using System.Text.Json.Serialization;

namespace Stilldisk.Format;

public sealed record BackupManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public required string BackupId { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    /// <summary>
    /// Optional monotonic sequence number assigned to timestamped backups for the same disk GUID
    /// so ordering stays accurate across backward system clock jumps.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Sequence { get; init; }

    public required DiskInfo Disk { get; init; }

    public required IReadOnlyList<PartitionInfo> Partitions { get; init; }

    public required int ChunkSizeBytes { get; init; }
}

public sealed record DiskInfo
{
    public required long SizeBytes { get; init; }

    public required int SectorSizeBytes { get; init; }

    public required string GptDiskId { get; init; }

    public required string Model { get; init; }
}

public sealed record PartitionInfo
{
    public required int Index { get; init; }

    public required string GptPartitionId { get; init; }

    public required string GptTypeId { get; init; }

    public required string Name { get; init; }

    public required long StartOffsetBytes { get; init; }

    public required long SizeBytes { get; init; }

    public required string FileSystem { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GptAttributes { get; init; }

    public IReadOnlyList<ChunkRef> Chunks { get; init; } = [];

    public long ContentLengthBytes { get; init; }
}

public sealed record ChunkRef
{
    public required string Hash { get; init; }

    public required int RawLength { get; init; }

    public required long CompressedLength { get; init; }
}

public sealed record VerificationResult
{
    public required bool IsValid { get; init; }

    public required IReadOnlyList<string> Errors { get; init; }

    public required int VerifiedChunks { get; init; }

    public required long TotalRawBytes { get; init; }
}
