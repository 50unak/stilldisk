using System.Buffers.Binary;
using System.Text;

namespace Stilldisk.Disk.Tests;

public sealed class WindowsDiskParsersTests
{
    [Fact]
    public void ParsePhysicalDriveNumbersFindsSparseSortedNumbers()
    {
        char[] multiString = "COM1\0PhysicalDrive3\0physicaldrive0\0PhysicalDrive10\0PhysicalDriveX\0\0".ToCharArray();

        IReadOnlyList<int> numbers = WindowsDiskParsers.ParsePhysicalDriveNumbers(multiString);

        Assert.Equal([0, 3, 10], numbers);
    }

    [Fact]
    public void ParseVolumeDiskExtentsReadsMultipleExtents()
    {
        byte[] buffer = new byte[8 + (24 * 2)];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8, 4), 0);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(16, 8), 1_048_576);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(24, 8), 536_870_912);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(32, 4), 2);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(40, 8), 2_097_152);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(48, 8), 1_073_741_824);

        IReadOnlyList<WindowsDiskParsers.VolumeDiskExtent> extents =
            WindowsDiskParsers.ParseVolumeDiskExtents(buffer);

        Assert.Equal(2, extents.Count);
        Assert.Equal(new WindowsDiskParsers.VolumeDiskExtent(0, 1_048_576, 536_870_912), extents[0]);
        Assert.Equal(new WindowsDiskParsers.VolumeDiskExtent(2, 2_097_152, 1_073_741_824), extents[1]);
    }

    [Fact]
    public void ParseStorageDeviceDescriptorReadsModelSerialAndUsbFlag()
    {
        byte[] vendor = Encoding.ASCII.GetBytes("SanDisk\0");
        byte[] product = Encoding.ASCII.GetBytes("Extreme SSD\0");
        byte[] serial = Encoding.ASCII.GetBytes("  ABC123\0");

        int vendorOffset = 40;
        int productOffset = vendorOffset + vendor.Length;
        int serialOffset = productOffset + product.Length;
        byte[] buffer = new byte[serialOffset + serial.Length];

        buffer[10] = 0; // RemovableMedia = false
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(12, 4), (uint)vendorOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16, 4), (uint)productOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(24, 4), (uint)serialOffset);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(28, 4), 7); // BusTypeUsb
        vendor.CopyTo(buffer, vendorOffset);
        product.CopyTo(buffer, productOffset);
        serial.CopyTo(buffer, serialOffset);

        WindowsDiskParsers.StorageDeviceDetails details =
            WindowsDiskParsers.ParseStorageDeviceDescriptor(buffer);

        Assert.Equal("SanDisk Extreme SSD", details.Model);
        Assert.Equal("ABC123", details.SerialNumber);
        Assert.True(details.IsRemovable);
    }

    [Fact]
    public void ParseDriveLayoutExReadsGptDiskAndPartitions()
    {
        Guid diskId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        Guid typeId = Guid.Parse("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
        Guid partId = Guid.Parse("99999999-8888-7777-6666-555555555555");

        byte[] buffer = new byte[48 + (144 * 2)];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), 1); // GPT
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), 2);
        diskId.TryWriteBytes(buffer.AsSpan(8, 16));

        // Entry 0: empty slot (size 0) should be skipped.
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(48, 4), 1);

        // Entry 1: valid GPT partition.
        int entryOffset = 48 + 144;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(entryOffset, 4), 1); // GPT
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(entryOffset + 8, 8), 16_777_216);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(entryOffset + 16, 8), 107_374_182_400);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(entryOffset + 24, 4), 2);
        typeId.TryWriteBytes(buffer.AsSpan(entryOffset + 32, 16));
        partId.TryWriteBytes(buffer.AsSpan(entryOffset + 48, 16));
        Encoding.Unicode.GetBytes("Data\0").CopyTo(buffer, entryOffset + 72);

        WindowsDiskParsers.DriveLayoutDetails layout = WindowsDiskParsers.ParseDriveLayoutEx(buffer);

        Assert.Equal(PartitionStyle.Gpt, layout.PartitionStyle);
        Assert.Equal(diskId.ToString("D"), layout.GptDiskId);
        Assert.Single(layout.Partitions);
        Assert.Equal(2, layout.Partitions[0].Index);
        Assert.Equal(partId.ToString("D"), layout.Partitions[0].GptPartitionId);
        Assert.Equal(typeId.ToString("D"), layout.Partitions[0].GptTypeId);
        Assert.Equal("Data", layout.Partitions[0].Name);
        Assert.Equal(16_777_216, layout.Partitions[0].StartOffsetBytes);
        Assert.Equal(107_374_182_400, layout.Partitions[0].SizeBytes);
    }

    [Fact]
    public void ParseVolumeDiskExtentsThrowsWhenBufferIsTruncated()
    {
        byte[] buffer = new byte[8 + 12];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), 1);

        Assert.Throws<InvalidDataException>(() => WindowsDiskParsers.ParseVolumeDiskExtents(buffer));
        Assert.Throws<InvalidDataException>(() => WindowsDiskParsers.ParseVolumeDiskExtents([1, 2, 3]));
    }

    [Fact]
    public void ParseLogicalSectorSizeReadsOffset16NotOffset20()
    {
        byte[] buffer = new byte[28];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16, 4), 4096);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(20, 4), 512);

        int sectorSize = WindowsDiskParsers.ParseLogicalSectorSize(buffer);

        Assert.Equal(4096, sectorSize);
    }

    [Fact]
    public void ParseDiskGeometryExReadsSizeAndSectorSize()
    {
        byte[] buffer = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(20, 4), 512);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(24, 8), 256_000_000_000);

        (long diskSizeBytes, int bytesPerSector) = WindowsDiskParsers.ParseDiskGeometryEx(buffer);

        Assert.Equal(256_000_000_000, diskSizeBytes);
        Assert.Equal(512, bytesPerSector);
    }

    [Fact]
    public void ParseStorageDeviceDescriptorHandlesInvalidAndUnterminatedOffsets()
    {
        byte[] product = Encoding.ASCII.GetBytes("NoNullProduct");
        int productOffset = 36;
        byte[] buffer = new byte[productOffset + product.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(12, 4), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16, 4), (uint)productOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(24, 4), (uint)buffer.Length);
        product.CopyTo(buffer, productOffset);

        WindowsDiskParsers.StorageDeviceDetails details =
            WindowsDiskParsers.ParseStorageDeviceDescriptor(buffer);

        Assert.Equal("NoNullProduct", details.Model);
        Assert.Equal(string.Empty, details.SerialNumber);
        Assert.False(details.IsRemovable);
    }

    [Fact]
    public void ParseDriveLayoutExThrowsWhenBufferIsTruncated()
    {
        byte[] buffer = new byte[48 + 100];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), 1); // GPT
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), 1);

        Assert.Throws<InvalidDataException>(() => WindowsDiskParsers.ParseDriveLayoutEx(buffer));
        Assert.Throws<InvalidDataException>(() => WindowsDiskParsers.ParseDriveLayoutEx(new byte[16]));
    }

    [Fact]
    public void ParseDriveLayoutExSkipsGptPartitionNumberZeroEvenWithGuid()
    {
        Guid diskId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        Guid partId = Guid.Parse("99999999-8888-7777-6666-555555555555");

        byte[] buffer = new byte[48 + 144];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), 1); // GPT
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), 1);
        diskId.TryWriteBytes(buffer.AsSpan(8, 16));

        int entryOffset = 48;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(entryOffset, 4), 1); // GPT
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(entryOffset + 8, 8), 1_048_576);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(entryOffset + 16, 8), 104_857_600);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(entryOffset + 24, 4), 0); // unnumbered
        partId.TryWriteBytes(buffer.AsSpan(entryOffset + 48, 16));

        WindowsDiskParsers.DriveLayoutDetails layout = WindowsDiskParsers.ParseDriveLayoutEx(buffer);

        Assert.Equal(PartitionStyle.Gpt, layout.PartitionStyle);
        Assert.Empty(layout.Partitions);
    }

    [Fact]
    public void ParseDriveLettersAndVolumeDevicePathNormalizeValues()
    {
        IReadOnlyList<string> letters = WindowsDiskParsers.ParseDriveLetters("d:\\\0C:\\\0\0".ToCharArray());

        Assert.Equal(["C:", "D:"], letters);
        Assert.Equal(@"\\.\C:", WindowsDiskParsers.ToVolumeDevicePath(@"C:\"));
        Assert.Null(WindowsDiskParsers.ToVolumeDevicePath(@"\\server\share"));
    }

    [Theory]
    [InlineData(0x0000000000000000UL)]
    [InlineData(0x8000000000000001UL)]
    [InlineData(0xC000000000000001UL)]
    public void ParseDriveLayoutExReadsGptAttributesAtOffset64(ulong expectedAttributes)
    {
        Guid diskId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        Guid typeId = Guid.Parse("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
        Guid partId = Guid.Parse("99999999-8888-7777-6666-555555555555");

        byte[] buffer = new byte[48 + 144];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), 1); // GPT
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), 1);
        diskId.TryWriteBytes(buffer.AsSpan(8, 16));

        int entryOffset = 48;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(entryOffset, 4), 1); // GPT
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(entryOffset + 8, 8), 16_777_216);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(entryOffset + 16, 8), 107_374_182_400);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(entryOffset + 24, 4), 1);
        typeId.TryWriteBytes(buffer.AsSpan(entryOffset + 32, 16));
        partId.TryWriteBytes(buffer.AsSpan(entryOffset + 48, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(entryOffset + 64, 8), expectedAttributes);
        Encoding.Unicode.GetBytes("Recovery\0").CopyTo(buffer, entryOffset + 72);

        WindowsDiskParsers.DriveLayoutDetails layout = WindowsDiskParsers.ParseDriveLayoutEx(buffer);

        Assert.Single(layout.Partitions);
        Assert.Equal(expectedAttributes, layout.Partitions[0].GptAttributes);
        Assert.Equal("Recovery", layout.Partitions[0].Name);
    }

    [Fact]
    public void HasBitLockerBootSectorSignatureMatchesOnlyFveOemId()
    {
        Assert.True(WindowsDiskParsers.HasBitLockerBootSectorSignature(CreateBootSector("-FVE-FS-")));
        Assert.False(WindowsDiskParsers.HasBitLockerBootSectorSignature(CreateBootSector("NTFS    ")));
        Assert.False(WindowsDiskParsers.HasBitLockerBootSectorSignature(CreateBootSector("MSDOS5.0")));
        Assert.False(WindowsDiskParsers.HasBitLockerBootSectorSignature(new byte[10]));
        Assert.False(WindowsDiskParsers.HasBitLockerBootSectorSignature(new byte[512]));
    }

    [Theory]
    [InlineData(true, true, "NTFS", BitLockerStatus.EncryptedUnlocked)]
    [InlineData(true, true, "FAT32", BitLockerStatus.EncryptedUnlocked)]
    [InlineData(true, true, "", BitLockerStatus.EncryptedLocked)]
    [InlineData(true, true, "   ", BitLockerStatus.EncryptedLocked)]
    [InlineData(true, true, "BitLocker", BitLockerStatus.EncryptedLocked)]
    [InlineData(true, true, null, BitLockerStatus.EncryptedLocked)]
    [InlineData(true, false, "NTFS", BitLockerStatus.NotEncrypted)]
    [InlineData(true, false, "", BitLockerStatus.NotEncrypted)]
    [InlineData(false, true, "NTFS", BitLockerStatus.Unknown)]
    [InlineData(false, false, "NTFS", BitLockerStatus.Unknown)]
    public void ClassifyBitLockerStatusReturnsExpectedState(
        bool readSucceeded,
        bool hasSignature,
        string? fileSystem,
        BitLockerStatus expected)
    {
        BitLockerStatus actual = WindowsDiskParsers.ClassifyBitLockerStatus(
            readSucceeded,
            hasSignature,
            fileSystem);

        Assert.Equal(expected, actual);
    }

    private static byte[] CreateBootSector(string oemId)
    {
        byte[] sector = new byte[512];
        Encoding.ASCII.GetBytes(oemId).CopyTo(sector, 3);
        return sector;
    }
}
