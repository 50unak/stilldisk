using System.Text.Json;
using Stilldisk.Disk;
using Stilldisk.Engine;
using Stilldisk.Format;
using Stilldisk.Vss;

namespace Stilldisk.Engine.Tests;

public sealed class RetentionAndRunLogTests : IDisposable
{
    private const string DiskAGuid = "11111111-2222-3333-4444-555555555555";
    private const string DiskBGuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const int ChunkSize = 4096;

    private readonly string _root;

    public RetentionAndRunLogTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"stilldisk-retention-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task TimestampedLayoutHandlesSameSecondCollisionAndAutoParentReusesChunks()
    {
        byte[] osBytes = CreatePattern(ChunkSize * 2, seed: 5);
        DiskDescriptor diskA = CreateDisk(DiskAGuid, osBytes.Length);
        FixedTimeProvider clock = new(new DateTimeOffset(2026, 6, 1, 3, 0, 0, TimeSpan.Zero));
        string backupRoot = Path.Combine(_root, "backups");

        FakeVssProvider vss = new();
        BackupEngine engine = new(
            new FakeDiskDiscovery([diskA]),
            vss,
            new FakeOpener(osBytes),
            timeProvider: clock,
            volumePathResolver: new AlwaysOtherVolumeResolver(),
            freeSpaceProvider: new FakeFreeSpaceProvider(100 * 1024 * 1024));

        BackupResult first = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
            ParentBackupDirectory = BackupRequest.AutoParentToken,
        });

        Assert.Equal("2026-06-01T03-00-00Z", Path.GetFileName(first.BackupDirectory));
        Assert.Null(first.ResolvedParentBackupDirectory);
        Assert.Equal(0, first.ReusedChunkCount);
        Assert.Equal(2, first.NewChunkCount);

        // Second backup in the exact same UTC second must get a unique suffix and reuse all chunks via auto parent.
        BackupResult second = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
            ParentBackupDirectory = BackupRequest.AutoParentToken,
        });

        Assert.NotEqual(first.BackupDirectory, second.BackupDirectory);
        Assert.StartsWith("2026-06-01T03-00-00Z-", Path.GetFileName(second.BackupDirectory), StringComparison.Ordinal);
        Assert.Equal(first.BackupDirectory, second.ResolvedParentBackupDirectory);
        Assert.Equal(2, second.ReusedChunkCount);
        Assert.Equal(0, second.NewChunkCount);
        Assert.True((await BackupStore.VerifyAsync(second.BackupDirectory)).IsValid);
    }

    [Fact]
    public async Task AutoParentSkipsCorruptDifferentDiskAndDifferentChunkSizeBackups()
    {
        byte[] osBytes = CreatePattern(ChunkSize, seed: 9);
        DiskDescriptor diskA = CreateDisk(DiskAGuid, osBytes.Length);
        DiskDescriptor diskB = CreateDisk(DiskBGuid, osBytes.Length);
        string backupRoot = Path.Combine(_root, "backups");
        Directory.CreateDirectory(backupRoot);

        // Valid older backup of disk A with matching chunk size.
        FixedTimeProvider clock = new(new DateTimeOffset(2026, 6, 1, 1, 0, 0, TimeSpan.Zero));
        BackupEngine engineA = new(
            new FakeDiskDiscovery([diskA]),
            new FakeVssProvider(),
            new FakeOpener(osBytes),
            timeProvider: clock,
            volumePathResolver: new AlwaysOtherVolumeResolver(),
            freeSpaceProvider: new FakeFreeSpaceProvider(100 * 1024 * 1024));
        BackupResult goodParent = await engineA.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
        });

        // Newer backup of disk B (must be skipped).
        clock.UtcNow = new DateTimeOffset(2026, 6, 1, 2, 0, 0, TimeSpan.Zero);
        BackupEngine engineB = new(
            new FakeDiskDiscovery([diskB]),
            new FakeVssProvider(),
            new FakeOpener(osBytes),
            timeProvider: clock,
            volumePathResolver: new AlwaysOtherVolumeResolver(),
            freeSpaceProvider: new FakeFreeSpaceProvider(100 * 1024 * 1024));
        await engineB.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskBGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
        });

        // Newer backup of disk A with different chunk size (must be skipped).
        clock.UtcNow = new DateTimeOffset(2026, 6, 1, 3, 0, 0, TimeSpan.Zero);
        await engineA.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize * 2,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
        });

        // Newer corrupt timestamped backup directory (must be skipped with warning).
        string corruptDir = Path.Combine(backupRoot, "2026-06-01T04-00-00Z");
        Directory.CreateDirectory(corruptDir);
        await File.WriteAllTextAsync(Path.Combine(corruptDir, BackupStore.ManifestFileName), "{not-json");

        clock.UtcNow = new DateTimeOffset(2026, 6, 1, 5, 0, 0, TimeSpan.Zero);
        BackupResult child = await engineA.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
            ParentBackupDirectory = BackupRequest.AutoParentToken,
        });

        Assert.Equal(goodParent.BackupDirectory, child.ResolvedParentBackupDirectory);
        Assert.Contains(child.Warnings, static w => w.Contains("2026-06-01T04-00-00Z", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RetentionPrunesOnlyOlderSameDiskBackupsAndNeverTouchesUnrelatedOrNewBackup()
    {
        byte[] osBytes = CreatePattern(ChunkSize, seed: 12);
        DiskDescriptor diskA = CreateDisk(DiskAGuid, osBytes.Length);
        DiskDescriptor diskB = CreateDisk(DiskBGuid, osBytes.Length);
        string backupRoot = Path.Combine(_root, "backups");
        Directory.CreateDirectory(backupRoot);

        string unrelatedFolder = Path.Combine(backupRoot, "family-photos");
        Directory.CreateDirectory(unrelatedFolder);
        await File.WriteAllTextAsync(Path.Combine(unrelatedFolder, "keep.txt"), "do-not-delete");

        FixedTimeProvider clock = new(new DateTimeOffset(2026, 6, 1, 1, 0, 0, TimeSpan.Zero));
        BackupEngine engineA = new(
            new FakeDiskDiscovery([diskA]),
            new FakeVssProvider(),
            new FakeOpener(osBytes),
            timeProvider: clock,
            volumePathResolver: new AlwaysOtherVolumeResolver(),
            freeSpaceProvider: new FakeFreeSpaceProvider(100 * 1024 * 1024));
        BackupEngine engineB = new(
            new FakeDiskDiscovery([diskB]),
            new FakeVssProvider(),
            new FakeOpener(osBytes),
            timeProvider: clock,
            volumePathResolver: new AlwaysOtherVolumeResolver(),
            freeSpaceProvider: new FakeFreeSpaceProvider(100 * 1024 * 1024));

        BackupResult a1 = await engineA.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
        });

        clock.UtcNow = new DateTimeOffset(2026, 6, 1, 2, 0, 0, TimeSpan.Zero);
        BackupResult b1 = await engineB.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskBGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
        });

        clock.UtcNow = new DateTimeOffset(2026, 6, 1, 3, 0, 0, TimeSpan.Zero);
        BackupResult a2 = await engineA.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
        });

        // Simulate backward clock jump on the newly created backup; it MUST still survive pruning!
        clock.UtcNow = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        BackupResult a3 = await engineA.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
            KeepCount = 2,
        });

        Assert.Single(a3.PrunedBackupDirectories);
        Assert.Equal(a1.BackupDirectory, a3.PrunedBackupDirectories[0]);
        Assert.False(Directory.Exists(a1.BackupDirectory));
        Assert.True(Directory.Exists(a2.BackupDirectory));
        Assert.True(Directory.Exists(a3.BackupDirectory));
        Assert.True(Directory.Exists(b1.BackupDirectory));
        Assert.True(Directory.Exists(unrelatedFolder));
    }

    [Fact]
    public async Task FailedBackupNeverPrunesExistingBackups()
    {
        byte[] osBytes = CreatePattern(ChunkSize, seed: 15);
        DiskDescriptor diskA = CreateDisk(DiskAGuid, osBytes.Length);
        string backupRoot = Path.Combine(_root, "backups");
        FixedTimeProvider clock = new(new DateTimeOffset(2026, 6, 1, 1, 0, 0, TimeSpan.Zero));

        BackupEngine okEngine = new(
            new FakeDiskDiscovery([diskA]),
            new FakeVssProvider(),
            new FakeOpener(osBytes),
            timeProvider: clock,
            volumePathResolver: new AlwaysOtherVolumeResolver(),
            freeSpaceProvider: new FakeFreeSpaceProvider(100 * 1024 * 1024));
        BackupResult first = await okEngine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
        });

        clock.UtcNow = new DateTimeOffset(2026, 6, 1, 2, 0, 0, TimeSpan.Zero);
        BackupEngine failingEngine = new(
            new FakeDiskDiscovery([diskA]),
            new FakeVssProvider(),
            new FakeOpener(osBytes, throwOnRead: new IOException("simulated read failure")),
            timeProvider: clock,
            volumePathResolver: new AlwaysOtherVolumeResolver(),
            freeSpaceProvider: new FakeFreeSpaceProvider(100 * 1024 * 1024));

        await Assert.ThrowsAsync<IOException>(() => failingEngine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
            KeepCount = 1,
        }));

        Assert.True(Directory.Exists(first.BackupDirectory));
        Assert.True((await BackupStore.VerifyAsync(first.BackupDirectory)).IsValid);
        Assert.Single(Directory.GetDirectories(backupRoot));
    }

    [Fact]
    public async Task RetentionClearsReadOnlyFilesInsideOldBackupBeforeDeleting()
    {
        byte[] osBytes = CreatePattern(ChunkSize, seed: 22);
        DiskDescriptor diskA = CreateDisk(DiskAGuid, osBytes.Length);
        string backupRoot = Path.Combine(_root, "backups-ro");
        FixedTimeProvider clock = new(new DateTimeOffset(2026, 6, 1, 1, 0, 0, TimeSpan.Zero));
        BackupEngine engine = new(
            new FakeDiskDiscovery([diskA]),
            new FakeVssProvider(),
            new FakeOpener(osBytes),
            timeProvider: clock,
            volumePathResolver: new AlwaysOtherVolumeResolver(),
            freeSpaceProvider: new FakeFreeSpaceProvider(100 * 1024 * 1024));

        BackupResult first = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
        });

        string readOnlyFile = Path.Combine(first.BackupDirectory, BackupStore.ManifestFileName);
        File.SetAttributes(readOnlyFile, File.GetAttributes(readOnlyFile) | FileAttributes.ReadOnly);
        string readOnlyChunkDir = Path.Combine(first.BackupDirectory, BackupStore.ChunksDirectoryName);
        string firstChunkFile = Directory.EnumerateFiles(readOnlyChunkDir, "*.zst", SearchOption.AllDirectories).First();
        File.SetAttributes(firstChunkFile, File.GetAttributes(firstChunkFile) | FileAttributes.ReadOnly);
        File.SetAttributes(readOnlyChunkDir, File.GetAttributes(readOnlyChunkDir) | FileAttributes.ReadOnly);

        clock.UtcNow = new DateTimeOffset(2026, 6, 1, 2, 0, 0, TimeSpan.Zero);
        BackupResult second = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
            KeepCount = 1,
        });

        Assert.Single(second.PrunedBackupDirectories);
        Assert.False(Directory.Exists(first.BackupDirectory));
        Assert.True(Directory.Exists(second.BackupDirectory));
    }

    [Fact]
    public async Task TimestampedRetentionUsesSequenceWhenClockJumpsBackward()
    {
        byte[] osBytes = CreatePattern(ChunkSize, seed: 31);
        DiskDescriptor diskA = CreateDisk(DiskAGuid, osBytes.Length);
        string backupRoot = Path.Combine(_root, "backups-clock-jump");
        FixedTimeProvider clock = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        BackupEngine engine = new(
            new FakeDiskDiscovery([diskA]),
            new FakeVssProvider(),
            new FakeOpener(osBytes),
            timeProvider: clock,
            volumePathResolver: new AlwaysOtherVolumeResolver(),
            freeSpaceProvider: new FakeFreeSpaceProvider(100 * 1024 * 1024));

        BackupResult first = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
            ParentBackupDirectory = BackupRequest.AutoParentToken,
            KeepCount = 2,
        });
        Assert.Equal(1L, first.Manifest.Sequence);

        // Simulate backward NTP clock jump.
        clock.UtcNow = new DateTimeOffset(2026, 6, 1, 11, 0, 0, TimeSpan.Zero);
        BackupResult second = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
            ParentBackupDirectory = BackupRequest.AutoParentToken,
            KeepCount = 2,
        });
        Assert.Equal(2L, second.Manifest.Sequence);
        Assert.Equal(first.BackupDirectory, second.ResolvedParentBackupDirectory);

        clock.UtcNow = new DateTimeOffset(2026, 6, 1, 11, 30, 0, TimeSpan.Zero);
        BackupResult third = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
            ParentBackupDirectory = BackupRequest.AutoParentToken,
            KeepCount = 2,
        });
        Assert.Equal(3L, third.Manifest.Sequence);
        Assert.Equal(second.BackupDirectory, third.ResolvedParentBackupDirectory);
        Assert.Single(third.PrunedBackupDirectories);
        Assert.False(Directory.Exists(first.BackupDirectory));
        Assert.True(Directory.Exists(second.BackupDirectory));
        Assert.True(Directory.Exists(third.BackupDirectory));
    }

    [Fact]
    public async Task PruneOldBackupsSkipsLockedOldBackupWithWarning()
    {
        byte[] osBytes = CreatePattern(ChunkSize, seed: 32);
        DiskDescriptor diskA = CreateDisk(DiskAGuid, osBytes.Length);
        string backupRoot = Path.Combine(_root, "backups-locked-prune");
        FixedTimeProvider clock = new(new DateTimeOffset(2026, 6, 1, 1, 0, 0, TimeSpan.Zero));
        BackupEngine engine = new(
            new FakeDiskDiscovery([diskA]),
            new FakeVssProvider(),
            new FakeOpener(osBytes),
            timeProvider: clock,
            volumePathResolver: new AlwaysOtherVolumeResolver(),
            freeSpaceProvider: new FakeFreeSpaceProvider(100 * 1024 * 1024));

        BackupResult first = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
        });

        using IDisposable held = BackupStore.AcquireDirectoryLock(first.BackupDirectory);
        clock.UtcNow = new DateTimeOffset(2026, 6, 1, 2, 0, 0, TimeSpan.Zero);
        BackupResult second = await engine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = backupRoot,
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            DestinationLayout = DestinationLayout.Timestamped,
            KeepCount = 1,
        });

        Assert.Empty(second.PrunedBackupDirectories);
        Assert.True(Directory.Exists(first.BackupDirectory));
        Assert.Contains(second.Warnings, w => w.Contains("currently locked", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FreeSpacePreflightRejectsLowSpaceBeforeSnapshotAndAllowsUnknown()
    {
        byte[] osBytes = CreatePattern(ChunkSize, seed: 18);
        DiskDescriptor diskA = CreateDisk(DiskAGuid, osBytes.Length);
        FakeVssProvider lowVss = new();
        BackupEngine lowEngine = new(
            new FakeDiskDiscovery([diskA]),
            lowVss,
            new FakeOpener(osBytes),
            volumePathResolver: new AlwaysOtherVolumeResolver(),
            freeSpaceProvider: new FakeFreeSpaceProvider(1024));

        IOException ex = await Assert.ThrowsAsync<IOException>(() => lowEngine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = Path.Combine(_root, "low-dest"),
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            MinFreeSpaceBytes = 1024 * 1024,
        }));
        Assert.Contains("Insufficient free space", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, lowVss.CreateCount);

        FakeVssProvider unknownVss = new();
        BackupEngine unknownEngine = new(
            new FakeDiskDiscovery([diskA]),
            unknownVss,
            new FakeOpener(osBytes),
            volumePathResolver: new AlwaysOtherVolumeResolver(),
            freeSpaceProvider: new FakeFreeSpaceProvider(null));
        await unknownEngine.BackupAsync(new BackupRequest
        {
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = Path.Combine(_root, "unc-like-dest"),
            ChunkSizeBytes = ChunkSize,
            IncludeRawPartitions = false,
            MinFreeSpaceBytes = 1024 * 1024,
        });
        Assert.Equal(1, unknownVss.CreateCount);
    }

    [Fact]
    public async Task BackupRunLogAppendsValidJsonLines()
    {
        string logPath = Path.Combine(_root, "logs", "history.jsonl");
        await BackupRunLog.AppendAsync(logPath, new BackupRunLogEntry
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            ExitCode = 0,
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = @"D:\Backups",
            BackupId = "b-1",
            ChunkCount = 4,
            ElapsedMs = 123,
        });
        await BackupRunLog.AppendAsync(logPath, new BackupRunLogEntry
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            ExitCode = 1,
            SourceDiskIdentifier = DiskAGuid,
            DestinationDirectory = @"D:\Backups",
            Error = "disk full",
            ElapsedMs = 45,
        });

        string[] lines = await File.ReadAllLinesAsync(logPath);
        Assert.Equal(2, lines.Length);
        using JsonDocument first = JsonDocument.Parse(lines[0]);
        using JsonDocument second = JsonDocument.Parse(lines[1]);
        Assert.Equal(0, first.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Equal("b-1", first.RootElement.GetProperty("backupId").GetString());
        Assert.Equal(1, second.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Equal("disk full", second.RootElement.GetProperty("error").GetString());
    }

    private static byte[] CreatePattern(int length, int seed)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static DiskDescriptor CreateDisk(string gptDiskId, long partSizeBytes) => new()
    {
        Number = 1,
        DevicePath = @"\\.\PhysicalDrive1",
        Model = "TestDisk",
        SerialNumber = $"SER-{gptDiskId[..8]}",
        GptDiskId = gptDiskId,
        SizeBytes = partSizeBytes * 2,
        SectorSizeBytes = 512,
        PartitionStyle = PartitionStyle.Gpt,
        IsOsDisk = false,
        IsRemovable = false,
        Partitions =
        [
            new PartitionDescriptor
            {
                Index = 1,
                GptPartitionId = Guid.NewGuid().ToString("D"),
                GptTypeId = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                Name = "Data",
                StartOffsetBytes = 0,
                SizeBytes = partSizeBytes,
                FileSystem = "NTFS",
                DriveLetters = [@"Q:\"],
            },
        ],
    };

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class FakeFreeSpaceProvider(long? availableBytes) : IFreeSpaceProvider
    {
        public long? TryGetAvailableFreeSpaceBytes(string directoryPath) => availableBytes;
    }

    private sealed class AlwaysOtherVolumeResolver : IVolumePathResolver
    {
        public string ResolveVolumeGuidPath(string path) => $@"\\?\Volume{{{Guid.NewGuid():D}}}\";
    }

    private sealed class FakeDiskDiscovery(IReadOnlyList<DiskDescriptor> disks) : IDiskDiscovery
    {
        public IReadOnlyList<DiskDescriptor> ListDisks() => disks;
    }

    private sealed class FakeVssProvider : IVssProvider
    {
        public int CreateCount { get; private set; }

        public VssProbeResult Probe() => new(true, "fake", "Fake");

        public Task<IVssSnapshotHandle> CreateSnapshotAsync(string volumePath, VssBackupMode backupMode = VssBackupMode.Full, CancellationToken cancellationToken = default)
        {
            CreateCount++;
            return Task.FromResult<IVssSnapshotHandle>(new FakeSnapshot(volumePath));
        }
    }

    private sealed class FakeSnapshot(string volumePath) : IVssSnapshotHandle
    {
        public Guid SnapshotId { get; } = Guid.NewGuid();

        public string VolumePath => volumePath;

        public string SnapshotDevicePath => @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy1";

        public DateTimeOffset CreatedUtc => DateTimeOffset.UtcNow;

        public Task CompleteBackupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeOpener(byte[] data, Exception? throwOnRead = null) : IPartitionStreamOpener
    {
        public Stream OpenSnapshotRead(IVssSnapshotHandle snapshot, PartitionDescriptor partition) =>
            throwOnRead is null ? new MemoryStream(data, writable: false) : new ThrowingStream(throwOnRead);

        public Stream OpenRawPartitionRead(DiskDescriptor disk, PartitionDescriptor partition) =>
            throw new NotSupportedException();

        public Stream OpenRawPartitionRangeRead(DiskDescriptor disk, PartitionDescriptor partition, long offsetWithinPartition, long length) =>
            throw new NotSupportedException();

        public Stream OpenRestorePartitionWrite(DiskDescriptor targetDisk, PartitionInfo partition) =>
            throw new NotSupportedException();
    }

    private sealed class ThrowingStream(Exception ex) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => 0;

        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw ex;

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
