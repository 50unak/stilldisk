using System.Buffers;
using ZstdSharp;

namespace Stilldisk.Format;

public static class FormatValidator
{
    private static readonly SearchValues<char> LowercaseHexChars = SearchValues.Create("0123456789abcdef");
    private static readonly SearchValues<char> HexChars = SearchValues.Create("0123456789abcdefABCDEF");

    public static bool IsValidHash(string? hash)
    {
        return hash is { Length: 64 } && hash.AsSpan().IndexOfAnyExcept(LowercaseHexChars) < 0;
    }

    public static bool IsValidGptAttributes(string? value)
    {
        if (value is null || value.Length < 3 || value.Length > 18)
        {
            return false;
        }

        if (value[0] != '0' || (value[1] != 'x' && value[1] != 'X'))
        {
            return false;
        }

        return value.AsSpan(2).IndexOfAnyExcept(HexChars) < 0;
    }

    public static long GetMaxCompressedLength(int rawLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rawLength);
        ulong bound = Compressor.GetCompressBoundLong((ulong)rawLength);
        return bound > long.MaxValue ? long.MaxValue : (long)bound;
    }

    public static IReadOnlyList<string> ValidateManifest(BackupManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        List<string> errors = [];

        if (manifest.SchemaVersion != BackupManifest.CurrentSchemaVersion)
        {
            errors.Add(
                $"Unsupported schema version {manifest.SchemaVersion}. Expected {BackupManifest.CurrentSchemaVersion}.");
        }

        if (string.IsNullOrWhiteSpace(manifest.BackupId))
        {
            errors.Add("BackupId must not be empty.");
        }

        if (manifest.CreatedUtc == default)
        {
            errors.Add("CreatedUtc must be set.");
        }
        else if (manifest.CreatedUtc.Offset != TimeSpan.Zero)
        {
            errors.Add("CreatedUtc must use UTC offset (+00:00).");
        }

        if (manifest.ChunkSizeBytes <= 0)
        {
            errors.Add("ChunkSizeBytes must be greater than zero.");
        }

        if (manifest.Sequence is <= 0)
        {
            errors.Add("Sequence must be greater than zero when specified.");
        }

        if (manifest.Disk is null)
        {
            errors.Add("Disk must not be null.");
            return errors;
        }

        if (manifest.Disk.SizeBytes < 0)
        {
            errors.Add("Disk.SizeBytes must not be negative.");
        }

        if (manifest.Disk.SectorSizeBytes <= 0)
        {
            errors.Add("Disk.SectorSizeBytes must be greater than zero.");
        }

        if (manifest.Disk.GptDiskId is null)
        {
            errors.Add("Disk.GptDiskId must not be null.");
        }

        if (manifest.Disk.Model is null)
        {
            errors.Add("Disk.Model must not be null.");
        }

        if (manifest.Partitions is null)
        {
            errors.Add("Partitions must not be null.");
            return errors;
        }

        HashSet<int> seenIndices = [];
        HashSet<string> seenPartitionIds = new(StringComparer.OrdinalIgnoreCase);
        List<(long Start, long End, int Index)> extents = [];

        foreach (PartitionInfo? partition in manifest.Partitions)
        {
            ValidatePartition(partition, manifest.Disk.SizeBytes, manifest.ChunkSizeBytes, errors);

            if (partition is null)
            {
                continue;
            }

            if (partition.Index >= 0 && !seenIndices.Add(partition.Index))
            {
                errors.Add($"Partition {partition.Index}: duplicate partition Index.");
            }

            if (!string.IsNullOrWhiteSpace(partition.GptPartitionId) &&
                !seenPartitionIds.Add(partition.GptPartitionId))
            {
                errors.Add($"Partition {partition.Index}: duplicate GptPartitionId '{partition.GptPartitionId}'.");
            }

            if (partition.StartOffsetBytes >= 0 &&
                partition.SizeBytes > 0 &&
                partition.SizeBytes <= long.MaxValue - partition.StartOffsetBytes)
            {
                extents.Add((partition.StartOffsetBytes, partition.StartOffsetBytes + partition.SizeBytes, partition.Index));
            }
        }

        extents.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        for (int i = 1; i < extents.Count; i++)
        {
            var previous = extents[i - 1];
            var current = extents[i];
            if (current.Start < previous.End)
            {
                errors.Add(
                    $"Partition {current.Index} overlaps partition {previous.Index} " +
                    $"([{current.Start}, {current.End}) vs [{previous.Start}, {previous.End})).");
            }
        }

        return errors;
    }

    public static void ValidateAndThrow(BackupManifest manifest)
    {
        IReadOnlyList<string> errors = ValidateManifest(manifest);
        if (errors.Count > 0)
        {
            throw new InvalidDataException(string.Join(" ", errors));
        }
    }

    public static void ValidateChunkHash(string? hash)
    {
        if (!IsValidHash(hash))
        {
            throw new InvalidDataException($"Invalid chunk hash '{hash}'. Expected 64 lowercase hex characters.");
        }
    }

    private static void ValidatePartition(
        PartitionInfo? partition,
        long diskSizeBytes,
        int chunkSizeBytes,
        List<string> errors)
    {
        if (partition is null)
        {
            errors.Add("Partition entry must not be null.");
            return;
        }

        string label = $"Partition {partition.Index}";

        if (partition.Index < 0)
        {
            errors.Add($"{label}: Index must not be negative.");
        }

        if (partition.GptPartitionId is null)
        {
            errors.Add($"{label}: GptPartitionId must not be null.");
        }

        if (partition.GptTypeId is null)
        {
            errors.Add($"{label}: GptTypeId must not be null.");
        }

        if (partition.Name is null)
        {
            errors.Add($"{label}: Name must not be null.");
        }

        if (partition.FileSystem is null)
        {
            errors.Add($"{label}: FileSystem must not be null.");
        }

        if (partition.GptAttributes is not null && !IsValidGptAttributes(partition.GptAttributes))
        {
            errors.Add(
                $"{label}: invalid GptAttributes '{partition.GptAttributes}'. Expected hex string matching 0x[0-9a-fA-F]{{1,16}}.");
        }

        if (partition.StartOffsetBytes < 0)
        {
            errors.Add($"{label}: StartOffsetBytes must not be negative.");
        }

        if (partition.SizeBytes < 0)
        {
            errors.Add($"{label}: SizeBytes must not be negative.");
        }

        if (diskSizeBytes >= 0 &&
            partition.StartOffsetBytes >= 0 &&
            partition.SizeBytes >= 0 &&
            (partition.StartOffsetBytes > diskSizeBytes || partition.SizeBytes > diskSizeBytes - partition.StartOffsetBytes))
        {
            errors.Add($"{label}: bounds exceed disk size {diskSizeBytes}.");
        }

        if (partition.ContentLengthBytes < 0)
        {
            errors.Add($"{label}: ContentLengthBytes must not be negative.");
        }

        if (partition.SizeBytes >= 0 && partition.ContentLengthBytes > partition.SizeBytes)
        {
            errors.Add($"{label}: ContentLengthBytes exceeds partition SizeBytes.");
        }

        if (partition.Chunks is null)
        {
            errors.Add($"{label}: Chunks must not be null.");
            return;
        }

        long totalChunkRawBytes = 0;
        bool allChunkLengthsValid = chunkSizeBytes > 0;

        for (int i = 0; i < partition.Chunks.Count; i++)
        {
            ChunkRef? chunk = partition.Chunks[i];
            if (chunk is null)
            {
                errors.Add($"{label} chunk {i}: entry must not be null.");
                allChunkLengthsValid = false;
                continue;
            }

            if (!IsValidHash(chunk.Hash))
            {
                errors.Add($"{label} chunk {i}: invalid hash '{chunk.Hash}'.");
            }

            if (chunk.RawLength <= 0)
            {
                errors.Add($"{label} chunk {i}: RawLength must be greater than zero.");
                allChunkLengthsValid = false;
            }
            else if (chunkSizeBytes > 0 && chunk.RawLength > chunkSizeBytes)
            {
                errors.Add($"{label} chunk {i}: RawLength exceeds ChunkSizeBytes.");
                allChunkLengthsValid = false;
            }
            else if (chunkSizeBytes > 0)
            {
                try
                {
                    totalChunkRawBytes = checked(totalChunkRawBytes + chunk.RawLength);
                }
                catch (OverflowException)
                {
                    errors.Add($"{label} chunk {i}: total chunk RawLength overflowed Int64.");
                    allChunkLengthsValid = false;
                }
            }

            if (chunk.CompressedLength <= 0)
            {
                errors.Add($"{label} chunk {i}: CompressedLength must be greater than zero.");
            }
            else if (chunk.RawLength > 0 && chunk.CompressedLength > GetMaxCompressedLength(chunk.RawLength))
            {
                errors.Add($"{label} chunk {i}: CompressedLength exceeds maximum Zstandard bound for RawLength {chunk.RawLength}.");
            }
        }

        if (allChunkLengthsValid &&
            partition.ContentLengthBytes >= 0 &&
            totalChunkRawBytes != partition.ContentLengthBytes)
        {
            errors.Add(
                $"{label}: sum of chunk RawLength ({totalChunkRawBytes}) does not match ContentLengthBytes ({partition.ContentLengthBytes}).");
        }
    }
}
