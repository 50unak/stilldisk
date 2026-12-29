using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Stilldisk.Engine;

/// <summary>
/// Resolves Windows paths through junctions, symlinks, SUBST drives, and volume mount points
/// using metadata-only (<c>desiredAccess = 0</c>) Win32 handles.
/// </summary>
public sealed class WindowsVolumePathResolver : IVolumePathResolver
{
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint FileShareAll = FileShareRead | FileShareWrite | FileShareDelete;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    private const uint VolumeNameDos = 0x0;
    private const uint VolumeNameGuid = 0x1;
    private const uint FileNameNormalized = 0x0;

    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorFilenameExceededRange = 206;
    private const int ErrorMoreData = 234;

    private const int MaxPathBufferLength = 32768;
    private const int InitialVolumeGuidBufferLength = 64;
    private const string ExtendedPathPrefix = @"\\?\";
    private const string ExtendedUncPrefix = @"\\?\UNC\";
    private const string VolumeGuidPrefix = @"\\?\Volume{";

    /// <inheritdoc />
    public string ResolveVolumeGuidPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        (string existingAncestor, _) = FindNearestExistingPath(path);
        using SafeFileHandle handle = OpenMetadataHandle(existingAncestor);

        string finalPath = GetFinalPath(handle, existingAncestor, VolumeNameGuid | FileNameNormalized);
        string mountPoint = GetVolumeMountPoint(finalPath);
        string rawVolumeName = GetVolumeGuidNameForMountPoint(mountPoint);

