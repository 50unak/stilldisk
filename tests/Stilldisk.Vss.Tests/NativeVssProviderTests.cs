using System.Runtime.InteropServices;
using Xunit.Abstractions;

namespace Stilldisk.Vss.Tests;

public sealed class NativeVssProviderTests(ITestOutputHelper output)
{
    [Fact]
    public void ProbeSucceedsOnWindowsHostWithoutVcRedist()
    {
        NativeVssProvider provider = new();

        VssProbeResult result = provider.Probe();

        output.WriteLine(
            $"IsAvailable={result.IsAvailable}; Implementation={result.ImplementationName}; Details={result.Details}");
        Assert.Equal(NativeVssProvider.ImplementationName, result.ImplementationName);
        Assert.True(result.IsAvailable, result.Details);
        Assert.Contains(NativeVssProvider.CreateBackupComponentsExport, result.Details, StringComparison.Ordinal);
        Assert.Contains(NativeVssProvider.FreeSnapshotPropertiesExport, result.Details, StringComparison.Ordinal);
    }

    [Fact]
    public void SnapshotPropStructLayoutMatchesWindowsSdkHeader()
    {
        bool is64Bit = IntPtr.Size == 8;
        int expectedSize = is64Bit ? 128 : 96;
        int actualSize = Marshal.SizeOf<NativeVssProvider.VssSnapshotProp>();
        Assert.Equal(expectedSize, actualSize);

        AssertOffset(nameof(NativeVssProvider.VssSnapshotProp.SnapshotId), 0);
        AssertOffset(nameof(NativeVssProvider.VssSnapshotProp.SnapshotSetId), 16);
        AssertOffset(nameof(NativeVssProvider.VssSnapshotProp.SnapshotsCount), 32);
        AssertOffset(nameof(NativeVssProvider.VssSnapshotProp.SnapshotDeviceObject), is64Bit ? 40 : 36);
        AssertOffset(nameof(NativeVssProvider.VssSnapshotProp.OriginalVolumeName), is64Bit ? 48 : 40);
        AssertOffset(nameof(NativeVssProvider.VssSnapshotProp.OriginatingMachine), is64Bit ? 56 : 44);
        AssertOffset(nameof(NativeVssProvider.VssSnapshotProp.ServiceMachine), is64Bit ? 64 : 48);
        AssertOffset(nameof(NativeVssProvider.VssSnapshotProp.ExposedName), is64Bit ? 72 : 52);
        AssertOffset(nameof(NativeVssProvider.VssSnapshotProp.ExposedPath), is64Bit ? 80 : 56);
        AssertOffset(nameof(NativeVssProvider.VssSnapshotProp.ProviderId), is64Bit ? 88 : 60);
        AssertOffset(nameof(NativeVssProvider.VssSnapshotProp.SnapshotAttributes), is64Bit ? 104 : 76);
        AssertOffset(nameof(NativeVssProvider.VssSnapshotProp.CreationTimestamp), is64Bit ? 112 : 80);
        AssertOffset(nameof(NativeVssProvider.VssSnapshotProp.Status), is64Bit ? 120 : 88);
    }

