using System.Text;
using System.Text.Json;

namespace Stilldisk.Engine;

/// <summary>
/// Structured JSON-lines entry recording the outcome of one backup run.
/// </summary>
public sealed record BackupRunLogEntry
{
    public required DateTimeOffset TimestampUtc { get; init; }

    public required int ExitCode { get; init; }

    public required string SourceDiskIdentifier { get; init; }

    public required string DestinationDirectory { get; init; }

    public string? BackupDirectory { get; init; }

    public string? BackupId { get; init; }

    public string? ParentBackupDirectory { get; init; }

    public int ChunkCount { get; init; }

    public int ReusedChunkCount { get; init; }

    public int NewChunkCount { get; init; }

    public long TotalRawBytes { get; init; }

    public long TotalCompressedBytes { get; init; }

    public int PrunedCount { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];

    public string? Error { get; init; }

    public long ElapsedMs { get; init; }
}

/// <summary>
/// Appends newline-delimited JSON run history entries without a local database.
/// </summary>
public static class BackupRunLog
{
    private const int MaxAppendAttempts = 5;
    private const int ErrorSharingViolation = unchecked((int)0x80070020);
    private const int ErrorLockViolation = unchecked((int)0x80070021);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task AppendAsync(
        string logFilePath,
        BackupRunLogEntry entry,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logFilePath);
        ArgumentNullException.ThrowIfNull(entry);

        string fullPath = Path.GetFullPath(logFilePath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string line = JsonSerializer.Serialize(entry, JsonOptions) + "\n";
        byte[] bytes = Utf8NoBom.GetBytes(line);

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await using FileStream stream = new(
                    fullPath,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.Read,
                    bufferSize: 4096,
                    useAsync: true);
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (IOException ex) when (
                attempt < MaxAppendAttempts &&
                (ex.HResult == ErrorSharingViolation || ex.HResult == ErrorLockViolation))
            {
                await Task.Delay(attempt * 30, ct).ConfigureAwait(false);
            }
        }
    }
}
