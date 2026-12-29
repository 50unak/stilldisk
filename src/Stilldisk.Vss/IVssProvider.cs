namespace Stilldisk.Vss;

/// <summary>
/// Selects the VSS backup type requested for a snapshot.
/// </summary>
public enum VssBackupMode
{
    Full,
    Copy,
}

/// <summary>
/// Represents an active VSS snapshot that must be disposed after backup capture.
/// </summary>
public interface IVssSnapshotHandle : IAsyncDisposable, IDisposable
{
    Guid SnapshotId { get; }

    string VolumePath { get; }

    string SnapshotDevicePath { get; }

    DateTimeOffset CreatedUtc { get; }

    /// <summary>
    /// Signals VSS writers that the backup succeeded.
    /// If not called before disposal, disposal aborts the backup instead.
    /// </summary>
    Task CompleteBackupAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Describes whether a VSS provider can load on the current runtime and OS.
/// </summary>
public sealed record VssProbeResult(
    bool IsAvailable,
    string Details,
    string ImplementationName);

/// <summary>
/// Describes the outcome of a Milestone 0 VSS smoke check.
/// </summary>
public sealed record VssSmokeResult(
    VssProbeResult Probe,
    bool Succeeded,
    Guid? SnapshotId,
    string? SnapshotDevicePath,
    string Details);

/// <summary>
/// Abstracts Volume Shadow Copy Service operations behind a testable boundary.
/// </summary>
public interface IVssProvider
{
    VssProbeResult Probe();

    Task<IVssSnapshotHandle> CreateSnapshotAsync(
        string volumePath,
        VssBackupMode backupMode = VssBackupMode.Full,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Normalizes and validates Windows drive volume root paths for VSS operations.
/// </summary>
public static class VssPathHelper
{
    public static string NormalizeVolumePath(string? volumePath)
    {
        if (string.IsNullOrWhiteSpace(volumePath))
        {
            throw new ArgumentException("Volume path must not be empty.", nameof(volumePath));
        }

        foreach (char ch in volumePath)
        {
            if (char.IsControl(ch))
            {
                throw new ArgumentException(
                    "Control characters are not allowed in volume path.",
                    nameof(volumePath));
            }
        }

        ReadOnlySpan<char> trimmed = volumePath.AsSpan().Trim(' ');

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"UNC or device path '{volumePath}' is not supported. Use a local drive root such as 'C:\\'.",
                nameof(volumePath));
        }

        if (trimmed.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Path traversal is not allowed in volume path '{volumePath}'.",
                nameof(volumePath));
        }

        bool isSingleLetter = trimmed.Length == 1 && char.IsAsciiLetter(trimmed[0]);
        bool isLetterColon = trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':';
        bool isLetterColonBackslash = trimmed.Length == 3 &&
                                      char.IsAsciiLetter(trimmed[0]) &&
                                      trimmed[1] == ':' &&
                                      trimmed[2] == '\\';

        if (!isSingleLetter && !isLetterColon && !isLetterColonBackslash)
        {
            throw new ArgumentException(
                $"Invalid volume path '{volumePath}'. Expected a local drive root such as 'C', 'C:', or 'C:\\'.",
                nameof(volumePath));
        }

        return $"{char.ToUpperInvariant(trimmed[0])}:\\";
    }
}
