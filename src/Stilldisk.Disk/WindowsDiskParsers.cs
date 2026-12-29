using System.Buffers.Binary;
using System.Text;

namespace Stilldisk.Disk;

internal static class WindowsDiskParsers
{
    private const int BusTypeUsb = 7;
    private const int Win32PartitionStyleMbr = 0;
    private const int Win32PartitionStyleGpt = 1;
    private const int Win32PartitionStyleRaw = 2;

    private const int StorageDeviceDescriptorMinSize = 36;
    private const int AccessAlignmentDescriptorMinSize = 20;
    private const int DiskGeometryExMinSize = 32;
    private const int VolumeDiskExtentsHeaderSize = 8;
    private const int DiskExtentStride = 24;
    private const int DriveLayoutExHeaderSize = 48;
    private const int PartitionInfoExStride = 144;
    private const int GptAttributesOffsetInPartition = 64;
    private const int GptAttributesByteLength = 8;
    private const int GptNameOffsetInPartition = 72;
    private const int GptNameByteLength = 72;
    private const int BootSectorOemIdOffset = 3;
    private const int BootSectorOemIdLength = 8;

    internal sealed record StorageDeviceDetails(
        string Model,
        string SerialNumber,
        bool IsRemovable);

    internal sealed record VolumeDiskExtent(
        int DiskNumber,
        long StartingOffset,
        long ExtentLength);

    internal sealed record DriveLayoutDetails(
        PartitionStyle PartitionStyle,
        string GptDiskId,
        IReadOnlyList<RawPartitionEntry> Partitions);

    internal sealed record RawPartitionEntry(
        int Index,
        PartitionStyle PartitionStyle,
        string GptPartitionId,
        string GptTypeId,
        string Name,
        long StartOffsetBytes,
        long SizeBytes,
        ulong GptAttributes = 0);

    internal static IReadOnlyList<int> ParsePhysicalDriveNumbers(ReadOnlySpan<char> multiString)
    {
        const string prefix = "PhysicalDrive";
        SortedSet<int> numbers = [];
        int start = 0;

        while (start < multiString.Length)
        {
            int nullIndex = multiString[start..].IndexOf('\0');
            int length = nullIndex < 0 ? multiString.Length - start : nullIndex;
            if (length == 0)
            {
                break;
            }

            ReadOnlySpan<char> entry = multiString.Slice(start, length);
            if (entry.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                entry.Length > prefix.Length &&
                int.TryParse(entry[prefix.Length..], out int driveNumber) &&
                driveNumber >= 0)
            {
                numbers.Add(driveNumber);
            }

            if (nullIndex < 0)
            {
                break;
            }

            start += nullIndex + 1;
        }

        return [.. numbers];
    }

    internal static IReadOnlyList<VolumeDiskExtent> ParseVolumeDiskExtents(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < VolumeDiskExtentsHeaderSize)
        {
            throw new InvalidDataException(
                $"VOLUME_DISK_EXTENTS buffer is truncated: expected at least {VolumeDiskExtentsHeaderSize} bytes, got {buffer.Length}.");
        }

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        long requiredLength = VolumeDiskExtentsHeaderSize + ((long)count * DiskExtentStride);
        if (buffer.Length < requiredLength)
        {
            throw new InvalidDataException(
                $"VOLUME_DISK_EXTENTS buffer is truncated: expected at least {requiredLength} bytes, got {buffer.Length}.");
        }

        List<VolumeDiskExtent> extents = [];

