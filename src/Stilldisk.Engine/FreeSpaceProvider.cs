using System.Runtime.InteropServices;

namespace Stilldisk.Engine;

/// <summary>
/// Queries available free bytes on a backup destination volume before snapshot creation.
/// </summary>
public interface IFreeSpaceProvider
{
    /// <summary>
    /// Returns available free bytes for <paramref name="directoryPath"/>, or <see langword="null"/>
    /// when free space cannot be determined (for example, unready virtual volumes).
    /// </summary>
    long? TryGetAvailableFreeSpaceBytes(string directoryPath);
}

/// <summary>
/// Default <see cref="IFreeSpaceProvider"/> using <c>GetDiskFreeSpaceExW</c> on Windows so
/// extended-length paths, NTFS volume mount points, directory junctions, and UNC shares report
/// the true target volume's available space. Falls back to <see cref="DriveInfo"/> elsewhere.
/// </summary>
public sealed class DriveInfoFreeSpaceProvider : IFreeSpaceProvider
{
    public long? TryGetAvailableFreeSpaceBytes(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return null;
        }

        try
        {
            string fullPath = Path.GetFullPath(directoryPath);
            string? probeDir = FindNearestExistingDirectory(fullPath);
            if (probeDir is null)
            {
                return null;
            }

            if (OperatingSystem.IsWindows())
            {
                if (NativeMethods.GetDiskFreeSpaceExW(
                        probeDir,
                        out ulong freeBytesAvailable,
                        out _,
                        out _))
                {
                    return freeBytesAvailable > long.MaxValue ? long.MaxValue : (long)freeBytesAvailable;
                }

                return null;
            }

            string? root = Path.GetPathRoot(probeDir);
            if (string.IsNullOrWhiteSpace(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return null;
            }

            DriveInfo drive = new(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? FindNearestExistingDirectory(string fullPath)
    {
        string? current = fullPath;
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (Directory.Exists(current))
            {
                return current;
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            current = parent;
        }

        return Path.GetPathRoot(fullPath);
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetDiskFreeSpaceExW(
            string lpDirectoryName,
            out ulong lpFreeBytesAvailableToCaller,
            out ulong lpTotalNumberOfBytes,
            out ulong lpTotalNumberOfFreeBytes);
    }
}