        return NormalizeVolumeGuidPath(rawVolumeName);
    }

    /// <summary>
    /// Resolves <paramref name="path"/> through reparse points and SUBST mappings to its final
    /// normalized path, preserving any non-existent trailing path segments.
    /// Falls back to <c>VOLUME_NAME_GUID</c> when the target volume has no DOS drive letter.
    /// </summary>
    public static string ResolveFinalPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        (string existingAncestor, List<string> trailingSegments) = FindNearestExistingPath(path);
        using SafeFileHandle handle = OpenMetadataHandle(existingAncestor);

        string resolvedBase;
        try
        {
            resolvedBase = GetFinalPath(handle, existingAncestor, VolumeNameDos | FileNameNormalized);
            resolvedBase = StripExtendedDrivePrefix(resolvedBase);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorPathNotFound)
        {
            resolvedBase = GetFinalPath(handle, existingAncestor, VolumeNameGuid | FileNameNormalized);
        }

        for (int i = trailingSegments.Count - 1; i >= 0; i--)
        {
            resolvedBase = Path.Combine(resolvedBase, trailingSegments[i]);
        }

        return resolvedBase;
    }

    internal static string NormalizeVolumeGuidPath(string volumeGuidPath)
    {
        if (string.IsNullOrWhiteSpace(volumeGuidPath))
        {
            throw new InvalidOperationException("Resolved volume GUID path is empty.");
        }

        string trimmed = volumeGuidPath.Trim().TrimEnd('\0');
        string normalized = trimmed.EndsWith('\\') ? trimmed : trimmed + '\\';

        if (!normalized.StartsWith(VolumeGuidPrefix, StringComparison.OrdinalIgnoreCase) ||
            !normalized.EndsWith(@"}\", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Resolved volume path '{volumeGuidPath}' is not a valid volume GUID path.");
        }

        string guidText = normalized[VolumeGuidPrefix.Length..^2];
        if (!Guid.TryParse(guidText, out Guid parsedGuid))
        {
            throw new InvalidOperationException(
                $"Resolved volume path '{volumeGuidPath}' contains an invalid GUID '{guidText}'.");
        }

        return $@"\\?\Volume{{{parsedGuid:D}}}\";
    }

    private static (string ExistingPath, List<string> TrailingSegments) FindNearestExistingPath(string path)
    {
        string current = Path.GetFullPath(path);
        List<string> trailingSegments = [];

        while (!string.IsNullOrEmpty(current))
        {
            uint attributes = NativeMethods.GetFileAttributesW(current);
            if (attributes != InvalidFileAttributes)
            {
                return (current, trailingSegments);
            }

            int error = Marshal.GetLastWin32Error();
            if (error is not (ErrorFileNotFound or ErrorPathNotFound))
            {
                throw new Win32Exception(
                    error,
                    $"Failed to query attributes for '{current}' while resolving '{path}'.");
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            string segment = Path.GetFileName(current);
            if (!string.IsNullOrEmpty(segment))
            {
                trailingSegments.Add(segment);
            }

            current = parent;
        }

        throw new InvalidOperationException(
            $"Unable to locate any existing ancestor directory for '{path}'.");
    }

    private static SafeFileHandle OpenMetadataHandle(string existingPath)
    {
        SafeFileHandle handle = NativeMethods.CreateFileW(
            existingPath,
            dwDesiredAccess: 0,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics,
            IntPtr.Zero);

        if (!handle.IsInvalid)
        {
            return handle;
        }

        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(
            error,
            $"Failed to open metadata handle for '{existingPath}' to resolve its underlying volume.");
    }

    private static string GetFinalPath(SafeFileHandle handle, string displayPath, uint flags)
    {
        int bufferLength = 260;
        while (bufferLength <= MaxPathBufferLength)
        {
            char[] buffer = new char[bufferLength];
            uint result = NativeMethods.GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, flags);
            if (result == 0)
            {
                int error = Marshal.GetLastWin32Error();
                throw new Win32Exception(
                    error,
                    $"GetFinalPathNameByHandleW failed for '{displayPath}'.");
            }

            if (result < buffer.Length)
            {
                return new string(buffer, 0, (int)result);
            }

            bufferLength = checked((int)Math.Min((long)result + 1, MaxPathBufferLength + 1));
        }

        throw new InvalidOperationException(
            $"GetFinalPathNameByHandleW exceeded maximum path buffer length ({MaxPathBufferLength}) for '{displayPath}'.");
    }

    private static string GetVolumeMountPoint(string resolvedPath)
    {
        int bufferLength = Math.Max(260, resolvedPath.Length + 2);
        while (bufferLength <= MaxPathBufferLength)
        {
            char[] buffer = new char[bufferLength];
            if (NativeMethods.GetVolumePathNameW(resolvedPath, buffer, (uint)buffer.Length))
            {
                int nullIndex = Array.IndexOf(buffer, '\0');
                string mountPoint = nullIndex >= 0
                    ? new string(buffer, 0, nullIndex)
                    : new string(buffer);

                if (string.IsNullOrWhiteSpace(mountPoint))
                {
                    throw new InvalidOperationException(
                        $"GetVolumePathNameW returned an empty mount point for '{resolvedPath}'.");
                }

                return mountPoint.EndsWith('\\') ? mountPoint : mountPoint + '\\';
            }

            int error = Marshal.GetLastWin32Error();
            if (error is ErrorMoreData or ErrorInsufficientBuffer or ErrorFilenameExceededRange &&
                bufferLength < MaxPathBufferLength)
            {
                bufferLength = Math.Min(bufferLength * 2, MaxPathBufferLength);
                continue;
            }

            throw new Win32Exception(
                error,
                $"GetVolumePathNameW failed for resolved path '{resolvedPath}'.");
        }

        throw new InvalidOperationException(
            $"GetVolumePathNameW exceeded maximum path buffer length ({MaxPathBufferLength}) for '{resolvedPath}'.");
    }

    private static string GetVolumeGuidNameForMountPoint(string mountPoint)
    {
        int bufferLength = InitialVolumeGuidBufferLength;
        while (bufferLength <= 512)
        {
            char[] buffer = new char[bufferLength];
            if (NativeMethods.GetVolumeNameForVolumeMountPointW(mountPoint, buffer, (uint)buffer.Length))
            {
                int nullIndex = Array.IndexOf(buffer, '\0');
                string volumeName = nullIndex >= 0
                    ? new string(buffer, 0, nullIndex)
                    : new string(buffer);

                if (string.IsNullOrWhiteSpace(volumeName))
                {
                    throw new InvalidOperationException(
                        $"GetVolumeNameForVolumeMountPointW returned an empty volume GUID for '{mountPoint}'.");
                }

                return volumeName;
            }

            int error = Marshal.GetLastWin32Error();
            if (error is ErrorMoreData or ErrorInsufficientBuffer && bufferLength < 512)
            {
                bufferLength *= 2;
                continue;
            }

            throw new Win32Exception(
                error,
                $"GetVolumeNameForVolumeMountPointW failed for mount point '{mountPoint}'.");
        }

        throw new InvalidOperationException(
            $"GetVolumeNameForVolumeMountPointW exceeded buffer limit for '{mountPoint}'.");
    }

    private static string StripExtendedDrivePrefix(string path)
    {
        if (path.StartsWith(ExtendedUncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[ExtendedUncPrefix.Length..];
        }

        if (path.StartsWith(ExtendedPathPrefix, StringComparison.Ordinal))
        {
            string remainder = path[ExtendedPathPrefix.Length..];
            if (remainder.Length >= 2 &&
                char.IsAsciiLetter(remainder[0]) &&
                remainder[1] == ':' &&
                (remainder.Length == 2 || remainder[2] == '\\'))
            {
                return remainder;
            }
        }

        return path;
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint GetFileAttributesW(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint GetFinalPathNameByHandleW(
            SafeFileHandle hFile,
            [Out] char[] lpszFilePath,
            uint cchFilePath,
            uint dwFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern bool GetVolumePathNameW(
            string lpszFileName,
            [Out] char[] lpszVolumePathName,
            uint cchBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern bool GetVolumeNameForVolumeMountPointW(
            string lpszVolumeMountPoint,
            [Out] char[] lpszVolumeName,
            uint cchBufferLength);
    }
}
