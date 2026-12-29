using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Stilldisk.Vss;

/// <summary>
/// Implements <see cref="IVssProvider"/> directly over Windows' built-in vssapi.dll COM API
/// with no third-party or VC++ runtime dependency.
/// </summary>
public sealed class NativeVssProvider : IVssProvider
{
    public const string ImplementationName = "NativeVSS";

    internal const string VssApiDllName = "vssapi.dll";
    internal const string CreateBackupComponentsExport = "CreateVssBackupComponentsInternal";
    internal const string FreeSnapshotPropertiesExport = "VssFreeSnapshotPropertiesInternal";

    // From Windows SDK 10.0.26100.0 um/vsbackup.h and um/vss.h
    internal static readonly Guid BackupComponentsIid = new("665c1d5f-c218-414d-a05d-7fef5f9d5c86");
    internal static readonly Guid VssAsyncIid = new("507c37b4-cf5b-4e95-b0af-14eb9767467e");

    // From um/vss.h
    internal const int VssObjectSnapshot = 3;
    internal const int VssContextBackup = 0;
    internal const int VssBackupTypeFull = 1;
    internal const int VssBackupTypeCopy = 5;

    // From um/vsserror.h
    internal const int VssSAsyncPending = 0x00042309;
    internal const int VssSAsyncFinished = 0x0004230A;
    internal const int VssSAsyncCancelled = 0x0004230B;
    internal const int VssEObjectNotFound = unchecked((int)0x80042308);
    internal const int VssEWriterErrorTimeout = unchecked((int)0x800423F2);

    internal const int VssWriterStateCount = 16;

    private const uint CoinitMultithreaded = 0x0;
    private const int HrSOk = 0;
    private const int HrSFalse = 1;
    private const int HrRpcEChangedMode = unchecked((int)0x80010106);

    private static readonly TimeSpan DefaultAsyncTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan AsyncWaitSlice = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan DefaultTeardownTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxConfiguredTimeout = TimeSpan.FromHours(24);

