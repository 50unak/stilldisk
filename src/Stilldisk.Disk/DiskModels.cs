namespace Stilldisk.Disk;

public enum PartitionStyle
{
    Unknown = 0,
    Mbr = 1,
    Gpt = 2,
    Raw = 3,
}

public enum BitLockerStatus
{
    Unknown = 0,
    NotEncrypted = 1,
    EncryptedUnlocked = 2,
    EncryptedLocked = 3,
}

public sealed record DiskDescriptor
{
    public required int Number { get; init; }

    public required string DevicePath { get; init; }

    public required string Model { get; init; }

    public required string SerialNumber { get; init; }

    public required string GptDiskId { get; init; }

    public required long SizeBytes { get; init; }

    public required int SectorSizeBytes { get; init; }

    public required PartitionStyle PartitionStyle { get; init; }

    public required bool IsOsDisk { get; init; }

    public required bool IsRemovable { get; init; }

    public IReadOnlyList<PartitionDescriptor> Partitions { get; init; } = [];
}

public sealed record PartitionDescriptor
{
    public required int Index { get; init; }

    public required string GptPartitionId { get; init; }

    public required string GptTypeId { get; init; }

    public required string Name { get; init; }

    public required long StartOffsetBytes { get; init; }

    public required long SizeBytes { get; init; }

    public required string FileSystem { get; init; }

    public IReadOnlyList<string> DriveLetters { get; init; } = [];

    public ulong GptAttributes { get; init; }

    public BitLockerStatus BitLockerStatus { get; init; } = BitLockerStatus.Unknown;

    /// <summary>
    /// Windows Mount Manager volume GUID paths (for example <c>\\?\Volume{...}\</c>) discovered for
    /// this partition's extent. Used to match mounted backup destinations even when a partition has
    /// no drive letter and its volume GUID differs from <see cref="GptPartitionId"/>.
    /// </summary>
    public IReadOnlyList<string> VolumeGuidPaths { get; init; } = [];
}

public sealed record RestoreSafetyRequest
{
    public string? TargetIdentifier { get; init; }

    public bool ConfirmNonOsDisk { get; init; }
}

public sealed record RestoreTargetValidation
{
    public required bool Allowed { get; init; }

    public DiskDescriptor? TargetDisk { get; init; }

    public string? RejectionReason { get; init; }

    public static RestoreTargetValidation Allow(DiskDescriptor targetDisk)
    {
        ArgumentNullException.ThrowIfNull(targetDisk);
        return new RestoreTargetValidation
        {
            Allowed = true,
            TargetDisk = targetDisk,
            RejectionReason = null,
        };
    }

    public static RestoreTargetValidation Reject(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new RestoreTargetValidation
        {
            Allowed = false,
            TargetDisk = null,
            RejectionReason = reason,
        };
    }
}
