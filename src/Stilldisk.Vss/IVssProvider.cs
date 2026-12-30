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
/// Represents an active multi-volume VSS snapshot set captured at a single point in time.
/// Individual <see cref="IVssSnapshotHandle"/> entries in <see cref="Snapshots"/> do not
/// independently own the underlying VSS session: do not call
/// <see cref="IVssSnapshotHandle.CompleteBackupAsync"/> on a member handle (it throws
/// <see cref="InvalidOperationException"/>), and disposing a member handle is a no-op.
/// Always call <see cref="CompleteBackupAsync"/> and dispose on this owning set handle.
/// </summary>
public interface IVssSnapshotSetHandle : IAsyncDisposable, IDisposable
{
    IReadOnlyList<IVssSnapshotHandle> Snapshots { get; }

    /// <summary>
    /// Signals VSS writers that the backup succeeded for the entire snapshot set.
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

    /// <summary>
    /// Creates an atomic snapshot set covering all specified local volumes at a single point in time.
    /// Providers that only implement <see cref="CreateSnapshotAsync"/> support a single volume
    /// via a wrapping adapter and throw <see cref="NotSupportedException"/> for multiple volumes.
    /// </summary>
    async Task<IVssSnapshotSetHandle> CreateSnapshotSetAsync(
        IReadOnlyList<string> volumePaths,
        VssBackupMode backupMode = VssBackupMode.Full,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<string> normalized = VssPathHelper.NormalizeUniqueVolumePaths(volumePaths);

        if (normalized.Count > 1)
        {
            throw new NotSupportedException(
                $"VSS provider '{Probe().ImplementationName}' does not support multi-volume atomic snapshot sets.");
        }

        IVssSnapshotHandle handle = await CreateSnapshotAsync(
            normalized[0],
            backupMode,
            cancellationToken).ConfigureAwait(false);

        return new SingleSnapshotSetAdapter(handle);
    }
}

/// <summary>
/// Non-owning projection of one snapshot inside an <see cref="IVssSnapshotSetHandle"/>.
/// Completion and disposal are managed exclusively by the owning set handle.
/// </summary>
internal sealed class SetMemberSnapshotHandle(
    Guid snapshotId,
    string volumePath,
    string snapshotDevicePath,
    DateTimeOffset createdUtc) : IVssSnapshotHandle
{
    public Guid SnapshotId { get; } = snapshotId;

    public string VolumePath { get; } = volumePath;

    public string SnapshotDevicePath { get; } = snapshotDevicePath;

    public DateTimeOffset CreatedUtc { get; } = createdUtc;

    public Task CompleteBackupAsync(CancellationToken cancellationToken = default)
    {
        throw new InvalidOperationException(
            $"Snapshot '{VolumePath}' belongs to a snapshot set. Call CompleteBackupAsync on the owning IVssSnapshotSetHandle instead.");
    }

    public void Dispose()
    {
        // Ownership stays with the parent IVssSnapshotSetHandle.
    }

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Adapts a single-volume <see cref="IVssSnapshotHandle"/> to <see cref="IVssSnapshotSetHandle"/>
/// for providers that do not override <see cref="IVssProvider.CreateSnapshotSetAsync"/>.
/// </summary>
internal sealed class SingleSnapshotSetAdapter : IVssSnapshotSetHandle
{
    private readonly Lock _disposeLock = new();
    private readonly IVssSnapshotHandle _inner;
    private Task? _disposeTask;

    public SingleSnapshotSetAdapter(IVssSnapshotHandle inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        Snapshots =
        [
            new SetMemberSnapshotHandle(
                inner.SnapshotId,
                inner.VolumePath,
                inner.SnapshotDevicePath,
                inner.CreatedUtc),
        ];
    }

    public IReadOnlyList<IVssSnapshotHandle> Snapshots { get; }

    public Task CompleteBackupAsync(CancellationToken cancellationToken = default)
    {
        lock (_disposeLock)
        {
            ObjectDisposedException.ThrowIf(_disposeTask is not null, this);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return _inner.CompleteBackupAsync(cancellationToken);
    }

    public void Dispose()
    {
        TaskCompletionSource? tcs = null;
        Task pending;
        lock (_disposeLock)
        {
            if (_disposeTask is not null)
            {
                pending = _disposeTask;
            }
            else
            {
                tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposeTask = tcs.Task;
                pending = tcs.Task;
            }
        }

        if (tcs is not null)
        {
            try
            {
                _inner.Dispose();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
                // Mark faulted task observed because the first caller rethrows synchronously below;
                // subsequent callers still observe the fault when awaiting/getting the result.
                _ = tcs.Task.Exception;
                throw;
            }

            return;
        }

        pending.GetAwaiter().GetResult();
    }

    public ValueTask DisposeAsync()
    {
        Task disposeTask;
        lock (_disposeLock)
        {
            _disposeTask ??= DisposeInnerAsync();
            disposeTask = _disposeTask;
        }

        return new ValueTask(disposeTask);
    }

    private async Task DisposeInnerAsync()
    {
        await _inner.DisposeAsync().ConfigureAwait(false);
    }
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

    internal static IReadOnlyList<string> NormalizeUniqueVolumePaths(IReadOnlyList<string>? volumePaths)
    {
        ArgumentNullException.ThrowIfNull(volumePaths);

        if (volumePaths.Count == 0)
        {
            throw new ArgumentException("At least one volume path must be specified.", nameof(volumePaths));
        }

        string[] normalized = new string[volumePaths.Count];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < volumePaths.Count; i++)
        {
            string entry = NormalizeVolumePath(volumePaths[i]);
            if (!seen.Add(entry))
            {
                throw new ArgumentException(
                    $"Duplicate volume path '{entry}' was specified.",
                    nameof(volumePaths));
            }

            normalized[i] = entry;
        }

        return normalized;
    }
}
