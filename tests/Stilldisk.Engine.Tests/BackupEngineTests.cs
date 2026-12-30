using System.Security.Cryptography;
using Stilldisk.Disk;
using Stilldisk.Format;
using Stilldisk.Vss;

namespace Stilldisk.Engine.Tests;

public sealed class BackupEngineTests : IDisposable
{
    private const int TestChunkSize = 4096;
    private const string SourceDiskGuid = "11111111-2222-3333-4444-555555555555";
    private const string TargetDiskGuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private readonly string _tempDir;
    private readonly string _backupDir;

    public BackupEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"stilldisk-engine-tests-{Guid.NewGuid():N}");
        _backupDir = Path.Combine(_tempDir, "backup");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task BackupCapturesLetteredAndRawPartitionsCommitsAfterManifestAndVerifies()
    {
        byte[] efiBytes = CreatePatternBytes(4096, seed: 1);
        byte[] osBytes = CreatePatternBytes((TestChunkSize * 2) + 333, seed: 2);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length, driveLetter: @"Q:\");

        string manifestPath = Path.Combine(_backupDir, BackupStore.ManifestFileName);
        bool manifestExistedAtComplete = false;

        FakeDiskDiscovery discovery = new([sourceDisk]);
        FakeVssProvider vss = new(onComplete: () => manifestExistedAtComplete = File.Exists(manifestPath));
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });
        FixedTimeProvider timeProvider = new(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
        BackupEngine engine = new(discovery, vss, opener, timeProvider);

        RecordingProgress progress = new();

        BackupResult result = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = $"{{{SourceDiskGuid.ToUpperInvariant()}}}",
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
            BackupMode = VssBackupMode.Copy,
            IncludeRawPartitions = true,
        }, progress);

        Assert.True(manifestExistedAtComplete);
        Assert.True(File.Exists(result.ManifestPath));
        Assert.Equal(VssBackupMode.Copy, vss.LastBackupMode);
        Assert.Equal(1, vss.CreateCount);
        Assert.Equal(1, vss.CompleteCount);
        Assert.Equal(0, vss.AbortCount);
        Assert.Equal(1, vss.DisposeCount);
        Assert.Equal(efiBytes.Length + osBytes.Length, result.TotalRawBytes);
        Assert.Equal(4, result.ChunkCount);
        Assert.True(result.TotalCompressedBytes > 0);
        Assert.Equal(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero), result.Manifest.CreatedUtc);

        VerificationResult verification = await engine.VerifyAsync(result.BackupDirectory);
        Assert.True(verification.IsValid, string.Join("; ", verification.Errors));
        Assert.Equal(result.ChunkCount, verification.VerifiedChunks);
        Assert.Equal(result.TotalRawBytes, verification.TotalRawBytes);

        Assert.Contains(progress.Reports, r => r.Stage == "snapshot");
        Assert.Contains(progress.Reports, r => r.Stage == "capture");
        Assert.Contains(progress.Reports, r => r.Stage == "manifest");
        Assert.Contains(progress.Reports, r => r.Stage == "complete");
    }

    [Fact]
    public async Task BackupFailureMidCaptureDoesNotCompleteAndAbortsSnapshot()
    {
        byte[] efiBytes = CreatePatternBytes(4096, seed: 3);
        byte[] osBytes = CreatePatternBytes(4096, seed: 4);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length, driveLetter: @"Q:\");

        FakeDiskDiscovery discovery = new([sourceDisk]);
        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes },
            failSnapshotPartitionIndex: 2);
        BackupEngine engine = new(discovery, vss, opener);

        await Assert.ThrowsAsync<IOException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
        }));

        Assert.Equal(1, vss.CreateCount);
        Assert.Equal(0, vss.CompleteCount);
        Assert.Equal(1, vss.AbortCount);
        Assert.Equal(1, vss.DisposeCount);
        Assert.False(File.Exists(Path.Combine(_backupDir, BackupStore.ManifestFileName)));
    }

    [Fact]
    public async Task BackupCancellationMidCaptureDoesNotCompleteAndAbortsSnapshot()
    {
        byte[] efiBytes = CreatePatternBytes(4096, seed: 5);
        byte[] osBytes = CreatePatternBytes(4096, seed: 6);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length, driveLetter: @"Q:\");

        using CancellationTokenSource cts = new();
        FakeDiskDiscovery discovery = new([sourceDisk]);
        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes },
            onRawOpen: _ => cts.Cancel());
        BackupEngine engine = new(discovery, vss, opener);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
        }, ct: cts.Token));

        Assert.Equal(1, vss.CreateCount);
        Assert.Equal(0, vss.CompleteCount);
        Assert.Equal(1, vss.AbortCount);
        Assert.Equal(1, vss.DisposeCount);
        Assert.False(File.Exists(Path.Combine(_backupDir, BackupStore.ManifestFileName)));
    }

    [Fact]
    public async Task BackupRejectsDestinationOnSourceDiskBeforeCreatingSnapshot()
    {
        string destRoot = Path.GetPathRoot(_backupDir)!;
        DiskDescriptor sourceDisk = CreateSourceDisk(4096, 4096, driveLetter: destRoot);

        FakeDiskDiscovery discovery = new([sourceDisk]);
        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new();
        BackupEngine engine = new(discovery, vss, opener);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = _backupDir,
                ChunkSizeBytes = TestChunkSize,
                PartitionIndices = [1],
            }));

        Assert.Contains("destination is on source disk", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, vss.CreateCount);
    }

    [Theory]
    [InlineData(@"\\?\")]
    [InlineData(@"\\.\")]
    public async Task BackupRejectsDevicePrefixedSelfBackupPaths(string prefix)
    {
        string destRoot = Path.GetPathRoot(_backupDir)!;
        string prefixedDestination = prefix + _backupDir;
        DiskDescriptor sourceDisk = CreateSourceDisk(4096, 4096, driveLetter: destRoot);

        FakeDiskDiscovery discovery = new([sourceDisk]);
        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new();
        BackupEngine engine = new(discovery, vss, opener);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = prefixedDestination,
                ChunkSizeBytes = TestChunkSize,
            }));

        Assert.Contains("destination is on source disk", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, vss.CreateCount);
    }

    [Fact]
    public async Task BackupRejectsUnresolvableDevicePathBeforeCreatingSnapshot()
    {
        DiskDescriptor sourceDisk = CreateSourceDisk(4096, 4096, driveLetter: @"Q:\");

        FakeDiskDiscovery discovery = new([sourceDisk]);
        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new();
        BackupEngine engine = new(discovery, vss, opener);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = @"\\?\Volume{11111111-2222-3333-4444-555555555555}\backup",
                ChunkSizeBytes = TestChunkSize,
            }));

        Assert.Contains("cannot be verified", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, vss.CreateCount);
    }

    [Fact]
    public async Task BackupRejectsDestinationOnSourceDiskViaJunctionWithDifferentDriveLetter()
    {
        string existingSourceRoot = Path.GetPathRoot(Environment.SystemDirectory)!;
        const string sharedVolumeGuid = @"\\?\Volume{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}\";
        DiskDescriptor sourceDisk = CreateSourceDisk(4096, 4096, driveLetter: existingSourceRoot);

        // Ensure the match happens via resolved volume GUID, not GptPartitionId.
        FakeVolumePathResolver resolver = new(path =>
        {
            if (path.StartsWith(@"B:\junction-to-g", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, existingSourceRoot, StringComparison.OrdinalIgnoreCase))
            {
                return sharedVolumeGuid;
            }

            return @"\\?\Volume{99999999-9999-9999-9999-999999999999}\";
        });

        FakeVssProvider vss = new();
        BackupEngine engine = new(
            new FakeDiskDiscovery([sourceDisk]),
            vss,
            new FakePartitionStreamOpener(),
            volumePathResolver: resolver);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = @"B:\junction-to-g\backup",
                ChunkSizeBytes = TestChunkSize,
            }));

        Assert.Contains("source disk", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, vss.CreateCount);
    }

    [Fact]
    public async Task BackupRejectsDestinationOnUnletteredSourcePartitionViaMountPoint()
    {
        const string recoveryPartitionGuid = "40000000-0000-0000-0000-000000000004";
        DiskDescriptor baseDisk = CreateSourceDisk(4096, 4096, driveLetter: @"Q:\");
        DiskDescriptor diskWithUnletteredRecovery = baseDisk with
        {
            SizeBytes = 4096 * 3,
            Partitions =
            [
                baseDisk.Partitions[0],
                baseDisk.Partitions[1],
                new PartitionDescriptor
                {
                    Index = 3,
                    GptPartitionId = recoveryPartitionGuid,
                    GptTypeId = "de94bba4-06d1-4d40-a16a-bfd50179d6ac",
                    Name = "Recovery",
                    StartOffsetBytes = 8192,
                    SizeBytes = 4096,
                    FileSystem = "NTFS",
                    DriveLetters = [],
                },
            ],
        };

        FakeVolumePathResolver resolver = new(_ => $@"\\?\Volume{{{recoveryPartitionGuid.ToUpperInvariant()}}}\");
        FakeVssProvider vss = new();
        BackupEngine engine = new(
            new FakeDiskDiscovery([diskWithUnletteredRecovery]),
            vss,
            new FakePartitionStreamOpener(),
            volumePathResolver: resolver);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = @"B:\mnt-recovery\backup",
                ChunkSizeBytes = TestChunkSize,
            }));

        Assert.Contains("partition 3", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, vss.CreateCount);
    }

    [Fact]
    public async Task BackupFailsClosedWhenVolumePathResolverThrowsWin32Exception()
    {
        DiskDescriptor sourceDisk = CreateSourceDisk(4096, 4096, driveLetter: @"Q:\");
        FakeVolumePathResolver resolver = new(_ =>
            throw new System.ComponentModel.Win32Exception(3, "Simulated unresolvable reparse point."));
        FakeVssProvider vss = new();
        BackupEngine engine = new(
            new FakeDiskDiscovery([sourceDisk]),
            vss,
            new FakePartitionStreamOpener(),
            volumePathResolver: resolver);

        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() =>
            engine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = @"B:\broken-junction\backup",
                ChunkSizeBytes = TestChunkSize,
            }));

        Assert.Equal(0, vss.CreateCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("C:\\")]
    [InlineData(@"\\?\Volume{not-a-guid}\")]
    public async Task BackupFailsClosedWhenVolumePathResolverReturnsInvalidVolumeGuid(string invalidResult)
    {
        DiskDescriptor sourceDisk = CreateSourceDisk(4096, 4096, driveLetter: @"Q:\");
        FakeVolumePathResolver resolver = new(_ => invalidResult);
        FakeVssProvider vss = new();
        BackupEngine engine = new(
            new FakeDiskDiscovery([sourceDisk]),
            vss,
            new FakePartitionStreamOpener(),
            volumePathResolver: resolver);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = @"B:\ambiguous\backup",
                ChunkSizeBytes = TestChunkSize,
            }));

        Assert.Equal(0, vss.CreateCount);
    }

    private sealed class FakeVolumePathResolver(Func<string, string> resolve) : IVolumePathResolver
    {
        public string ResolveVolumeGuidPath(string path) => resolve(path);
    }

    [Fact]
    public async Task BackupRejectsEmptyAndUnknownPartitionIndicesBeforeSnapshot()
    {
        DiskDescriptor sourceDisk = CreateSourceDisk(4096, 4096, driveLetter: @"Q:\");
        FakeDiskDiscovery discovery = new([sourceDisk]);
        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new();
        BackupEngine engine = new(discovery, vss, opener);

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            PartitionIndices = [],
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            PartitionIndices = [99],
        }));

        Assert.Equal(0, vss.CreateCount);
    }

    [Fact]
    public async Task BackupRejectsDuplicatePartitionIndexAndNegativeSizeBeforeSnapshot()
    {
        DiskDescriptor baseDisk = CreateSourceDisk(4096, 4096, driveLetter: @"Q:\");
        DiskDescriptor duplicateIndexDisk = baseDisk with
        {
            Partitions = [baseDisk.Partitions[0], baseDisk.Partitions[1] with { Index = 1 }],
        };
        DiskDescriptor negativeSizeDisk = baseDisk with
        {
            Partitions = [baseDisk.Partitions[0] with { SizeBytes = -1 }, baseDisk.Partitions[1]],
        };

        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new();

        BackupEngine duplicateEngine = new(new FakeDiskDiscovery([duplicateIndexDisk]), vss, opener);
        await Assert.ThrowsAsync<InvalidDataException>(() => duplicateEngine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
        }));

        BackupEngine negativeEngine = new(new FakeDiskDiscovery([negativeSizeDisk]), vss, opener);
        await Assert.ThrowsAsync<InvalidDataException>(() => negativeEngine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
        }));

        Assert.Equal(0, vss.CreateCount);
    }

    [Fact]
    public async Task BackupMultiSnapshotPartialFailureAbortsAllInReverseOrder()
    {
        byte[] dataA = CreatePatternBytes(4096, seed: 30);
        byte[] dataB = CreatePatternBytes(4096, seed: 31);
        DiskDescriptor disk = new()
        {
            Number = 0,
            DevicePath = @"\\.\PhysicalDrive0",
            Model = "Dual Volume Disk",
            SerialNumber = "DUAL-001",
            GptDiskId = SourceDiskGuid,
            SizeBytes = dataA.Length + dataB.Length,
            SectorSizeBytes = 512,
            PartitionStyle = PartitionStyle.Gpt,
            IsOsDisk = true,
            IsRemovable = false,
            Partitions =
            [
                new PartitionDescriptor
                {
                    Index = 1,
                    GptPartitionId = "10000000-0000-0000-0000-000000000001",
                    GptTypeId = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                    Name = "VolA",
                    StartOffsetBytes = 0,
                    SizeBytes = dataA.Length,
                    FileSystem = "NTFS",
                    DriveLetters = [@"Q:\"],
                },
                new PartitionDescriptor
                {
                    Index = 2,
                    GptPartitionId = "20000000-0000-0000-0000-000000000002",
                    GptTypeId = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                    Name = "VolB",
                    StartOffsetBytes = dataA.Length,
                    SizeBytes = dataB.Length,
                    FileSystem = "NTFS",
                    DriveLetters = [@"R:\"],
                },
            ],
        };

        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [1] = dataA, [2] = dataB },
            failSnapshotPartitionIndex: 2);
        BackupEngine engine = new(new FakeDiskDiscovery([disk]), vss, opener);

        await Assert.ThrowsAsync<IOException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
        }));

        Assert.Equal(2, vss.CreateCount);
        Assert.Equal(1, vss.CreateSetCount);
        Assert.Equal(0, vss.CompleteCount);
        Assert.Equal(1, vss.AbortCount);
        Assert.Equal(1, vss.DisposeCount);
        Assert.Equal([@"R:\", @"Q:\"], vss.DisposedVolumes);
    }

    [Fact]
    public async Task BackupExcludesRawPartitionsWhenDisabledAndRejectsExplicitRawSelection()
    {
        byte[] osBytes = CreatePatternBytes(4096, seed: 8);
        DiskDescriptor sourceDisk = CreateSourceDisk(4096, osBytes.Length, driveLetter: @"Q:\");

        FakeDiskDiscovery discovery = new([sourceDisk]);
        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new(snapshotData: new() { [2] = osBytes });
        BackupEngine engine = new(discovery, vss, opener);

        BackupResult result = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
            IncludeRawPartitions = false,
        });

        Assert.Single(result.Manifest.Partitions);
        Assert.Equal(2, result.Manifest.Partitions[0].Index);

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = Path.Combine(_tempDir, "backup2"),
            ChunkSizeBytes = TestChunkSize,
            IncludeRawPartitions = false,
            PartitionIndices = [1],
        }));
    }

    [Fact]
    public async Task BackupRejectsMissingAmbiguousAndPhysicalDriveIdentifiers()
    {
        DiskDescriptor diskA = CreateSourceDisk(4096, 4096, driveLetter: @"Q:\", serial: "DUP-SERIAL");
        DiskDescriptor diskB = CreateSourceDisk(4096, 4096, driveLetter: @"R:\", serial: "DUP-SERIAL") with
        {
            Number = 2,
            DevicePath = @"\\.\PhysicalDrive2",
            GptDiskId = "99999999-8888-7777-6666-555555555555",
        };

        FakeDiskDiscovery discovery = new([diskA, diskB]);
        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new();
        BackupEngine engine = new(discovery, vss, opener);

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = "00000000-0000-0000-0000-000000000001",
            DestinationDirectory = _backupDir,
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = "DUP-SERIAL",
            DestinationDirectory = _backupDir,
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = @"\\.\PhysicalDrive0",
            DestinationDirectory = _backupDir,
        }));

        Assert.Equal(0, vss.CreateCount);
    }

    [Fact]
    public async Task RestoreRejectsOsDiskEvenWhenConfirmedAndNeverOpensWriteStream()
    {
        byte[] payload = CreatePatternBytes(4096, seed: 9);
        DiskDescriptor osDisk = CreateSourceDisk(4096, payload.Length, driveLetter: @"Q:\", isOsDisk: true);
        BackupEngine engine = CreateEngineWithBackup(osDisk, payload, out FakePartitionStreamOpener opener);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.RestorePartitionAsync(new RestoreRequest
            {
                BackupDirectory = _backupDir,
                TargetDiskIdentifier = osDisk.GptDiskId,
                ConfirmNonOsDisk = true,
                PartitionIndex = 2,
            }));

        Assert.Contains("live OS disk", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, opener.RestoreWriteOpenCount);
    }

    [Fact]
    public async Task RestoreRejectsUnconfirmedAndUndersizedTargetAndNeverOpensWriteStream()
    {
        byte[] payload = CreatePatternBytes(4096, seed: 10);
        DiskDescriptor osDisk = CreateSourceDisk(4096, payload.Length, driveLetter: @"Q:\", isOsDisk: true);
        DiskDescriptor smallTarget = new()
        {
            Number = 3,
            DevicePath = @"\\.\PhysicalDrive3",
            Model = "Small Disk",
            SerialNumber = "SMALL-001",
            GptDiskId = TargetDiskGuid,
            SizeBytes = 1024,
            SectorSizeBytes = 512,
            PartitionStyle = PartitionStyle.Gpt,
            IsOsDisk = false,
            IsRemovable = false,
        };

        await SeedBackupAsync(osDisk, payload);

        FakePartitionStreamOpener opener = new();
        BackupEngine engine = new(new FakeDiskDiscovery([osDisk, smallTarget]), new FakeVssProvider(), opener);

        InvalidOperationException unconfirmed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.RestorePartitionAsync(new RestoreRequest
            {
                BackupDirectory = _backupDir,
                TargetDiskIdentifier = TargetDiskGuid,
                ConfirmNonOsDisk = false,
                PartitionIndex = 2,
            }));

        Assert.Contains("explicit confirmation", unconfirmed.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, opener.RestoreWriteOpenCount);

        InvalidOperationException undersized = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.RestorePartitionAsync(new RestoreRequest
            {
                BackupDirectory = _backupDir,
                TargetDiskIdentifier = TargetDiskGuid,
                ConfirmNonOsDisk = true,
                PartitionIndex = 2,
            }));

        Assert.Contains("smaller than the required", undersized.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, opener.RestoreWriteOpenCount);
    }

    [Fact]
    public async Task RestoreRejectsCorruptBackupAndNeverOpensWriteStream()
    {
        byte[] payload = CreatePatternBytes(4096, seed: 11);
        DiskDescriptor osDisk = CreateSourceDisk(4096, payload.Length, driveLetter: @"Q:\", isOsDisk: true);
        DiskDescriptor target = CreateTargetDisk(osDisk.SizeBytes);

        BackupResult backup = await SeedBackupAsync(osDisk, payload);
        string hash = backup.Manifest.Partitions.Single(p => p.Index == 2).Chunks[0].Hash;
        string chunkPath = BackupStore.GetChunkPath(_backupDir, hash);
        byte[] bytes = await File.ReadAllBytesAsync(chunkPath);
        bytes[0] ^= 0xFF;
        await File.WriteAllBytesAsync(chunkPath, bytes);

        FakePartitionStreamOpener opener = new();
        BackupEngine engine = new(new FakeDiskDiscovery([osDisk, target]), new FakeVssProvider(), opener);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            engine.RestorePartitionAsync(new RestoreRequest
            {
                BackupDirectory = _backupDir,
                TargetDiskIdentifier = TargetDiskGuid,
                ConfirmNonOsDisk = true,
                PartitionIndex = 2,
            }));

        Assert.Equal(0, opener.RestoreWriteOpenCount);
    }

    [Fact]
    public async Task RestoreHappyPathWritesExactBytesToApprovedNonOsTarget()
    {
        byte[] payload = CreatePatternBytes((TestChunkSize * 2) + 123, seed: 12);
        DiskDescriptor osDisk = CreateSourceDisk(4096, payload.Length, driveLetter: @"Q:\", isOsDisk: true);
        DiskDescriptor target = CreateTargetDisk(osDisk.SizeBytes);

        await SeedBackupAsync(osDisk, payload);

        FakePartitionStreamOpener opener = new();
        BackupEngine engine = new(new FakeDiskDiscovery([osDisk, target]), new FakeVssProvider(), opener);

        await engine.RestorePartitionAsync(new RestoreRequest
        {
            BackupDirectory = _backupDir,
            TargetDiskIdentifier = target.SerialNumber,
            ConfirmNonOsDisk = true,
            PartitionIndex = 2,
        });

        Assert.Equal(1, opener.RestoreWriteOpenCount);
        Assert.Equal(SHA256.HashData(payload), SHA256.HashData(opener.LastRestoredBytes));
    }

    [Fact]
    public void WindowsPartitionStreamOpenerDisablesLiveRestoreWrites()
    {
        WindowsPartitionStreamOpener opener = new();
        DiskDescriptor target = CreateTargetDisk(8192);
        PartitionInfo partition = new()
        {
            Index = 1,
            GptPartitionId = Guid.NewGuid().ToString("D"),
            GptTypeId = Guid.NewGuid().ToString("D"),
            Name = "Data",
            StartOffsetBytes = 0,
            SizeBytes = 4096,
            FileSystem = "NTFS",
        };

        NotSupportedException ex = Assert.Throws<NotSupportedException>(() =>
            opener.OpenRestorePartitionWrite(target, partition));

        Assert.Contains("Linux recovery ISO", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IncrementalBackupReusesParentChunksAndRestoresIndependentlyAfterParentDeletion()
    {
        byte[] efiBytes = CreateRandomBytes(TestChunkSize, seed: 40);
        byte[] fullOsBytes = CreateRandomBytes(TestChunkSize * 4, seed: 41);
        byte[] incOsBytes = [.. fullOsBytes];
        byte[] changedChunk = CreateRandomBytes(TestChunkSize, seed: 99);
        Buffer.BlockCopy(changedChunk, 0, incOsBytes, TestChunkSize, TestChunkSize);

        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, fullOsBytes.Length, driveLetter: @"Q:\");
        DiskDescriptor targetDisk = CreateTargetDisk(sourceDisk.SizeBytes);

        string fullDir = Path.Combine(_tempDir, "full");
        string incDir = Path.Combine(_tempDir, "inc");

        FakeDiskDiscovery discovery = new([sourceDisk, targetDisk]);
        FakeVssProvider fullVss = new();
        FakePartitionStreamOpener fullOpener = new(
            snapshotData: new() { [2] = fullOsBytes },
            rawData: new() { [1] = efiBytes });
        BackupEngine fullEngine = new(discovery, fullVss, fullOpener);

        BackupResult fullResult = await fullEngine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = fullDir,
            ChunkSizeBytes = TestChunkSize,
            IncludeRawPartitions = true,
        });

        Assert.Equal(5, fullResult.ChunkCount);
        Assert.Equal(0, fullResult.ReusedChunkCount);
        Assert.Equal(5, fullResult.NewChunkCount);
        Assert.Equal(fullResult.TotalCompressedBytes, fullResult.BytesWrittenCompressed);

        FakeVssProvider incVss = new();
        FakePartitionStreamOpener incOpener = new(
            snapshotData: new() { [2] = incOsBytes },
            rawData: new() { [1] = efiBytes });
        BackupEngine incEngine = new(discovery, incVss, incOpener);

        BackupResult incResult = await incEngine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = incDir,
            ChunkSizeBytes = TestChunkSize,
            IncludeRawPartitions = true,
            ParentBackupDirectory = fullDir,
        });

        Assert.Equal(5, incResult.ChunkCount);
        Assert.Equal(4, incResult.ReusedChunkCount);
        Assert.Equal(1, incResult.NewChunkCount);
        Assert.True(incResult.BytesWrittenCompressed > 0);
        Assert.True(incResult.BytesWrittenCompressed < fullResult.TotalCompressedBytes);

        await fullEngine.RestorePartitionAsync(new RestoreRequest
        {
            BackupDirectory = fullDir,
            TargetDiskIdentifier = TargetDiskGuid,
            ConfirmNonOsDisk = true,
            PartitionIndex = 2,
        });
        Assert.Equal(fullOsBytes, fullOpener.LastRestoredBytes);

        Directory.Delete(fullDir, recursive: true);

        VerificationResult incVerification = await incEngine.VerifyAsync(incDir);
        Assert.True(incVerification.IsValid, string.Join("; ", incVerification.Errors));

        await incEngine.RestorePartitionAsync(new RestoreRequest
        {
            BackupDirectory = incDir,
            TargetDiskIdentifier = TargetDiskGuid,
            ConfirmNonOsDisk = true,
            PartitionIndex = 2,
        });
        Assert.Equal(incOsBytes, incOpener.LastRestoredBytes);
    }

    [Fact]
    public async Task IncrementalBackupUnchangedPayloadReusesAllChunks()
    {
        byte[] efiBytes = CreateRandomBytes(TestChunkSize, seed: 50);
        byte[] osBytes = CreateRandomBytes(TestChunkSize * 4, seed: 51);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length, driveLetter: @"Q:\");

        string fullDir = Path.Combine(_tempDir, "full");
        string incDir = Path.Combine(_tempDir, "inc");

        FakeDiskDiscovery discovery = new([sourceDisk]);
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });
        BackupEngine engine = new(discovery, new FakeVssProvider(), opener);

        BackupResult fullResult = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = fullDir,
            ChunkSizeBytes = TestChunkSize,
        });

        BackupResult incResult = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = incDir,
            ChunkSizeBytes = TestChunkSize,
            ParentBackupDirectory = fullDir,
        });

        Assert.Equal(fullResult.ChunkCount, incResult.ChunkCount);
        Assert.Equal(fullResult.ChunkCount, incResult.ReusedChunkCount);
        Assert.Equal(0, incResult.NewChunkCount);
        Assert.Equal(0, incResult.BytesWrittenCompressed);
    }

    [Fact]
    public async Task IncrementalBackupValidatesParentBeforeCreatingSnapshot()
    {
        byte[] efiBytes = CreatePatternBytes(TestChunkSize, seed: 60);
        byte[] osBytes = CreatePatternBytes(TestChunkSize, seed: 61);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length, driveLetter: @"Q:\");

        string fullDir = Path.Combine(_tempDir, "full");
        string incDir = Path.Combine(_tempDir, "inc");

        FakeDiskDiscovery discovery = new([sourceDisk]);
        FakeVssProvider seedVss = new();
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });
        BackupEngine seedEngine = new(discovery, seedVss, opener);

        await seedEngine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = fullDir,
            ChunkSizeBytes = TestChunkSize,
        });

        FakeVssProvider vss = new();
        BackupEngine engine = new(discovery, vss, opener);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = incDir,
            ChunkSizeBytes = TestChunkSize,
            ParentBackupDirectory = Path.Combine(_tempDir, "missing"),
        }));

        await Assert.ThrowsAsync<InvalidDataException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = incDir,
            ChunkSizeBytes = TestChunkSize * 2,
            ParentBackupDirectory = fullDir,
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = fullDir,
            ChunkSizeBytes = TestChunkSize,
            ParentBackupDirectory = fullDir + Path.DirectorySeparatorChar,
        }));

        await Assert.ThrowsAsync<ArgumentException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = incDir,
            ChunkSizeBytes = TestChunkSize,
            ParentBackupDirectory = "   ",
        }));

        string[] sameDirAliases =
        [
            @"\\?\" + fullDir,
            @"\\.\" + fullDir,
            fullDir.Replace('\\', '/') + "///",
        ];

        foreach (string alias in sameDirAliases)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => engine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = fullDir,
                ChunkSizeBytes = TestChunkSize,
                ParentBackupDirectory = alias,
            }));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = @"\\server\share\stilldisk-backup",
            ChunkSizeBytes = TestChunkSize,
            ParentBackupDirectory = @"\\?\UNC\server\share\stilldisk-backup/",
        }));

        string corruptManifestDir = Path.Combine(_tempDir, "corrupt-manifest");
        Directory.CreateDirectory(corruptManifestDir);
        await File.WriteAllTextAsync(Path.Combine(corruptManifestDir, BackupStore.ManifestFileName), "{ not json");

        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = incDir,
            ChunkSizeBytes = TestChunkSize,
            ParentBackupDirectory = corruptManifestDir,
        }));

        Assert.Equal(0, vss.CreateCount);
    }

    [Fact]
    public async Task IncrementalBackupFailsClosedOnCorruptParentChunkAndAbortsSnapshot()
    {
        byte[] efiBytes = CreatePatternBytes(TestChunkSize, seed: 70);
        byte[] osBytes = CreatePatternBytes(TestChunkSize * 2, seed: 71);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length, driveLetter: @"Q:\");

        string fullDir = Path.Combine(_tempDir, "full");
        string incDir = Path.Combine(_tempDir, "inc");

        FakeDiskDiscovery discovery = new([sourceDisk]);
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });
        BackupEngine seedEngine = new(discovery, new FakeVssProvider(), opener);

        BackupResult fullResult = await seedEngine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = fullDir,
            ChunkSizeBytes = TestChunkSize,
        });

        string corruptHash = fullResult.Manifest.Partitions.Single(p => p.Index == 2).Chunks[0].Hash;
        string corruptPath = BackupStore.GetChunkPath(fullDir, corruptHash);
        byte[] bytes = await File.ReadAllBytesAsync(corruptPath);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(corruptPath, bytes);

        FakeVssProvider incVss = new();
        BackupEngine incEngine = new(discovery, incVss, opener);

        await Assert.ThrowsAsync<InvalidDataException>(() => incEngine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = incDir,
            ChunkSizeBytes = TestChunkSize,
            ParentBackupDirectory = fullDir,
        }));

        Assert.Equal(0, incVss.CompleteCount);
        Assert.Equal(1, incVss.AbortCount);
        Assert.False(File.Exists(Path.Combine(incDir, BackupStore.ManifestFileName)));
    }

    private BackupEngine CreateEngineWithBackup(
        DiskDescriptor sourceDisk,
        byte[] osPayload,
        out FakePartitionStreamOpener restoreOpener)
    {
        SeedBackupAsync(sourceDisk, osPayload).GetAwaiter().GetResult();
        restoreOpener = new FakePartitionStreamOpener();
        return new BackupEngine(new FakeDiskDiscovery([sourceDisk]), new FakeVssProvider(), restoreOpener);
    }

    private async Task<BackupResult> SeedBackupAsync(DiskDescriptor sourceDisk, byte[] osPayload)
    {
        byte[] efiBytes = CreatePatternBytes(4096, seed: 20);
        FakePartitionStreamOpener seedOpener = new(
            snapshotData: new() { [2] = osPayload },
            rawData: new() { [1] = efiBytes });
        BackupEngine seedEngine = new(new FakeDiskDiscovery([sourceDisk]), new FakeVssProvider(), seedOpener);
        return await seedEngine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = sourceDisk.GptDiskId,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
            IncludeRawPartitions = true,
        });
    }

    [Fact]
    public async Task BackupAppends4096ByteTailWhenSnapshotIsShortAndMatchesRawOracle()
    {
        const int tailBytes = 4096;
        byte[] efiBytes = CreatePatternBytes(4096, seed: 10);
        byte[] fullOsOracle = CreateRandomBytes((TestChunkSize * 3) + tailBytes, seed: 91);
        fullOsOracle[^2] = 0x55;
        fullOsOracle[^1] = 0xAA;

        int shortSnapshotLength = fullOsOracle.Length - tailBytes;
        byte[] snapshotPrefix = fullOsOracle[..shortSnapshotLength];

        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, fullOsOracle.Length, driveLetter: @"Q:\");
        List<(int PartitionIndex, long Offset, long Length)> tailRequests = [];

        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = snapshotPrefix },
            rawData: new() { [1] = efiBytes, [2] = fullOsOracle },
            onRawRangeOpen: (index, offset, length) => tailRequests.Add((index, offset, length)));
        BackupEngine engine = new(new FakeDiskDiscovery([sourceDisk]), vss, opener);

        BackupResult result = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
        });

        Assert.Single(tailRequests);
        Assert.Equal((2, shortSnapshotLength, tailBytes), tailRequests[0]);
        Assert.Equal(1, vss.CompleteCount);
        Assert.Equal(0, vss.AbortCount);

        PartitionInfo osPartition = result.Manifest.Partitions.Single(p => p.Index == 2);
        Assert.Equal(fullOsOracle.Length, osPartition.ContentLengthBytes);

        await using MemoryStream restored = new();
        await BackupStore.RestorePartitionToStreamAsync(
            _backupDir,
            osPartition,
            restored,
            result.Manifest.ChunkSizeBytes);
        byte[] restoredBytes = restored.ToArray();
        Assert.Equal(SHA256.HashData(fullOsOracle), SHA256.HashData(restoredBytes));
        Assert.Equal(0x55, restoredBytes[^2]);
        Assert.Equal(0xAA, restoredBytes[^1]);
    }

    [Fact]
    public async Task BackupTailReadIoFailureAbortsSnapshotAndWritesNoManifest()
    {
        const int tailBytes = 4096;
        byte[] efiBytes = CreatePatternBytes(4096, seed: 11);
        byte[] osOracle = CreateRandomBytes((TestChunkSize * 2) + tailBytes, seed: 92);
        byte[] snapshotPrefix = osOracle[..(osOracle.Length - tailBytes)];
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osOracle.Length, driveLetter: @"Q:\");

        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = snapshotPrefix },
            rawData: new() { [1] = efiBytes, [2] = osOracle },
            failRawRangePartitionIndex: 2);
        BackupEngine engine = new(new FakeDiskDiscovery([sourceDisk]), vss, opener);

        await Assert.ThrowsAsync<IOException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
        }));

        Assert.Equal(1, vss.CreateCount);
        Assert.Equal(0, vss.CompleteCount);
        Assert.Equal(1, vss.AbortCount);
        Assert.False(File.Exists(Path.Combine(_backupDir, BackupStore.ManifestFileName)));
    }

    [Theory]
    [InlineData(unchecked((int)0x80070017), "ERROR_CRC")]
    [InlineData(unchecked((int)0x8007045D), "ERROR_IO_DEVICE")]
    [InlineData(unchecked((int)0x80070070), "ERROR_DISK_FULL")]
    public async Task BackupIoFaultMidSnapshotAbortsAndLeavesNoManifestOrTempFiles(int hResult, string faultLabel)
    {
        byte[] efiBytes = CreatePatternBytes(4096, seed: 12);
        byte[] osPrefix = CreateRandomBytes(TestChunkSize * 2, seed: 93);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osPrefix.Length, driveLetter: @"Q:\");
        IOException injectedFault = new($"Simulated {faultLabel} mid-snapshot.") { HResult = hResult };

        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osPrefix },
            rawData: new() { [1] = efiBytes },
            snapshotFault: injectedFault,
            snapshotFaultAfterBytes: TestChunkSize,
            snapshotFaultPartitionIndex: 2);
        BackupEngine engine = new(new FakeDiskDiscovery([sourceDisk]), vss, opener);

        IOException thrown = await Assert.ThrowsAsync<IOException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
        }));

        Assert.Equal(hResult, thrown.HResult);
        Assert.Equal(1, vss.CreateCount);
        Assert.Equal(0, vss.CompleteCount);
        Assert.Equal(1, vss.AbortCount);
        Assert.False(File.Exists(Path.Combine(_backupDir, BackupStore.ManifestFileName)));
        AssertNoTempFiles(_backupDir);
    }

    [Fact]
    public async Task BackupWriteFailureWhenChunksPathIsBlockedAbortsAndLeavesNoManifest()
    {
        byte[] efiBytes = CreatePatternBytes(4096, seed: 13);
        byte[] osBytes = CreatePatternBytes(TestChunkSize, seed: 14);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length, driveLetter: @"Q:\");

        Directory.CreateDirectory(_backupDir);
        string blockingFile = Path.Combine(_backupDir, BackupStore.ChunksDirectoryName);
        await File.WriteAllBytesAsync(blockingFile, [0x01]);

        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });
        BackupEngine engine = new(new FakeDiskDiscovery([sourceDisk]), vss, opener);

        await Assert.ThrowsAnyAsync<IOException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
        }));

        Assert.Equal(1, vss.CreateCount);
        Assert.Equal(0, vss.CompleteCount);
        Assert.Equal(1, vss.AbortCount);
        Assert.False(File.Exists(Path.Combine(_backupDir, BackupStore.ManifestFileName)));
        AssertNoTempFiles(_backupDir);
    }

    [Fact]
    public async Task BackupCancellationMidSnapshotReadAbortsAndWritesNoManifest()
    {
        byte[] efiBytes = CreatePatternBytes(4096, seed: 15);
        byte[] osBytes = CreateRandomBytes(TestChunkSize * 3, seed: 94);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length, driveLetter: @"Q:\");

        using CancellationTokenSource cts = new();
        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes },
            onSnapshotBytesRead: (index, totalRead) =>
            {
                if (index == 2 && totalRead >= TestChunkSize)
                {
                    cts.Cancel();
                }
            });
        BackupEngine engine = new(new FakeDiskDiscovery([sourceDisk]), vss, opener);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
        }, ct: cts.Token));

        Assert.Equal(1, vss.CreateCount);
        Assert.Equal(0, vss.CompleteCount);
        Assert.Equal(1, vss.AbortCount);
        Assert.False(File.Exists(Path.Combine(_backupDir, BackupStore.ManifestFileName)));
        AssertNoTempFiles(_backupDir);
    }

    [Fact]
    public async Task BackupRefusesToOverwriteExistingManifestUnlessAllowOverwriteIsTrue()
    {
        byte[] efiBytes = CreatePatternBytes(4096, seed: 31);
        byte[] osBytes = CreatePatternBytes(TestChunkSize, seed: 32);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length, driveLetter: @"Q:\");
        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });
        BackupEngine engine = new(new FakeDiskDiscovery([sourceDisk]), vss, opener);

        BackupResult first = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
        });
        byte[] originalManifestBytes = await File.ReadAllBytesAsync(first.ManifestPath);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = _backupDir,
                ChunkSizeBytes = TestChunkSize,
            }));

        Assert.Contains("--allow-overwrite", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, vss.CreateCount);
        Assert.Equal(originalManifestBytes, await File.ReadAllBytesAsync(first.ManifestPath));

        BackupResult overwritten = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
            AllowOverwrite = true,
        });

        Assert.Equal(2, vss.CreateCount);
        Assert.NotEqual(first.Manifest.BackupId, overwritten.Manifest.BackupId);
    }

    [Fact]
    public async Task BackupRefusesDirectoryNamedManifestBeforeSnapshot()
    {
        byte[] efiBytes = CreatePatternBytes(4096, seed: 33);
        byte[] osBytes = CreatePatternBytes(TestChunkSize, seed: 34);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length, driveLetter: @"Q:\");
        Directory.CreateDirectory(Path.Combine(_backupDir, BackupStore.ManifestFileName));

        FakeVssProvider vss = new();
        BackupEngine engine = new(new FakeDiskDiscovery([sourceDisk]), vss, new FakePartitionStreamOpener());

        await Assert.ThrowsAsync<InvalidDataException>(() => engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
            AllowOverwrite = true,
        }));

        Assert.Equal(0, vss.CreateCount);
    }

    [Fact]
    public async Task BackupRejectsDestinationMatchingUnletteredPartitionVolumeGuidPath()
    {
        const string mountManagerGuid = @"\\?\Volume{99999999-8888-7777-6666-555555555555}\";
        DiskDescriptor sourceDisk = CreateSourceDisk(4096, 4096, driveLetter: @"Q:\") with
        {
            SizeBytes = 4096 * 3,
            Partitions =
            [
                new PartitionDescriptor
                {
                    Index = 1,
                    GptPartitionId = "11111111-1111-1111-1111-111111111111",
                    GptTypeId = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                    Name = "UnletteredMounted",
                    StartOffsetBytes = 0,
                    SizeBytes = 4096,
                    FileSystem = "NTFS",
                    DriveLetters = [],
                    VolumeGuidPaths =
                    [
                        @"\\?\Volume{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}\",
                        @"\\?\Volume{99999999-8888-7777-6666-555555555555}",
                    ],
                },
            ],
        };

        FakeVssProvider vss = new();
        FixedVolumeGuidResolver resolver = new(mountManagerGuid.ToUpperInvariant());
        BackupEngine engine = new(
            new FakeDiskDiscovery([sourceDisk]),
            vss,
            new FakePartitionStreamOpener(),
            volumePathResolver: resolver);

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = @"R:\mounted-source-vol\backups",
            }));

        Assert.Contains("resolves to volume", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, vss.CreateCount);
    }

    private sealed class FixedVolumeGuidResolver(string resolvedGuid) : IVolumePathResolver
    {
        public string ResolveVolumeGuidPath(string path) => resolvedGuid;
    }

    [Theory]
    [InlineData(PartitionStyle.Mbr)]
    [InlineData(PartitionStyle.Raw)]
    [InlineData(PartitionStyle.Unknown)]
    public async Task BackupRejectsNonGptDiskBeforeCreatingSnapshot(PartitionStyle style)
    {
        DiskDescriptor nonGptDisk = CreateSourceDisk(4096, 4096, driveLetter: @"Q:\") with
        {
            PartitionStyle = style,
        };
        FakeVssProvider vss = new();
        BackupEngine engine = new(new FakeDiskDiscovery([nonGptDisk]), vss, new FakePartitionStreamOpener());

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = _backupDir,
            }));

        Assert.Contains("GPT", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, vss.CreateCount);
    }

    [Theory]
    [InlineData("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7")]
    [InlineData("{EBD0A0A2-B9E5-4433-87C0-68B6B72699C7}")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("12345678-1234-1234-1234-123456789abc")]
    public async Task BackupRefusesSilentRawFallbackOnUnallowlistedUnletteredOsPartition(string gptTypeId)
    {
        DiskDescriptor baseDisk = CreateSourceDisk(4096, 4096, driveLetter: @"Q:\", isOsDisk: true);
        DiskDescriptor diskWithUnletteredData = baseDisk with
        {
            SizeBytes = 4096 * 3,
            Partitions =
            [
                baseDisk.Partitions[0],
                baseDisk.Partitions[1],
                new PartitionDescriptor
                {
                    Index = 3,
                    GptPartitionId = "30000000-0000-0000-0000-000000000003",
                    GptTypeId = gptTypeId,
                    Name = "Hidden Data",
                    StartOffsetBytes = 8192,
                    SizeBytes = 4096,
                    FileSystem = "NTFS",
                    DriveLetters = [],
                },
            ],
        };

        FakeVssProvider vss = new();
        BackupEngine engine = new(new FakeDiskDiscovery([diskWithUnletteredData]), vss, new FakePartitionStreamOpener());

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = _backupDir,
            }));

        Assert.Contains("raw", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, vss.CreateCount);
    }

    [Fact]
    public async Task BackupUnlockedBitLockerRejectsShortSnapshotInsteadOfSplicingCiphertextTail()
    {
        const int tailBytes = 4096;
        byte[] efiBytes = CreatePatternBytes(4096, seed: 35);
        byte[] osOracle = CreateRandomBytes((TestChunkSize * 2) + tailBytes, seed: 95);
        byte[] shortSnapshot = osOracle[..(osOracle.Length - tailBytes)];

        DiskDescriptor baseDisk = CreateSourceDisk(efiBytes.Length, osOracle.Length, driveLetter: @"Q:\");
        DiskDescriptor unlockedDisk = baseDisk with
        {
            Partitions =
            [
                baseDisk.Partitions[0],
                baseDisk.Partitions[1] with { BitLockerStatus = BitLockerStatus.EncryptedUnlocked },
            ],
        };

        int tailOpenCount = 0;
        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = shortSnapshot },
            rawData: new() { [1] = efiBytes, [2] = osOracle },
            onRawRangeOpen: (_, _, _) => tailOpenCount++);
        BackupEngine engine = new(new FakeDiskDiscovery([unlockedDisk]), vss, opener);

        InvalidDataException ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            engine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = _backupDir,
                ChunkSizeBytes = TestChunkSize,
                AllowBitLockerUnlocked = true,
            }));

        Assert.Contains("ciphertext", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, tailOpenCount);
        Assert.Equal(1, vss.CreateCount);
        Assert.Equal(0, vss.CompleteCount);
        Assert.Equal(1, vss.AbortCount);
        Assert.False(File.Exists(Path.Combine(_backupDir, BackupStore.ManifestFileName)));
    }

    [Fact]
    public async Task BackupPassesDiskSectorSizeToSnapshotOpener()
    {
        byte[] efiBytes = CreatePatternBytes(4096, seed: 36);
        byte[] osBytes = CreatePatternBytes(4096, seed: 37);
        DiskDescriptor disk4Kn = CreateSourceDisk(efiBytes.Length, osBytes.Length, driveLetter: @"Q:\") with
        {
            SectorSizeBytes = 4096,
        };

        int? observedSectorSize = null;
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes },
            onSnapshotOpen: sectorSize => observedSectorSize = sectorSize);
        BackupEngine engine = new(new FakeDiskDiscovery([disk4Kn]), new FakeVssProvider(), opener);

        await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
        });

        Assert.Equal(4096, observedSectorSize);
    }

    [Fact]
    public async Task BackupAllowsOsDiskEfiMsrAndRecoveryWithoutDriveLettersAsRaw()
    {
        byte[] efiBytes = CreatePatternBytes(4096, seed: 21);
        byte[] msrBytes = CreatePatternBytes(4096, seed: 22);
        byte[] osBytes = CreatePatternBytes(4096, seed: 23);
        byte[] recoveryBytes = CreatePatternBytes(4096, seed: 24);

        DiskDescriptor osDisk = new()
        {
            Number = 0,
            DevicePath = @"\\.\PhysicalDrive0",
            Model = "OS NVMe",
            SerialNumber = "OS-NVME-1",
            GptDiskId = SourceDiskGuid,
            SizeBytes = 4096 * 4,
            SectorSizeBytes = 512,
            PartitionStyle = PartitionStyle.Gpt,
            IsOsDisk = true,
            IsRemovable = false,
            Partitions =
            [
                new PartitionDescriptor
                {
                    Index = 1,
                    GptPartitionId = "10000000-0000-0000-0000-000000000001",
                    GptTypeId = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b",
                    Name = "EFI",
                    StartOffsetBytes = 0,
                    SizeBytes = 4096,
                    FileSystem = "FAT32",
                    GptAttributes = 0x8000_0000_0000_0000UL,
                },
                new PartitionDescriptor
                {
                    Index = 2,
                    GptPartitionId = "20000000-0000-0000-0000-000000000002",
                    GptTypeId = "e3c9e316-0b5c-4db8-817d-f92df00215ae",
                    Name = "MSR",
                    StartOffsetBytes = 4096,
                    SizeBytes = 4096,
                    FileSystem = "",
                },
                new PartitionDescriptor
                {
                    Index = 3,
                    GptPartitionId = "30000000-0000-0000-0000-000000000003",
                    GptTypeId = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                    Name = "Windows",
                    StartOffsetBytes = 8192,
                    SizeBytes = 4096,
                    FileSystem = "NTFS",
                    DriveLetters = [@"Q:\"],
                },
                new PartitionDescriptor
                {
                    Index = 4,
                    GptPartitionId = "40000000-0000-0000-0000-000000000004",
                    GptTypeId = "de94bba4-06d1-4d40-a16a-bfd50179d6ac",
                    Name = "Recovery",
                    StartOffsetBytes = 12288,
                    SizeBytes = 4096,
                    FileSystem = "NTFS",
                    GptAttributes = 0x8000_0000_0000_0001UL,
                },
            ],
        };

        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [3] = osBytes },
            rawData: new() { [1] = efiBytes, [2] = msrBytes, [4] = recoveryBytes });
        BackupEngine engine = new(new FakeDiskDiscovery([osDisk]), vss, opener);

        BackupResult result = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            ChunkSizeBytes = TestChunkSize,
        });

        Assert.Equal(4, result.Manifest.Partitions.Count);
        Assert.Equal(1, vss.CreateCount);
        Assert.Equal(1, vss.CompleteCount);

        BackupManifest loaded = await BackupStore.ReadManifestAsync(_backupDir);
        Assert.Equal("0x8000000000000000", loaded.Partitions.Single(p => p.Index == 1).GptAttributes);
        Assert.Null(loaded.Partitions.Single(p => p.Index == 2).GptAttributes);
        Assert.Null(loaded.Partitions.Single(p => p.Index == 3).GptAttributes);
        Assert.Equal("0x8000000000000001", loaded.Partitions.Single(p => p.Index == 4).GptAttributes);

        string json = await File.ReadAllTextAsync(Path.Combine(_backupDir, BackupStore.ManifestFileName));
        Assert.Contains("\"gptAttributes\": \"0x8000000000000001\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BackupBitLockerGuardsBlockLockedAlwaysAndUnlockedUnlessOptedIn()
    {
        byte[] efiBytes = CreatePatternBytes(4096, seed: 31);
        byte[] osBytes = CreatePatternBytes(4096, seed: 32);
        DiskDescriptor baseDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length, driveLetter: @"Q:\");

        DiskDescriptor lockedDisk = baseDisk with
        {
            Partitions =
            [
                baseDisk.Partitions[0],
                baseDisk.Partitions[1] with { BitLockerStatus = BitLockerStatus.EncryptedLocked },
            ],
        };
        FakeVssProvider lockedVss = new();
        BackupEngine lockedEngine = new(
            new FakeDiskDiscovery([lockedDisk]),
            lockedVss,
            new FakePartitionStreamOpener(snapshotData: new() { [2] = osBytes }, rawData: new() { [1] = efiBytes }));
        InvalidOperationException lockedEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lockedEngine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = _backupDir,
                AllowBitLockerUnlocked = true,
            }));
        Assert.Contains("locked", lockedEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, lockedVss.CreateCount);

        DiskDescriptor unlockedDisk = baseDisk with
        {
            Partitions =
            [
                baseDisk.Partitions[0],
                baseDisk.Partitions[1] with { BitLockerStatus = BitLockerStatus.EncryptedUnlocked },
            ],
        };
        FakeVssProvider blockedVss = new();
        BackupEngine unlockedEngine = new(
            new FakeDiskDiscovery([unlockedDisk]),
            blockedVss,
            new FakePartitionStreamOpener(snapshotData: new() { [2] = osBytes }, rawData: new() { [1] = efiBytes }));
        InvalidOperationException unlockedEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            unlockedEngine.BackupAsync(new BackupRequest
            {
                SourceDiskIdentifier = SourceDiskGuid,
                DestinationDirectory = _backupDir,
                AllowBitLockerUnlocked = false,
            }));
        Assert.Contains("allow-bitlocker-unlocked", unlockedEx.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, blockedVss.CreateCount);

        BackupResult allowedResult = await unlockedEngine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = SourceDiskGuid,
            DestinationDirectory = _backupDir,
            AllowBitLockerUnlocked = true,
        });
        Assert.Equal(1, blockedVss.CompleteCount);
        Assert.Equal(2, allowedResult.Manifest.Partitions.Count);
    }

    private static void AssertNoTempFiles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        string[] tempFiles = Directory.GetFiles(directory, "*.tmp", SearchOption.AllDirectories);
        Assert.Empty(tempFiles);
    }

    private static DiskDescriptor CreateSourceDisk(
        long efiSizeBytes,
        long osSizeBytes,
        string driveLetter,
        bool isOsDisk = true,
        string serial = "SRC-001")
    {
        return new DiskDescriptor
        {
            Number = 0,
            DevicePath = @"\\.\PhysicalDrive0",
            Model = "Test Source NVMe",
            SerialNumber = serial,
            GptDiskId = SourceDiskGuid,
            SizeBytes = efiSizeBytes + osSizeBytes,
            SectorSizeBytes = 512,
            PartitionStyle = PartitionStyle.Gpt,
            IsOsDisk = isOsDisk,
            IsRemovable = false,
            Partitions =
            [
                new PartitionDescriptor
                {
                    Index = 1,
                    GptPartitionId = "10000000-0000-0000-0000-000000000001",
                    GptTypeId = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b",
                    Name = "EFI",
                    StartOffsetBytes = 0,
                    SizeBytes = efiSizeBytes,
                    FileSystem = "FAT32",
                    DriveLetters = [],
                },
                new PartitionDescriptor
                {
                    Index = 2,
                    GptPartitionId = "20000000-0000-0000-0000-000000000002",
                    GptTypeId = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                    Name = "Windows",
                    StartOffsetBytes = efiSizeBytes,
                    SizeBytes = osSizeBytes,
                    FileSystem = "NTFS",
                    DriveLetters = [driveLetter],
                },
            ],
        };
    }

    private static DiskDescriptor CreateTargetDisk(long sizeBytes) => new()
    {
        Number = 1,
        DevicePath = @"\\.\PhysicalDrive1",
        Model = "Test Target SSD",
        SerialNumber = "TGT-001",
        GptDiskId = TargetDiskGuid,
        SizeBytes = sizeBytes,
        SectorSizeBytes = 512,
        PartitionStyle = PartitionStyle.Gpt,
        IsOsDisk = false,
        IsRemovable = false,
    };

    private static byte[] CreatePatternBytes(int length, byte seed)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 31 + seed) & 0xFF);
        }

        return data;
    }

    private static byte[] CreateRandomBytes(int length, int seed)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private sealed class FakeDiskDiscovery(IReadOnlyList<DiskDescriptor> disks) : IDiskDiscovery
    {
        public IReadOnlyList<DiskDescriptor> ListDisks() => disks;
    }

    private sealed class FakeVssProvider(Action? onComplete = null) : IVssProvider
    {
        public int CreateCount { get; private set; }
        public int CreateSetCount { get; private set; }
        public int CompleteCount { get; private set; }
        public int AbortCount { get; private set; }
        public int DisposeCount { get; private set; }
        public List<string> DisposedVolumes { get; } = [];
        public VssBackupMode? LastBackupMode { get; private set; }

        public VssProbeResult Probe() => new(true, "Fake provider ready.", "FakeVss");

        public Task<IVssSnapshotHandle> CreateSnapshotAsync(
            string volumePath,
            VssBackupMode backupMode = VssBackupMode.Full,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CreateCount++;
            LastBackupMode = backupMode;
            string normalized = VssPathHelper.NormalizeVolumePath(volumePath);
            IVssSnapshotHandle handle = new FakeSnapshotHandle(this, normalized, onComplete);
            return Task.FromResult(handle);
        }

        public Task<IVssSnapshotSetHandle> CreateSnapshotSetAsync(
            IReadOnlyList<string> volumePaths,
            VssBackupMode backupMode = VssBackupMode.Full,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CreateSetCount++;
            LastBackupMode = backupMode;
            List<FakeMemberSnapshot> members = [];
            foreach (string volumePath in volumePaths)
            {
                CreateCount++;
                string normalized = VssPathHelper.NormalizeVolumePath(volumePath);
                members.Add(new FakeMemberSnapshot(normalized));
            }

            IVssSnapshotSetHandle setHandle = new FakeSnapshotSetHandle(this, members, onComplete);
            return Task.FromResult(setHandle);
        }

        private sealed class FakeMemberSnapshot(string volumePath) : IVssSnapshotHandle
        {
            public Guid SnapshotId { get; } = Guid.NewGuid();
            public string VolumePath { get; } = volumePath;
            public string SnapshotDevicePath { get; } = $@"\\?\GLOBALROOT\Device\FakeSnapshot{Guid.NewGuid():N}";
            public DateTimeOffset CreatedUtc { get; } = DateTimeOffset.UtcNow;

            public Task CompleteBackupAsync(CancellationToken cancellationToken = default) =>
                throw new InvalidOperationException("Complete the owning snapshot set instead.");

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class FakeSnapshotSetHandle(
            FakeVssProvider owner,
            List<FakeMemberSnapshot> members,
            Action? onComplete) : IVssSnapshotSetHandle
        {
            private int _completed;
            private int _disposed;

            public IReadOnlyList<IVssSnapshotHandle> Snapshots { get; } = members;

            public Task CompleteBackupAsync(CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Interlocked.Exchange(ref _completed, 1) == 0)
                {
                    owner.CompleteCount++;
                    onComplete?.Invoke();
                }

                return Task.CompletedTask;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    if (Volatile.Read(ref _completed) == 0)
                    {
                        owner.AbortCount++;
                    }

                    owner.DisposeCount++;
                    for (int i = members.Count - 1; i >= 0; i--)
                    {
                        owner.DisposedVolumes.Add(members[i].VolumePath);
                    }
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        private sealed class FakeSnapshotHandle(
            FakeVssProvider owner,
            string volumePath,
            Action? onComplete) : IVssSnapshotHandle
        {
            private int _completed;
            private int _disposed;

            public Guid SnapshotId { get; } = Guid.NewGuid();
            public string VolumePath { get; } = volumePath;
            public string SnapshotDevicePath { get; } = $@"\\?\GLOBALROOT\Device\FakeSnapshot{Guid.NewGuid():N}";
            public DateTimeOffset CreatedUtc { get; } = DateTimeOffset.UtcNow;

            public Task CompleteBackupAsync(CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Interlocked.Exchange(ref _completed, 1) == 0)
                {
                    owner.CompleteCount++;
                    onComplete?.Invoke();
                }

                return Task.CompletedTask;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    if (Volatile.Read(ref _completed) == 0)
                    {
                        owner.AbortCount++;
                    }

                    owner.DisposeCount++;
                    owner.DisposedVolumes.Add(VolumePath);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FakePartitionStreamOpener(
        Dictionary<int, byte[]>? snapshotData = null,
        Dictionary<int, byte[]>? rawData = null,
        int? failSnapshotPartitionIndex = null,
        Action<int>? onRawOpen = null,
        Action<int, long, long>? onRawRangeOpen = null,
        int? failRawRangePartitionIndex = null,
        IOException? snapshotFault = null,
        int? snapshotFaultAfterBytes = null,
        int? snapshotFaultPartitionIndex = null,
        Action<int, long>? onSnapshotBytesRead = null,
        Action<int>? onSnapshotOpen = null) : IPartitionStreamOpener
    {
        public int RestoreWriteOpenCount { get; private set; }

        public byte[] LastRestoredBytes { get; private set; } = [];

        public Stream OpenSnapshotRead(IVssSnapshotHandle snapshot, PartitionDescriptor partition, int sectorSizeBytes)
        {
            onSnapshotOpen?.Invoke(sectorSizeBytes);
            return OpenSnapshotRead(snapshot, partition);
        }

        public Stream OpenSnapshotRead(IVssSnapshotHandle snapshot, PartitionDescriptor partition)
        {
            if (failSnapshotPartitionIndex == partition.Index)
            {
                return new ThrowingReadStream();
            }

            byte[] data = snapshotData is not null && snapshotData.TryGetValue(partition.Index, out byte[]? found)
                ? found
                : [];

            if ((snapshotFault is not null && snapshotFaultPartitionIndex == partition.Index) ||
                onSnapshotBytesRead is not null)
            {
                return new ControlledReadStream(
                    data,
                    fault: snapshotFaultPartitionIndex == partition.Index ? snapshotFault : null,
                    faultAfterBytes: snapshotFaultAfterBytes,
                    onBytesRead: onSnapshotBytesRead is null
                        ? null
                        : total => onSnapshotBytesRead(partition.Index, total));
            }

            return new MemoryStream(data, writable: false);
        }

        public Stream OpenRawPartitionRead(DiskDescriptor disk, PartitionDescriptor partition)
        {
            onRawOpen?.Invoke(partition.Index);
            byte[] data = rawData is not null && rawData.TryGetValue(partition.Index, out byte[]? found)
                ? found
                : [];
            return new MemoryStream(data, writable: false);
        }

        public Stream OpenRawPartitionRangeRead(
            DiskDescriptor disk,
            PartitionDescriptor partition,
            long offsetWithinPartition,
            long length)
        {
            onRawRangeOpen?.Invoke(partition.Index, offsetWithinPartition, length);
            if (failRawRangePartitionIndex == partition.Index)
            {
                return new ThrowingReadStream();
            }

            byte[] data = rawData is not null && rawData.TryGetValue(partition.Index, out byte[]? found)
                ? found
                : [];
            return new MemoryStream(data, (int)offsetWithinPartition, (int)length, writable: false);
        }

        public Stream OpenRestorePartitionWrite(DiskDescriptor targetDisk, PartitionInfo partition)
        {
            RestoreWriteOpenCount++;
            return new CapturingWriteStream(bytes => LastRestoredBytes = bytes);
        }
    }

    private sealed class ControlledReadStream(
        byte[] data,
        IOException? fault = null,
        int? faultAfterBytes = null,
        Action<long>? onBytesRead = null) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (fault is not null && faultAfterBytes.HasValue && _position >= faultAfterBytes.Value)
            {
                throw fault;
            }

            int remaining = data.Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            int toCopy = Math.Min(count, remaining);
            if (faultAfterBytes.HasValue && _position + toCopy > faultAfterBytes.Value)
            {
                toCopy = Math.Max(1, faultAfterBytes.Value - _position);
            }

            Array.Copy(data, _position, buffer, offset, toCopy);
            _position += toCopy;
            onBytesRead?.Invoke(_position);
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            byte[] temp = new byte[buffer.Length];
            try
            {
                int read = Read(temp, 0, temp.Length);
                temp.AsMemory(0, read).CopyTo(buffer);
                return ValueTask.FromResult(read);
            }
            catch (Exception ex)
            {
                return ValueTask.FromException<int>(ex);
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CapturingWriteStream(Action<byte[]> onDispose) : Stream
    {
        private readonly MemoryStream _inner = new();
        private bool _disposed;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (!_disposed && disposing)
            {
                _disposed = true;
                onDispose(_inner.ToArray());
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class ThrowingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 4096;
        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new IOException("Simulated read failure mid-capture.");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("Simulated read failure mid-capture."));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class RecordingProgress : IProgress<ProgressReport>
    {
        public List<ProgressReport> Reports { get; } = [];
        public void Report(ProgressReport value) => Reports.Add(value);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