    private static readonly Lazy<VssApiEntryPoints> CachedVssApi =
        new(LoadRequiredVssApi, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<Ole32EntryPoints> CachedOle32 =
        new(LoadRequiredOle32, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly Action<Exception>? _onCleanupError;
    private readonly TimeSpan _asyncTimeout;
    private readonly TimeSpan _teardownTimeout;

    public NativeVssProvider(
        Action<Exception>? onCleanupError = null,
        TimeSpan? asyncTimeout = null,
        TimeSpan? teardownTimeout = null)
    {
        _onCleanupError = onCleanupError;
        _asyncTimeout = ValidateTimeout(asyncTimeout ?? DefaultAsyncTimeout, nameof(asyncTimeout));
        _teardownTimeout = ValidateTimeout(teardownTimeout ?? DefaultTeardownTimeout, nameof(teardownTimeout));
    }

    internal TimeSpan AsyncTimeout => _asyncTimeout;

    internal TimeSpan TeardownTimeout => _teardownTimeout;

    public VssProbeResult Probe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new VssProbeResult(
                IsAvailable: false,
                Details: "VSS requires Windows.",
                ImplementationName: ImplementationName);
        }

        nint moduleHandle = IntPtr.Zero;
        try
        {
            if (!TryLoadVssApi(out moduleHandle, out _, out _, out string errorDetails))
            {
                return new VssProbeResult(
                    IsAvailable: false,
                    Details: errorDetails,
                    ImplementationName: ImplementationName);
            }

            string details =
                $"Loaded System32\\{VssApiDllName} and resolved {CreateBackupComponentsExport} + " +
                $"{FreeSnapshotPropertiesExport} on .NET {Environment.Version} ({RuntimeInformation.ProcessArchitecture}).";

            return new VssProbeResult(
                IsAvailable: true,
                Details: details,
                ImplementationName: ImplementationName);
        }
        catch (Exception ex) when (ex is
            BadImageFormatException or
            DllNotFoundException or
            EntryPointNotFoundException or
            InvalidOperationException or
            NotSupportedException or
            PlatformNotSupportedException or
            UnauthorizedAccessException)
        {
            return new VssProbeResult(
                IsAvailable: false,
                Details: $"Failed to probe {VssApiDllName} on .NET {Environment.Version} ({RuntimeInformation.ProcessArchitecture}): " +
                         $"{ex.GetType().Name}: {ex.Message}",
                ImplementationName: ImplementationName);
        }
        finally
        {
            if (moduleHandle != IntPtr.Zero)
            {
                NativeLibrary.Free(moduleHandle);
            }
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

        NativeVssSession session = await CreateSessionAsync(
            [normalizedVolume],
            backupMode,
            cancellationToken).ConfigureAwait(false);

        return new NativeVssSnapshotHandle(session, session.Snapshots[0]);
    }

    public async Task<IVssSnapshotSetHandle> CreateSnapshotSetAsync(
        IReadOnlyList<string> volumePaths,
        VssBackupMode backupMode = VssBackupMode.Full,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<string> normalizedVolumes = VssPathHelper.NormalizeUniqueVolumePaths(volumePaths);

        if (!IsElevated())
        {
            string target = normalizedVolumes.Count == 1 ? "a VSS snapshot" : "a VSS snapshot set";
            throw new UnauthorizedAccessException(
                $"Administrator privileges are required to create {target}.");
        }

        NativeVssSession session = await CreateSessionAsync(
            normalizedVolumes,
            backupMode,
            cancellationToken).ConfigureAwait(false);

        return new NativeVssSnapshotSetHandle(session);
    }

    private async Task<NativeVssSession> CreateSessionAsync(
        IReadOnlyList<string> normalizedVolumes,
        VssBackupMode backupMode,
        CancellationToken cancellationToken)
    {
        MtaExecutor mta = new("Stilldisk.Vss.NativeMtaWorker", ComApartmentScope.EnterMultithreaded);
        bool transferred = false;

        try
        {
            (IntPtr backupPtr, IReadOnlyList<SnapshotMetadata> snapshots) =
                await mta.RunAsync(() =>
                    CreateSnapshotSetOnMtaThread(
                        normalizedVolumes,
                        backupMode,
                        _asyncTimeout,
                        _onCleanupError,
                        cancellationToken))
                    .ConfigureAwait(false);

            transferred = true;
            return new NativeVssSession(
                mta,
                backupPtr,
                snapshots,
                _onCleanupError,
                _asyncTimeout,
                _teardownTimeout);
        }
        finally
        {
            if (!transferred)
            {
                mta.Dispose();
            }
        }
    }

    internal static DateTimeOffset NormalizeTimestampUtc(long fileTime)
    {
        if (fileTime <= 0)
        {
            return DateTimeOffset.UtcNow;
        }

        try
        {
            return new DateTimeOffset(DateTime.FromFileTimeUtc(fileTime));
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTimeOffset.UtcNow;
        }
    }

    internal static bool IsFailedWriterState(int status) =>
        status is < (int)VssWriterState.Unknown or >= (int)VssWriterState.FailedAtIdentify;

    internal static bool ShouldFailForWriterStatus(int status, int failureHr) =>
        IsFailedWriterState(status) || failureHr < 0;

    internal static string FormatWriterFailures(string phase, IReadOnlyList<VssWriterFailure> failures)
    {
        string details = string.Join(
            "; ",
            failures.Select(f =>
            {
                string name = string.IsNullOrWhiteSpace(f.WriterName) ? "<unknown writer>" : f.WriterName;
                return $"{name} (state={f.State}, hr=0x{f.FailureHResult:X8})";
            }));
        return $"VSS writer status check failed after {phase}: {details}.";
    }

    private static TimeSpan ValidateTimeout(TimeSpan timeout, string paramName)
    {
        if (timeout <= TimeSpan.Zero || timeout > MaxConfiguredTimeout)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                timeout,
                $"Timeout must be greater than zero and at most {MaxConfiguredTimeout}.");
        }