        for (uint i = 0; i < count; i++)
        {
            int offset = VolumeDiskExtentsHeaderSize + ((int)i * DiskExtentStride);
            uint diskNumber = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset, 4));
            long startingOffset = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(offset + 8, 8));
            long extentLength = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(offset + 16, 8));

            if (diskNumber <= int.MaxValue && extentLength > 0)
            {
                extents.Add(new VolumeDiskExtent((int)diskNumber, startingOffset, extentLength));
            }
        }

        return extents;
    }

    internal static StorageDeviceDetails ParseStorageDeviceDescriptor(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < StorageDeviceDescriptorMinSize)
        {
            return new StorageDeviceDetails(string.Empty, string.Empty, false);
        }

        bool removableMedia = buffer[10] != 0;
        uint vendorOffset = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(12, 4));
        uint productOffset = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(16, 4));
        uint serialOffset = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(24, 4));
        int busType = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(28, 4));

        string vendor = ReadAsciiZ(buffer, vendorOffset);
        string product = ReadAsciiZ(buffer, productOffset);
        string serial = ReadAsciiZ(buffer, serialOffset);
        string model = CombineModel(vendor, product);
        bool isRemovable = removableMedia || busType == BusTypeUsb;

        return new StorageDeviceDetails(model, serial, isRemovable);
    }

    internal static int ParseLogicalSectorSize(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < AccessAlignmentDescriptorMinSize)
        {
            return 0;
        }

        uint bytesPerLogicalSector = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(16, 4));
        return bytesPerLogicalSector > 0 && bytesPerLogicalSector <= int.MaxValue
            ? (int)bytesPerLogicalSector
            : 0;
    }

    internal static (long DiskSizeBytes, int BytesPerSector) ParseDiskGeometryEx(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < DiskGeometryExMinSize)
        {
            return (0, 0);
        }

        uint bytesPerSector = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(20, 4));
        long diskSize = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(24, 8));
        int sectorSize = bytesPerSector > 0 && bytesPerSector <= int.MaxValue
            ? (int)bytesPerSector
            : 0;

        return (diskSize > 0 ? diskSize : 0, sectorSize);
    }

    internal static DriveLayoutDetails ParseDriveLayoutEx(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < DriveLayoutExHeaderSize)
        {
            throw new InvalidDataException(
                $"DRIVE_LAYOUT_INFORMATION_EX buffer is truncated: expected at least {DriveLayoutExHeaderSize} bytes, got {buffer.Length}.");
        }

        uint rawStyle = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(0, 4));
        uint partitionCount = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(4, 4));
        long requiredLength = DriveLayoutExHeaderSize + ((long)partitionCount * PartitionInfoExStride);
        if (buffer.Length < requiredLength)
        {
            throw new InvalidDataException(
                $"DRIVE_LAYOUT_INFORMATION_EX buffer is truncated: expected at least {requiredLength} bytes, got {buffer.Length}.");
        }

        PartitionStyle diskStyle = MapPartitionStyle(rawStyle);
        string gptDiskId = string.Empty;

        if (diskStyle == PartitionStyle.Gpt)
        {
            Guid diskGuid = new(buffer.Slice(8, 16));
            if (diskGuid != Guid.Empty)
            {
                gptDiskId = diskGuid.ToString("D");
            }
        }

        List<RawPartitionEntry> partitions = [];
        for (uint i = 0; i < partitionCount; i++)
        {
            int offset = DriveLayoutExHeaderSize + ((int)i * PartitionInfoExStride);
            ReadOnlySpan<byte> entry = buffer.Slice(offset, PartitionInfoExStride);
            PartitionStyle partStyle = MapPartitionStyle(BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(0, 4)));
            long startOffset = BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(8, 8));
            long sizeBytes = BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(16, 8));
            uint partitionNumber = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(24, 4));

            if (sizeBytes <= 0 || partitionNumber == 0 || partitionNumber > int.MaxValue)
            {
                continue;
            }

            string gptPartitionId = string.Empty;
            string gptTypeId = string.Empty;
            string name = string.Empty;
            ulong gptAttributes = 0;

            if (partStyle == PartitionStyle.Gpt)
            {
                Guid typeGuid = new(entry.Slice(32, 16));
                Guid partGuid = new(entry.Slice(48, 16));
                if (typeGuid != Guid.Empty)
                {
                    gptTypeId = typeGuid.ToString("D");
                }

                if (partGuid != Guid.Empty)
                {
                    gptPartitionId = partGuid.ToString("D");
                }

                gptAttributes = BinaryPrimitives.ReadUInt64LittleEndian(
                    entry.Slice(GptAttributesOffsetInPartition, GptAttributesByteLength));
                name = ReadUtf16Z(entry.Slice(GptNameOffsetInPartition, GptNameByteLength));
            }

            partitions.Add(new RawPartitionEntry(
                Index: (int)partitionNumber,
                PartitionStyle: partStyle,
                GptPartitionId: gptPartitionId,
                GptTypeId: gptTypeId,
                Name: name,
                StartOffsetBytes: startOffset,
                SizeBytes: sizeBytes,
                GptAttributes: gptAttributes));
        }

        partitions.Sort(static (left, right) =>
        {
            int byOffset = left.StartOffsetBytes.CompareTo(right.StartOffsetBytes);
            return byOffset != 0 ? byOffset : left.Index.CompareTo(right.Index);
        });

        return new DriveLayoutDetails(diskStyle, gptDiskId, partitions);
    }

    internal static bool HasBitLockerBootSectorSignature(ReadOnlySpan<byte> sector0) =>
        sector0.Length >= BootSectorOemIdOffset + BootSectorOemIdLength &&
        sector0.Slice(BootSectorOemIdOffset, BootSectorOemIdLength).SequenceEqual("-FVE-FS-"u8);

    internal static BitLockerStatus ClassifyBitLockerStatus(
        bool readSucceeded,
        bool hasBitLockerSignature,
        string? volumeFileSystem)
    {
        if (!readSucceeded)
        {
            return BitLockerStatus.Unknown;
        }

        if (!hasBitLockerSignature)
        {
            return BitLockerStatus.NotEncrypted;
        }

        return !string.IsNullOrWhiteSpace(volumeFileSystem) &&
            !string.Equals(volumeFileSystem.Trim(), "BitLocker", StringComparison.OrdinalIgnoreCase)
                ? BitLockerStatus.EncryptedUnlocked
                : BitLockerStatus.EncryptedLocked;
    }

    internal static IReadOnlyList<string> ParseDriveLetters(ReadOnlySpan<char> multiString)
    {
        SortedSet<string> letters = new(StringComparer.OrdinalIgnoreCase);
        int start = 0;

        while (start < multiString.Length)
        {
            int nullIndex = multiString[start..].IndexOf('\0');
            int length = nullIndex < 0 ? multiString.Length - start : nullIndex;
            if (length == 0)
            {
                break;
            }

            ReadOnlySpan<char> path = multiString.Slice(start, length);
            if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
            {
                string letter = $"{char.ToUpperInvariant(path[0])}:";
                letters.Add(letter);
            }

            if (nullIndex < 0)
            {
                break;
            }

            start += nullIndex + 1;
        }

        return [.. letters];
    }

    internal static string? ToVolumeDevicePath(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return null;
        }

        string trimmed = rootPath.Trim().TrimEnd('\\');
        if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return $@"\\.\{trimmed}";
        }

        return null;
    }

    private static PartitionStyle MapPartitionStyle(uint value) => value switch
    {
        Win32PartitionStyleMbr => PartitionStyle.Mbr,
        Win32PartitionStyleGpt => PartitionStyle.Gpt,
        Win32PartitionStyleRaw => PartitionStyle.Raw,
        _ => PartitionStyle.Unknown,
    };

    private static string ReadAsciiZ(ReadOnlySpan<byte> buffer, uint offset)
    {
        if (offset == 0 || offset >= buffer.Length)
        {
            return string.Empty;
        }

        ReadOnlySpan<byte> slice = buffer[(int)offset..];
        int nullIndex = slice.IndexOf((byte)0);
        if (nullIndex >= 0)
        {
            slice = slice[..nullIndex];
        }

        string raw = Encoding.ASCII.GetString(slice);
        return CleanPrintable(raw);
    }

    private static string ReadUtf16Z(ReadOnlySpan<byte> bytes)
    {
        string raw = Encoding.Unicode.GetString(bytes);
        int nullIndex = raw.IndexOf('\0');
        if (nullIndex >= 0)
        {
            raw = raw[..nullIndex];
        }

        return CleanPrintable(raw);
    }

    private static string CombineModel(string vendor, string product)
    {
        if (string.IsNullOrEmpty(vendor))
        {
            return product;
        }

        if (string.IsNullOrEmpty(product))
        {
            return vendor;
        }

        return product.StartsWith(vendor, StringComparison.OrdinalIgnoreCase)
            ? product
            : $"{vendor} {product}";
    }

    private static string CleanPrintable(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        StringBuilder builder = new(value.Length);
        foreach (char ch in value)
        {
            if (!char.IsControl(ch))
            {
                builder.Append(ch);
            }
        }

        return builder.ToString().Trim();
    }
}
