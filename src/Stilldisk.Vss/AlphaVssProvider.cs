using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Alphaleonis.Win32.Vss;

namespace Stilldisk.Vss;

/// <summary>
/// Implements <see cref="IVssProvider"/> using AlphaVSS on a dedicated MTA worker thread.
/// </summary>
public sealed class AlphaVssProvider(Action<Exception>? onCleanupError = null) : IVssProvider
{
    public const string ImplementationName = "AlphaVSS";
    private static readonly TimeSpan DefaultTeardownTimeout = TimeSpan.FromSeconds(30);

    public VssProbeResult Probe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new VssProbeResult(
                IsAvailable: false,
                Details: "VSS requires Windows.",
                ImplementationName: ImplementationName);
        }

        try
        {
            IVssFactory factory = VssFactoryProvider.Default.GetVssFactory();
            var assemblyName = factory.GetType().Assembly.GetName();
            string assemblyVersion = assemblyName.Version?.ToString() ?? "unknown";
            string details =
                $"Loaded {factory.GetType().FullName} from {assemblyName.Name ?? "unknown"} ({assemblyVersion}) on " +
                $".NET {Environment.Version} ({RuntimeInformation.ProcessArchitecture}).";

            return new VssProbeResult(
                IsAvailable: true,
                Details: details,
                ImplementationName: ImplementationName);
        }
        catch (Exception ex) when (ex is
            BadImageFormatException or
            COMException or
            DllNotFoundException or
            FileLoadException or
            FileNotFoundException or
            InvalidOperationException or
            MissingMethodException or
            NotSupportedException or
            PlatformNotSupportedException or
            TypeInitializationException or
            TypeLoadException or
            UnauthorizedAccessException or
            VssException or
            Win32Exception)
        {
            return new VssProbeResult(
                IsAvailable: false,
                Details: $"Failed to load AlphaVSS on .NET {Environment.Version} ({RuntimeInformation.ProcessArchitecture}): " +
                         $"{ex.GetType().Name}: {ex.Message}",
                ImplementationName: ImplementationName);
        }
    }

    public async Task<IVssSnapshotHandle> CreateSnapshotAsync(
        string volumePath,
        VssBackupMode backupMode = VssBackupMode.Full,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string normalizedVolume = VssPathHelper.NormalizeVolumePath(volumePath);

        if (!IsElevated())
        {
            throw new UnauthorizedAccessException(
                "Administrator privileges are required to create a VSS snapshot.");
        }

        MtaExecutor mta = new();
        bool transferred = false;

        try
        {
            (IVssBackupComponents components, Guid snapshotId, string devicePath, DateTimeOffset createdUtc) =
                await mta.RunAsync(() =>
                    CreateSnapshotOnMtaThread(normalizedVolume, backupMode, onCleanupError, cancellationToken))
                    .ConfigureAwait(false);

            transferred = true;
            return new AlphaVssSnapshotHandle(
                mta,
                components,
                snapshotId,
                normalizedVolume,
                devicePath,
                createdUtc,
                onCleanupError,
                DefaultTeardownTimeout);
        }
        finally
        {
            if (!transferred)
            {
                mta.Dispose();
            }
        }
    }

    private static (IVssBackupComponents Components, Guid SnapshotId, string DevicePath, DateTimeOffset CreatedUtc)
        CreateSnapshotOnMtaThread(
            string normalizedVolume,
            VssBackupMode backupMode,
            Action<Exception>? onCleanupError,
            CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IVssFactory factory = VssFactoryProvider.Default.GetVssFactory();
        IVssBackupComponents components = factory.CreateVssBackupComponents();

        bool writerMetadataGathered = false;
        bool snapshotSetStarted = false;
        Guid snapshotId = Guid.Empty;
        bool transferred = false;

        try
        {
            components.InitializeForBackup(null);

            bool isFullBackup = backupMode == VssBackupMode.Full;
            components.SetBackupState(
                selectComponents: false,
                backupBootableSystemState: isFullBackup,
                backupType: isFullBackup ? VssBackupType.Full : VssBackupType.Copy,
                partialFileSupport: false);
            components.SetContext(VssSnapshotContext.Backup);

            cancellationToken.ThrowIfCancellationRequested();
            components.GatherWriterMetadata();
            writerMetadataGathered = true;

            cancellationToken.ThrowIfCancellationRequested();
            _ = components.StartSnapshotSet();
            snapshotSetStarted = true;

            snapshotId = components.AddToSnapshotSet(normalizedVolume);

            cancellationToken.ThrowIfCancellationRequested();
            components.PrepareForBackup();

            cancellationToken.ThrowIfCancellationRequested();
            components.DoSnapshotSet();

            VssSnapshotProperties properties = components.GetSnapshotProperties(snapshotId);
            if (string.IsNullOrWhiteSpace(properties.SnapshotDeviceObject))
            {
                throw new InvalidOperationException(
                    $"VSS snapshot {snapshotId} for volume '{normalizedVolume}' returned an empty device path.");
            }

            DateTimeOffset createdUtc = NormalizeTimestampUtc(properties.CreationTimestamp);

            transferred = true;
            return (components, snapshotId, properties.SnapshotDeviceObject, createdUtc);
        }
        finally
        {
            if (!transferred)
            {
                CleanupFailedSnapshot(components, snapshotId, snapshotSetStarted, writerMetadataGathered, onCleanupError);
            }
        }
    }

    private static bool IsElevated()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        WindowsPrincipal principal = new(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static DateTimeOffset NormalizeTimestampUtc(DateTime timestamp)
    {
        if (timestamp == default)
        {
            return DateTimeOffset.UtcNow;
        }

        return timestamp.Kind == DateTimeKind.Unspecified
            ? new DateTimeOffset(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc))
            : new DateTimeOffset(timestamp).ToUniversalTime();
    }

    private static void CleanupFailedSnapshot(
        IVssBackupComponents components,
        Guid snapshotId,
        bool snapshotSetStarted,
        bool writerMetadataGathered,
        Action<Exception>? onCleanupError)
    {
        if (snapshotSetStarted)
        {
            RunBestEffort(components.AbortBackup, onCleanupError);
        }

        if (snapshotId != Guid.Empty)
        {
            RunBestEffort(() => components.DeleteSnapshot(snapshotId, forceDelete: false), onCleanupError);
        }

        if (writerMetadataGathered)
        {
            RunBestEffort(components.FreeWriterMetadata, onCleanupError);
        }

        RunBestEffort(components.Dispose, onCleanupError);
    }

    private static void RunBestEffort(Action action, Action<Exception>? onCleanupError)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is
            COMException or
            InvalidOperationException or
            IOException or
            ObjectDisposedException or
            VssException ||
            ex.GetType() == typeof(SystemException))
        {
            onCleanupError?.Invoke(ex);
        }
    }

    private sealed class MtaExecutor : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly BlockingCollection<Action> _queue = [];
        private readonly Thread _thread;
        private bool _disposed;

        public MtaExecutor()
        {
            _thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = "Stilldisk.Vss.MtaWorker",
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        public Task RunAsync(Action action)
        {
            TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Enqueue(() =>
            {
                try
                {
                    action();
                    tcs.SetResult();
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            });
            return tcs.Task;
        }

        public Task<T> RunAsync<T>(Func<T> func)
        {
            TaskCompletionSource<T> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Enqueue(() =>
            {
                try
                {
                    tcs.SetResult(func());
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            });
            return tcs.Task;
        }

        private void Enqueue(Action work)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                _queue.Add(work);
            }
        }

        private void RunLoop()
        {
            foreach (Action work in _queue.GetConsumingEnumerable())
            {
                work();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _queue.CompleteAdding();
            }

            if (Thread.CurrentThread != _thread && _thread.IsAlive)
            {
                if (_thread.Join(TimeSpan.FromSeconds(5)))
                {
                    _queue.Dispose();
                }
            }
        }
    }

    private sealed class AlphaVssSnapshotHandle(
        MtaExecutor mta,
        IVssBackupComponents components,
        Guid snapshotId,
        string volumePath,
        string snapshotDevicePath,
        DateTimeOffset createdUtc,
        Action<Exception>? onCleanupError,
        TimeSpan teardownTimeout) : IVssSnapshotHandle
    {
        private readonly Lock _disposeLock = new();
        private Task? _disposeTask;
        private int _backupCompleted;

        public Guid SnapshotId { get; } = snapshotId;

        public string VolumePath { get; } = volumePath;

        public string SnapshotDevicePath { get; } = snapshotDevicePath;

        public DateTimeOffset CreatedUtc { get; } = createdUtc;

        public Task CompleteBackupAsync(CancellationToken cancellationToken = default)
        {
            lock (_disposeLock)
            {
                ObjectDisposedException.ThrowIf(_disposeTask is not null, this);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (Volatile.Read(ref _backupCompleted) != 0)
            {
                return Task.CompletedTask;
            }

            return mta.RunAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _backupCompleted) != 0)
                {
                    return;
                }

                components.BackupComplete();
                Volatile.Write(ref _backupCompleted, 1);
            });
        }

        public void Dispose()
        {
            GetOrStartDisposeTask().GetAwaiter().GetResult();
        }

        public ValueTask DisposeAsync()
        {
            return new ValueTask(GetOrStartDisposeTask());
        }

        private Task GetOrStartDisposeTask()
        {
            lock (_disposeLock)
            {
                _disposeTask ??= TeardownAsync();
                return _disposeTask;
            }
        }

        private async Task TeardownAsync()
        {
            using CancellationTokenSource timeoutCts = new(teardownTimeout);
            try
            {
                Task teardownWork = mta.RunAsync(() =>
                {
                    if (Volatile.Read(ref _backupCompleted) == 0)
                    {
                        RunBestEffort(components.AbortBackup, onCleanupError);
                    }

                    RunBestEffort(() => components.DeleteSnapshot(SnapshotId, forceDelete: false), onCleanupError);
                    RunBestEffort(components.FreeWriterMetadata, onCleanupError);
                    RunBestEffort(components.Dispose, onCleanupError);
                });

                await teardownWork.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                onCleanupError?.Invoke(new TimeoutException(
                    $"VSS snapshot teardown timed out after {teardownTimeout.TotalSeconds:F0} seconds.",
                    ex));
            }
            catch (ObjectDisposedException ex)
            {
                onCleanupError?.Invoke(ex);
            }
            finally
            {
                mta.Dispose();
            }
        }
    }
}

