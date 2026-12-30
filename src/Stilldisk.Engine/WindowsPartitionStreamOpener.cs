using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Stilldisk.Disk;
using Stilldisk.Format;
using Stilldisk.Vss;

namespace Stilldisk.Engine;

/// <summary>
/// Opens Windows VSS snapshot devices and raw partition ranges strictly read-only.
/// Live partition restore writes are disabled inside running Windows per ADR 0004.
/// </summary>
public sealed class WindowsPartitionStreamOpener : IPartitionStreamOpener
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint FileShareAll = FileShareRead | FileShareWrite | FileShareDelete;
    private const uint OpenExisting = 3;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const int ErrorAccessDenied = 5;
    private const int MinSectorSizeBytes = 512;
    private const int DefaultSnapshotSectorSizeBytes = 4096;
    private const int FileStreamBufferSizeBytes = 1;

    public Stream OpenSnapshotRead(IVssSnapshotHandle snapshot, PartitionDescriptor partition)
    {
        return OpenSnapshotRead(snapshot, partition, DefaultSnapshotSectorSizeBytes);
    }

    public Stream OpenSnapshotRead(IVssSnapshotHandle snapshot, PartitionDescriptor partition, int sectorSizeBytes)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot.SnapshotDevicePath);
        ArgumentOutOfRangeException.ThrowIfNegative(partition.SizeBytes);

        if (sectorSizeBytes < MinSectorSizeBytes || !System.Numerics.BitOperations.IsPow2(sectorSizeBytes))
        {
            throw new ArgumentOutOfRangeException(
                nameof(sectorSizeBytes),
                sectorSizeBytes,
                $"Sector size must be a power of two >= {MinSectorSizeBytes} bytes.");
        }

        if (partition.SizeBytes % sectorSizeBytes != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(partition),
                partition.SizeBytes,
                $"Partition {partition.Index} SizeBytes ({partition.SizeBytes}) must align to sector size ({sectorSizeBytes}).");
        }

        string devicePath = snapshot.SnapshotDevicePath.TrimEnd('\\');
        if (string.IsNullOrWhiteSpace(devicePath))
        {
            throw new ArgumentException("Snapshot device path is empty after trimming.", nameof(snapshot));
        }

        SafeFileHandle handle = OpenReadOnlyHandle(devicePath);
        FileStream? fileStream = null;
        try
        {
            fileStream = new FileStream(handle, FileAccess.Read, FileStreamBufferSizeBytes, isAsync: false);
            return WrapBoundedSectorAligned(fileStream, sectorSizeBytes, partition.SizeBytes);
        }
        catch
        {
            if (fileStream is not null)
            {
                fileStream.Dispose();
            }
            else
            {
                handle.Dispose();
            }

            throw;
        }
    }

    public Stream OpenRawPartitionRead(DiskDescriptor disk, PartitionDescriptor partition)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(partition);
        return OpenRawPartitionRangeRead(disk, partition, offsetWithinPartition: 0, length: partition.SizeBytes);
    }

    public Stream OpenRawPartitionRangeRead(
        DiskDescriptor disk,
        PartitionDescriptor partition,
        long offsetWithinPartition,
        long length)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentException.ThrowIfNullOrWhiteSpace(disk.DevicePath);
        ArgumentOutOfRangeException.ThrowIfNegative(disk.SizeBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(disk.SectorSizeBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(partition.StartOffsetBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(partition.SizeBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(offsetWithinPartition);
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        if (partition.StartOffsetBytes % disk.SectorSizeBytes != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(partition),
                partition.StartOffsetBytes,
                $"Partition {partition.Index} StartOffsetBytes must align to sector size ({disk.SectorSizeBytes}).");
        }

        if (partition.SizeBytes % disk.SectorSizeBytes != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(partition),
                partition.SizeBytes,
                $"Partition {partition.Index} SizeBytes must align to sector size ({disk.SectorSizeBytes}).");
        }

        if (offsetWithinPartition % disk.SectorSizeBytes != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(offsetWithinPartition),
                offsetWithinPartition,
                $"Range offset within partition {partition.Index} must align to sector size ({disk.SectorSizeBytes}).");
        }

        if (length % disk.SectorSizeBytes != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(length),
                length,
                $"Range length within partition {partition.Index} must align to sector size ({disk.SectorSizeBytes}).");
        }

        if (partition.StartOffsetBytes > disk.SizeBytes ||
            partition.SizeBytes > disk.SizeBytes - partition.StartOffsetBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(partition),
                $"Partition {partition.Index} bounds [{partition.StartOffsetBytes}, +{partition.SizeBytes}) exceed disk size {disk.SizeBytes}.");
        }

        if (offsetWithinPartition > partition.SizeBytes ||
            length > partition.SizeBytes - offsetWithinPartition)
        {
            throw new ArgumentOutOfRangeException(
                nameof(length),
                $"Partition {partition.Index} range [{offsetWithinPartition}, +{length}) exceeds partition size {partition.SizeBytes}.");
        }

        long seekOffset = checked(partition.StartOffsetBytes + offsetWithinPartition);
        SafeFileHandle handle = OpenReadOnlyHandle(disk.DevicePath);
        FileStream? fileStream = null;
        try
        {
            fileStream = new FileStream(handle, FileAccess.Read, FileStreamBufferSizeBytes, isAsync: false);
            long seeked = fileStream.Seek(seekOffset, SeekOrigin.Begin);
            if (seeked != seekOffset)
            {
                throw new IOException(
                    $"Failed to seek raw disk '{disk.DevicePath}' to offset {seekOffset} (landed at {seeked}).");
            }

            return WrapBoundedSectorAligned(fileStream, disk.SectorSizeBytes, length);
        }
        catch
        {
            if (fileStream is not null)
            {
                fileStream.Dispose();
            }
            else
            {
                handle.Dispose();
            }

            throw;
        }
    }

    public Stream OpenRestorePartitionWrite(DiskDescriptor targetDisk, PartitionInfo partition)
    {
        throw new NotSupportedException(
            "Live partition restore writes inside running Windows are not supported in v0. " +
            "Restore disks using the Linux recovery ISO (see ADR 0004).");
    }

    /// <summary>
    /// Places <see cref="BoundedReadStream"/> inside <see cref="SectorAlignedReadStream"/> so aligned
    /// buffer refills never read past the declared partition or range boundary into adjacent data or
    /// beyond the end of the physical disk.
    /// </summary>
    internal static Stream WrapBoundedSectorAligned(Stream inner, int sectorSizeBytes, long maxBytes)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sectorSizeBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);

        if (maxBytes % sectorSizeBytes != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxBytes),
                maxBytes,
                $"Bound length ({maxBytes}) must align to sector size ({sectorSizeBytes}).");
        }

        int alignedBufferSize = SectorAlignedReadStream.AlignBufferSize(sectorSizeBytes);
        BoundedReadStream bounded = new(inner, maxBytes, ownsStream: true);
        try
        {
            return new SectorAlignedReadStream(bounded, sectorSizeBytes, alignedBufferSize, ownsStream: true);
        }
        catch
        {
            bounded.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenReadOnlyHandle(string devicePath)
    {
        SafeFileHandle handle = NativeMethods.CreateFileW(
            devicePath,
            GenericRead,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagSequentialScan,
            IntPtr.Zero);

        if (!handle.IsInvalid)
        {
            return handle;
        }

        int error = Marshal.GetLastWin32Error();
        handle.Dispose();

        if (error == ErrorAccessDenied)
        {
            throw new UnauthorizedAccessException($"Read-only access to '{devicePath}' was denied.");
        }

        throw new Win32Exception(error, $"Failed to open '{devicePath}' for read-only access.");
    }

    private static class NativeMethods
    {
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
    }
}
