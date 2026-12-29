using Stilldisk.Disk;
using Stilldisk.Format;
using Stilldisk.Vss;

namespace Stilldisk.Engine;

/// <summary>
/// Opens partition byte streams for backup capture and safety-guarded restore.
/// </summary>
public interface IPartitionStreamOpener
{
    /// <summary>
    /// Opens a read-only stream for a partition backed by an active VSS snapshot.
    /// </summary>
    Stream OpenSnapshotRead(IVssSnapshotHandle snapshot, PartitionDescriptor partition);

    /// <summary>
    /// Opens a read-only stream for a partition backed by an active VSS snapshot using the disk sector size.
    /// </summary>
    Stream OpenSnapshotRead(IVssSnapshotHandle snapshot, PartitionDescriptor partition, int sectorSizeBytes) =>
        OpenSnapshotRead(snapshot, partition);

    /// <summary>
    /// Opens a read-only stream for an unlettered raw partition (for example EFI, MSR, or Recovery).
    /// </summary>
    Stream OpenRawPartitionRead(DiskDescriptor disk, PartitionDescriptor partition);

    /// <summary>
    /// Opens a read-only stream for a sector-aligned byte range within a raw partition.
    /// </summary>
    Stream OpenRawPartitionRangeRead(
        DiskDescriptor disk,
        PartitionDescriptor partition,
        long offsetWithinPartition,
        long length);

    /// <summary>
    /// Opens a write stream for restoring a partition.
    /// Callers must invoke this only after <see cref="RestoreSafetyGuard"/> approves the target disk.
    /// </summary>
    Stream OpenRestorePartitionWrite(DiskDescriptor targetDisk, PartitionInfo partition);
}
