using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using ZstdSharp;

namespace Stilldisk.Format;

/// <summary>
/// Chunk accounting for a partition write operation.
/// </summary>
/// <param name="ReusedChunks">Chunks reused from the destination chunk pool or parent backup without re-compression.</param>
/// <param name="NewChunks">Chunks newly compressed and written during the operation.</param>
/// <param name="BytesWrittenCompressed">Compressed byte count for newly compressed chunks only (excludes verified parent copies and locally deduplicated chunks).</param>
public sealed record ChunkWriteStats(
    int ReusedChunks,
    int NewChunks,
    long BytesWrittenCompressed);

public sealed record PartitionWriteResult(
    PartitionInfo Partition,
    ChunkWriteStats Stats);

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

    /// <summary>
    /// Normalizes a backup directory path for equality comparisons across Windows device and UNC prefixes.
    /// Note: directory junctions, symlinks, and Windows 8.3 short names are not resolved.
    /// </summary>
    public static string NormalizeComparisonPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string normalized = path;
        if (OperatingSystem.IsWindows())
        {
            normalized = normalized.Replace('/', '\\');

            if (normalized.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                normalized = @"\\" + normalized[8..];
            }
            else if (normalized.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                     normalized.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                string remainder = normalized[4..];
                if (remainder.Length >= 2 &&
                    char.IsAsciiLetter(remainder[0]) &&
                    remainder[1] == ':' &&
                    (remainder.Length == 2 || remainder[2] == '\\'))
                {
                    normalized = remainder;
                }
            }
        }

        normalized = Path.GetFullPath(normalized);
        string? root = Path.GetPathRoot(normalized);
        int rootLength = root?.Length ?? 0;

        while (normalized.Length > rootLength &&
               (normalized[^1] == Path.DirectorySeparatorChar ||
                normalized[^1] == Path.AltDirectorySeparatorChar))
        {
            normalized = normalized[..^1];
        }

        return normalized;
    }

    /// <summary>
    /// Returns true when two paths refer to the same backup directory after prefix and separator normalization.
    /// Note: directory junctions, symlinks, and Windows 8.3 short names are not resolved.
    /// </summary>
    public static bool AreSameBackupDirectory(string firstDir, string secondDir)
    {
        string normalizedFirst = NormalizeComparisonPath(firstDir);
        string normalizedSecond = NormalizeComparisonPath(secondDir);
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(normalizedFirst, normalizedSecond, comparison);
    }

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
        PartitionWriteResult result = await WritePartitionAsync(
                backupDir,
                partition,
                source,
                chunkSizeBytes,
                parentBackupDir: null,
                ct)
            .ConfigureAwait(false);
        return result.Partition;
    }

    public static async Task<PartitionWriteResult> WritePartitionAsync(
        string backupDir,
        PartitionInfo partition,
        Stream source,
        int chunkSizeBytes,
        string? parentBackupDir,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDir);
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSizeBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(partition.SizeBytes);

        string? fullParentBackupDir = null;
        if (parentBackupDir is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(parentBackupDir);
            if (AreSameBackupDirectory(backupDir, parentBackupDir))
            {
                throw new InvalidOperationException(
                    "Parent backup directory must not be the same as the destination directory.");
            }

            fullParentBackupDir = Path.GetFullPath(parentBackupDir);
            if (!Directory.Exists(fullParentBackupDir))
            {
                throw new DirectoryNotFoundException(
                    $"Parent backup directory not found: '{fullParentBackupDir}'.");
            }

            BackupManifest parentManifest = await ReadManifestAsync(fullParentBackupDir, ct).ConfigureAwait(false);
            if (parentManifest.ChunkSizeBytes != chunkSizeBytes)
            {
                throw new InvalidDataException(
                    $"Parent backup chunk size ({parentManifest.ChunkSizeBytes}) does not match requested chunk size ({chunkSizeBytes}).");
            }
        }

        byte[] buffer = new byte[chunkSizeBytes];
        List<ChunkRef> chunks = [];
        long totalRawBytes = 0;
        int reusedChunks = 0;
        int newChunks = 0;
        long bytesWrittenCompressed = 0;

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
                (compressedLength, _) = await ReadAndVerifyExistingChunkFileAsync(
                        chunkPath,
                        hash,
                        rawLength,
                        decompressor,
                        label: "Existing",
                        retainCompressedBytes: false,
                        ct)
                    .ConfigureAwait(false);
                reusedChunks = checked(reusedChunks + 1);
            }
            else if (fullParentBackupDir is not null &&
                     TryGetExistingParentChunkPath(fullParentBackupDir, hash, out string parentChunkPath))
            {
                byte[]? parentCompressed;
                (compressedLength, parentCompressed) = await ReadAndVerifyExistingChunkFileAsync(
                        parentChunkPath,
                        hash,
                        rawLength,
                        decompressor,
                        label: "Parent",
                        retainCompressedBytes: true,
                        ct)
                    .ConfigureAwait(false);
                string chunkDir = Path.GetDirectoryName(chunkPath)
                    ?? throw new InvalidOperationException($"Unable to resolve directory for '{chunkPath}'.");
                Directory.CreateDirectory(chunkDir);
                await WriteFileAtomicallyAsync(chunkPath, parentCompressed!, ct).ConfigureAwait(false);
                reusedChunks = checked(reusedChunks + 1);
            }
            else
            {
                byte[] compressed = compressor.Wrap(rawSlice.Span).ToArray();
                string chunkDir = Path.GetDirectoryName(chunkPath)
                    ?? throw new InvalidOperationException($"Unable to resolve directory for '{chunkPath}'.");
                Directory.CreateDirectory(chunkDir);
                await WriteFileAtomicallyAsync(chunkPath, compressed, ct).ConfigureAwait(false);
                compressedLength = compressed.Length;
                newChunks = checked(newChunks + 1);
                bytesWrittenCompressed = checked(bytesWrittenCompressed + compressedLength);
            }

            chunks.Add(new ChunkRef
            {
                Hash = hash,
                RawLength = rawLength,
                CompressedLength = compressedLength,
            });
            totalRawBytes = nextTotalRawBytes;
        }

        PartitionInfo writtenPartition = partition with
        {
            Chunks = chunks,
            ContentLengthBytes = totalRawBytes,
        };
        ChunkWriteStats stats = new(reusedChunks, newChunks, bytesWrittenCompressed);
        return new PartitionWriteResult(writtenPartition, stats);
    }

    public static Task WriteManifestAsync(
        string backupDir,
        BackupManifest manifest,
        CancellationToken ct = default)
    {
        return WriteManifestAsync(backupDir, manifest, overwrite: true, ct);
    }

    public static async Task WriteManifestAsync(
        string backupDir,
        BackupManifest manifest,
        bool overwrite,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDir);
        FormatValidator.ValidateAndThrow(manifest);

        Directory.CreateDirectory(backupDir);
        string manifestPath = Path.Combine(backupDir, ManifestFileName);
        if (Directory.Exists(manifestPath))
        {
            throw new InvalidDataException($"Manifest path '{manifestPath}' is a directory, not a file.");
        }

        if (!overwrite && File.Exists(manifestPath))
        {
            throw new InvalidOperationException(
                $"Refusing to overwrite existing backup at '{backupDir}' because '{ManifestFileName}' already exists.");
        }

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        await WriteFileAtomicallyAsync(manifestPath, jsonBytes, overwrite, ct).ConfigureAwait(false);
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

    private static bool TryGetExistingParentChunkPath(
        string parentBackupDir,
        string hash,
        out string parentChunkPath)
    {
        parentChunkPath = GetChunkPath(parentBackupDir, hash);
        if (Directory.Exists(parentChunkPath))
        {
            throw new InvalidDataException(
                $"Parent chunk path '{parentChunkPath}' is a directory, not a file.");
        }

        return File.Exists(parentChunkPath);
    }

    private static async Task<(long CompressedLength, byte[]? CompressedBytes)> ReadAndVerifyExistingChunkFileAsync(
        string chunkPath,
        string hash,
        int rawLength,
        Decompressor decompressor,
        string label,
        bool retainCompressedBytes,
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
                    $"{label} chunk '{hash}' has invalid compressed length {length} (max {maxCompressed}).");
            }

            int expectedLength = (int)length;
            if (retainCompressedBytes)
            {
                byte[] compressed = await ReadStreamExactlyWithEofCheckAsync(stream, expectedLength, ct)
                    .ConfigureAwait(false);
                _ = DecompressAndVerifyChunk(hash, rawLength, compressed, decompressor);
                return (length, compressed);
            }

            byte[] pooled = ArrayPool<byte>.Shared.Rent(expectedLength);
            try
            {
                Memory<byte> slice = pooled.AsMemory(0, expectedLength);
                await ReadStreamExactlyWithEofCheckAsync(stream, slice, ct).ConfigureAwait(false);
                _ = DecompressAndVerifyChunk(hash, rawLength, slice.Span, decompressor);
                return (length, null);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pooled);
            }
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"{label} chunk '{hash}' failed integrity check: {ex.Message}", ex);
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
        await ReadStreamExactlyWithEofCheckAsync(stream, buffer, ct).ConfigureAwait(false);
        return buffer;
    }

    private static async Task ReadStreamExactlyWithEofCheckAsync(
        FileStream stream,
        Memory<byte> buffer,
        CancellationToken ct)
    {
        await stream.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);

        byte[] extra = new byte[1];
        int trailingRead = await stream.ReadAsync(extra, ct).ConfigureAwait(false);
        if (trailingRead != 0)
        {
            throw new InvalidDataException($"chunk file grew beyond expected length {buffer.Length}.");
        }
    }

    private static byte[] DecompressAndVerifyChunk(
        string expectedHash,
        int expectedRawLength,
        ReadOnlySpan<byte> compressed,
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

    private static Task WriteFileAtomicallyAsync(
        string destinationPath,
        ReadOnlyMemory<byte> content,
        CancellationToken ct)
    {
        return WriteFileAtomicallyAsync(destinationPath, content, overwrite: true, ct);
    }

    private static async Task WriteFileAtomicallyAsync(
        string destinationPath,
        ReadOnlyMemory<byte> content,
        bool overwrite,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        string directory = Path.GetDirectoryName(destinationPath)
            ?? throw new InvalidOperationException($"Unable to resolve directory for '{destinationPath}'.");
        string tempPath = Path.Combine(directory, $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            FileStream stream = new(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true);

            Exception? primaryError = null;
            Exception? disposeError = null;
            try
            {
                await stream.WriteAsync(content, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            catch (Exception ex)
            {
                primaryError = ex;
                throw;
            }
            finally
            {
                // Close the OS handle before any temp-file cleanup runs on Windows,
                // without letting a flush-on-dispose error mask the primary write error.
                try
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    disposeError = ex;
                }
            }

            if (primaryError is null && disposeError is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(disposeError).Throw();
            }

            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, destinationPath, overwrite: overwrite);
        }
        catch
        {
            TryDeleteTempFile(tempPath);
            throw;
        }
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            File.Delete(tempPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Preserve the primary error instead of masking it with a cleanup failure.
        }
    }
}