    [Fact]
    public void ComIdentifiersAndVtableSlotsMatchWindowsSdkHeader()
    {
        Assert.Equal(
            new Guid("665c1d5f-c218-414d-a05d-7fef5f9d5c86"),
            NativeVssProvider.BackupComponentsIid);
        Assert.Equal(
            new Guid("507c37b4-cf5b-4e95-b0af-14eb9767467e"),
            NativeVssProvider.VssAsyncIid);

        Assert.Equal(5, NativeVssProvider.BackupComponentsSlots.InitializeForBackup);
        Assert.Equal(6, NativeVssProvider.BackupComponentsSlots.SetBackupState);
        Assert.Equal(9, NativeVssProvider.BackupComponentsSlots.GatherWriterMetadata);
        Assert.Equal(12, NativeVssProvider.BackupComponentsSlots.FreeWriterMetadata);
        Assert.Equal(14, NativeVssProvider.BackupComponentsSlots.PrepareForBackup);
        Assert.Equal(15, NativeVssProvider.BackupComponentsSlots.AbortBackup);
        Assert.Equal(16, NativeVssProvider.BackupComponentsSlots.GatherWriterStatus);
        Assert.Equal(17, NativeVssProvider.BackupComponentsSlots.GetWriterStatusCount);
        Assert.Equal(18, NativeVssProvider.BackupComponentsSlots.FreeWriterStatus);
        Assert.Equal(19, NativeVssProvider.BackupComponentsSlots.GetWriterStatus);
        Assert.Equal(27, NativeVssProvider.BackupComponentsSlots.BackupComplete);
        Assert.Equal(35, NativeVssProvider.BackupComponentsSlots.SetContext);
        Assert.Equal(36, NativeVssProvider.BackupComponentsSlots.StartSnapshotSet);
        Assert.Equal(37, NativeVssProvider.BackupComponentsSlots.AddToSnapshotSet);
        Assert.Equal(38, NativeVssProvider.BackupComponentsSlots.DoSnapshotSet);
        Assert.Equal(39, NativeVssProvider.BackupComponentsSlots.DeleteSnapshots);
        Assert.Equal(42, NativeVssProvider.BackupComponentsSlots.GetSnapshotProperties);

        Assert.Equal(3, NativeVssProvider.VssAsyncSlots.Cancel);
        Assert.Equal(4, NativeVssProvider.VssAsyncSlots.Wait);
        Assert.Equal(5, NativeVssProvider.VssAsyncSlots.QueryStatus);

        Assert.Equal(0, NativeVssProvider.VssContextBackup);
        Assert.Equal(1, NativeVssProvider.VssBackupTypeFull);
        Assert.Equal(5, NativeVssProvider.VssBackupTypeCopy);
        Assert.Equal(3, NativeVssProvider.VssObjectSnapshot);
        Assert.Equal(0x00042309, NativeVssProvider.VssSAsyncPending);
        Assert.Equal(0x0004230A, NativeVssProvider.VssSAsyncFinished);
        Assert.Equal(0x0004230B, NativeVssProvider.VssSAsyncCancelled);
        Assert.Equal(unchecked((int)0x80042308), NativeVssProvider.VssEObjectNotFound);
        Assert.Equal(unchecked((int)0x800423F2), NativeVssProvider.VssEWriterErrorTimeout);
        Assert.Equal(16, NativeVssProvider.VssWriterStateCount);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    [InlineData(6, true)]
    [InlineData(7, true)]
    [InlineData(8, true)]
    [InlineData(9, true)]
    [InlineData(10, true)]
    [InlineData(11, true)]
    [InlineData(12, true)]
    [InlineData(13, true)]
    [InlineData(14, true)]
    [InlineData(15, true)]
    [InlineData(16, true)]
    [InlineData(99, true)]
    public void IsFailedWriterStateFailsClosedOnFailureAndUnknownValues(int status, bool expectedFailed)
    {
        Assert.Equal(expectedFailed, NativeVssProvider.IsFailedWriterState(status));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(unchecked((int)0x80004005))]
    [InlineData(NativeVssProvider.VssEWriterErrorTimeout)]
    public void ShouldFailForWriterStatusCombinesStateAndFailureHResult(int failureHr)
    {
        int[] statuses = [-1, .. Enumerable.Range(0, 17), 99];
        foreach (int status in statuses)
        {
            bool expected = NativeVssProvider.IsFailedWriterState(status) || failureHr < 0;
            Assert.Equal(expected, NativeVssProvider.ShouldFailForWriterStatus(status, failureHr));
        }
    }

    [Fact]
    public void FormatWriterFailuresIncludesPhaseNamesStatesAndHexHResults()
    {
        NativeVssProvider.VssWriterFailure[] failures =
        [
            new("SqlServerWriter", NativeVssProvider.VssWriterState.FailedAtFreeze, NativeVssProvider.VssEWriterErrorTimeout),
            new("   ", NativeVssProvider.VssWriterState.Stable, unchecked((int)0x80004005)),
        ];

        string message = NativeVssProvider.FormatWriterFailures("DoSnapshotSet", failures);

        Assert.Contains("DoSnapshotSet", message, StringComparison.Ordinal);
        Assert.Contains("SqlServerWriter", message, StringComparison.Ordinal);
        Assert.Contains("FailedAtFreeze", message, StringComparison.Ordinal);
        Assert.Contains("0x800423F2", message, StringComparison.Ordinal);
        Assert.Contains("<unknown writer>", message, StringComparison.Ordinal);
        Assert.Contains("Stable", message, StringComparison.Ordinal);
        Assert.Contains("0x80004005", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(86401)]
    public void ConstructorRejectsInvalidAsyncTimeout(int seconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new NativeVssProvider(asyncTimeout: TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(86401)]
    public void ConstructorRejectsInvalidTeardownTimeout(int seconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new NativeVssProvider(teardownTimeout: TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void ConstructorRejectsInfiniteAndMaxTimeouts()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new NativeVssProvider(asyncTimeout: Timeout.InfiniteTimeSpan));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new NativeVssProvider(teardownTimeout: Timeout.InfiniteTimeSpan));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new NativeVssProvider(asyncTimeout: TimeSpan.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new NativeVssProvider(teardownTimeout: TimeSpan.MaxValue));
    }

    [Fact]
    public void ConstructorAcceptsCustomValidTimeoutsAndPreservesSingleArgForm()
    {
        NativeVssProvider defaults = new(onCleanupError: _ => { });
        Assert.Equal(TimeSpan.FromMinutes(2), defaults.AsyncTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), defaults.TeardownTimeout);

        NativeVssProvider custom = new(
            asyncTimeout: TimeSpan.FromMinutes(5),
            teardownTimeout: TimeSpan.FromSeconds(45));
        Assert.Equal(TimeSpan.FromMinutes(5), custom.AsyncTimeout);
        Assert.Equal(TimeSpan.FromSeconds(45), custom.TeardownTimeout);
    }

    [Fact]
    public void DeleteSnapshotTreatsOnlyObjectNotFoundAsBenign()
    {
        Assert.True(NativeVssProvider.IsBenignDeleteSnapshotResult(NativeVssProvider.VssEObjectNotFound));
        Assert.False(NativeVssProvider.IsBenignDeleteSnapshotResult(0));
        Assert.False(NativeVssProvider.IsBenignDeleteSnapshotResult(unchecked((int)0x80042302)));
        Assert.False(NativeVssProvider.IsBenignDeleteSnapshotResult(unchecked((int)0x80070005)));
    }

    [Theory]
    [InlineData(@"\\server\share")]
    [InlineData(@"..\bad")]
    [InlineData("")]
    public async Task CreateSnapshotRejectsInvalidVolumePathBeforeElevationOrVss(string volumePath)
    {
        NativeVssProvider provider = new();

        await Assert.ThrowsAsync<ArgumentException>(() => provider.CreateSnapshotAsync(volumePath));
    }

    [Fact]
    public async Task CreateSnapshotHonorsPreCancelledTokenBeforePathOrElevationCheck()
    {
        NativeVssProvider provider = new();
        using CancellationTokenSource cts = new();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.CreateSnapshotAsync(@"\\invalid", cancellationToken: cts.Token));
    }

