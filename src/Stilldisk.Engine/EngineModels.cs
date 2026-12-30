using Stilldisk.Format;
using Stilldisk.Vss;

namespace Stilldisk.Engine;

/// <summary>
/// Configures a live backup capture operation.
/// </summary>
public sealed record BackupRequest
{
    public const int DefaultChunkSizeBytes = 4 * 1024 * 1024;

    public required string SourceDiskIdentifier { get; init; }

    public required string DestinationDirectory { get; init; }

    public int ChunkSizeBytes { get; init; } = DefaultChunkSizeBytes;

    public VssBackupMode BackupMode { get; init; } = VssBackupMode.Full;

    public bool IncludeRawPartitions { get; init; } = true;

    public IReadOnlyList<int>? PartitionIndices { get; init; }

    public string? ParentBackupDirectory { get; init; }

    public bool AllowBitLockerUnlocked { get; init; }

    /// <summary>
    /// When <see langword="true"/>, allows replacing an existing completed backup whose
    /// <c>manifest.json</c> is already present in <see cref="DestinationDirectory"/>.
    /// </summary>
    public bool AllowOverwrite { get; init; }
}

/// <summary>
/// Summarizes a completed backup whose manifest was committed to disk.
/// </summary>
public sealed record BackupResult
{
    public required BackupManifest Manifest { get; init; }

    public required string ManifestPath { get; init; }

    public required string BackupDirectory { get; init; }

    public required long TotalRawBytes { get; init; }

    public required long TotalCompressedBytes { get; init; }

    public required int ChunkCount { get; init; }

    public int ReusedChunkCount { get; init; }

    public int NewChunkCount { get; init; }

    /// <summary>
    /// Compressed byte count for newly compressed chunks only (excludes verified parent copies and locally deduplicated chunks).
    /// </summary>
    public long BytesWrittenCompressed { get; init; }
}

/// <summary>
/// Configures a safety-guarded single-partition restore operation.
/// </summary>
public sealed record RestoreRequest
{
    public required string BackupDirectory { get; init; }

    public required string TargetDiskIdentifier { get; init; }

    public required bool ConfirmNonOsDisk { get; init; }

    public required int PartitionIndex { get; init; }
}

/// <summary>
/// Reports progress during backup capture stages.
/// </summary>
public sealed record ProgressReport
{
    public required string Stage { get; init; }

    public int? PartitionIndex { get; init; }

    public required long BytesProcessed { get; init; }

    public required long TotalBytes { get; init; }
}