/// <summary>
/// Runs a Milestone 0 VSS probe and copy-mode snapshot lifecycle check inside a Windows test VM.
/// </summary>
public static class AlphaVssSmokeProbe
{
    public static async Task<VssSmokeResult> RunAsync(
        IVssProvider provider,
        string volumePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);

        VssProbeResult probe = provider.Probe();
        if (!probe.IsAvailable)
        {
            return new VssSmokeResult(
                Probe: probe,
                Succeeded: false,
                SnapshotId: null,
                SnapshotDevicePath: null,
                Details: $"Probe failed: {probe.Details}");
        }

        await using IVssSnapshotHandle handle = await provider
            .CreateSnapshotAsync(volumePath, VssBackupMode.Copy, cancellationToken)
            .ConfigureAwait(false);

        bool valid = handle.SnapshotId != Guid.Empty &&
                     !string.IsNullOrWhiteSpace(handle.SnapshotDevicePath);

        string details = valid
            ? $"Created and verified snapshot {handle.SnapshotId} for '{handle.VolumePath}'."
            : $"Snapshot handle returned incomplete metadata for '{handle.VolumePath}'.";

        return new VssSmokeResult(
            Probe: probe,
            Succeeded: valid,
            SnapshotId: handle.SnapshotId,
            SnapshotDevicePath: handle.SnapshotDevicePath,
            Details: details);
    }
}