    [Fact]
    public void ImplementsIVssProviderContract()
    {
        NativeVssProvider provider = new();

        IVssProvider contract = Assert.IsAssignableFrom<IVssProvider>(provider);
        Assert.Equal(NativeVssProvider.ImplementationName, contract.Probe().ImplementationName);
    }

    [Fact]
    public void NormalizeTimestampUtcConvertsFileTimeAndHandlesInvalidValues()
    {
        DateTimeOffset expected = new(2026, 6, 15, 12, 30, 45, TimeSpan.Zero);
        long fileTime = expected.ToFileTime();

        DateTimeOffset actual = NativeVssProvider.NormalizeTimestampUtc(fileTime);
        Assert.Equal(expected, actual);
        Assert.Equal(TimeSpan.Zero, actual.Offset);

        DateTimeOffset zeroFallback = NativeVssProvider.NormalizeTimestampUtc(0);
        Assert.Equal(TimeSpan.Zero, zeroFallback.Offset);

        DateTimeOffset negativeFallback = NativeVssProvider.NormalizeTimestampUtc(-1);
        Assert.Equal(TimeSpan.Zero, negativeFallback.Offset);

        DateTimeOffset overflowFallback = NativeVssProvider.NormalizeTimestampUtc(long.MaxValue);
        Assert.Equal(TimeSpan.Zero, overflowFallback.Offset);
    }

    [Fact]
    public async Task MtaExecutorFailsQueuedAndFutureWorkWhenThreadScopeInitThrows()
    {
        InvalidOperationException expected = new("Simulated scope failure");
        using MtaExecutor executor = new("Test.FailingScope", () => throw expected);

        InvalidOperationException first = await Assert.ThrowsAsync<InvalidOperationException>(
            () => executor.RunAsync(() => 42));
        InvalidOperationException second = await Assert.ThrowsAsync<InvalidOperationException>(
            () => executor.RunAsync(() => { }));

        Assert.Same(expected, first);
        Assert.Same(expected, second);
        Assert.True(SpinWait.SpinUntil(() => !executor.IsWorkerAlive, TimeSpan.FromSeconds(5)));
    }

    private static void AssertOffset(string fieldName, int expectedOffset)
    {
        nint actualOffset = Marshal.OffsetOf<NativeVssProvider.VssSnapshotProp>(fieldName);
        Assert.Equal(expectedOffset, (int)actualOffset);
    }
}
