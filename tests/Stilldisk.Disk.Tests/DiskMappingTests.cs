using Stilldisk.Format;

namespace Stilldisk.Disk.Tests;

public sealed class DiskMappingTests
{
    [Fact]
    public void ToFormatDiskInfoMapsExpectedFields()
    {
        DiskDescriptor disk = new()
        {
            Number = 2,
            DevicePath = @"\\.\PhysicalDrive2",
            Model = "Samsung SSD 990 PRO",
            SerialNumber = "S6Z2NJ0X123456",
            GptDiskId = "12345678-1234-5678-1234-567812345678",
            SizeBytes = 2_000_398_934_016,
            SectorSizeBytes = 512,
            PartitionStyle = PartitionStyle.Gpt,
            IsOsDisk = false,
            IsRemovable = false,
        };

        DiskInfo info = disk.ToFormatDiskInfo();

        Assert.Equal(disk.SizeBytes, info.SizeBytes);
        Assert.Equal(disk.SectorSizeBytes, info.SectorSizeBytes);
        Assert.Equal(disk.GptDiskId, info.GptDiskId);
        Assert.Equal(disk.Model, info.Model);
    }

    [Fact]
    public void ToFormatPartitionInfoMapsExpectedFields()
    {
        PartitionDescriptor partition = new()
        {
            Index = 3,
            GptPartitionId = "87654321-4321-8765-4321-876543218765",
            GptTypeId = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
            Name = "Basic data partition",
            StartOffsetBytes = 122_683_392,
            SizeBytes = 100_000_000_000,
            FileSystem = "NTFS",
            DriveLetters = ["C:"],
        };

        PartitionInfo info = partition.ToFormatPartitionInfo();

        Assert.Equal(partition.Index, info.Index);
        Assert.Equal(partition.GptPartitionId, info.GptPartitionId);
        Assert.Equal(partition.GptTypeId, info.GptTypeId);
        Assert.Equal(partition.Name, info.Name);
        Assert.Equal(partition.StartOffsetBytes, info.StartOffsetBytes);
        Assert.Equal(partition.SizeBytes, info.SizeBytes);
        Assert.Equal(partition.FileSystem, info.FileSystem);
        Assert.Empty(info.Chunks);
        Assert.Equal(0, info.ContentLengthBytes);
    }
}
