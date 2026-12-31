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
    public async Task WriteManifestAsyncWithOverwriteFalseRefusesExistingFileAndDirectory()
    {
        PartitionInfo partition = CreatePartitionTemplate(index: 0, sizeBytes: 4096) with
        {
            ContentLengthBytes = 3,
            Chunks =
            [
                new ChunkRef
                {
                    Hash = new string('a', 64),
                    RawLength = 3,
                    CompressedLength = 12,
                },
            ],
        };

        BackupManifest original = CreateManifest([partition], diskSizeBytes: 16384);
        await BackupStore.WriteManifestAsync(_tempDir, original, overwrite: false);

        BackupManifest replacement = original with { BackupId = "backup-002" };
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => BackupStore.WriteManifestAsync(_tempDir, replacement, overwrite: false));

        Assert.Equal(original.BackupId, (await BackupStore.ReadManifestAsync(_tempDir)).BackupId);

        string dirManifestRoot = Path.Combine(_tempDir, "dir-manifest");
        Directory.CreateDirectory(Path.Combine(dirManifestRoot, BackupStore.ManifestFileName));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => BackupStore.WriteManifestAsync(dirManifestRoot, replacement, overwrite: true));
    }

    [Fact]
    public async Task CollectGarbageDryRunAndApplyRemoveOnlyVerifiedOrphansAndEmptyPrefixDirs()
    {
        byte[] liveData = new byte[4096];
        new Random(1).NextBytes(liveData);
        PartitionInfo template = CreatePartitionTemplate(index: 0, sizeBytes: liveData.Length);
        PartitionInfo written;
        using (MemoryStream source = new(liveData, writable: false))
        {
            written = await BackupStore.WritePartitionAsync(_tempDir, template, source, 4096);
        }

        BackupManifest manifest = CreateManifest([written], diskSizeBytes: 16384);
        await BackupStore.WriteManifestAsync(_tempDir, manifest);

        // Orphan valid-hash chunk in its own prefix directory (read-only!)
        string orphanHash = new('f', 64);
        if (string.Equals(orphanHash, written.Chunks[0].Hash, StringComparison.Ordinal))
        {
            orphanHash = new('e', 64);
        }

        string orphanDir = Path.Combine(_tempDir, BackupStore.ChunksDirectoryName, orphanHash[..2]);
        Directory.CreateDirectory(orphanDir);
        string orphanPath = Path.Combine(orphanDir, $"{orphanHash}.zst");
        await File.WriteAllBytesAsync(orphanPath, [1, 2, 3, 4, 5]);
        File.SetAttributes(orphanPath, File.GetAttributes(orphanPath) | FileAttributes.ReadOnly);

        // Unrelated files/dirs that GC must NEVER touch.
        string unrelatedFile = Path.Combine(_tempDir, BackupStore.ChunksDirectoryName, orphanHash[..2], "notes.txt");
        string unrelatedDir = Path.Combine(_tempDir, BackupStore.ChunksDirectoryName, "zz");
        Directory.CreateDirectory(unrelatedDir);
        await File.WriteAllTextAsync(unrelatedFile, "keep");
        string misnamedZst = Path.Combine(orphanDir, "custom.zst");
        await File.WriteAllBytesAsync(misnamedZst, [9, 9]);
        string wrongPrefixHash = new('0', 64);
        string wrongPrefixPath = Path.Combine(orphanDir, $"{wrongPrefixHash}.zst");
        await File.WriteAllBytesAsync(wrongPrefixPath, [7, 7]);

        GarbageCollectionResult dryRun = await BackupStore.CollectGarbageAsync(_tempDir, apply: false);
        Assert.False(dryRun.Applied);
        Assert.Equal(1, dryRun.OrphanChunkCount);
        Assert.Equal(5, dryRun.ReclaimableBytes);
        Assert.Equal(0, dryRun.DeletedChunkCount);
        Assert.True(File.Exists(orphanPath));

        GarbageCollectionResult applied = await BackupStore.CollectGarbageAsync(_tempDir, apply: true);
        Assert.True(applied.Applied);
        Assert.Equal(1, applied.OrphanChunkCount);
        Assert.Equal(1, applied.DeletedChunkCount);
        Assert.Equal(5, applied.ReclaimedBytes);
        Assert.False(File.Exists(orphanPath));
        Assert.True(File.Exists(BackupStore.GetChunkPath(_tempDir, written.Chunks[0].Hash)));
        Assert.True(File.Exists(unrelatedFile));
        Assert.True(File.Exists(misnamedZst));
        Assert.True(File.Exists(wrongPrefixPath));
        Assert.True(Directory.Exists(unrelatedDir));
        Assert.True((await BackupStore.VerifyAsync(_tempDir)).IsValid);

        // Remove unrelated files in orphanDir, add one more orphan, and confirm empty prefix dir is removed.
        File.Delete(unrelatedFile);
        File.Delete(misnamedZst);
        File.Delete(wrongPrefixPath);
        await File.WriteAllBytesAsync(orphanPath, [1, 2]);
        GarbageCollectionResult cleaned = await BackupStore.CollectGarbageAsync(_tempDir, apply: true);
        Assert.Equal(1, cleaned.DeletedChunkCount);
        Assert.Equal(1, cleaned.DeletedEmptyDirectories);
        Assert.False(Directory.Exists(orphanDir));
    }

    [Fact]
    public async Task CollectGarbageRefusesCorruptBackupWithoutDeletingOrphans()
    {
        byte[] liveData = new byte[4096];
        new Random(2).NextBytes(liveData);
        PartitionInfo template = CreatePartitionTemplate(index: 0, sizeBytes: liveData.Length);
        PartitionInfo written;
        using (MemoryStream source = new(liveData, writable: false))
        {
            written = await BackupStore.WritePartitionAsync(_tempDir, template, source, 4096);
        }

        BackupManifest manifest = CreateManifest([written], diskSizeBytes: 16384);
        await BackupStore.WriteManifestAsync(_tempDir, manifest);

        string orphanHash = new('d', 64);
        string orphanDir = Path.Combine(_tempDir, BackupStore.ChunksDirectoryName, orphanHash[..2]);
        Directory.CreateDirectory(orphanDir);
        string orphanPath = Path.Combine(orphanDir, $"{orphanHash}.zst");
        await File.WriteAllBytesAsync(orphanPath, [1, 2, 3]);

        // Corrupt the live chunk so verification fails.
        string livePath = BackupStore.GetChunkPath(_tempDir, written.Chunks[0].Hash);
        byte[] liveBytes = await File.ReadAllBytesAsync(livePath);
        liveBytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(livePath, liveBytes);

        await Assert.ThrowsAsync<InvalidDataException>(() => BackupStore.CollectGarbageAsync(_tempDir, apply: false));
        await Assert.ThrowsAsync<InvalidDataException>(() => BackupStore.CollectGarbageAsync(_tempDir, apply: true));
        Assert.True(File.Exists(orphanPath));
    }

    [Fact]
    public async Task CollectGarbageEdgeCasesMissingDirUppercaseAndFileChunks()
    {
        string missingDir = Path.Combine(_tempDir, "missing");
        await Assert.ThrowsAsync<FileNotFoundException>(() => BackupStore.CollectGarbageAsync(missingDir));

        string dirManifest = Path.Combine(_tempDir, "dir-manifest");
        Directory.CreateDirectory(Path.Combine(dirManifest, BackupStore.ManifestFileName));
        await Assert.ThrowsAsync<InvalidDataException>(() => BackupStore.CollectGarbageAsync(dirManifest));

        string fileChunks = Path.Combine(_tempDir, "file-chunks");
        BackupManifest emptyManifest = CreateManifest([], diskSizeBytes: 4096);
        await BackupStore.WriteManifestAsync(fileChunks, emptyManifest);
        await File.WriteAllBytesAsync(Path.Combine(fileChunks, BackupStore.ChunksDirectoryName), [1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => BackupStore.CollectGarbageAsync(fileChunks));

        // 0-chunk backup without chunks/ succeeds cleanly; uppercase .ZST is ignored.
        string emptyOk = Path.Combine(_tempDir, "empty-ok");
        await BackupStore.WriteManifestAsync(emptyOk, emptyManifest);
        GarbageCollectionResult noChunks = await BackupStore.CollectGarbageAsync(emptyOk, apply: true);
        Assert.Equal(0, noChunks.OrphanChunkCount);

        string upperDir = Path.Combine(emptyOk, BackupStore.ChunksDirectoryName, "ab");
        Directory.CreateDirectory(upperDir);
        string upperFile = Path.Combine(upperDir, $"{new string('a', 64)}.ZST");
        await File.WriteAllBytesAsync(upperFile, [1, 2]);
        GarbageCollectionResult upperResult = await BackupStore.CollectGarbageAsync(emptyOk, apply: true);
        Assert.Equal(0, upperResult.OrphanChunkCount);
        Assert.True(File.Exists(upperFile));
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

    [Theory]
    [InlineData(null)]
    [InlineData("0x8000000000000001")]
    [InlineData("0x0000000000000000")]
    [InlineData("0X1aF")]
    [InlineData("0xffffffffffffffff")]
    public async Task GptAttributesValidValuesAndOmittedFieldRoundTrip(string? gptAttributes)
    {
        PartitionInfo partition = CreatePartitionTemplate(index: 1, sizeBytes: 4096) with
        {
            GptAttributes = gptAttributes,
        };

        BackupManifest manifest = CreateManifest([partition], diskSizeBytes: 4096);
        IReadOnlyList<string> errors = FormatValidator.ValidateManifest(manifest);
        Assert.Empty(errors);

        if (gptAttributes is not null)
        {
            Assert.True(FormatValidator.IsValidGptAttributes(gptAttributes));
        }

        await BackupStore.WriteManifestAsync(_tempDir, manifest);
        string json = await File.ReadAllTextAsync(Path.Combine(_tempDir, BackupStore.ManifestFileName));
        if (gptAttributes is null)
        {
            Assert.DoesNotContain("gptAttributes", json, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains($"\"gptAttributes\": \"{gptAttributes}\"", json, StringComparison.Ordinal);
        }

        BackupManifest loaded = await BackupStore.ReadManifestAsync(_tempDir);
        Assert.Equal(gptAttributes, loaded.Partitions[0].GptAttributes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("8000")]
    [InlineData("0x")]
    [InlineData("0xZZ")]
    [InlineData("0x1234567890abcdef0")]
    [InlineData(" 0x1")]
    [InlineData("0x1\n")]
    [InlineData("0x1 ")]
    [InlineData("   ")]
    public async Task GptAttributesMalformedValuesAreRejected(string badAttributes)
    {
        Assert.False(FormatValidator.IsValidGptAttributes(badAttributes));

        PartitionInfo partition = CreatePartitionTemplate(index: 1, sizeBytes: 4096) with
        {
            GptAttributes = badAttributes,
        };

        BackupManifest manifest = CreateManifest([partition], diskSizeBytes: 4096);
        IReadOnlyList<string> errors = FormatValidator.ValidateManifest(manifest);
        Assert.Contains(errors, e => e.Contains("GptAttributes", StringComparison.OrdinalIgnoreCase));

        await Assert.ThrowsAsync<InvalidDataException>(() => BackupStore.WriteManifestAsync(_tempDir, manifest));

        await WriteRawManifestAsync(manifest);
        await Assert.ThrowsAsync<InvalidDataException>(() => BackupStore.ReadManifestAsync(_tempDir));
        VerificationResult verification = await BackupStore.VerifyAsync(_tempDir);
        Assert.False(verification.IsValid);
    }

    [Fact]
    public async Task TenStepIncrementalChainRemainsSelfContainedAndMatchesRawOracle()
    {
        const int initialChunks = 12;
        byte[] currentOracle = new byte[initialChunks * TestChunkSize];
        byte[] savedChunk2Original;
        byte[] savedChunk5Original;

        // v1: mix of zeros/sparse blocks and deterministic random chunks.
        for (int i = 0; i < initialChunks; i++)
        {
            if (i is 0 or 3 or 6 or 9)
            {
                continue;
            }

            byte[] chunk = CreateDeterministicBytes(TestChunkSize, seed: 1000 + i);
            Buffer.BlockCopy(chunk, 0, currentOracle, i * TestChunkSize, TestChunkSize);
        }

        savedChunk2Original = currentOracle[(2 * TestChunkSize)..(3 * TestChunkSize)];
        savedChunk5Original = currentOracle[(5 * TestChunkSize)..(6 * TestChunkSize)];

        string? previousDir = null;
        string? previousHash = null;

        for (int step = 1; step <= 10; step++)
        {
            currentOracle = ApplyTortureMutation(
                step,
                currentOracle,
                savedChunk2Original,
                savedChunk5Original);

            string stepDir = Path.Combine(_tempDir, $"gen-{step:D2}");
            string expectedOracleSha256 = Convert.ToHexStringLower(SHA256.HashData(currentOracle));
            PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: currentOracle.Length);

            await using (MemoryStream source = new(currentOracle, writable: false))
            {
                PartitionWriteResult writeResult = await BackupStore.WritePartitionAsync(
                    stepDir,
                    template,
                    source,
                    TestChunkSize,
                    parentBackupDir: previousDir);
                await BackupStore.WriteManifestAsync(
                    stepDir,
                    CreateManifest([writeResult.Partition], diskSizeBytes: currentOracle.Length) with
                    {
                        BackupId = $"chain-{step:D2}",
                    });
            }

            // Delete parent immediately after child completes to prove every generation is self-contained.
            if (previousDir is not null)
            {
                Directory.Delete(previousDir, recursive: true);
                Assert.False(Directory.Exists(previousDir));
            }

            VerificationResult verification = await BackupStore.VerifyAsync(stepDir);
            Assert.True(verification.IsValid, $"Step {step} failed verify: {string.Join("; ", verification.Errors)}");
            Assert.Equal(currentOracle.Length, verification.TotalRawBytes);

            BackupManifest manifest = await BackupStore.ReadManifestAsync(stepDir);
            await using MemoryStream restored = new();
            await BackupStore.RestorePartitionToStreamAsync(
                stepDir,
                manifest.Partitions[0],
                restored,
                manifest.ChunkSizeBytes);

            byte[] restoredBytes = restored.ToArray();
            string actualRestoredSha256 = Convert.ToHexStringLower(SHA256.HashData(restoredBytes));
            Assert.Equal(expectedOracleSha256, actualRestoredSha256);
            Assert.Equal(currentOracle, restoredBytes);

            if (step > 1)
            {
                Assert.NotNull(previousHash);
                Assert.NotEqual(previousHash, actualRestoredSha256);
            }

            previousDir = stepDir;
            previousHash = actualRestoredSha256;
        }
    }

    private static byte[] ApplyTortureMutation(
        int step,
        byte[] current,
        byte[] savedChunk2Original,
        byte[] savedChunk5Original)
    {
        byte[] next = [.. current];
        switch (step)
        {
            case 1:
                return next;
            case 2:
                // Partial rewrite inside chunk 2.
                byte[] patch2 = CreateDeterministicBytes(513, seed: 2002);
                Buffer.BlockCopy(patch2, 0, next, (2 * TestChunkSize) + 177, patch2.Length);
                return next;
            case 3:
                // Replace sparse zero chunk 3 with random data and zero out chunk 4.
                Buffer.BlockCopy(CreateDeterministicBytes(TestChunkSize, seed: 2003), 0, next, 3 * TestChunkSize, TestChunkSize);
                Array.Clear(next, 4 * TestChunkSize, TestChunkSize);
                return next;
            case 4:
                // Revert chunk 2 back to its exact v1 bytes while growing a partial tail.
                Buffer.BlockCopy(savedChunk2Original, 0, next, 2 * TestChunkSize, TestChunkSize);
                return [.. next, .. CreateDeterministicBytes(1024, seed: 2004)];
            case 5:
                // Grow tail past another chunk boundary.
                return [.. next, .. CreateDeterministicBytes(TestChunkSize + 512, seed: 2005)];
            case 6:
                // Overwrite chunk 5 completely.
                Buffer.BlockCopy(CreateDeterministicBytes(TestChunkSize, seed: 2006), 0, next, 5 * TestChunkSize, TestChunkSize);
                return next;
            case 7:
                // Shrink tail back to chunk-aligned size and rewrite chunk 1 partial middle.
                byte[] shrunk = next[..(11 * TestChunkSize)];
                byte[] patch7 = CreateDeterministicBytes(257, seed: 2007);
                Buffer.BlockCopy(patch7, 0, shrunk, (1 * TestChunkSize) + 999, patch7.Length);
                return shrunk;
            case 8:
                // Revert chunk 5 back to original v1 bytes and zero out chunk 8.
                Buffer.BlockCopy(savedChunk5Original, 0, next, 5 * TestChunkSize, TestChunkSize);
                Array.Clear(next, 8 * TestChunkSize, TestChunkSize);
                return next;
            case 9:
                // Shrink further with unaligned tail and overwrite final 512 bytes.
                byte[] shrunk9 = next[..((9 * TestChunkSize) + 512)];
                Buffer.BlockCopy(CreateDeterministicBytes(512, seed: 2009), 0, shrunk9, shrunk9.Length - 512, 512);
                return shrunk9;
            case 10:
                // Grow back by 3 chunks (zeros + random + 4096 tail) and flip a byte in chunk 0.
                next[0] ^= 0x5A;
                byte[] zeroTail = new byte[TestChunkSize];
                byte[] randTail = CreateDeterministicBytes(TestChunkSize, seed: 2010);
                byte[] backupBootSectorTail = CreateDeterministicBytes(TestChunkSize, seed: 2099);
                return [.. next[..(9 * TestChunkSize)], .. zeroTail, .. randTail, .. backupBootSectorTail];
            default:
                throw new InvalidOperationException($"Unexpected torture step {step}.");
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

    [Fact]
    public async Task WritePartitionLeavesNoTempFilesOrCorruptChunkOnDiskFullAndIoFailure()
    {
        byte[] firstChunk = CreateDeterministicBytes(TestChunkSize, seed: 301);
        byte[] secondChunk = CreateDeterministicBytes(TestChunkSize, seed: 302);
        byte[] payload = [.. firstChunk, .. secondChunk];
        string secondChunkHash = Convert.ToHexStringLower(SHA256.HashData(secondChunk));
        string secondChunkPath = BackupStore.GetChunkPath(_tempDir, secondChunkHash);
        const int errorDiskFullHResult = unchecked((int)0x80070070);

        PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: payload.Length);
        await using FaultingReadStream source = new(
            payload,
            faultAfterBytes: TestChunkSize,
            exceptionFactory: () => new IOException("Simulated ERROR_DISK_FULL.") { HResult = errorDiskFullHResult });

        IOException thrown = await Assert.ThrowsAsync<IOException>(
            () => BackupStore.WritePartitionAsync(_tempDir, template, source, TestChunkSize));

        Assert.Equal(errorDiskFullHResult, thrown.HResult);
        Assert.False(File.Exists(secondChunkPath));
        Assert.False(File.Exists(Path.Combine(_tempDir, BackupStore.ManifestFileName)));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task WritePartitionLeavesNoTempFilesOrCorruptChunkOnCancellation()
    {
        byte[] firstChunk = CreateDeterministicBytes(TestChunkSize, seed: 303);
        byte[] secondChunk = CreateDeterministicBytes(TestChunkSize, seed: 304);
        byte[] payload = [.. firstChunk, .. secondChunk];
        string secondChunkHash = Convert.ToHexStringLower(SHA256.HashData(secondChunk));
        string secondChunkPath = BackupStore.GetChunkPath(_tempDir, secondChunkHash);

        using CancellationTokenSource cts = new();
        PartitionInfo template = CreatePartitionTemplate(index: 1, sizeBytes: payload.Length);
        await using FaultingReadStream source = new(
            payload,
            faultAfterBytes: TestChunkSize,
            exceptionFactory: () =>
            {
                cts.Cancel();
                return new OperationCanceledException(cts.Token);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => BackupStore.WritePartitionAsync(_tempDir, template, source, TestChunkSize, parentBackupDir: null, cts.Token));

        Assert.False(File.Exists(secondChunkPath));
        Assert.False(File.Exists(Path.Combine(_tempDir, BackupStore.ManifestFileName)));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task WriteManifestCleansUpTempFileWhenAtomicMoveFails()
    {
        string manifestPath = Path.Combine(_tempDir, BackupStore.ManifestFileName);
        Directory.CreateDirectory(manifestPath);

        BackupManifest manifest = CreateManifest([], diskSizeBytes: 4096);
        await Assert.ThrowsAnyAsync<Exception>(() => BackupStore.WriteManifestAsync(_tempDir, manifest));

        Assert.True(Directory.Exists(manifestPath));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp", SearchOption.AllDirectories));
    }

    private sealed class FaultingReadStream(
        byte[] data,
        int faultAfterBytes,
        Func<Exception> exceptionFactory) : Stream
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

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= faultAfterBytes)
            {
                throw exceptionFactory();
            }

            int remaining = Math.Min(data.Length - _position, faultAfterBytes - _position);
            int toCopy = Math.Min(count, remaining);
            Array.Copy(data, _position, buffer, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= faultAfterBytes)
            {
                return ValueTask.FromException<int>(exceptionFactory());
            }

            int remaining = Math.Min(data.Length - _position, faultAfterBytes - _position);
            int toCopy = Math.Min(buffer.Length, remaining);
            data.AsMemory(_position, toCopy).CopyTo(buffer);
            _position += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task MoveFileWithRetryAsyncRetriesTransientSharingAndLockViolationsAndSucceeds()
    {
        int calls = 0;
        await BackupStore.MoveFileWithRetryAsync(
            "src",
            "dst",
            overwrite: true,
            moveAction: (_, _, _) =>
            {
                calls++;
                if (calls == 1)
                {
                    throw new IOException("sharing violation") { HResult = unchecked((int)0x80070020) };
                }

                if (calls == 2)
                {
                    throw new IOException("lock violation") { HResult = unchecked((int)0x80070021) };
                }
            });

        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task MoveFileWithRetryAsyncDoesNotRetryNonTransientIoException()
    {
        int calls = 0;
        IOException ex = await Assert.ThrowsAsync<IOException>(() => BackupStore.MoveFileWithRetryAsync(
            "src",
            "dst",
            overwrite: true,
            moveAction: (_, _, _) =>
            {
                calls++;
                throw new IOException("disk full") { HResult = unchecked((int)0x80070070) };
            }));

        Assert.Equal(1, calls);
        Assert.Equal("disk full", ex.Message);
    }

    [Fact]
    public void AcquireDirectoryLockBlocksConcurrentHolderAndReleasesOnDispose()
    {
        using (IDisposable first = BackupStore.AcquireDirectoryLock(_tempDir))
        {
            IOException ex = Assert.Throws<IOException>(() => BackupStore.AcquireDirectoryLock(_tempDir));
            Assert.Contains("currently locked", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        using IDisposable second = BackupStore.AcquireDirectoryLock(_tempDir);
        Assert.NotNull(second);
    }

    [Fact]
    public async Task CollectGarbageAsyncRefusesWhenDirectoryLockIsHeld()
    {
        PartitionInfo partition = CreatePartitionTemplate(index: 0, sizeBytes: 4096) with
        {
            ContentLengthBytes = 0,
            Chunks = [],
        };
        await BackupStore.WriteManifestAsync(_tempDir, CreateManifest([partition], diskSizeBytes: 16384));

        using IDisposable held = BackupStore.AcquireDirectoryLock(_tempDir);
        IOException ex = await Assert.ThrowsAsync<IOException>(
            () => BackupStore.CollectGarbageAsync(_tempDir, apply: false));
        Assert.Contains("currently locked", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void FormatValidatorRejectsZeroOrNegativeSequence(long invalidSequence)
    {
        BackupManifest manifest = CreateManifest([], diskSizeBytes: 16384) with
        {
            Sequence = invalidSequence,
        };

        IReadOnlyList<string> errors = FormatValidator.ValidateManifest(manifest);
        Assert.Contains(errors, e => e.Contains("Sequence", StringComparison.Ordinal));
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