        return timeout;
    }

    private static (IntPtr BackupPtr, IReadOnlyList<SnapshotMetadata> Snapshots)
        CreateSnapshotSetOnMtaThread(
            IReadOnlyList<string> normalizedVolumes,
            VssBackupMode backupMode,
            TimeSpan asyncTimeout,
            Action<Exception>? onCleanupError,
            CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        VssApiEntryPoints api = CachedVssApi.Value;
        ThrowIfFailed(api.CreateBackupComponents(out IntPtr backupPtr));
        if (backupPtr == IntPtr.Zero)
        {
            throw new InvalidOperationException($"{CreateBackupComponentsExport} returned a null pointer.");
        }

        bool writerMetadataGathered = false;
        bool snapshotSetStarted = false;
        List<Guid> snapshotIds = new(normalizedVolumes.Count);
        bool transferred = false;

        try
        {
            var initializeForBackup =
                GetVtableDelegate<InitializeForBackupDelegate>(backupPtr, BackupComponentsSlots.InitializeForBackup);
            ThrowIfFailed(initializeForBackup(backupPtr, IntPtr.Zero));

            bool isFullBackup = backupMode == VssBackupMode.Full;
            var setBackupState =
                GetVtableDelegate<SetBackupStateDelegate>(backupPtr, BackupComponentsSlots.SetBackupState);
            ThrowIfFailed(setBackupState(
                backupPtr,
                bSelectComponents: false,
                bBackupBootableSystemState: isFullBackup,
                backupType: isFullBackup ? VssBackupTypeFull : VssBackupTypeCopy,
                bPartialFileSupport: false));

            var setContext =
                GetVtableDelegate<SetContextDelegate>(backupPtr, BackupComponentsSlots.SetContext);
            ThrowIfFailed(setContext(backupPtr, VssContextBackup));

            cancellationToken.ThrowIfCancellationRequested();
            var gatherWriterMetadata =
                GetVtableDelegate<AsyncOperationDelegate>(backupPtr, BackupComponentsSlots.GatherWriterMetadata);
            ThrowIfFailed(gatherWriterMetadata(backupPtr, out IntPtr gatherAsync));
            WaitForVssAsync(gatherAsync, asyncTimeout, onCleanupError, cancellationToken);
            writerMetadataGathered = true;

            cancellationToken.ThrowIfCancellationRequested();
            var startSnapshotSet =
                GetVtableDelegate<StartSnapshotSetDelegate>(backupPtr, BackupComponentsSlots.StartSnapshotSet);
            ThrowIfFailed(startSnapshotSet(backupPtr, out _));
            snapshotSetStarted = true;

            var addToSnapshotSet =
                GetVtableDelegate<AddToSnapshotSetDelegate>(backupPtr, BackupComponentsSlots.AddToSnapshotSet);
            foreach (string normalizedVolume in normalizedVolumes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfFailed(addToSnapshotSet(backupPtr, normalizedVolume, Guid.Empty, out Guid snapshotId));
                if (snapshotId == Guid.Empty)
                {
                    throw new InvalidOperationException(
                        $"AddToSnapshotSet returned an empty snapshot ID for volume '{normalizedVolume}'.");
                }

                snapshotIds.Add(snapshotId);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var prepareForBackup =
                GetVtableDelegate<AsyncOperationDelegate>(backupPtr, BackupComponentsSlots.PrepareForBackup);
            ThrowIfFailed(prepareForBackup(backupPtr, out IntPtr prepareAsync));
            WaitForVssAsync(prepareAsync, asyncTimeout, onCleanupError, cancellationToken);
            VerifyWriterStatus(backupPtr, "PrepareForBackup", asyncTimeout, onCleanupError, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            var doSnapshotSet =
                GetVtableDelegate<AsyncOperationDelegate>(backupPtr, BackupComponentsSlots.DoSnapshotSet);
            ThrowIfFailed(doSnapshotSet(backupPtr, out IntPtr doSnapshotAsync));
            WaitForVssAsync(doSnapshotAsync, asyncTimeout, onCleanupError, cancellationToken);
            VerifyWriterStatus(backupPtr, "DoSnapshotSet", asyncTimeout, onCleanupError, cancellationToken);

            var getSnapshotProperties =
                GetVtableDelegate<GetSnapshotPropertiesDelegate>(backupPtr, BackupComponentsSlots.GetSnapshotProperties);

            List<SnapshotMetadata> snapshots = new(snapshotIds.Count);
            for (int i = 0; i < snapshotIds.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                Guid snapshotId = snapshotIds[i];
                string normalizedVolume = normalizedVolumes[i];

                VssSnapshotProp props = default;
                int propsHr = getSnapshotProperties(backupPtr, snapshotId, ref props);
                ThrowIfFailed(propsHr);

                string? devicePath;
                long creationTimestamp;
                try
                {
                    devicePath = Marshal.PtrToStringUni(props.SnapshotDeviceObject);
                    creationTimestamp = props.CreationTimestamp;
                }
                finally
                {
                    api.FreeSnapshotProperties(ref props);
                }

                if (string.IsNullOrWhiteSpace(devicePath))
                {
                    throw new InvalidOperationException(
                        $"VSS snapshot {snapshotId} for volume '{normalizedVolume}' returned an empty device path.");
                }

                DateTimeOffset createdUtc = NormalizeTimestampUtc(creationTimestamp);
                snapshots.Add(new SnapshotMetadata(snapshotId, normalizedVolume, devicePath, createdUtc));
            }

            transferred = true;
            return (backupPtr, snapshots);
        }
        finally
        {
            if (!transferred)
            {
                CleanupFailedSnapshotSet(
                    backupPtr,
                    snapshotIds,
                    snapshotSetStarted,
                    writerMetadataGathered,
                    onCleanupError);
            }
        }
    }

    private static void WaitForVssAsync(
        IntPtr asyncPtr,
        TimeSpan timeout,
        Action<Exception>? onCleanupError,
        CancellationToken cancellationToken)
    {
        if (asyncPtr == IntPtr.Zero)
        {
            throw new InvalidOperationException("VSS returned a null IVssAsync pointer.");
        }

        try
        {
            var cancel = GetVtableDelegate<VssAsyncCancelDelegate>(asyncPtr, VssAsyncSlots.Cancel);
            var wait = GetVtableDelegate<VssAsyncWaitDelegate>(asyncPtr, VssAsyncSlots.Wait);
            var queryStatus = GetVtableDelegate<VssAsyncQueryStatusDelegate>(asyncPtr, VssAsyncSlots.QueryStatus);

            long timeoutMs = timeout <= TimeSpan.Zero
                ? 1L
                : (long)Math.Min(long.MaxValue / 2, Math.Ceiling(timeout.TotalMilliseconds));
            long deadlineTicks = Environment.TickCount64 + timeoutMs;

            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    RunBestEffort(() => ReportHrFailure(cancel(asyncPtr), onCleanupError), onCleanupError);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                long remainingMs = deadlineTicks - Environment.TickCount64;
                if (remainingMs <= 0)
                {
                    RunBestEffort(() => ReportHrFailure(cancel(asyncPtr), onCleanupError), onCleanupError);
                    throw new TimeoutException(
                        $"VSS asynchronous operation was still pending after {timeout.TotalSeconds:F0} seconds.");
                }

                uint sliceMs = (uint)Math.Min((long)AsyncWaitSlice.TotalMilliseconds, remainingMs);
                ThrowIfFailed(wait(asyncPtr, sliceMs));
                ThrowIfFailed(queryStatus(asyncPtr, out int asyncResultHr, IntPtr.Zero));

                if (asyncResultHr == VssSAsyncFinished)
                {
                    return;
                }

                if (asyncResultHr == VssSAsyncPending)
                {
                    continue;
                }

                if (asyncResultHr == VssSAsyncCancelled)
                {
                    throw new OperationCanceledException("VSS asynchronous operation was cancelled.", cancellationToken);
                }

                ThrowIfFailed(asyncResultHr);
                throw new InvalidOperationException(
                    $"VSS asynchronous operation returned unexpected status 0x{asyncResultHr:X8}.");
            }
        }
        finally
        {
            _ = Marshal.Release(asyncPtr);
        }
    }

    private static void CleanupFailedSnapshotSet(
        IntPtr backupPtr,
        List<Guid> snapshotIds,
        bool snapshotSetStarted,
        bool writerMetadataGathered,
        Action<Exception>? onCleanupError)
    {
        if (snapshotSetStarted)
        {
            RunBestEffort(() => CallAbortBackup(backupPtr, onCleanupError), onCleanupError);
        }

        for (int i = snapshotIds.Count - 1; i >= 0; i--)
        {
            Guid snapshotId = snapshotIds[i];
            if (snapshotId != Guid.Empty)
            {
                RunBestEffort(() => CallDeleteSnapshot(backupPtr, snapshotId, onCleanupError), onCleanupError);
            }
        }

        if (writerMetadataGathered)
        {
            RunBestEffort(() => CallFreeWriterMetadata(backupPtr, onCleanupError), onCleanupError);
        }

        RunBestEffort(() => _ = Marshal.Release(backupPtr), onCleanupError);
    }

    private static void CallAbortBackup(IntPtr backupPtr, Action<Exception>? onCleanupError)
    {
        var abortBackup = GetVtableDelegate<SimpleMethodDelegate>(backupPtr, BackupComponentsSlots.AbortBackup);
        ReportHrFailure(abortBackup(backupPtr), onCleanupError);
    }

    private static void VerifyWriterStatus(
        IntPtr backupPtr,
        string phase,
        TimeSpan asyncTimeout,
        Action<Exception>? onCleanupError,
        CancellationToken cancellationToken)
    {
        var gatherWriterStatus =
            GetVtableDelegate<AsyncOperationDelegate>(backupPtr, BackupComponentsSlots.GatherWriterStatus);
        ThrowIfFailed(gatherWriterStatus(backupPtr, out IntPtr gatherAsync));
        bool writerStatusGathered = false;
        try
        {
            WaitForVssAsync(gatherAsync, asyncTimeout, onCleanupError, cancellationToken);
            writerStatusGathered = true;

            var getWriterStatusCount =
                GetVtableDelegate<GetWriterStatusCountDelegate>(backupPtr, BackupComponentsSlots.GetWriterStatusCount);
            ThrowIfFailed(getWriterStatusCount(backupPtr, out uint writerCount));

            var getWriterStatus =
                GetVtableDelegate<GetWriterStatusDelegate>(backupPtr, BackupComponentsSlots.GetWriterStatus);

            List<VssWriterFailure>? failures = null;
            for (uint i = 0; i < writerCount; i++)
            {
                IntPtr bstrWriter = IntPtr.Zero;
                Guid writerId;
                int status;
                int failureHr;
                string? writerName;
                try
                {
                    ThrowIfFailed(getWriterStatus(
                        backupPtr,
                        i,
                        out _,
                        out writerId,
                        out bstrWriter,
                        out status,
                        out failureHr));
                    writerName = bstrWriter != IntPtr.Zero ? Marshal.PtrToStringBSTR(bstrWriter) : null;
                }
                finally
                {
                    if (bstrWriter != IntPtr.Zero)
                    {
                        Marshal.FreeBSTR(bstrWriter);
                    }
                }

                if (ShouldFailForWriterStatus(status, failureHr))
                {
                    string resolvedName = string.IsNullOrWhiteSpace(writerName)
                        ? writerId.ToString("D")
                        : writerName;
                    failures ??= [];
                    failures.Add(new VssWriterFailure(resolvedName, (VssWriterState)status, failureHr));
                }
            }

            if (failures is { Count: > 0 })
            {
                throw new InvalidOperationException(FormatWriterFailures(phase, failures));
            }
        }
        finally
        {
            // Calling FreeWriterStatus after a failed or cancelled GatherWriterStatus triggers VSS_E_BAD_STATE.
            if (writerStatusGathered)
            {
                RunBestEffort(() => CallFreeWriterStatus(backupPtr, onCleanupError), onCleanupError);
            }
        }
    }

    private static void CallFreeWriterStatus(IntPtr backupPtr, Action<Exception>? onCleanupError)
    {
        var freeWriterStatus =
            GetVtableDelegate<SimpleMethodDelegate>(backupPtr, BackupComponentsSlots.FreeWriterStatus);
        ReportHrFailure(freeWriterStatus(backupPtr), onCleanupError);
    }

    private static void CallFreeWriterMetadata(IntPtr backupPtr, Action<Exception>? onCleanupError)
    {
        var freeWriterMetadata =
            GetVtableDelegate<SimpleMethodDelegate>(backupPtr, BackupComponentsSlots.FreeWriterMetadata);
        ReportHrFailure(freeWriterMetadata(backupPtr), onCleanupError);
    }

    internal static bool IsBenignDeleteSnapshotResult(int hr) => hr == VssEObjectNotFound;

    private static void CallDeleteSnapshot(IntPtr backupPtr, Guid snapshotId, Action<Exception>? onCleanupError)
    {
        var deleteSnapshots =
            GetVtableDelegate<DeleteSnapshotsDelegate>(backupPtr, BackupComponentsSlots.DeleteSnapshots);
        int hr = deleteSnapshots(backupPtr, snapshotId, VssObjectSnapshot, bForceDelete: 0, out _, out _);
        if (IsBenignDeleteSnapshotResult(hr))
        {
            return;
        }

        ReportHrFailure(hr, onCleanupError);
    }

    private static void ReportHrFailure(int hr, Action<Exception>? onCleanupError)
    {
        if (hr < 0)
        {
            Exception ex = Marshal.GetExceptionForHR(hr) ??
                           new InvalidOperationException($"VSS cleanup call failed with HRESULT 0x{hr:X8}.");
            onCleanupError?.Invoke(ex);
        }
    }

    private static TDelegate GetVtableDelegate<TDelegate>(IntPtr comPtr, int slotIndex)
        where TDelegate : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(comPtr);
        IntPtr methodPtr = Marshal.ReadIntPtr(vtable, slotIndex * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(methodPtr);
    }

    private static void ThrowIfFailed(int hr)
    {
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
        }
    }

    private static bool IsElevated()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        WindowsPrincipal principal = new(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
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
            OperationCanceledException or
            TimeoutException ||
            ex.GetType() == typeof(SystemException))
        {
            onCleanupError?.Invoke(ex);
        }
    }

    private static bool TryLoadVssApi(
        out nint moduleHandle,
        out nint createExport,
        out nint freeExport,
        out string errorDetails)
    {
        moduleHandle = IntPtr.Zero;
        createExport = IntPtr.Zero;
        freeExport = IntPtr.Zero;

        if (!NativeLibrary.TryLoad(
                VssApiDllName,
                typeof(NativeVssProvider).Assembly,
                DllImportSearchPath.System32,
                out moduleHandle))
        {
            errorDetails =
                $"Failed to load System32\\{VssApiDllName} on .NET {Environment.Version} " +
                $"({RuntimeInformation.ProcessArchitecture}).";
            return false;
        }

        bool hasCreate =
            NativeLibrary.TryGetExport(moduleHandle, CreateBackupComponentsExport, out createExport) &&
            createExport != IntPtr.Zero;
        bool hasFree =
            NativeLibrary.TryGetExport(moduleHandle, FreeSnapshotPropertiesExport, out freeExport) &&
            freeExport != IntPtr.Zero;

        if (!hasCreate || !hasFree)
        {
            List<string> missing = [];
            if (!hasCreate)
            {
                missing.Add(CreateBackupComponentsExport);
            }

            if (!hasFree)
            {
                missing.Add(FreeSnapshotPropertiesExport);
            }

            NativeLibrary.Free(moduleHandle);
            moduleHandle = IntPtr.Zero;
            createExport = IntPtr.Zero;
            freeExport = IntPtr.Zero;
            errorDetails =
                $"Loaded System32\\{VssApiDllName} but missing required export(s): {string.Join(", ", missing)}.";
            return false;
        }

        errorDetails = string.Empty;
        return true;
    }

    private static VssApiEntryPoints LoadRequiredVssApi()
    {
        if (!TryLoadVssApi(out _, out nint createExport, out nint freeExport, out string errorDetails))
        {
            throw new DllNotFoundException(errorDetails);
        }

        return new VssApiEntryPoints(
            Marshal.GetDelegateForFunctionPointer<CreateVssBackupComponentsInternalDelegate>(createExport),
            Marshal.GetDelegateForFunctionPointer<VssFreeSnapshotPropertiesInternalDelegate>(freeExport));
    }

    private static Ole32EntryPoints LoadRequiredOle32()
    {
        if (!NativeLibrary.TryLoad(
                "ole32.dll",
                typeof(NativeVssProvider).Assembly,
                DllImportSearchPath.System32,
                out nint ole32Handle))
        {
            throw new DllNotFoundException("Failed to load System32\\ole32.dll.");
        }

        try
        {
            nint coInitPtr = NativeLibrary.GetExport(ole32Handle, "CoInitializeEx");
            nint coUninitPtr = NativeLibrary.GetExport(ole32Handle, "CoUninitialize");

            return new Ole32EntryPoints(
                Marshal.GetDelegateForFunctionPointer<CoInitializeExDelegate>(coInitPtr),
                Marshal.GetDelegateForFunctionPointer<CoUninitializeDelegate>(coUninitPtr));
        }
        catch
        {
            NativeLibrary.Free(ole32Handle);
            throw;
        }
    }

    // Verified against Windows SDK 10.0.26100.0 um/vsbackup.h (IVssBackupComponents : IUnknown).
    internal static class BackupComponentsSlots
    {
        public const int InitializeForBackup = 5;
        public const int SetBackupState = 6;
        public const int GatherWriterMetadata = 9;
        public const int FreeWriterMetadata = 12;
        public const int PrepareForBackup = 14;
        public const int AbortBackup = 15;
        public const int GatherWriterStatus = 16;
        public const int GetWriterStatusCount = 17;
        public const int FreeWriterStatus = 18;
        public const int GetWriterStatus = 19;
        public const int BackupComplete = 27;
        public const int SetContext = 35;
        public const int StartSnapshotSet = 36;
        public const int AddToSnapshotSet = 37;
        public const int DoSnapshotSet = 38;
        public const int DeleteSnapshots = 39;
        public const int GetSnapshotProperties = 42;
    }

    // Verified against Windows SDK 10.0.26100.0 um/vss.h (IVssAsync : IUnknown).
    internal static class VssAsyncSlots
    {
        public const int Cancel = 3;
        public const int Wait = 4;
        public const int QueryStatus = 5;
    }

    // Verified against Windows SDK 10.0.26100.0 um/vss.h (_VSS_WRITER_STATE).
    internal enum VssWriterState
    {
        Unknown = 0,
        Stable = 1,
        WaitingForFreeze = 2,
        WaitingForThaw = 3,
        WaitingForPostSnapshot = 4,
        WaitingForBackupComplete = 5,
        FailedAtIdentify = 6,
        FailedAtPrepareBackup = 7,
        FailedAtPrepareSnapshot = 8,
        FailedAtFreeze = 9,
        FailedAtThaw = 10,
        FailedAtPostSnapshot = 11,
        FailedAtBackupComplete = 12,
        FailedAtPreRestore = 13,
        FailedAtPostRestore = 14,
        FailedAtBackupShutdown = 15,
    }

    internal sealed record VssWriterFailure(string WriterName, VssWriterState State, int FailureHResult);

    // Verified against Windows SDK 10.0.26100.0 um/vss.h (#pragma pack(push, 8)).
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct VssSnapshotProp
    {
        public Guid SnapshotId;
        public Guid SnapshotSetId;
        public int SnapshotsCount;
        public IntPtr SnapshotDeviceObject;
        public IntPtr OriginalVolumeName;
        public IntPtr OriginatingMachine;
        public IntPtr ServiceMachine;
        public IntPtr ExposedName;
        public IntPtr ExposedPath;
        public Guid ProviderId;
        public int SnapshotAttributes;
        public long CreationTimestamp;
        public int Status;
    }

    private sealed record VssApiEntryPoints(
        CreateVssBackupComponentsInternalDelegate CreateBackupComponents,
        VssFreeSnapshotPropertiesInternalDelegate FreeSnapshotProperties);

    private sealed record Ole32EntryPoints(
        CoInitializeExDelegate CoInitializeEx,
        CoUninitializeDelegate CoUninitialize);

    private sealed class ComApartmentScope : IDisposable
    {
        private readonly Ole32EntryPoints _ole32;
        private readonly bool _shouldUninitialize;

        private ComApartmentScope(Ole32EntryPoints ole32, bool shouldUninitialize)
        {
            _ole32 = ole32;
            _shouldUninitialize = shouldUninitialize;
        }

        public static ComApartmentScope EnterMultithreaded()
        {
            Ole32EntryPoints ole32 = CachedOle32.Value;
            int hr = ole32.CoInitializeEx(IntPtr.Zero, CoinitMultithreaded);
            if (hr is not (HrSOk or HrSFalse or HrRpcEChangedMode))
            {
                throw Marshal.GetExceptionForHR(hr) ??
                      new InvalidOperationException($"CoInitializeEx failed with HRESULT 0x{hr:X8}.");
            }

            bool shouldUninit = hr is HrSOk or HrSFalse;
            return new ComApartmentScope(ole32, shouldUninit);
        }

        public void Dispose()
        {
            if (_shouldUninitialize)
            {
                _ole32.CoUninitialize();
            }
        }
    }

    private sealed record SnapshotMetadata(
        Guid SnapshotId,
        string VolumePath,
        string SnapshotDevicePath,
        DateTimeOffset CreatedUtc);

    private sealed class NativeVssSession(
        MtaExecutor mta,
        IntPtr backupPtr,
        IReadOnlyList<SnapshotMetadata> snapshots,
        Action<Exception>? onCleanupError,
        TimeSpan asyncTimeout,
        TimeSpan teardownTimeout) : IAsyncDisposable, IDisposable
    {
        private readonly Lock _disposeLock = new();
        private IntPtr _backupPtr = backupPtr;
        private Task? _disposeTask;
        private int _backupCompleted;

        public IReadOnlyList<SnapshotMetadata> Snapshots { get; } = snapshots;

        public Task CompleteBackupAsync(CancellationToken cancellationToken = default)
        {
            lock (_disposeLock)
            {
                ObjectDisposedException.ThrowIf(_disposeTask is not null, this);
                cancellationToken.ThrowIfCancellationRequested();

                if (Volatile.Read(ref _backupCompleted) != 0)
                {
                    return Task.CompletedTask;
                }

                return mta.RunAsync(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref _backupCompleted) != 0 || _backupPtr == IntPtr.Zero)
                    {
                        return;
                    }

                    var backupComplete =
                        GetVtableDelegate<AsyncOperationDelegate>(_backupPtr, BackupComponentsSlots.BackupComplete);
                    ThrowIfFailed(backupComplete(_backupPtr, out IntPtr completeAsync));
                    WaitForVssAsync(completeAsync, asyncTimeout, onCleanupError, cancellationToken);
                    // Mark completed before verifying writers so Dispose will not call AbortBackup after BackupComplete finishes.
                    Volatile.Write(ref _backupCompleted, 1);
                    VerifyWriterStatus(_backupPtr, "BackupComplete", asyncTimeout, onCleanupError, cancellationToken);
                });
            }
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
                    IntPtr ptr = _backupPtr;
                    if (ptr == IntPtr.Zero)
                    {
                        return;
                    }

                    _backupPtr = IntPtr.Zero;

                    if (Volatile.Read(ref _backupCompleted) == 0)
                    {
                        RunBestEffort(() => CallAbortBackup(ptr, onCleanupError), onCleanupError);
                    }

                    for (int i = Snapshots.Count - 1; i >= 0; i--)
                    {
                        Guid snapshotId = Snapshots[i].SnapshotId;
                        RunBestEffort(() => CallDeleteSnapshot(ptr, snapshotId, onCleanupError), onCleanupError);
                    }

                    RunBestEffort(() => CallFreeWriterMetadata(ptr, onCleanupError), onCleanupError);
                    RunBestEffort(() => _ = Marshal.Release(ptr), onCleanupError);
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

    private sealed class NativeVssSnapshotHandle(
        NativeVssSession session,
        SnapshotMetadata snapshot) : IVssSnapshotHandle
    {
        public Guid SnapshotId { get; } = snapshot.SnapshotId;

        public string VolumePath { get; } = snapshot.VolumePath;

        public string SnapshotDevicePath { get; } = snapshot.SnapshotDevicePath;

        public DateTimeOffset CreatedUtc { get; } = snapshot.CreatedUtc;

        public Task CompleteBackupAsync(CancellationToken cancellationToken = default) =>
            session.CompleteBackupAsync(cancellationToken);

        public void Dispose() => session.Dispose();

        public ValueTask DisposeAsync() => session.DisposeAsync();
    }

    private sealed class NativeVssSnapshotSetHandle(NativeVssSession session) : IVssSnapshotSetHandle
    {
        public IReadOnlyList<IVssSnapshotHandle> Snapshots { get; } =
            Array.AsReadOnly(
                session.Snapshots
                    .Select(IVssSnapshotHandle (s) => new SetMemberSnapshotHandle(
                        s.SnapshotId,
                        s.VolumePath,
                        s.SnapshotDevicePath,
                        s.CreatedUtc))
                    .ToArray());

        public Task CompleteBackupAsync(CancellationToken cancellationToken = default) =>
            session.CompleteBackupAsync(cancellationToken);

        public void Dispose() => session.Dispose();

        public ValueTask DisposeAsync() => session.DisposeAsync();
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateVssBackupComponentsInternalDelegate(out IntPtr ppBackup);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void VssFreeSnapshotPropertiesInternalDelegate(ref VssSnapshotProp pProp);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CoInitializeExDelegate(IntPtr pvReserved, uint dwCoInit);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CoUninitializeDelegate();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SimpleMethodDelegate(IntPtr thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int InitializeForBackupDelegate(IntPtr thisPtr, IntPtr bstrXml);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetBackupStateDelegate(
        IntPtr thisPtr,
        [MarshalAs(UnmanagedType.U1)] bool bSelectComponents,
        [MarshalAs(UnmanagedType.U1)] bool bBackupBootableSystemState,
        int backupType,
        [MarshalAs(UnmanagedType.U1)] bool bPartialFileSupport);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetContextDelegate(IntPtr thisPtr, int lContext);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AsyncOperationDelegate(IntPtr thisPtr, out IntPtr ppAsync);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetWriterStatusCountDelegate(IntPtr thisPtr, out uint pcWriters);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetWriterStatusDelegate(
        IntPtr thisPtr,
        uint iWriter,
        out Guid pidInstance,
        out Guid pidWriter,
        out IntPtr pbstrWriter,
        out int pnStatus,
        out int phResultFailure);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StartSnapshotSetDelegate(IntPtr thisPtr, out Guid pSnapshotSetId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AddToSnapshotSetDelegate(
        IntPtr thisPtr,
        [MarshalAs(UnmanagedType.LPWStr)] string pwszVolumeName,
        Guid providerId,
        out Guid pidSnapshot);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DeleteSnapshotsDelegate(
        IntPtr thisPtr,
        Guid sourceObjectId,
        int eSourceObjectType,
        int bForceDelete,
        out int plDeletedSnapshots,
        out Guid pNondeletedSnapshotId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetSnapshotPropertiesDelegate(
        IntPtr thisPtr,
        Guid snapshotId,
        ref VssSnapshotProp pProp);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VssAsyncCancelDelegate(IntPtr thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VssAsyncWaitDelegate(IntPtr thisPtr, uint dwMilliseconds);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VssAsyncQueryStatusDelegate(IntPtr thisPtr, out int pHrResult, IntPtr pReserved);
}
