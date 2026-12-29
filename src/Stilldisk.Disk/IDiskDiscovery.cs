using Stilldisk.Format;

namespace Stilldisk.Disk;

/// <summary>
/// Provides read-only discovery of disks and partitions.
/// </summary>
public interface IDiskDiscovery
{
    IReadOnlyList<DiskDescriptor> ListDisks();
}

/// <summary>
/// Maps disk discovery models to backup manifest format models.
/// </summary>
public static class DiskMappingExtensions
{
    public static DiskInfo ToFormatDiskInfo(this DiskDescriptor disk)
    {
        ArgumentNullException.ThrowIfNull(disk);
        return new DiskInfo
        {
            SizeBytes = disk.SizeBytes,
            SectorSizeBytes = disk.SectorSizeBytes,
            GptDiskId = disk.GptDiskId,
            Model = disk.Model,
        };
    }

    public static PartitionInfo ToFormatPartitionInfo(this PartitionDescriptor partition)
    {
        ArgumentNullException.ThrowIfNull(partition);
        return new PartitionInfo
        {
            Index = partition.Index,
            GptPartitionId = partition.GptPartitionId,
            GptTypeId = partition.GptTypeId,
            Name = partition.Name,
            StartOffsetBytes = partition.StartOffsetBytes,
            SizeBytes = partition.SizeBytes,
            FileSystem = partition.FileSystem,
            GptAttributes = partition.GptAttributes == 0
                ? null
                : $"0x{partition.GptAttributes:x16}",
        };
    }
}
