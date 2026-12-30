using Stilldisk.Format;
using Stilldisk.Vss;

namespace Stilldisk.Engine;

/// <summary>
/// Controls how backup files are laid out under the requested destination directory.
/// </summary>
public enum DestinationLayout
{
    Direct = 0,
    Timestamped = 1,
}

/// <summary>
/// Configures a live backup capture operation.
/// </summary>
public sealed record BackupRequest
{
    public const int DefaultChunkSizeBytes = 4 * 1024 * 1024;
    public const string AutoParentToken = "auto";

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
    /// Not valid with <see cref="DestinationLayout.Timestamped"/>.
    /// </summary>
    public bool AllowOverwrite { get; init; }

    /// <summary>
    /// Selects whether backups are written directly into <see cref="DestinationDirectory"/>
    /// (<see cref="DestinationLayout.Direct"/>) or into a new UTC timestamped subdirectory
    /// under <see cref="DestinationDirectory"/> (<see cref="DestinationLayout.Timestamped"/>).
    /// </summary>
    public DestinationLayout DestinationLayout { get; init; } = DestinationLayout.Direct;

    /// <summary>
    /// Optional number of most-recent valid timestamped backups of the same source disk GUID
    /// to retain under <see cref="DestinationDirectory"/> after the new backup commits.
    /// Requires <see cref="DestinationLayout.Timestamped"/>.
    /// </summary>
    public int? KeepCount { get; init; }

    /// <summary>
    /// Optional minimum available free space required on the destination volume before
    /// creating a VSS snapshot. When omitted, defaults to <see cref="ChunkSizeBytes"/>.
    /// </summary>
    public long? MinFreeSpaceBytes { get; init; }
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

    public string? ResolvedParentBackupDirectory { get; init; }

    public IReadOnlyList<string> PrunedBackupDirectories { get; init; } = [];

    public IReadOnlyList<string> Warnings { get; init; } = [];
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
