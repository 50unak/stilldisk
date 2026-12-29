using System.Security.Cryptography;
using System.Text.Json;
using ZstdSharp;

namespace Stilldisk.Format;

public static class BackupStore
{
    public const string ManifestFileName = "manifest.json";
    public const string ChunksDirectoryName = "chunks";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        RespectNullableAnnotations = true,
    };

    public static string GetChunkPath(string backupDir, string hash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDir);
        FormatValidator.ValidateChunkHash(hash);

        return Path.Combine(backupDir, ChunksDirectoryName, hash[..2], $"{hash}.zst");
    }

    public static async Task<PartitionInfo> WritePartitionAsync(
        string backupDir,
        PartitionInfo partition,
        Stream source,
        int chunkSizeBytes,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDir);
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSizeBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(partition.SizeBytes);

        byte[] buffer = new byte[chunkSizeBytes];
        List<ChunkRef> chunks = [];
        long totalRawBytes = 0;

        using var compressor = new Compressor();
        using var decompressor = new Decompressor();

        while (true)
        {
            int rawLength = await source
                .ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct)
                .ConfigureAwait(false);
            if (rawLength == 0)
            {
                break;
            }

            long nextTotalRawBytes = checked(totalRawBytes + rawLength);
            if (partition.SizeBytes > 0 && nextTotalRawBytes > partition.SizeBytes)
            {
                throw new InvalidDataException(
                    $"Partition {partition.Index} source stream exceeds declared SizeBytes ({partition.SizeBytes}).");
            }

            ReadOnlyMemory<byte> rawSlice = buffer.AsMemory(0, rawLength);
            string hash = ComputeSha256HexLower(rawSlice.Span);
            string chunkPath = GetChunkPath(backupDir, hash);

            if (Directory.Exists(chunkPath))
            {
                throw new InvalidDataException($"Chunk path '{chunkPath}' is a directory, not a file.");
            }

            long compressedLength;
            if (File.Exists(chunkPath))
            {
                compressedLength = await VerifyExistingChunkFileAsync(
                        chunkPath,
                        hash,
                        rawLength,
                        decompressor,
                        ct)
                    .ConfigureAwait(false);
            }
            else
            {
                byte[] compressed = compressor.Wrap(rawSlice.Span).ToArray();
                string chunkDir = Path.GetDirectoryName(chunkPath)
                    ?? throw new InvalidOperationException($"Unable to resolve directory for '{chunkPath}'.");
                Directory.CreateDirectory(chunkDir);
                await WriteFileAtomicallyAsync(chunkPath, compressed, ct).ConfigureAwait(false);
                compressedLength = compressed.Length;
            }

            chunks.Add(new ChunkRef
            {
                Hash = hash,
                RawLength = rawLength,
                CompressedLength = compressedLength,
            });
            totalRawBytes = nextTotalRawBytes;
        }

        return partition with
        {
            Chunks = chunks,
            ContentLengthBytes = totalRawBytes,
        };
    }

    public static async Task WriteManifestAsync(
        string backupDir,
        BackupManifest manifest,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDir);
        FormatValidator.ValidateAndThrow(manifest);

        Directory.CreateDirectory(backupDir);
        string manifestPath = Path.Combine(backupDir, ManifestFileName);
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        await WriteFileAtomicallyAsync(manifestPath, jsonBytes, ct).ConfigureAwait(false);
    }

    public static async Task<BackupManifest> ReadManifestAsync(
        string backupDir,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDir);

        string manifestPath = Path.Combine(backupDir, ManifestFileName);
        await using FileStream stream = File.OpenRead(manifestPath);
        BackupManifest? manifest = await JsonSerializer
            .DeserializeAsync<BackupManifest>(stream, JsonOptions, ct)
            .ConfigureAwait(false);

        if (manifest is null)
        {
            throw new InvalidDataException("Manifest JSON deserialized to null.");
        }

        FormatValidator.ValidateAndThrow(manifest);
        return manifest;
    }

    public static async Task<VerificationResult> VerifyAsync(
        string backupDir,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDir);

        List<string> errors = [];
        string manifestPath = Path.Combine(backupDir, ManifestFileName);

        if (!File.Exists(manifestPath))
        {
            errors.Add($"Manifest file not found: '{manifestPath}'.");
            return new VerificationResult
            {
                IsValid = false,
                Errors = errors,
                VerifiedChunks = 0,
                TotalRawBytes = 0,
            };
        }

        BackupManifest? manifest;
        try
        {
            await using FileStream stream = File.OpenRead(manifestPath);
            manifest = await JsonSerializer
                .DeserializeAsync<BackupManifest>(stream, JsonOptions, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            errors.Add($"Failed to read manifest: {ex.Message}");
            return new VerificationResult
            {
                IsValid = false,
                Errors = errors,
                VerifiedChunks = 0,
                TotalRawBytes = 0,
            };
        }

        if (manifest is null)
        {
            errors.Add("Manifest JSON deserialized to null.");
            return new VerificationResult
            {
                IsValid = false,
                Errors = errors,
                VerifiedChunks = 0,
                TotalRawBytes = 0,
            };
        }

        IReadOnlyList<string> manifestErrors = FormatValidator.ValidateManifest(manifest);
        errors.AddRange(manifestErrors);

        if (manifest.Partitions is null || manifest.ChunkSizeBytes <= 0)
        {
            return new VerificationResult
            {
                IsValid = false,
                Errors = errors,
                VerifiedChunks = 0,
                TotalRawBytes = 0,
            };
        }

        int verifiedChunks = 0;
        long totalRawBytes = 0;
        Dictionary<string, (int RawLength, long CompressedLength)> verifiedCache = new(StringComparer.Ordinal);
        using var decompressor = new Decompressor();

        foreach (PartitionInfo? partition in manifest.Partitions)
        {
            if (partition?.Chunks is null)
            {
                continue;
            }

            foreach (ChunkRef? chunk in partition.Chunks)
            {
                ct.ThrowIfCancellationRequested();

                if (chunk is null || !IsChunkRefWithinBounds(chunk, manifest.ChunkSizeBytes))
                {
                    continue;
                }

                if (verifiedCache.TryGetValue(chunk.Hash, out var cached))
                {
                    if (cached.RawLength != chunk.RawLength || cached.CompressedLength != chunk.CompressedLength)
                    {
                        errors.Add(
                            $"Partition {partition.Index} chunk '{chunk.Hash}': metadata mismatch against verified chunk " +
                            $"(expected raw={cached.RawLength}/compressed={cached.CompressedLength}, " +
                            $"actual raw={chunk.RawLength}/compressed={chunk.CompressedLength}).");
                        continue;
                    }

                    verifiedChunks++;
                    totalRawBytes = checked(totalRawBytes + chunk.RawLength);
                    continue;
                }

                string? error = await VerifyChunkAsync(backupDir, chunk, decompressor, ct).ConfigureAwait(false);
                if (error is not null)
                {
                    errors.Add($"Partition {partition.Index} chunk '{chunk.Hash}': {error}");
                    continue;
                }

                verifiedCache[chunk.Hash] = (chunk.RawLength, chunk.CompressedLength);
                verifiedChunks++;
                totalRawBytes = checked(totalRawBytes + chunk.RawLength);
            }
        }

        return new VerificationResult
        {
            IsValid = errors.Count == 0,
            Errors = errors,
            VerifiedChunks = verifiedChunks,
            TotalRawBytes = totalRawBytes,
        };
    }

    public static async Task RestorePartitionToStreamAsync(
        string backupDir,
        PartitionInfo partition,
        Stream destination,
        int chunkSizeBytes,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDir);
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSizeBytes);

        ValidatePartitionForRestore(partition, chunkSizeBytes);

        using var decompressor = new Decompressor();
        long totalRawBytes = 0;

        foreach (ChunkRef chunk in partition.Chunks)
        {
            ct.ThrowIfCancellationRequested();

            string chunkPath = GetChunkPath(backupDir, chunk.Hash);
            if (!File.Exists(chunkPath))
            {
                throw new FileNotFoundException(
                    $"Missing chunk file for hash '{chunk.Hash}'.",
                    chunkPath);
            }

            long maxCompressed = FormatValidator.GetMaxCompressedLength(chunk.RawLength);
            byte[] compressed = await ReadExactChunkBytesAsync(
                    chunkPath,
                    chunk.CompressedLength,
                    maxCompressed,
                    ct)
                .ConfigureAwait(false);
            byte[] raw = DecompressAndVerifyChunk(chunk.Hash, chunk.RawLength, compressed, decompressor);

            await destination.WriteAsync(raw, ct).ConfigureAwait(false);
            totalRawBytes = checked(totalRawBytes + raw.Length);
        }

        if (totalRawBytes != partition.ContentLengthBytes)
        {
            throw new InvalidDataException(
                $"Partition {partition.Index} restored length mismatch: expected {partition.ContentLengthBytes}, actual {totalRawBytes}.");
        }
    }

    private static void ValidatePartitionForRestore(PartitionInfo partition, int chunkSizeBytes)
    {
        if (partition.ContentLengthBytes < 0)
        {
            throw new InvalidDataException(
                $"Partition {partition.Index} ContentLengthBytes must not be negative.");
        }

        if (partition.Chunks is null)
        {
            throw new InvalidDataException($"Partition {partition.Index} has null Chunks.");
        }

        long expectedTotalRaw = 0;

        for (int i = 0; i < partition.Chunks.Count; i++)
        {
            ChunkRef? chunk = partition.Chunks[i];
            if (chunk is null)
            {
                throw new InvalidDataException($"Partition {partition.Index} chunk {i} is null.");
            }

            FormatValidator.ValidateChunkHash(chunk.Hash);

            if (chunk.RawLength <= 0 || chunk.RawLength > chunkSizeBytes)
            {
                throw new InvalidDataException(
                    $"Partition {partition.Index} chunk '{chunk.Hash}' RawLength ({chunk.RawLength}) must be in [1, {chunkSizeBytes}].");
            }

            long maxCompressed = FormatValidator.GetMaxCompressedLength(chunk.RawLength);
            if (chunk.CompressedLength <= 0 || chunk.CompressedLength > maxCompressed || chunk.CompressedLength > Array.MaxLength)
            {
                throw new InvalidDataException(
                    $"Partition {partition.Index} chunk '{chunk.Hash}' CompressedLength ({chunk.CompressedLength}) exceeds allowed bound.");
            }

            expectedTotalRaw = checked(expectedTotalRaw + chunk.RawLength);
        }

        if (expectedTotalRaw != partition.ContentLengthBytes)
        {
            throw new InvalidDataException(
                $"Partition {partition.Index} sum of chunk RawLength ({expectedTotalRaw}) does not match ContentLengthBytes ({partition.ContentLengthBytes}).");
        }
    }

    private static bool IsChunkRefWithinBounds(ChunkRef chunk, int chunkSizeBytes)
    {
        if (!FormatValidator.IsValidHash(chunk.Hash))
        {
            return false;
        }

        if (chunk.RawLength <= 0 || chunk.RawLength > chunkSizeBytes)
        {
            return false;
        }

        long maxCompressed = FormatValidator.GetMaxCompressedLength(chunk.RawLength);
        return chunk.CompressedLength > 0 &&
               chunk.CompressedLength <= maxCompressed &&
               chunk.CompressedLength <= Array.MaxLength;
    }

    private static async Task<long> VerifyExistingChunkFileAsync(
        string chunkPath,
        string hash,
        int rawLength,
        Decompressor decompressor,
        CancellationToken ct)
    {
        long maxCompressed = FormatValidator.GetMaxCompressedLength(rawLength);
        try
        {
            await using FileStream stream = new(
                chunkPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                useAsync: true);

            long length = stream.Length;
            if (length <= 0 || length > maxCompressed || length > Array.MaxLength)
            {
                throw new InvalidDataException(
                    $"Existing chunk '{hash}' has invalid compressed length {length} (max {maxCompressed}).");
            }

            byte[] compressed = await ReadStreamExactlyWithEofCheckAsync(stream, (int)length, ct).ConfigureAwait(false);
            _ = DecompressAndVerifyChunk(hash, rawLength, compressed, decompressor);
            return length;
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"Existing chunk '{hash}' failed integrity check: {ex.Message}", ex);
        }
    }

    private static async Task<string?> VerifyChunkAsync(
        string backupDir,
        ChunkRef chunk,
        Decompressor decompressor,
        CancellationToken ct)
    {
        string chunkPath = GetChunkPath(backupDir, chunk.Hash);
        if (!File.Exists(chunkPath))
        {
            return "chunk file is missing.";
        }

        long maxCompressed = FormatValidator.GetMaxCompressedLength(chunk.RawLength);
        try
        {
            byte[] compressed = await ReadExactChunkBytesAsync(
                    chunkPath,
                    chunk.CompressedLength,
                    maxCompressed,
                    ct)
                .ConfigureAwait(false);
            _ = DecompressAndVerifyChunk(chunk.Hash, chunk.RawLength, compressed, decompressor);
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    private static async Task<byte[]> ReadExactChunkBytesAsync(
        string chunkPath,
        long expectedCompressedLength,
        long maxCompressedLength,
        CancellationToken ct)
    {
        if (expectedCompressedLength <= 0 || expectedCompressedLength > maxCompressedLength || expectedCompressedLength > Array.MaxLength)
        {
            throw new InvalidDataException(
                $"compressed length {expectedCompressedLength} is outside valid bounds [1, {maxCompressedLength}].");
        }

        await using FileStream stream = new(
            chunkPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: true);

        long actualLength = stream.Length;
        if (actualLength != expectedCompressedLength)
        {
            throw new InvalidDataException(
                $"compressed size mismatch (expected {expectedCompressedLength}, actual {actualLength}).");
        }

        return await ReadStreamExactlyWithEofCheckAsync(stream, (int)expectedCompressedLength, ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadStreamExactlyWithEofCheckAsync(
        FileStream stream,
        int expectedLength,
        CancellationToken ct)
    {
        byte[] buffer = new byte[expectedLength];
        await stream.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);

        byte[] extra = new byte[1];
        int trailingRead = await stream.ReadAsync(extra, ct).ConfigureAwait(false);
        if (trailingRead != 0)
        {
            throw new InvalidDataException($"chunk file grew beyond expected length {expectedLength}.");
        }

        return buffer;
    }

    private static byte[] DecompressAndVerifyChunk(
        string expectedHash,
        int expectedRawLength,
        byte[] compressed,
        Decompressor decompressor)
    {
        byte[] raw = new byte[expectedRawLength];
        int decompressedLength;

        try
        {
            decompressedLength = decompressor.Unwrap(compressed, raw);
        }
        catch (ZstdException ex)
        {
            throw new InvalidDataException($"failed to decompress chunk '{expectedHash}': {ex.Message}", ex);
        }

        if (decompressedLength != expectedRawLength)
        {
            throw new InvalidDataException(
                $"decompressed length mismatch (expected {expectedRawLength}, actual {decompressedLength}).");
        }

        string actualHash = ComputeSha256HexLower(raw);
        if (!string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"SHA-256 mismatch (expected {expectedHash}, actual {actualHash}).");
        }

        return raw;
    }

    private static string ComputeSha256HexLower(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(data, hash);
        return Convert.ToHexStringLower(hash);
    }

    private static async Task WriteFileAtomicallyAsync(
        string destinationPath,
        ReadOnlyMemory<byte> content,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        string directory = Path.GetDirectoryName(destinationPath)
            ?? throw new InvalidOperationException($"Unable to resolve directory for '{destinationPath}'.");
        string tempPath = Path.Combine(directory, $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (FileStream stream = new(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await stream.WriteAsync(content, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }
    }
}
