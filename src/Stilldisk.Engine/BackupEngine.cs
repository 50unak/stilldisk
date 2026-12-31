using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Stilldisk.Disk;
using Stilldisk.Format;
using Stilldisk.Vss;

namespace Stilldisk.Engine;

/// <summary>
/// Orchestrates live backups, read-only verification, and safety-guarded partition restores.
/// </summary>
public sealed partial class BackupEngine
{
    private static readonly HashSet<Guid> AllowedRawOsPartitionTypeGuids =
    [
        new("c12a7328-f81f-11d2-ba4b-00a0c93ec93b"), // EFI System Partition
        new("e3c9e316-0b5c-4db8-817d-f92df00215ae"), // Microsoft Reserved (MSR)
        new("de94bba4-06d1-4d40-a16a-bfd50179d6ac"), // Windows Recovery Environment
    ];

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
    };

    private static readonly HashSet<string> PlaceholderSerials = new(StringComparer.OrdinalIgnoreCase)
    {
        "N/A",
        "NA",
        "NONE",
        "UNKNOWN",
        "DEFAULT STRING",
        "NOT SPECIFIED",
        "TO BE FILLED BY O.E.M.",
        "INVALID",
    };

    private readonly IDiskDiscovery _diskDiscovery;
    private readonly IVssProvider _vssProvider;
    private readonly IPartitionStreamOpener _streamOpener;
    private readonly TimeProvider _timeProvider;
    private readonly IVolumePathResolver? _volumePathResolver;
    private readonly IFreeSpaceProvider _freeSpaceProvider;

    public BackupEngine(
        IDiskDiscovery diskDiscovery,
        IVssProvider vssProvider,
        IPartitionStreamOpener streamOpener,
        TimeProvider? timeProvider = null,
        IVolumePathResolver? volumePathResolver = null,
        IFreeSpaceProvider? freeSpaceProvider = null)
    {
        ArgumentNullException.ThrowIfNull(diskDiscovery);
        ArgumentNullException.ThrowIfNull(vssProvider);
        ArgumentNullException.ThrowIfNull(streamOpener);

        _diskDiscovery = diskDiscovery;
        _vssProvider = vssProvider;
        _streamOpener = streamOpener;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _volumePathResolver = volumePathResolver ?? (OperatingSystem.IsWindows() ? new WindowsVolumePathResolver() : null);
        _freeSpaceProvider = freeSpaceProvider ?? new DriveInfoFreeSpaceProvider();
    }

    public async Task<BackupResult> BackupAsync(
        BackupRequest request,
        IProgress<ProgressReport>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceDiskIdentifier);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DestinationDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.ChunkSizeBytes);
        if (!Enum.IsDefined(request.DestinationLayout))
        {
            throw new ArgumentException(
                $"Unsupported destination layout '{request.DestinationLayout}'.",
                nameof(request));
        }

        if (request.MinFreeSpaceBytes.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(request.MinFreeSpaceBytes.Value);
        }

        bool isTimestamped = request.DestinationLayout == DestinationLayout.Timestamped;
        if (request.KeepCount.HasValue)
        {
            if (!isTimestamped)
            {
                throw new ArgumentException(
                    "Option KeepCount requires DestinationLayout.Timestamped.",
                    nameof(request));
            }

            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.KeepCount.Value);
        }

        if (isTimestamped && request.AllowOverwrite)
        {
            throw new ArgumentException(
                "AllowOverwrite cannot be combined with DestinationLayout.Timestamped.",
                nameof(request));
        }

        bool isAutoParent = string.Equals(
            request.ParentBackupDirectory,
            BackupRequest.AutoParentToken,
            StringComparison.OrdinalIgnoreCase);
        if (isAutoParent && !isTimestamped)
        {
            throw new ArgumentException(
                $"ParentBackupDirectory '{BackupRequest.AutoParentToken}' requires DestinationLayout.Timestamped.",
                nameof(request));
        }

        ct.ThrowIfCancellationRequested();

        string requestedDestRoot = Path.GetFullPath(request.DestinationDirectory);
        string? fullParentBackupDir = null;
        if (request.ParentBackupDirectory is not null && !isAutoParent)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(request.ParentBackupDirectory);
            if (!isTimestamped &&
                BackupStore.AreSameBackupDirectory(request.ParentBackupDirectory, request.DestinationDirectory))
            {
                throw new InvalidOperationException(
                    "Parent backup directory must not be the same as the destination directory.");
            }

            fullParentBackupDir = Path.GetFullPath(request.ParentBackupDirectory);
        }

        IReadOnlyList<DiskDescriptor> disks = _diskDiscovery.ListDisks();
        DiskDescriptor sourceDisk = ResolveSourceDisk(disks, request.SourceDiskIdentifier);

        if (sourceDisk.PartitionStyle != PartitionStyle.Gpt)
        {
            throw new InvalidOperationException(
                $"Unsupported partition style '{sourceDisk.PartitionStyle}' on disk {sourceDisk.Number} ({sourceDisk.Model}). " +
                "v0 backups require a GPT disk.");
        }

        EnsureDestinationNotOnSourceDisk(sourceDisk, requestedDestRoot);

        List<string> warnings = [];
        bool canMatchDiskGuid = HasUsableGptDiskId(sourceDisk.GptDiskId);
        if (isTimestamped && isAutoParent)
        {
            if (canMatchDiskGuid)
            {
                fullParentBackupDir = await ResolveAutoParentAsync(
                        requestedDestRoot,
                        sourceDisk.GptDiskId,
                        request.ChunkSizeBytes,
                        warnings,
                        ct)
                    .ConfigureAwait(false);
            }
            else
            {
                warnings.Add("Skipping '--parent auto' because the source disk has no usable GPT disk GUID.");
            }
        }

        if (!isTimestamped)
        {
            string directManifestPath = Path.Combine(requestedDestRoot, BackupStore.ManifestFileName);
            if (Directory.Exists(directManifestPath))
            {
                throw new InvalidDataException(
                    $"Refusing to save backup to '{requestedDestRoot}' because '{BackupStore.ManifestFileName}' is a directory, not a file.");
            }

            if (!request.AllowOverwrite && File.Exists(directManifestPath))
            {
                throw new InvalidOperationException(
                    $"Refusing to overwrite existing backup at '{requestedDestRoot}' because '{BackupStore.ManifestFileName}' already exists. " +
                    "Choose a new destination directory or pass --allow-overwrite to overwrite manifest.json (unreferenced chunks from the previous backup may remain in chunks/).");
            }
        }

        if (fullParentBackupDir is not null)
        {
            if (!isTimestamped && BackupStore.AreSameBackupDirectory(fullParentBackupDir, requestedDestRoot))
            {
                throw new InvalidOperationException(
                    "Parent backup directory must not be the same as the destination directory.");
            }

            await ValidateParentBackupAsync(
                    fullParentBackupDir,
                    request.ChunkSizeBytes,
                    ct)
                .ConfigureAwait(false);
        }

        ValidateSourcePartitions(sourceDisk);

        List<PartitionDescriptor> selectedPartitions = SelectPartitions(
            sourceDisk,
            request.IncludeRawPartitions,
            request.PartitionIndices);

        ValidateSelectedPartitionGuards(sourceDisk, selectedPartitions, request.AllowBitLockerUnlocked);
        EnsureSufficientFreeSpace(requestedDestRoot, request.MinFreeSpaceBytes ?? request.ChunkSizeBytes);

        string fullDestinationDir = isTimestamped
            ? ReserveTimestampedDestinationDir(requestedDestRoot, _timeProvider.GetUtcNow().ToUniversalTime())
            : requestedDestRoot;

        bool manifestCommitted = false;
        BackupResult result;
        Exception? disposeException = null;
        IDisposable? directoryLock = null;
        IVssSnapshotSetHandle? snapshotSet = null;
        Dictionary<int, IVssSnapshotHandle> snapshotsByPartition = [];
        List<(int PartitionIndex, string VolumePath)> volumePartitions = [];
        HashSet<string> seenVolumePaths = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            directoryLock = BackupStore.AcquireDirectoryLock(fullDestinationDir);

            if (isTimestamped && fullParentBackupDir is not null &&
                BackupStore.AreSameBackupDirectory(fullParentBackupDir, fullDestinationDir))
            {
                throw new InvalidOperationException(
                    "Parent backup directory must not be the same as the destination directory.");
            }

            long totalExpectedBytes = 0;
            foreach (PartitionDescriptor partition in selectedPartitions)
            {
                totalExpectedBytes = checked(totalExpectedBytes + partition.SizeBytes);
            }

            foreach (PartitionDescriptor partition in selectedPartitions)
            {
                string? volumePath = GetPrimaryVolumePath(partition);
                if (volumePath is null)
                {
                    continue;
                }

                if (!seenVolumePaths.Add(volumePath))
                {
                    throw new InvalidOperationException(
                        $"Multiple selected partitions on disk {sourceDisk.Number} share primary volume '{volumePath}'.");
                }

                volumePartitions.Add((partition.Index, volumePath));
            }
            if (volumePartitions.Count > 0)
            {
                ct.ThrowIfCancellationRequested();

                progress?.Report(new ProgressReport
                {
                    Stage = "snapshot",
                    PartitionIndex = volumePartitions.Count == 1 ? volumePartitions[0].PartitionIndex : null,
                    BytesProcessed = 0,
                    TotalBytes = totalExpectedBytes,
                });

                string[] volumePaths = [.. volumePartitions.Select(static pair => pair.VolumePath)];
                snapshotSet = await _vssProvider
                    .CreateSnapshotSetAsync(volumePaths, request.BackupMode, ct)
                    .ConfigureAwait(false);

                Dictionary<string, IVssSnapshotHandle> handleByVolume = new(StringComparer.OrdinalIgnoreCase);
                foreach (IVssSnapshotHandle handle in snapshotSet.Snapshots)
                {
                    string normalizedHandleVolume = VssPathHelper.NormalizeVolumePath(handle.VolumePath);
                    if (!handleByVolume.TryAdd(normalizedHandleVolume, handle))
                    {
                        throw new InvalidOperationException(
                            $"VSS snapshot set returned duplicate snapshot handle for volume '{normalizedHandleVolume}'.");
                    }
                }

                foreach ((int partitionIndex, string volumePath) in volumePartitions)
                {
                    if (!handleByVolume.TryGetValue(volumePath, out IVssSnapshotHandle? memberHandle))
                    {
                        throw new InvalidOperationException(
                            $"VSS snapshot set did not return a snapshot handle for volume '{volumePath}' (partition {partitionIndex}).");
                    }

                    snapshotsByPartition[partitionIndex] = memberHandle;
                }
            }

            List<PartitionInfo> writtenPartitions = [];
            long totalBytesProcessed = 0;
            int reusedChunkCount = 0;
            int newChunkCount = 0;
            long bytesWrittenCompressed = 0;

            foreach (PartitionDescriptor partition in selectedPartitions)
            {
                ct.ThrowIfCancellationRequested();

                progress?.Report(new ProgressReport
                {
                    Stage = "capture",
                    PartitionIndex = partition.Index,
                    BytesProcessed = totalBytesProcessed,
                    TotalBytes = totalExpectedBytes,
                });

                await using Stream source = snapshotsByPartition.TryGetValue(
                    partition.Index,
                    out IVssSnapshotHandle? snapshot)
                    ? OpenSnapshotWithTail(sourceDisk, snapshot, partition)
                    : _streamOpener.OpenRawPartitionRead(sourceDisk, partition);

                PartitionInfo template = partition.ToFormatPartitionInfo();
                PartitionWriteResult writeResult;
                try
                {
                    writeResult = await BackupStore
                        .WritePartitionAsync(
                            fullDestinationDir,
                            template,
                            source,
                            request.ChunkSizeBytes,
                            fullParentBackupDir,
                            ct)
                        .ConfigureAwait(false);
                }
                catch (InvalidDataException ex) when (
                    isAutoParent &&
                    fullParentBackupDir is not null &&
                    ex.Message.Contains("Parent chunk", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Auto-selected parent backup '{fullParentBackupDir}' failed chunk integrity check. " +
                        $"Inspect or remove that backup directory, or rerun without '--parent auto'. Details: {ex.Message}",
                        ex);
                }

                writtenPartitions.Add(writeResult.Partition);
                totalBytesProcessed = checked(totalBytesProcessed + writeResult.Partition.ContentLengthBytes);
                reusedChunkCount = checked(reusedChunkCount + writeResult.Stats.ReusedChunks);
                newChunkCount = checked(newChunkCount + writeResult.Stats.NewChunks);
                bytesWrittenCompressed = checked(bytesWrittenCompressed + writeResult.Stats.BytesWrittenCompressed);

                progress?.Report(new ProgressReport
                {
                    Stage = "capture",
                    PartitionIndex = partition.Index,
                    BytesProcessed = totalBytesProcessed,
                    TotalBytes = totalExpectedBytes,
                });
            }

            long? sequence = isTimestamped && canMatchDiskGuid
                ? await ComputeNextSequenceAsync(requestedDestRoot, sourceDisk.GptDiskId, fullDestinationDir, ct)
                    .ConfigureAwait(false)
                : null;

            BackupManifest manifest = new()
            {
                BackupId = Guid.NewGuid().ToString("D"),
                CreatedUtc = _timeProvider.GetUtcNow().ToUniversalTime(),
                Sequence = sequence,
                Disk = sourceDisk.ToFormatDiskInfo(),
                Partitions = writtenPartitions,
                ChunkSizeBytes = request.ChunkSizeBytes,
            };

            progress?.Report(new ProgressReport
            {
                Stage = "manifest",
                PartitionIndex = null,
                BytesProcessed = totalBytesProcessed,
                TotalBytes = totalExpectedBytes,
            });

            await BackupStore
                .WriteManifestAsync(fullDestinationDir, manifest, overwrite: request.AllowOverwrite, ct)
                .ConfigureAwait(false);
            manifestCommitted = true;

            // Commit VSS backup completion only after manifest.json is durably written.
            // Do not abort writers after the manifest commits.
            if (snapshotSet is not null)
            {
                await snapshotSet.CompleteBackupAsync(CancellationToken.None).ConfigureAwait(false);
            }

            progress?.Report(new ProgressReport
            {
                Stage = "complete",
                PartitionIndex = null,
                BytesProcessed = totalBytesProcessed,
                TotalBytes = totalExpectedBytes,
            });

            (int chunkCount, long totalCompressedBytes) = SummarizeChunks(writtenPartitions);
            result = new BackupResult
            {
                Manifest = manifest,
                ManifestPath = Path.Combine(fullDestinationDir, BackupStore.ManifestFileName),
                BackupDirectory = fullDestinationDir,
                TotalRawBytes = totalBytesProcessed,
                TotalCompressedBytes = totalCompressedBytes,
                ChunkCount = chunkCount,
                ReusedChunkCount = reusedChunkCount,
                NewChunkCount = newChunkCount,
                BytesWrittenCompressed = bytesWrittenCompressed,
                ResolvedParentBackupDirectory = fullParentBackupDir,
                Warnings = warnings,
            };
        }
        finally
        {
            if (snapshotSet is not null)
            {
                try
                {
                    await snapshotSet.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    disposeException = ex;
                }
            }

            directoryLock?.Dispose();
            directoryLock = null;

            if (isTimestamped && !manifestCommitted)
            {
                TryDeleteLockFile(fullDestinationDir);
                TryDeleteEmptyDirectory(fullDestinationDir);
            }
        }

        if (disposeException is not null)
        {
            throw new AggregateException("VSS snapshot set failed to dispose.", disposeException);
        }

        if (isTimestamped && request.KeepCount is int keepCount)
        {
            if (!canMatchDiskGuid)
            {
                warnings.Add("Skipping retention pruning because the source disk has no usable GPT disk GUID.");
                result = result with { Warnings = [.. warnings] };
            }
            else
            {
                // Run pruning with CancellationToken.None because manifest.json and VSS completion are already committed.
                IReadOnlyList<string> pruned = await PruneOldBackupsAsync(
                        requestedDestRoot,
                        fullDestinationDir,
                        sourceDisk.GptDiskId,
                        keepCount,
                        warnings,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                result = result with
                {
                    PrunedBackupDirectories = pruned,
                    Warnings = [.. warnings],
                };
            }
        }

        return result;
    }

    [SuppressMessage(
        "Performance",
        "CA1822:Mark members as static",
        Justification = "Preserves cohesive BackupEngine instance API surface.")]
    public Task<VerificationResult> VerifyAsync(
        string backupDirectory,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectory);
        return BackupStore.VerifyAsync(backupDirectory, ct);
    }

    public async Task RestorePartitionAsync(
        RestoreRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.BackupDirectory);
        ArgumentOutOfRangeException.ThrowIfNegative(request.PartitionIndex);
        ct.ThrowIfCancellationRequested();

        string fullBackupDir = Path.GetFullPath(request.BackupDirectory);
        string manifestPath = Path.Combine(fullBackupDir, BackupStore.ManifestFileName);
        byte[] manifestBytes = await File.ReadAllBytesAsync(manifestPath, ct).ConfigureAwait(false);
        byte[] manifestHash = SHA256.HashData(manifestBytes);

        BackupManifest? manifest = JsonSerializer.Deserialize<BackupManifest>(manifestBytes, ManifestJsonOptions);
        if (manifest is null)
        {
            throw new InvalidDataException("Manifest JSON deserialized to null.");
        }

        FormatValidator.ValidateAndThrow(manifest);

        PartitionInfo? partition = manifest.Partitions.FirstOrDefault(p => p.Index == request.PartitionIndex);
        if (partition is null)
        {
            throw new InvalidOperationException(
                $"Partition {request.PartitionIndex} was not found in backup manifest.");
        }

        IReadOnlyList<DiskDescriptor> disks = _diskDiscovery.ListDisks();
        RestoreTargetValidation validation = RestoreSafetyGuard.ValidateRestoreTarget(
            disks,
            request.TargetDiskIdentifier,
            request.ConfirmNonOsDisk,
            manifest.Disk.SizeBytes);

        if (!validation.Allowed)
        {
            throw new InvalidOperationException(
                validation.RejectionReason ?? "Restore target was rejected by safety guard.");
        }

        VerificationResult verification = await BackupStore.VerifyAsync(fullBackupDir, ct).ConfigureAwait(false);
        if (!verification.IsValid)
        {
            throw new InvalidDataException(
                $"Backup verification failed before restore: {string.Join("; ", verification.Errors)}");
        }

        byte[] currentManifestBytes = await File.ReadAllBytesAsync(manifestPath, ct).ConfigureAwait(false);
        byte[] currentManifestHash = SHA256.HashData(currentManifestBytes);
        if (!CryptographicOperations.FixedTimeEquals(manifestHash, currentManifestHash))
        {
            throw new InvalidDataException("Backup manifest changed during restore verification.");
        }

        DiskDescriptor targetDisk = validation.TargetDisk
            ?? throw new InvalidOperationException("Validated target disk is missing.");

        await using Stream destination = _streamOpener.OpenRestorePartitionWrite(targetDisk, partition);
        await BackupStore
            .RestorePartitionToStreamAsync(fullBackupDir, partition, destination, manifest.ChunkSizeBytes, ct)
            .ConfigureAwait(false);
        await destination.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task ValidateParentBackupAsync(
        string fullParentBackupDir,
        int chunkSizeBytes,
        CancellationToken ct)
    {
        if (!Directory.Exists(fullParentBackupDir))
        {
            throw new DirectoryNotFoundException(
                $"Parent backup directory not found: '{fullParentBackupDir}'.");
        }

        BackupManifest parentManifest = await BackupStore
            .ReadManifestAsync(fullParentBackupDir, ct)
            .ConfigureAwait(false);

        if (parentManifest.ChunkSizeBytes != chunkSizeBytes)
        {
            throw new InvalidDataException(
                $"Parent backup chunk size ({parentManifest.ChunkSizeBytes}) does not match requested chunk size ({chunkSizeBytes}).");
        }
    }

    private static DiskDescriptor ResolveSourceDisk(
        IReadOnlyList<DiskDescriptor> disks,
        string sourceDiskIdentifier)
    {
        string identifier = sourceDiskIdentifier.Trim();
        if (PhysicalDriveNameRegex().IsMatch(identifier))
        {
            throw new InvalidOperationException(
                $"Source disk identifier '{identifier}' is a disk number path. Supply a GPT disk GUID or serial number.");
        }

        List<DiskDescriptor> matches = [];
        foreach (DiskDescriptor disk in disks)
        {
            if (disk is null)
            {
                continue;
            }

            if (MatchesUsableIdentifier(disk, identifier))
            {
                matches.Add(disk);
            }
        }

        if (matches.Count == 0)
        {
            throw new InvalidOperationException(
                $"No disk matched source identifier '{identifier}'.");
        }

        if (matches.Count > 1)
        {
            throw new InvalidOperationException(
                $"Source disk identifier '{identifier}' is ambiguous. It matched {matches.Count} disks.");
        }

        return matches[0];
    }

    /// <summary>
    /// Rejects destination directories located on any partition of the source disk, including
    /// paths routed through NTFS directory junctions, symlinks, SUBST drives, or volume mount points.
    /// Fails closed for unresolvable local device paths and reparse points.
    /// </summary>
    private void EnsureDestinationNotOnSourceDisk(DiskDescriptor sourceDisk, string fullDestinationDir)
    {
        string? destinationRoot = ResolveDestinationDriveRoot(sourceDisk, fullDestinationDir);
        if (destinationRoot is null)
        {
            return;
        }

        foreach (PartitionDescriptor partition in sourceDisk.Partitions)
        {
            foreach (string driveLetter in partition.DriveLetters)
            {
                string? partitionRoot = TryNormalizeDriveRoot(driveLetter);
                if (string.Equals(destinationRoot, partitionRoot, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Refusing to save backup to '{fullDestinationDir}': destination is on source disk {sourceDisk.Number} ({sourceDisk.Model}).");
                }
            }
        }

        if (_volumePathResolver is null)
        {
            return;
        }

        string destinationVolumeGuid = WindowsVolumePathResolver.NormalizeVolumeGuidPath(
            _volumePathResolver.ResolveVolumeGuidPath(fullDestinationDir));

        foreach (PartitionDescriptor partition in sourceDisk.Partitions)
        {
            foreach (string rawVolumeGuid in partition.VolumeGuidPaths)
            {
                if (string.IsNullOrWhiteSpace(rawVolumeGuid))
                {
                    continue;
                }

                string partitionVolumeGuid = WindowsVolumePathResolver.NormalizeVolumeGuidPath(rawVolumeGuid);
                if (string.Equals(destinationVolumeGuid, partitionVolumeGuid, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Refusing to save backup to '{fullDestinationDir}': destination resolves to volume '{destinationVolumeGuid}' on source disk {sourceDisk.Number} ({sourceDisk.Model}), partition {partition.Index}.");
                }
            }

            if (Guid.TryParse(partition.GptPartitionId, out Guid gptPartitionGuid) &&
                gptPartitionGuid != Guid.Empty)
            {
                string partitionGuidPath = $@"\\?\Volume{{{gptPartitionGuid:D}}}\";
                if (string.Equals(destinationVolumeGuid, partitionGuidPath, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Refusing to save backup to '{fullDestinationDir}': destination resolves to volume '{destinationVolumeGuid}' on source disk {sourceDisk.Number} ({sourceDisk.Model}), partition {partition.Index}.");
                }
            }

            foreach (string driveLetter in partition.DriveLetters)
            {
                string? partitionRoot = TryNormalizeDriveRoot(driveLetter);
                if (partitionRoot is null || !Directory.Exists(partitionRoot))
                {
                    continue;
                }

                string sourceVolumeGuid = WindowsVolumePathResolver.NormalizeVolumeGuidPath(
                    _volumePathResolver.ResolveVolumeGuidPath(partitionRoot));
                if (string.Equals(destinationVolumeGuid, sourceVolumeGuid, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Refusing to save backup to '{fullDestinationDir}': destination resolves to volume '{destinationVolumeGuid}' on source disk {sourceDisk.Number} ({sourceDisk.Model}), partition {partition.Index} ({partitionRoot}).");
                }
            }
        }
    }

    private static string? ResolveDestinationDriveRoot(DiskDescriptor sourceDisk, string fullDestinationDir)
    {
        if (fullDestinationDir.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (fullDestinationDir.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            fullDestinationDir.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            string remainder = fullDestinationDir[4..];
            string? prefixedDrive = TryNormalizePrefixedDriveRoot(remainder);
            if (prefixedDrive is not null)
            {
                return prefixedDrive;
            }

            throw new InvalidOperationException(
                $"Refusing to save backup to '{fullDestinationDir}': local device path cannot be verified to be off source disk {sourceDisk.Number} ({sourceDisk.Model}).");
        }

        string? root = Path.GetPathRoot(fullDestinationDir);
        if (root is not null && root.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        string? normalized = TryNormalizeDriveRoot(root);
        if (normalized is null)
        {
            throw new InvalidOperationException(
                $"Refusing to save backup to '{fullDestinationDir}': destination root cannot be verified to be off source disk {sourceDisk.Number} ({sourceDisk.Model}).");
        }

        return normalized;
    }

    private static void ValidateSourcePartitions(DiskDescriptor sourceDisk)
    {
        HashSet<int> seenIndices = [];
        foreach (PartitionDescriptor partition in sourceDisk.Partitions)
        {
            if (partition.SizeBytes < 0)
            {
                throw new InvalidDataException(
                    $"Partition {partition.Index} on disk {sourceDisk.Number} has negative SizeBytes ({partition.SizeBytes}).");
            }

            if (!seenIndices.Add(partition.Index))
            {
                throw new InvalidDataException(
                    $"Disk {sourceDisk.Number} contains duplicate partition index {partition.Index}.");
            }
        }
    }

    private SnapshotWithTailStream OpenSnapshotWithTail(
        DiskDescriptor sourceDisk,
        IVssSnapshotHandle snapshot,
        PartitionDescriptor partition)
    {
        bool allowRawTail = partition.BitLockerStatus != BitLockerStatus.EncryptedUnlocked;
        string? rawTailDisabledReason = allowRawTail
            ? null
            : "raw tail bytes on an unlocked BitLocker volume are ciphertext while the VSS snapshot stream is plaintext";

        return new SnapshotWithTailStream(
            _streamOpener.OpenSnapshotRead(snapshot, partition, sourceDisk.SectorSizeBytes),
            partition.SizeBytes,
            sourceDisk.SectorSizeBytes,
            (offset, length) => _streamOpener.OpenRawPartitionRangeRead(sourceDisk, partition, offset, length),
            allowRawTail,
            rawTailDisabledReason);
    }

    private static void ValidateSelectedPartitionGuards(
        DiskDescriptor sourceDisk,
        IReadOnlyList<PartitionDescriptor> selectedPartitions,
        bool allowBitLockerUnlocked)
    {
        foreach (PartitionDescriptor partition in selectedPartitions)
        {
            if (sourceDisk.IsOsDisk &&
                GetPrimaryVolumePath(partition) is null &&
                !IsAllowedRawOsPartition(partition.GptTypeId))
            {
                throw new InvalidOperationException(
                    $"Refusing to capture un-snapshotted OS partition {partition.Index} ('{partition.Name}', type '{partition.GptTypeId}') raw: " +
                    "only EFI, MSR, and Windows Recovery partitions may be captured without a drive letter on the OS disk. " +
                    "Assign a drive letter or exclude it with --partitions.");
            }

            if (partition.BitLockerStatus == BitLockerStatus.EncryptedLocked)
            {
                throw new InvalidOperationException(
                    $"Refusing to back up BitLocker-locked partition {partition.Index} ('{partition.Name}'). " +
                    "Unlock the volume before running backup.");
            }

            if (partition.BitLockerStatus == BitLockerStatus.EncryptedUnlocked && !allowBitLockerUnlocked)
            {
                throw new InvalidOperationException(
                    $"Refusing to back up BitLocker-encrypted unlocked partition {partition.Index} ('{partition.Name}'). " +
                    "Pass --allow-bitlocker-unlocked after verifying you have the recovery key.");
            }
        }
    }

    private static bool IsAllowedRawOsPartition(string? gptTypeId)
    {
        if (string.IsNullOrWhiteSpace(gptTypeId))
        {
            return false;
        }

        return Guid.TryParse(gptTypeId.Trim(), out Guid parsed) &&
               AllowedRawOsPartitionTypeGuids.Contains(parsed);
    }

    private static List<PartitionDescriptor> SelectPartitions(
        DiskDescriptor sourceDisk,
        bool includeRawPartitions,
        IReadOnlyList<int>? requestedIndices)
    {
        List<PartitionDescriptor> selected = [];

        if (requestedIndices is not null)
        {
            if (requestedIndices.Count == 0)
            {
                throw new InvalidOperationException("At least one partition index must be specified.");
            }

            Dictionary<int, PartitionDescriptor> byIndex = [];
            foreach (PartitionDescriptor partition in sourceDisk.Partitions)
            {
                byIndex[partition.Index] = partition;
            }

            HashSet<int> seen = [];
            foreach (int index in requestedIndices)
            {
                if (!seen.Add(index))
                {
                    continue;
                }

                if (!byIndex.TryGetValue(index, out PartitionDescriptor? partition))
                {
                    throw new InvalidOperationException(
                        $"Requested partition {index} was not found on disk {sourceDisk.Number}.");
                }

                if (GetPrimaryVolumePath(partition) is null && !includeRawPartitions)
                {
                    throw new InvalidOperationException(
                        $"Requested partition {index} has no drive letter, but raw partitions are excluded.");
                }

                selected.Add(partition);
            }
        }
        else
        {
            foreach (PartitionDescriptor partition in sourceDisk.Partitions)
            {
                bool hasDriveLetter = GetPrimaryVolumePath(partition) is not null;
                if (hasDriveLetter || includeRawPartitions)
                {
                    selected.Add(partition);
                }
            }
        }

        selected.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        if (selected.Count == 0)
        {
            throw new InvalidOperationException(
                $"No eligible partitions were found on disk {sourceDisk.Number}.");
        }

        return selected;
    }

    private static string? GetPrimaryVolumePath(PartitionDescriptor partition)
    {
        foreach (string driveLetter in partition.DriveLetters)
        {
            string? normalized = TryNormalizeDriveRoot(driveLetter);
            if (normalized is not null)
            {
                return normalized;
            }
        }

        return null;
    }

    private static string? TryNormalizeDriveRoot(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string candidate = value.Trim();
        if (candidate.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            candidate.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return TryNormalizePrefixedDriveRoot(candidate[4..]);
        }

        try
        {
            return VssPathHelper.NormalizeVolumePath(candidate);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string? TryNormalizePrefixedDriveRoot(string remainder)
    {
        if (remainder.Length >= 2 &&
            char.IsAsciiLetter(remainder[0]) &&
            remainder[1] == ':' &&
            (remainder.Length == 2 || remainder[2] == '\\'))
        {
            return $"{char.ToUpperInvariant(remainder[0])}:\\";
        }

        return null;
    }

    private static (int ChunkCount, long TotalCompressedBytes) SummarizeChunks(
        IReadOnlyList<PartitionInfo> partitions)
    {
        int chunkCount = 0;
        long totalCompressedBytes = 0;
        HashSet<string> seenHashes = new(StringComparer.Ordinal);

        foreach (PartitionInfo partition in partitions)
        {
            foreach (ChunkRef chunk in partition.Chunks)
            {
                chunkCount = checked(chunkCount + 1);
                if (seenHashes.Add(chunk.Hash))
                {
                    totalCompressedBytes = checked(totalCompressedBytes + chunk.CompressedLength);
                }
            }
        }

        return (chunkCount, totalCompressedBytes);
    }

    private static bool MatchesUsableIdentifier(DiskDescriptor disk, string identifier)
    {
        if (HasUsableGptDiskId(disk.GptDiskId) && MatchesIdentifierValue(disk.GptDiskId, identifier))
        {
            return true;
        }

        if (HasUsableSerialNumber(disk.SerialNumber) && MatchesIdentifierValue(disk.SerialNumber, identifier))
        {
            return true;
        }

        return false;
    }

    private static bool MatchesIdentifierValue(string candidate, string identifier)
    {
        string trimmed = candidate.Trim();
        return string.Equals(trimmed, identifier, StringComparison.OrdinalIgnoreCase) ||
               (Guid.TryParse(trimmed, out Guid candidateGuid) &&
                Guid.TryParse(identifier, out Guid identifierGuid) &&
                candidateGuid == identifierGuid);
    }

    private static bool HasUsableGptDiskId(string? gptDiskId)
    {
        if (string.IsNullOrWhiteSpace(gptDiskId))
        {
            return false;
        }

        return !(Guid.TryParse(gptDiskId.Trim(), out Guid parsed) && parsed == Guid.Empty);
    }

    private static bool HasUsableSerialNumber(string? serialNumber)
    {
        if (string.IsNullOrWhiteSpace(serialNumber))
        {
            return false;
        }

        string trimmed = serialNumber.Trim();
        if (PlaceholderSerials.Contains(trimmed))
        {
            return false;
        }

        foreach (char ch in trimmed)
        {
            if (ch is not ('0' or '-' or ' ' or ':'))
            {
                return true;
            }
        }

        return false;
    }

    private void EnsureSufficientFreeSpace(string destinationRoot, long requiredMinFreeBytes)
    {
        long? availableBytes = _freeSpaceProvider.TryGetAvailableFreeSpaceBytes(destinationRoot);
        if (availableBytes is long free && free < requiredMinFreeBytes)
        {
            throw new IOException(
                $"Insufficient free space on destination '{destinationRoot}': {free} bytes available, " +
                $"at least {requiredMinFreeBytes} bytes required before creating a VSS snapshot.")
            {
                HResult = unchecked((int)0x80070070),
            };
        }
    }

    private static string ReserveTimestampedDestinationDir(string destinationRoot, DateTimeOffset utcNow)
    {
        Directory.CreateDirectory(destinationRoot);

        string baseName = utcNow.ToString(
            "yyyy-MM-dd'T'HH-mm-ss'Z'",
            System.Globalization.CultureInfo.InvariantCulture);

        for (int attempt = 0; attempt <= 8; attempt++)
        {
            string name = attempt == 0 ? baseName : $"{baseName}-{Guid.NewGuid().ToString("N")[..8]}";
            string candidate = Path.Combine(destinationRoot, name);
            if (TryCreateDirectoryExclusive(candidate))
            {
                return candidate;
            }
        }

        throw new IOException($"Unable to allocate a unique timestamped backup directory under '{destinationRoot}'.");
    }

    private static bool TryCreateDirectoryExclusive(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (NativeDirectoryMethods.CreateDirectoryW(path, IntPtr.Zero))
            {
                return true;
            }

            int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            if (error == 183 /* ERROR_ALREADY_EXISTS */)
            {
                return false;
            }

            throw new System.ComponentModel.Win32Exception(error, $"Failed to create backup directory '{path}'.");
        }

        if (Directory.Exists(path) || File.Exists(path))
        {
            return false;
        }

        Directory.CreateDirectory(path);
        return true;
    }

    private static class NativeDirectoryMethods
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        internal static extern bool CreateDirectoryW(string lpPathName, IntPtr lpSecurityAttributes);
    }

    private static async Task<long> ComputeNextSequenceAsync(
        string destinationRoot,
        string sourceGptDiskId,
        string currentBackupDir,
        CancellationToken ct)
    {
        if (!Directory.Exists(destinationRoot))
        {
            return 1;
        }

        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string normalizedCurrent = BackupStore.NormalizeComparisonPath(currentBackupDir);

        long maxSequence = 0;
        List<string> ignoredWarnings = [];
        foreach (string dirPath in EnumerateTimestampedBackupDirectories(destinationRoot, ignoredWarnings))
        {
            ct.ThrowIfCancellationRequested();
            if (string.Equals(BackupStore.NormalizeComparisonPath(dirPath), normalizedCurrent, pathComparison))
            {
                continue;
            }

            string manifestPath = Path.Combine(dirPath, BackupStore.ManifestFileName);
            if (!IsRegularManifestFile(manifestPath, ignoredWarnings))
            {
                continue;
            }

            try
            {
                BackupManifest manifest = await BackupStore.ReadManifestAsync(dirPath, ct).ConfigureAwait(false);
                if (!MatchesIdentifierValue(manifest.Disk.GptDiskId, sourceGptDiskId))
                {
                    continue;
                }

                if (manifest.Sequence is long seq && seq > maxSequence)
                {
                    maxSequence = seq;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
            {
                // Ignore unreadable backups when computing the next monotonic sequence number.
            }
        }

        return checked(maxSequence + 1);
    }

    private static async Task<string?> ResolveAutoParentAsync(
        string destinationRoot,
        string sourceGptDiskId,
        int chunkSizeBytes,
        List<string> warnings,
        CancellationToken ct)
    {
        if (!Directory.Exists(destinationRoot))
        {
            return null;
        }

        List<(string Path, long? Sequence, DateTimeOffset CreatedUtc, string Name)> candidates = [];
        foreach (string dirPath in EnumerateTimestampedBackupDirectories(destinationRoot, warnings))
        {
            ct.ThrowIfCancellationRequested();
            string manifestPath = Path.Combine(dirPath, BackupStore.ManifestFileName);
            if (!IsRegularManifestFile(manifestPath, warnings))
            {
                continue;
            }

            try
            {
                BackupManifest manifest = await BackupStore.ReadManifestAsync(dirPath, ct).ConfigureAwait(false);
                if (!MatchesIdentifierValue(manifest.Disk.GptDiskId, sourceGptDiskId))
                {
                    continue;
                }

                if (manifest.ChunkSizeBytes != chunkSizeBytes)
                {
                    continue;
                }

                candidates.Add((dirPath, manifest.Sequence, manifest.CreatedUtc, Path.GetFileName(dirPath)));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                warnings.Add($"Skipping unreadable candidate parent backup '{dirPath}': {ex.Message}");
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        return candidates
            .OrderByDescending(static item => item.Sequence.HasValue)
            .ThenByDescending(static item => item.Sequence ?? 0L)
            .ThenByDescending(static item => item.CreatedUtc)
            .ThenByDescending(static item => item.Name, StringComparer.Ordinal)
            .First()
            .Path;
    }

    private static async Task<IReadOnlyList<string>> PruneOldBackupsAsync(
        string destinationRoot,
        string newlyCreatedBackupDir,
        string sourceGptDiskId,
        int keepCount,
        List<string> warnings,
        CancellationToken ct)
    {
        if (!Directory.Exists(destinationRoot))
        {
            return [];
        }

        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string normalizedNew = BackupStore.NormalizeComparisonPath(newlyCreatedBackupDir);

        List<(string Path, long? Sequence, DateTimeOffset CreatedUtc, string Name)> priorBackups = [];
        foreach (string dirPath in EnumerateTimestampedBackupDirectories(destinationRoot, warnings))
        {
            ct.ThrowIfCancellationRequested();
            string normalizedCandidate = BackupStore.NormalizeComparisonPath(dirPath);
            if (string.Equals(normalizedCandidate, normalizedNew, pathComparison))
            {
                continue;
            }

            string manifestPath = Path.Combine(dirPath, BackupStore.ManifestFileName);
            if (!IsRegularManifestFile(manifestPath, warnings))
            {
                continue;
            }

            try
            {
                BackupManifest manifest = await BackupStore.ReadManifestAsync(dirPath, ct).ConfigureAwait(false);
                if (!MatchesIdentifierValue(manifest.Disk.GptDiskId, sourceGptDiskId))
                {
                    continue;
                }

                priorBackups.Add((dirPath, manifest.Sequence, manifest.CreatedUtc, Path.GetFileName(dirPath)));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                warnings.Add($"Skipping unreadable backup '{dirPath}' during retention pruning: {ex.Message}");
            }
        }

        int priorToKeep = Math.Max(0, keepCount - 1);
        List<string> toDelete = priorBackups
            .OrderByDescending(static item => item.Sequence.HasValue)
            .ThenByDescending(static item => item.Sequence ?? 0L)
            .ThenByDescending(static item => item.CreatedUtc)
            .ThenByDescending(static item => item.Name, StringComparer.Ordinal)
            .Skip(priorToKeep)
            .Select(static item => item.Path)
            .ToList();

        List<string> pruned = [];
        foreach (string dirPath in toDelete)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using (BackupStore.AcquireDirectoryLock(dirPath))
                {
                    // Confirmed no active backup/gc holds the lock before removing the directory.
                }

                ClearReadOnlyAttributes(dirPath, warnings);
                Directory.Delete(dirPath, recursive: true);
                pruned.Add(dirPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                warnings.Add($"Failed to prune old backup '{dirPath}': {ex.Message}");
            }
        }

        return pruned;
    }

    private static void TryDeleteLockFile(string directoryPath)
    {
        try
        {
            string lockPath = Path.Combine(directoryPath, BackupStore.LockFileName);
            if (File.Exists(lockPath))
            {
                File.Delete(lockPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of an uncommitted reserved directory lock file.
        }
    }

    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path, recursive: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of an empty reserved directory without masking the primary error.
        }
    }

    private static void ClearReadOnlyAttributes(string directoryPath, List<string> warnings)
    {
        Stack<string> pending = new();
        pending.Push(directoryPath);

        while (pending.Count > 0)
        {
            string current = pending.Pop();
            try
            {
                FileAttributes dirAttrs = File.GetAttributes(current);
                if ((dirAttrs & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if ((dirAttrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(current, dirAttrs & ~FileAttributes.ReadOnly);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Failed to clear attributes on directory '{current}': {ex.Message}");
                continue;
            }

            try
            {
                foreach (string file in Directory.EnumerateFiles(current))
                {
                    try
                    {
                        FileAttributes fileAttrs = File.GetAttributes(file);
                        if ((fileAttrs & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }

                        if ((fileAttrs & FileAttributes.ReadOnly) != 0)
                        {
                            File.SetAttributes(file, fileAttrs & ~FileAttributes.ReadOnly);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        warnings.Add($"Failed to clear read-only attribute on '{file}': {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Failed to enumerate files in '{current}': {ex.Message}");
            }

            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(current))
                {
                    pending.Push(subDir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Failed to enumerate subdirectories in '{current}': {ex.Message}");
            }
        }
    }

    private static bool IsRegularManifestFile(string manifestPath, List<string> warnings)
    {
        if (Directory.Exists(manifestPath))
        {
            warnings.Add($"Skipping backup directory with directory-named manifest '{manifestPath}'.");
            return false;
        }

        if (!File.Exists(manifestPath))
        {
            return false;
        }

        try
        {
            if ((File.GetAttributes(manifestPath) & FileAttributes.ReparsePoint) != 0)
            {
                warnings.Add($"Skipping reparse-point manifest '{manifestPath}'.");
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"Skipping inaccessible manifest '{manifestPath}': {ex.Message}");
            return false;
        }

        return true;
    }

    private static IEnumerable<string> EnumerateTimestampedBackupDirectories(
        string destinationRoot,
        List<string> warnings)
    {
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateDirectories(destinationRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"Failed to enumerate '{destinationRoot}': {ex.Message}");
            yield break;
        }

        foreach (string dirPath in entries)
        {
            string name = Path.GetFileName(dirPath);
            if (!TimestampedFolderRegex().IsMatch(name))
            {
                continue;
            }

            try
            {
                FileAttributes attrs = File.GetAttributes(dirPath);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    warnings.Add($"Skipping reparse-point directory '{dirPath}'.");
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Skipping inaccessible directory '{dirPath}': {ex.Message}");
                continue;
            }

            yield return dirPath;
        }
    }

    [GeneratedRegex(@"\A\d{4}-\d{2}-\d{2}T\d{2}-\d{2}-\d{2}Z(?:-[0-9a-f]{8})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex TimestampedFolderRegex();

    [GeneratedRegex(@"^(?:\\\\\.\\)?PhysicalDrive\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PhysicalDriveNameRegex();
}
