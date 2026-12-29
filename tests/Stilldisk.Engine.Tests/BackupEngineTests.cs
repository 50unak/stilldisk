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
        Assert.Equal(0, vss.CompleteCount);
        Assert.Equal(2, vss.AbortCount);
        Assert.Equal(2, vss.DisposeCount);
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
        Action<int>? onRawOpen = null) : IPartitionStreamOpener
    {
        public int RestoreWriteOpenCount { get; private set; }

        public byte[] LastRestoredBytes { get; private set; } = [];

        public Stream OpenSnapshotRead(IVssSnapshotHandle snapshot, PartitionDescriptor partition)
        {
            if (failSnapshotPartitionIndex == partition.Index)
            {
                return new ThrowingReadStream();
            }

            byte[] data = snapshotData is not null && snapshotData.TryGetValue(partition.Index, out byte[]? found)
                ? found
                : [];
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

        public Stream OpenRestorePartitionWrite(DiskDescriptor targetDisk, PartitionInfo partition)
        {
            RestoreWriteOpenCount++;
            return new CapturingWriteStream(bytes => LastRestoredBytes = bytes);
        }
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
