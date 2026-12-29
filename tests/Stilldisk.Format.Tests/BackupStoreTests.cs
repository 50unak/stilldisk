using System.Security.Cryptography;
using System.Text.Json;
using ZstdSharp;

namespace Stilldisk.Format.Tests;

public sealed class BackupStoreTests : IDisposable
{
    private const int TestChunkSize = 4096;
    private static readonly JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
    private readonly string _tempDir;

    public BackupStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"stilldisk-format-tests-{Guid.NewGuid():N}");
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
    public async Task RoundTripMultiChunkRestoresExactBytes()
    {
        byte[] payload = CreateDeterministicBytes((TestChunkSize * 3) + 517);
        PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: payload.Length);

        await using MemoryStream source = new(payload);
        PartitionInfo written = await BackupStore.WritePartitionAsync(_tempDir, template, source, TestChunkSize);
        BackupManifest manifest = CreateManifest([written], diskSizeBytes: payload.Length);
        await BackupStore.WriteManifestAsync(_tempDir, manifest);

        VerificationResult verification = await BackupStore.VerifyAsync(_tempDir);
        Assert.True(verification.IsValid, string.Join("; ", verification.Errors));
        Assert.Equal(4, verification.VerifiedChunks);
        Assert.Equal(payload.Length, verification.TotalRawBytes);

        BackupManifest loaded = await BackupStore.ReadManifestAsync(_tempDir);
        await using MemoryStream restored = new();
        await BackupStore.RestorePartitionToStreamAsync(_tempDir, loaded.Partitions[0], restored, loaded.ChunkSizeBytes);

        Assert.Equal(payload, restored.ToArray());
    }

    [Fact]
    public async Task DeduplicationReusesValidIdenticalAndZeroChunks()
    {
        byte[] zeroChunk = new byte[TestChunkSize];
        byte[] repeatedChunk = CreateDeterministicBytes(TestChunkSize, seed: 42);
        byte[] payload = [.. zeroChunk, .. zeroChunk, .. repeatedChunk, .. repeatedChunk];

        PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: payload.Length);
        await using MemoryStream source = new(payload);
        PartitionInfo written = await BackupStore.WritePartitionAsync(_tempDir, template, source, TestChunkSize);

        Assert.Equal(4, written.Chunks.Count);
        Assert.Equal(written.Chunks[0].Hash, written.Chunks[1].Hash);
        Assert.Equal(written.Chunks[2].Hash, written.Chunks[3].Hash);

        string[] chunkFiles = Directory.GetFiles(
            Path.Combine(_tempDir, BackupStore.ChunksDirectoryName),
            "*.zst",
            SearchOption.AllDirectories);
        Assert.Equal(2, chunkFiles.Length);

        string zeroChunkPath = BackupStore.GetChunkPath(_tempDir, written.Chunks[0].Hash);
        DateTime originalWriteUtc = File.GetLastWriteTimeUtc(zeroChunkPath);

        await using MemoryStream secondSource = new(payload);
        PartitionInfo rewritten = await BackupStore.WritePartitionAsync(_tempDir, template, secondSource, TestChunkSize);
        Assert.Equal(originalWriteUtc, File.GetLastWriteTimeUtc(zeroChunkPath));
        Assert.Equal(written.Chunks[0].CompressedLength, rewritten.Chunks[0].CompressedLength);

        BackupManifest manifest = CreateManifest([written], diskSizeBytes: payload.Length);
        await BackupStore.WriteManifestAsync(_tempDir, manifest);
        VerificationResult verification = await BackupStore.VerifyAsync(_tempDir);
        Assert.True(verification.IsValid, string.Join("; ", verification.Errors));
        Assert.Equal(4, verification.VerifiedChunks);
        Assert.Equal(payload.Length, verification.TotalRawBytes);
    }

    [Fact]
    public async Task WritePartitionRejectsCorruptExistingChunkDuringDedup()
    {
        byte[] payload = CreateDeterministicBytes(TestChunkSize, seed: 7);
        PartitionInfo written = await WriteSinglePartitionBackupAsync(payload);
        string chunkPath = BackupStore.GetChunkPath(_tempDir, written.Chunks[0].Hash);

        byte[] compressed = await File.ReadAllBytesAsync(chunkPath);
        await File.WriteAllBytesAsync(chunkPath, compressed[..^2]);

        PartitionInfo template = CreatePartitionTemplate(index: 2, sizeBytes: payload.Length);
        await using MemoryStream source = new(payload);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => BackupStore.WritePartitionAsync(_tempDir, template, source, TestChunkSize));
    }

    [Fact]
    public async Task WritePartitionRejectsDirectoryAtChunkPath()
    {
        byte[] payload = CreateDeterministicBytes(128, seed: 9);
        string hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        string chunkPath = BackupStore.GetChunkPath(_tempDir, hash);
        Directory.CreateDirectory(chunkPath);

        PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: payload.Length);
        await using MemoryStream source = new(payload);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => BackupStore.WritePartitionAsync(_tempDir, template, source, TestChunkSize));
    }

    [Fact]
    public async Task WritePartitionHandlesShortReadingStream()
    {
        byte[] payload = CreateDeterministicBytes((TestChunkSize * 2) + 333, seed: 11);
        PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: payload.Length);

        await using ShortReadStream source = new(payload, maxBytesPerRead: 17);
        PartitionInfo written = await BackupStore.WritePartitionAsync(_tempDir, template, source, TestChunkSize);
        Assert.Equal(3, written.Chunks.Count);
        Assert.Equal(payload.Length, written.ContentLengthBytes);

        await using MemoryStream restored = new();
        await BackupStore.RestorePartitionToStreamAsync(_tempDir, written, restored, TestChunkSize);
        Assert.Equal(payload, restored.ToArray());
    }

    [Fact]
    public async Task WritePartitionRejectsStreamExceedingDeclaredPartitionSize()
    {
        byte[] payload = CreateDeterministicBytes(TestChunkSize + 1, seed: 13);
        PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: TestChunkSize);

        await using MemoryStream source = new(payload);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => BackupStore.WritePartitionAsync(_tempDir, template, source, TestChunkSize));
    }

    [Fact]
    public async Task VerifyAndRestoreDetectCorruptChunkBytes()
    {
        byte[] payload = CreateDeterministicBytes((TestChunkSize * 2) + 123);
        PartitionInfo written = await WriteSinglePartitionBackupAsync(payload);

        string chunkPath = BackupStore.GetChunkPath(_tempDir, written.Chunks[0].Hash);
        byte[] compressed = await File.ReadAllBytesAsync(chunkPath);
        compressed[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(chunkPath, compressed);

        VerificationResult verification = await BackupStore.VerifyAsync(_tempDir);
        Assert.False(verification.IsValid);
        Assert.NotEmpty(verification.Errors);

        await using MemoryStream restored = new();
        await Assert.ThrowsAsync<InvalidDataException>(
            () => BackupStore.RestorePartitionToStreamAsync(_tempDir, written, restored, TestChunkSize));
    }

    [Fact]
    public async Task VerifyAndRestoreDetectTruncatedPaddedAndTrailingGarbageChunks()
    {
        byte[] payload = CreateDeterministicBytes(TestChunkSize, seed: 21);
        PartitionInfo written = await WriteSinglePartitionBackupAsync(payload);
        string chunkPath = BackupStore.GetChunkPath(_tempDir, written.Chunks[0].Hash);
        byte[] originalCompressed = await File.ReadAllBytesAsync(chunkPath);

        // Truncated file.
        await File.WriteAllBytesAsync(chunkPath, originalCompressed[..^1]);
        Assert.False((await BackupStore.VerifyAsync(_tempDir)).IsValid);
        await using (MemoryStream restored = new())
        {
            await Assert.ThrowsAsync<InvalidDataException>(
                () => BackupStore.RestorePartitionToStreamAsync(_tempDir, written, restored, TestChunkSize));
        }

        // Padded file with trailing garbage bytes (manifest length mismatch).
        byte[] padded = [.. originalCompressed, 0xDE, 0xAD, 0xBE, 0xEF];
        await File.WriteAllBytesAsync(chunkPath, padded);
        Assert.False((await BackupStore.VerifyAsync(_tempDir)).IsValid);
        await using (MemoryStream restored = new())
        {
            await Assert.ThrowsAsync<InvalidDataException>(
                () => BackupStore.RestorePartitionToStreamAsync(_tempDir, written, restored, TestChunkSize));
        }

        // Trailing garbage bytes even when manifest CompressedLength matches padded file length.
        PartitionInfo bumped = written with
        {
            Chunks = [written.Chunks[0] with { CompressedLength = padded.Length }],
        };
        BackupManifest bumpedManifest = CreateManifest([bumped], diskSizeBytes: payload.Length);
        await File.WriteAllBytesAsync(
            Path.Combine(_tempDir, BackupStore.ManifestFileName),
            JsonSerializer.SerializeToUtf8Bytes(bumpedManifest, CamelCaseJson));

        VerificationResult trailingResult = await BackupStore.VerifyAsync(_tempDir);
        Assert.False(trailingResult.IsValid);
        await using (MemoryStream restored = new())
        {
            await Assert.ThrowsAsync<InvalidDataException>(
                () => BackupStore.RestorePartitionToStreamAsync(_tempDir, bumped, restored, TestChunkSize));
        }
    }

    [Fact]
    public async Task VerifyAndRestoreDetectValidZstdFrameWithWrongLengthAndWrongHash()
    {
        byte[] original = CreateDeterministicBytes(256, seed: 31);
        byte[] wrongLengthPayload = CreateDeterministicBytes(128, seed: 31);
        byte[] wrongContentPayload = CreateDeterministicBytes(256, seed: 32);

        PartitionInfo written = await WriteSinglePartitionBackupAsync(original);
        string chunkPath = BackupStore.GetChunkPath(_tempDir, written.Chunks[0].Hash);
        using var compressor = new Compressor();

        // Valid zstd frame decompressing to wrong length.
        byte[] wrongLengthCompressed = compressor.Wrap(wrongLengthPayload).ToArray();
        await File.WriteAllBytesAsync(chunkPath, wrongLengthCompressed);
        PartitionInfo wrongLengthPartition = written with
        {
            Chunks = [written.Chunks[0] with { CompressedLength = wrongLengthCompressed.Length }],
        };
        await WriteRawManifestAsync(CreateManifest([wrongLengthPartition], diskSizeBytes: original.Length));
        Assert.False((await BackupStore.VerifyAsync(_tempDir)).IsValid);
        await using (MemoryStream restored = new())
        {
            await Assert.ThrowsAsync<InvalidDataException>(
                () => BackupStore.RestorePartitionToStreamAsync(_tempDir, wrongLengthPartition, restored, TestChunkSize));
        }

        // Valid zstd frame decompressing to expected length but wrong SHA-256.
        byte[] wrongContentCompressed = compressor.Wrap(wrongContentPayload).ToArray();
        await File.WriteAllBytesAsync(chunkPath, wrongContentCompressed);
        PartitionInfo wrongContentPartition = written with
        {
            Chunks = [written.Chunks[0] with { CompressedLength = wrongContentCompressed.Length }],
        };
        await WriteRawManifestAsync(CreateManifest([wrongContentPartition], diskSizeBytes: original.Length));
        VerificationResult verification = await BackupStore.VerifyAsync(_tempDir);
        Assert.False(verification.IsValid);
        Assert.Contains(verification.Errors, e => e.Contains("SHA-256", StringComparison.OrdinalIgnoreCase));
        await using (MemoryStream restored = new())
        {
            await Assert.ThrowsAsync<InvalidDataException>(
                () => BackupStore.RestorePartitionToStreamAsync(_tempDir, wrongContentPartition, restored, TestChunkSize));
        }
    }

    [Fact]
    public async Task VerifyAndRestoreDetectMissingChunk()
    {
        byte[] payload = CreateDeterministicBytes(TestChunkSize + 10);
        PartitionInfo written = await WriteSinglePartitionBackupAsync(payload);

        string chunkPath = BackupStore.GetChunkPath(_tempDir, written.Chunks[1].Hash);
        File.Delete(chunkPath);

        VerificationResult verification = await BackupStore.VerifyAsync(_tempDir);
        Assert.False(verification.IsValid);
        Assert.Contains(verification.Errors, e => e.Contains("missing", StringComparison.OrdinalIgnoreCase));

        await using MemoryStream restored = new();
        await Assert.ThrowsAsync<FileNotFoundException>(
            () => BackupStore.RestorePartitionToStreamAsync(_tempDir, written, restored, TestChunkSize));
    }

    [Fact]
    public async Task RawLengthExceedingChunkSizeIsRejectedWithoutAllocation()
    {
        string validHash = Convert.ToHexStringLower(SHA256.HashData([1, 2, 3]));
        PartitionInfo partition = CreatePartitionTemplate(index: 0, sizeBytes: int.MaxValue) with
        {
            ContentLengthBytes = int.MaxValue,
            Chunks =
            [
                new ChunkRef
                {
                    Hash = validHash,
                    RawLength = int.MaxValue,
                    CompressedLength = 100,
                },
            ],
        };

        BackupManifest manifest = CreateManifest([partition], diskSizeBytes: int.MaxValue);
        await WriteRawManifestAsync(manifest);

        VerificationResult verification = await BackupStore.VerifyAsync(_tempDir);
        Assert.False(verification.IsValid);
        Assert.Contains(verification.Errors, e => e.Contains("RawLength", StringComparison.OrdinalIgnoreCase));

        await using MemoryStream restored = new();
        await Assert.ThrowsAsync<InvalidDataException>(
            () => BackupStore.RestorePartitionToStreamAsync(_tempDir, partition, restored, TestChunkSize));
    }

    [Fact]
    public async Task ZeroRawLengthAndZeroCompressedLengthAreRejected()
    {
        string validHash = Convert.ToHexStringLower(SHA256.HashData([1, 2, 3]));
        PartitionInfo zeroChunk = CreatePartitionTemplate(index: 0, sizeBytes: 4096) with
        {
            ContentLengthBytes = 0,
            Chunks =
            [
                new ChunkRef
                {
                    Hash = validHash,
                    RawLength = 0,
                    CompressedLength = 0,
                },
            ],
        };

        BackupManifest manifest = CreateManifest([zeroChunk], diskSizeBytes: 4096);
        IReadOnlyList<string> errors = FormatValidator.ValidateManifest(manifest);
        Assert.Contains(errors, e => e.Contains("RawLength", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("CompressedLength", StringComparison.OrdinalIgnoreCase));

        await WriteRawManifestAsync(manifest);
        Assert.False((await BackupStore.VerifyAsync(_tempDir)).IsValid);

        await using MemoryStream restored = new();
        await Assert.ThrowsAsync<InvalidDataException>(
            () => BackupStore.RestorePartitionToStreamAsync(_tempDir, zeroChunk, restored, TestChunkSize));
    }

    [Fact]
    public async Task RestoreRejectsContentLengthMismatchBeforeWritingAnyBytes()
    {
        byte[] payload = CreateDeterministicBytes(TestChunkSize, seed: 55);
        PartitionInfo written = await WriteSinglePartitionBackupAsync(payload);
        PartitionInfo mismatched = written with { ContentLengthBytes = payload.Length + 1 };

        await using MemoryStream destination = new();
        await Assert.ThrowsAsync<InvalidDataException>(
            () => BackupStore.RestorePartitionToStreamAsync(_tempDir, mismatched, destination, TestChunkSize));
        Assert.Equal(0, destination.Length);
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("..\\..\\windows\\system32\\config")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("0123456789abcdef")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\n")]
    [InlineData("")]
    public void InvalidOrPathTraversalHashIsRejected(string badHash)
    {
        Assert.False(FormatValidator.IsValidHash(badHash));
        Assert.Throws<InvalidDataException>(() => BackupStore.GetChunkPath(_tempDir, badHash));

        PartitionInfo partition = new()
        {
            Index = 0,
            GptPartitionId = "00000000-0000-0000-0000-000000000001",
            GptTypeId = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
            Name = "Data",
            StartOffsetBytes = 0,
            SizeBytes = 4096,
            FileSystem = "NTFS",
            ContentLengthBytes = 100,
            Chunks =
            [
                new ChunkRef
                {
                    Hash = badHash,
                    RawLength = 100,
                    CompressedLength = 50,
                },
            ],
        };

        BackupManifest manifest = CreateManifest([partition], diskSizeBytes: 4096);
        IReadOnlyList<string> errors = FormatValidator.ValidateManifest(manifest);
        Assert.NotEmpty(errors);
        Assert.Throws<InvalidDataException>(() => FormatValidator.ValidateAndThrow(manifest));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(-1)]
    public async Task UnsupportedSchemaVersionIsRejected(int schemaVersion)
    {
        BackupManifest manifest = CreateManifest([], diskSizeBytes: 8192) with
        {
            SchemaVersion = schemaVersion,
        };

        IReadOnlyList<string> errors = FormatValidator.ValidateManifest(manifest);
        Assert.Contains(errors, e => e.Contains("schema version", StringComparison.OrdinalIgnoreCase));

        await Assert.ThrowsAsync<InvalidDataException>(() => BackupStore.WriteManifestAsync(_tempDir, manifest));

        await WriteRawManifestAsync(manifest);
        await Assert.ThrowsAsync<InvalidDataException>(() => BackupStore.ReadManifestAsync(_tempDir));
        VerificationResult verification = await BackupStore.VerifyAsync(_tempDir);
        Assert.False(verification.IsValid);
    }

    [Fact]
    public async Task MalformedJsonAndNullFieldsAreRejected()
    {
        string manifestPath = Path.Combine(_tempDir, BackupStore.ManifestFileName);

        await File.WriteAllTextAsync(manifestPath, "{ not valid json");
        await Assert.ThrowsAsync<JsonException>(() => BackupStore.ReadManifestAsync(_tempDir));
        Assert.False((await BackupStore.VerifyAsync(_tempDir)).IsValid);

        const string jsonWithNullString = """
        {
          "schemaVersion": 1,
          "backupId": "backup-001",
          "createdUtc": "2026-12-29T12:00:00Z",
          "disk": {
            "sizeBytes": 4096,
            "sectorSizeBytes": 512,
            "gptDiskId": null,
            "model": "Test"
          },
          "partitions": [],
          "chunkSizeBytes": 4096
        }
        """;
        await File.WriteAllTextAsync(manifestPath, jsonWithNullString);
        await Assert.ThrowsAsync<JsonException>(() => BackupStore.ReadManifestAsync(_tempDir));
        Assert.False((await BackupStore.VerifyAsync(_tempDir)).IsValid);

        const string jsonWithNullPartition = """
        {
          "schemaVersion": 1,
          "backupId": "backup-001",
          "createdUtc": "2026-12-29T12:00:00Z",
          "disk": {
            "sizeBytes": 4096,
            "sectorSizeBytes": 512,
            "gptDiskId": "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
            "model": "Test"
          },
          "partitions": [null],
          "chunkSizeBytes": 4096
        }
        """;
        await File.WriteAllTextAsync(manifestPath, jsonWithNullPartition);
        await Assert.ThrowsAsync<InvalidDataException>(() => BackupStore.ReadManifestAsync(_tempDir));
        Assert.False((await BackupStore.VerifyAsync(_tempDir)).IsValid);
    }

    [Fact]
    public void DuplicateIndexDuplicateIdOverlappingExtentsAndInvalidCreatedUtcAreRejected()
    {
        PartitionInfo first = CreatePartitionTemplate(index: 1, sizeBytes: 4096) with
        {
            StartOffsetBytes = 0,
            GptPartitionId = "11111111-1111-1111-1111-111111111111",
        };
        PartitionInfo duplicate = CreatePartitionTemplate(index: 1, sizeBytes: 4096) with
        {
            StartOffsetBytes = 2048,
            GptPartitionId = "11111111-1111-1111-1111-111111111111",
        };

        BackupManifest invalid = CreateManifest([first, duplicate], diskSizeBytes: 8192) with
        {
            CreatedUtc = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.FromHours(5)),
        };

        IReadOnlyList<string> errors = FormatValidator.ValidateManifest(invalid);
        Assert.Contains(errors, e => e.Contains("duplicate partition Index", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("duplicate GptPartitionId", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("overlaps", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("UTC offset", StringComparison.OrdinalIgnoreCase));

        BackupManifest defaultDate = CreateManifest([], diskSizeBytes: 4096) with { CreatedUtc = default };
        Assert.Contains(
            FormatValidator.ValidateManifest(defaultDate),
            e => e.Contains("CreatedUtc", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CompressedLengthAboveZstdBoundIsRejected()
    {
        string validHash = Convert.ToHexStringLower(SHA256.HashData([1, 2, 3]));
        long maxBound = FormatValidator.GetMaxCompressedLength(10);
        PartitionInfo partition = CreatePartitionTemplate(index: 0, sizeBytes: 4096) with
        {
            ContentLengthBytes = 10,
            Chunks =
            [
                new ChunkRef
                {
                    Hash = validHash,
                    RawLength = 10,
                    CompressedLength = maxBound + 1,
                },
            ],
        };

        BackupManifest manifest = CreateManifest([partition], diskSizeBytes: 4096);
        IReadOnlyList<string> errors = FormatValidator.ValidateManifest(manifest);
        Assert.Contains(errors, e => e.Contains("Zstandard bound", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EmptyPartitionRoundTripsWithZeroChunks()
    {
        PartitionInfo template = CreatePartitionTemplate(index: 0, sizeBytes: 4096);
        await using MemoryStream source = new();
        PartitionInfo written = await BackupStore.WritePartitionAsync(_tempDir, template, source, TestChunkSize);

        Assert.Empty(written.Chunks);
        Assert.Equal(0, written.ContentLengthBytes);

        BackupManifest manifest = CreateManifest([written], diskSizeBytes: 4096);
        await BackupStore.WriteManifestAsync(_tempDir, manifest);

        VerificationResult verification = await BackupStore.VerifyAsync(_tempDir);
        Assert.True(verification.IsValid, string.Join("; ", verification.Errors));
        Assert.Equal(0, verification.VerifiedChunks);
        Assert.Equal(0, verification.TotalRawBytes);

        await using MemoryStream restored = new();
        await BackupStore.RestorePartitionToStreamAsync(_tempDir, written, restored, TestChunkSize);
        Assert.Empty(restored.ToArray());
    }

    [Fact]
    public async Task AtomicManifestWriteAndReadPreservesFieldsAndLeavesNoTempFiles()
    {
        string validHash = Convert.ToHexStringLower(SHA256.HashData([1, 2, 3]));
        PartitionInfo partition = new()
        {
            Index = 2,
            GptPartitionId = "11111111-1111-1111-1111-111111111111",
            GptTypeId = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
            Name = "Windows",
            StartOffsetBytes = 1024,
            SizeBytes = 8192,
            FileSystem = "NTFS",
            ContentLengthBytes = 3,
            Chunks =
            [
                new ChunkRef
                {
                    Hash = validHash,
                    RawLength = 3,
                    CompressedLength = 12,
                },
            ],
        };

        BackupManifest original = CreateManifest([partition], diskSizeBytes: 16384);
        await BackupStore.WriteManifestAsync(_tempDir, original);

        BackupManifest updated = original with { BackupId = "backup-002" };
        await BackupStore.WriteManifestAsync(_tempDir, updated);

        BackupManifest loaded = await BackupStore.ReadManifestAsync(_tempDir);
        Assert.Equal("backup-002", loaded.BackupId);
        Assert.Equal(BackupManifest.CurrentSchemaVersion, loaded.SchemaVersion);
        Assert.Equal(updated.Disk, loaded.Disk);
        Assert.Single(loaded.Partitions);
        Assert.Equal(updated.Partitions[0].Chunks, loaded.Partitions[0].Chunks);

        string[] files = Directory.GetFiles(_tempDir);
        Assert.Single(files);
        Assert.Equal(BackupStore.ManifestFileName, Path.GetFileName(files[0]));
    }

    [Fact]
    public void PartitionBoundsAndNegativeLengthsAreRejected()
    {
        PartitionInfo outOfBounds = CreatePartitionTemplate(index: 0, sizeBytes: 4096) with
        {
            StartOffsetBytes = 2048,
        };
        BackupManifest boundsManifest = CreateManifest([outOfBounds], diskSizeBytes: 4096);
        IReadOnlyList<string> boundsErrors = FormatValidator.ValidateManifest(boundsManifest);
        Assert.Contains(boundsErrors, e => e.Contains("bounds", StringComparison.OrdinalIgnoreCase));

        PartitionInfo negativeLengths = CreatePartitionTemplate(index: 0, sizeBytes: -1) with
        {
            StartOffsetBytes = -5,
            ContentLengthBytes = -2,
        };
        BackupManifest negativeManifest = CreateManifest([negativeLengths], diskSizeBytes: 4096);
        IReadOnlyList<string> negativeErrors = FormatValidator.ValidateManifest(negativeManifest);
        Assert.True(negativeErrors.Count >= 3);
    }

    [Fact]
    public async Task IncrementalWriteReusesParentChunksAndRemainsSelfContainedAfterParentDeletion()
    {
        string parentDir = Path.Combine(_tempDir, "full");
        string incrementalDir = Path.Combine(_tempDir, "inc");
        byte[] fullPayload = CreateDeterministicBytes(TestChunkSize * 4, seed: 101);
        byte[] incrementalPayload = [.. fullPayload];
        byte[] modifiedChunk = CreateDeterministicBytes(TestChunkSize, seed: 202);
        Buffer.BlockCopy(modifiedChunk, 0, incrementalPayload, TestChunkSize * 2, TestChunkSize);

        PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: fullPayload.Length);
        await using MemoryStream fullSource = new(fullPayload);
        PartitionWriteResult fullWrite = await BackupStore.WritePartitionAsync(
            parentDir,
            template,
            fullSource,
            TestChunkSize,
            parentBackupDir: null);
        await BackupStore.WriteManifestAsync(
            parentDir,
            CreateManifest([fullWrite.Partition], diskSizeBytes: fullPayload.Length));

        long fullCompressedBytes = fullWrite.Partition.Chunks.Sum(c => c.CompressedLength);
        Assert.Equal(0, fullWrite.Stats.ReusedChunks);
        Assert.Equal(4, fullWrite.Stats.NewChunks);
        Assert.Equal(fullCompressedBytes, fullWrite.Stats.BytesWrittenCompressed);

        await using MemoryStream incSource = new(incrementalPayload);
        PartitionWriteResult incWrite = await BackupStore.WritePartitionAsync(
            incrementalDir,
            template,
            incSource,
            TestChunkSize,
            parentBackupDir: parentDir);
        await BackupStore.WriteManifestAsync(
            incrementalDir,
            CreateManifest([incWrite.Partition], diskSizeBytes: incrementalPayload.Length));

        Assert.Equal(3, incWrite.Stats.ReusedChunks);
        Assert.Equal(1, incWrite.Stats.NewChunks);
        Assert.Equal(incWrite.Partition.Chunks[2].CompressedLength, incWrite.Stats.BytesWrittenCompressed);
        Assert.True(incWrite.Stats.BytesWrittenCompressed < fullCompressedBytes);

        VerificationResult fullVerification = await BackupStore.VerifyAsync(parentDir);
        Assert.True(fullVerification.IsValid, string.Join("; ", fullVerification.Errors));
        await using (MemoryStream fullRestored = new())
        {
            await BackupStore.RestorePartitionToStreamAsync(parentDir, fullWrite.Partition, fullRestored, TestChunkSize);
            Assert.Equal(fullPayload, fullRestored.ToArray());
        }

        Directory.Delete(parentDir, recursive: true);

        VerificationResult incVerification = await BackupStore.VerifyAsync(incrementalDir);
        Assert.True(incVerification.IsValid, string.Join("; ", incVerification.Errors));
        await using (MemoryStream incRestored = new())
        {
            await BackupStore.RestorePartitionToStreamAsync(incrementalDir, incWrite.Partition, incRestored, TestChunkSize);
            Assert.Equal(incrementalPayload, incRestored.ToArray());
        }
    }

    [Fact]
    public async Task IncrementalWriteUnchangedPayloadReusesAllParentChunks()
    {
        string parentDir = Path.Combine(_tempDir, "full");
        string incrementalDir = Path.Combine(_tempDir, "inc");
        byte[] payload = CreateDeterministicBytes(TestChunkSize * 4, seed: 103);
        PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: payload.Length);

        await using MemoryStream fullSource = new(payload);
        PartitionWriteResult fullWrite = await BackupStore.WritePartitionAsync(
            parentDir,
            template,
            fullSource,
            TestChunkSize,
            parentBackupDir: null);
        await BackupStore.WriteManifestAsync(
            parentDir,
            CreateManifest([fullWrite.Partition], diskSizeBytes: payload.Length));

        await using MemoryStream incSource = new(payload);
        PartitionWriteResult incWrite = await BackupStore.WritePartitionAsync(
            incrementalDir,
            template,
            incSource,
            TestChunkSize,
            parentBackupDir: parentDir);
        await BackupStore.WriteManifestAsync(
            incrementalDir,
            CreateManifest([incWrite.Partition], diskSizeBytes: payload.Length));

        Assert.Equal(4, incWrite.Stats.ReusedChunks);
        Assert.Equal(0, incWrite.Stats.NewChunks);
        Assert.Equal(0, incWrite.Stats.BytesWrittenCompressed);

        Directory.Delete(parentDir, recursive: true);

        VerificationResult incVerification = await BackupStore.VerifyAsync(incrementalDir);
        Assert.True(incVerification.IsValid, string.Join("; ", incVerification.Errors));
        await using MemoryStream restored = new();
        await BackupStore.RestorePartitionToStreamAsync(incrementalDir, incWrite.Partition, restored, TestChunkSize);
        Assert.Equal(payload, restored.ToArray());
    }

    [Fact]
    public async Task IncrementalWriteRejectsCorruptParentChunkAndDirectoryAtParentChunkPath()
    {
        string parentDir = Path.Combine(_tempDir, "full");
        string incrementalDir = Path.Combine(_tempDir, "inc");
        byte[] payload = CreateDeterministicBytes(TestChunkSize * 2, seed: 105);
        PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: payload.Length);

        await using MemoryStream fullSource = new(payload);
        PartitionWriteResult fullWrite = await BackupStore.WritePartitionAsync(
            parentDir,
            template,
            fullSource,
            TestChunkSize,
            parentBackupDir: null);
        await BackupStore.WriteManifestAsync(
            parentDir,
            CreateManifest([fullWrite.Partition], diskSizeBytes: payload.Length));

        string parentChunkPath = BackupStore.GetChunkPath(parentDir, fullWrite.Partition.Chunks[0].Hash);
        byte[] compressed = await File.ReadAllBytesAsync(parentChunkPath);
        compressed[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(parentChunkPath, compressed);

        await using (MemoryStream incSource = new(payload))
        {
            await Assert.ThrowsAsync<InvalidDataException>(
                () => BackupStore.WritePartitionAsync(incrementalDir, template, incSource, TestChunkSize, parentDir));
        }

        File.Delete(parentChunkPath);
        Directory.CreateDirectory(parentChunkPath);

        await using (MemoryStream incSource = new(payload))
        {
            await Assert.ThrowsAsync<InvalidDataException>(
                () => BackupStore.WritePartitionAsync(incrementalDir, template, incSource, TestChunkSize, parentDir));
        }
    }

    [Fact]
    public async Task IncrementalWriteRejectsMissingParentAndMismatchedChunkSize()
    {
        string missingParentDir = Path.Combine(_tempDir, "does-not-exist");
        string parentDir = Path.Combine(_tempDir, "full");
        string incrementalDir = Path.Combine(_tempDir, "inc");
        byte[] payload = CreateDeterministicBytes(TestChunkSize, seed: 107);
        PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: payload.Length);

        await using (MemoryStream source = new(payload))
        {
            await Assert.ThrowsAsync<DirectoryNotFoundException>(
                () => BackupStore.WritePartitionAsync(incrementalDir, template, source, TestChunkSize, missingParentDir));
        }

        await using (MemoryStream fullSource = new(payload))
        {
            PartitionWriteResult fullWrite = await BackupStore.WritePartitionAsync(
                parentDir,
                template,
                fullSource,
                TestChunkSize,
                parentBackupDir: null);
            await BackupStore.WriteManifestAsync(
                parentDir,
                CreateManifest([fullWrite.Partition], diskSizeBytes: payload.Length));
        }

        await using (MemoryStream incSource = new(payload))
        {
            await Assert.ThrowsAsync<InvalidDataException>(
                () => BackupStore.WritePartitionAsync(incrementalDir, template, incSource, TestChunkSize * 2, parentDir));
        }
    }

    [Fact]
    public async Task WritePartitionStatsReportLocalDeduplication()
    {
        byte[] zeroChunk = new byte[TestChunkSize];
        byte[] repeatedChunk = CreateDeterministicBytes(TestChunkSize, seed: 109);
        byte[] payload = [.. zeroChunk, .. zeroChunk, .. repeatedChunk, .. repeatedChunk];

        PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: payload.Length);
        await using MemoryStream source = new(payload);
        PartitionWriteResult writeResult = await BackupStore.WritePartitionAsync(
            _tempDir,
            template,
            source,
            TestChunkSize,
            parentBackupDir: null);

        Assert.Equal(2, writeResult.Stats.ReusedChunks);
        Assert.Equal(2, writeResult.Stats.NewChunks);
        Assert.Equal(
            writeResult.Partition.Chunks[0].CompressedLength + writeResult.Partition.Chunks[2].CompressedLength,
            writeResult.Stats.BytesWrittenCompressed);
    }

    [Fact]
    public async Task IncrementalWriteCombinesParentReuseAndLocalDeduplicationStats()
    {
        string parentDir = Path.Combine(_tempDir, "full");
        string incrementalDir = Path.Combine(_tempDir, "inc");
        byte[] chunkA = CreateDeterministicBytes(TestChunkSize, seed: 111);
        byte[] chunkB = CreateDeterministicBytes(TestChunkSize, seed: 112);

        PartitionInfo parentTemplate = CreatePartitionTemplate(index: 1, sizeBytes: chunkA.Length);
        await using (MemoryStream fullSource = new(chunkA))
        {
            PartitionWriteResult fullWrite = await BackupStore.WritePartitionAsync(
                parentDir,
                parentTemplate,
                fullSource,
                TestChunkSize,
                parentBackupDir: null);
            await BackupStore.WriteManifestAsync(
                parentDir,
                CreateManifest([fullWrite.Partition], diskSizeBytes: chunkA.Length));
        }

        byte[] incPayload = [.. chunkA, .. chunkA, .. chunkB, .. chunkB];
        PartitionInfo incTemplate = CreatePartitionTemplate(index: 1, sizeBytes: incPayload.Length);
        await using MemoryStream incSource = new(incPayload);
        PartitionWriteResult incWrite = await BackupStore.WritePartitionAsync(
            incrementalDir,
            incTemplate,
            incSource,
            TestChunkSize,
            parentBackupDir: parentDir);

        Assert.Equal(3, incWrite.Stats.ReusedChunks);
        Assert.Equal(1, incWrite.Stats.NewChunks);
        Assert.Equal(incWrite.Partition.Chunks[2].CompressedLength, incWrite.Stats.BytesWrittenCompressed);
    }

    [Fact]
    public async Task IncrementalWriteRejectsWhitespaceAndSameDirectoryPrefixes()
    {
        byte[] payload = CreateDeterministicBytes(TestChunkSize, seed: 113);
        PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: payload.Length);

        await using (MemoryStream source = new(payload))
        {
            await Assert.ThrowsAsync<ArgumentException>(
                () => BackupStore.WritePartitionAsync(_tempDir, template, source, TestChunkSize, "   "));
        }

        string[] equivalentDirs =
        [
            _tempDir,
            _tempDir + @"\\\",
            @"\\?\" + _tempDir,
            @"\\.\" + _tempDir,
            _tempDir.Replace('\\', '/'),
        ];

        foreach (string equivalent in equivalentDirs)
        {
            await using MemoryStream source = new(payload);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => BackupStore.WritePartitionAsync(_tempDir, template, source, TestChunkSize, equivalent));
        }

        const string uncDir = @"\\server\share\stilldisk-backup";
        const string extendedUncDir = @"\\?\UNC\server\share\stilldisk-backup///";
        Assert.True(BackupStore.AreSameBackupDirectory(uncDir, extendedUncDir));
        await using (MemoryStream source = new(payload))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => BackupStore.WritePartitionAsync(uncDir, template, source, TestChunkSize, extendedUncDir));
        }

        if (OperatingSystem.IsWindows())
        {
            string driveRoot = Path.GetPathRoot(_tempDir)!;
            Assert.Equal(
                driveRoot,
                BackupStore.NormalizeComparisonPath(driveRoot.Replace('\\', '/')),
                ignoreCase: true);
        }
    }

    private async Task<PartitionInfo> WriteSinglePartitionBackupAsync(byte[] payload)
    {
        PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: payload.Length);
        await using MemoryStream source = new(payload);
        PartitionInfo written = await BackupStore.WritePartitionAsync(_tempDir, template, source, TestChunkSize);
        BackupManifest manifest = CreateManifest([written], diskSizeBytes: payload.Length);
        await BackupStore.WriteManifestAsync(_tempDir, manifest);
        return written;
    }

    private Task WriteRawManifestAsync(BackupManifest manifest)
    {
        string manifestPath = Path.Combine(_tempDir, BackupStore.ManifestFileName);
        return File.WriteAllBytesAsync(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, CamelCaseJson));
    }

    private static BackupManifest CreateManifest(IReadOnlyList<PartitionInfo> partitions, long diskSizeBytes)
    {
        return new BackupManifest
        {
            BackupId = "backup-001",
            CreatedUtc = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero),
            Disk = new DiskInfo
            {
                SizeBytes = diskSizeBytes,
                SectorSizeBytes = 512,
                GptDiskId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                Model = "Test Disk",
            },
            Partitions = partitions,
            ChunkSizeBytes = TestChunkSize,
        };
    }

    private static PartitionInfo CreatePartitionTemplate(int index, long sizeBytes)
    {
        return new PartitionInfo
        {
            Index = index,
            GptPartitionId = $"00000000-0000-0000-0000-{index:D12}",
            GptTypeId = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
            Name = $"Partition-{index}",
            StartOffsetBytes = 0,
            SizeBytes = sizeBytes,
            FileSystem = "NTFS",
        };
    }

    private static byte[] CreateDeterministicBytes(int length, int seed = 1)
    {
        byte[] data = new byte[length];
        Random rng = new(seed);
        rng.NextBytes(data);
        return data;
    }

    private sealed class ShortReadStream(byte[] data, int maxBytesPerRead) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int remaining = data.Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            int toCopy = Math.Min(Math.Min(count, maxBytesPerRead), remaining);
            Array.Copy(data, _position, buffer, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int remaining = data.Length - _position;
            if (remaining <= 0)
            {
                return ValueTask.FromResult(0);
            }

            int toCopy = Math.Min(Math.Min(buffer.Length, maxBytesPerRead), remaining);
            data.AsMemory(_position, toCopy).CopyTo(buffer);
            _position += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
