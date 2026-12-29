using Xunit.Abstractions;

namespace Stilldisk.Vss.Tests;

public sealed class VssTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("C:", @"C:\")]
    [InlineData("c:\\", @"C:\")]
    [InlineData("C", @"C:\")]
    [InlineData("d", @"D:\")]
    [InlineData("  e:  ", @"E:\")]
    public void NormalizeVolumePathReturnsUppercaseDriveRoot(string input, string expected)
    {
        string actual = VssPathHelper.NormalizeVolumePath(input);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("C:\r\n")]
    [InlineData("C:\t")]
    [InlineData("é:\\")]
    [InlineData(@"\\server\share")]
    [InlineData(@"\\.\C:")]
    [InlineData(@"\\?\C:\")]
    [InlineData(@"..\foo")]
    [InlineData(@"1:\")]
    [InlineData(@"C:\\")]
    [InlineData(@"C:\folder\")]
    [InlineData(@"C:\folder")]
    [InlineData("C:/")]
    [InlineData(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\")]
    public void NormalizeVolumePathRejectsInvalidPaths(string? input)
    {
        Assert.Throws<ArgumentException>(() => VssPathHelper.NormalizeVolumePath(input));
    }

    [Fact]
    public async Task FakeVssProviderAbortsWhenDisposedWithoutComplete()
    {
        FakeVssProvider provider = new();

        IVssSnapshotHandle handle = await provider.CreateSnapshotAsync("c:");
        Assert.Equal(VssBackupMode.Full, provider.LastBackupMode);
        Assert.Equal(@"C:\", handle.VolumePath);
        Assert.NotEqual(Guid.Empty, handle.SnapshotId);
        Assert.False(string.IsNullOrWhiteSpace(handle.SnapshotDevicePath));
        Assert.Equal(TimeSpan.Zero, handle.CreatedUtc.Offset);

        await Task.WhenAll(handle.DisposeAsync().AsTask(), Task.Run(handle.Dispose), handle.DisposeAsync().AsTask());

        Assert.Equal(0, provider.CompleteCount);
        Assert.Equal(1, provider.AbortCount);
        Assert.Equal(1, provider.DisposeCount);
    }

    [Fact]
    public async Task FakeVssProviderCompletesWithoutAbortWhenMarkedComplete()
    {
        FakeVssProvider provider = new();

        await using (IVssSnapshotHandle handle = await provider.CreateSnapshotAsync("D:", VssBackupMode.Full))
        {
            await handle.CompleteBackupAsync();
            await handle.CompleteBackupAsync();
        }

        Assert.Equal(1, provider.CompleteCount);
        Assert.Equal(0, provider.AbortCount);
        Assert.Equal(1, provider.DisposeCount);
    }

    [Fact]
    public async Task SmokeProbeUsesCopyModeAndAbortsOnDispose()
    {
        FakeVssProvider provider = new();

        VssSmokeResult result = await AlphaVssSmokeProbe.RunAsync(provider, "C");

        Assert.True(result.Succeeded);
        Assert.True(result.Probe.IsAvailable);
        Assert.Equal(VssBackupMode.Copy, provider.LastBackupMode);
        Assert.NotNull(result.SnapshotId);
        Assert.False(string.IsNullOrWhiteSpace(result.SnapshotDevicePath));
        Assert.Equal(0, provider.CompleteCount);
        Assert.Equal(1, provider.AbortCount);
        Assert.Equal(1, provider.DisposeCount);
    }

    [Fact]
    public async Task SmokeProbeStopsWhenProviderIsUnavailable()
    {
        FakeVssProvider provider = new(isAvailable: false);

        VssSmokeResult result = await AlphaVssSmokeProbe.RunAsync(provider, "C:");

        Assert.False(result.Succeeded);
        Assert.False(result.Probe.IsAvailable);
        Assert.Null(result.SnapshotId);
        Assert.Equal(0, provider.CreateCount);
    }

    [Fact]
    public async Task SmokeProbeRejectsInvalidPathAndPropagatesException()
    {
        FakeVssProvider provider = new();

        await Assert.ThrowsAsync<ArgumentException>(() => AlphaVssSmokeProbe.RunAsync(provider, @"..\bad"));
        Assert.Equal(0, provider.AbortCount);
        Assert.Equal(0, provider.DisposeCount);
    }

    [Fact]
    public async Task SmokeProbeDisposesAndAbortsHandleWhenMetadataIsIncomplete()
    {
        FakeVssProvider provider = new(returnEmptyDevicePath: true);

        VssSmokeResult result = await AlphaVssSmokeProbe.RunAsync(provider, "C:");

        Assert.False(result.Succeeded);
        Assert.Equal(0, provider.CompleteCount);
        Assert.Equal(1, provider.AbortCount);
        Assert.Equal(1, provider.DisposeCount);
    }

    [Fact]
    public async Task AlphaVssProviderRejectsInvalidVolumePathBeforeElevationOrVss()
    {
        AlphaVssProvider provider = new();

        await Assert.ThrowsAsync<ArgumentException>(() => provider.CreateSnapshotAsync(@"\\server\share"));
    }

    [Fact]
    public void AlphaVssProviderProbeReportsNativeLoadResult()
    {
        AlphaVssProvider provider = new();

        VssProbeResult result = provider.Probe();

        output.WriteLine($"IsAvailable={result.IsAvailable}; Implementation={result.ImplementationName}; Details={result.Details}");
        Assert.Equal(AlphaVssProvider.ImplementationName, result.ImplementationName);
        Assert.False(string.IsNullOrWhiteSpace(result.Details));
    }

    private sealed class FakeVssProvider(bool isAvailable = true, bool returnEmptyDevicePath = false) : IVssProvider
    {
        public int CreateCount { get; private set; }

        public int CompleteCount { get; private set; }

        public int AbortCount { get; private set; }

        public int DisposeCount { get; private set; }

        public VssBackupMode? LastBackupMode { get; private set; }

        public VssProbeResult Probe()
        {
            return new VssProbeResult(
                IsAvailable: isAvailable,
                Details: isAvailable ? "Fake provider ready." : "Fake provider unavailable.",
                ImplementationName: "Fake");
        }

        public Task<IVssSnapshotHandle> CreateSnapshotAsync(
            string volumePath,
            VssBackupMode backupMode = VssBackupMode.Full,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string normalized = VssPathHelper.NormalizeVolumePath(volumePath);
            CreateCount++;
            LastBackupMode = backupMode;
            Guid snapshotId = Guid.NewGuid();
            string devicePath = returnEmptyDevicePath
                ? string.Empty
                : $@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy{CreateCount}";

            IVssSnapshotHandle handle = new FakeSnapshotHandle(
                snapshotId,
                normalized,
                devicePath,
                DateTimeOffset.UtcNow,
                () => CompleteCount++,
                () => AbortCount++,
                () => DisposeCount++);

            return Task.FromResult(handle);
        }

        private sealed class FakeSnapshotHandle(
            Guid snapshotId,
            string volumePath,
            string snapshotDevicePath,
            DateTimeOffset createdUtc,
            Action onComplete,
            Action onAbort,
            Action onDispose) : IVssSnapshotHandle
        {
            private readonly Lock _gate = new();
            private bool _completed;
            private bool _disposed;

            public Guid SnapshotId { get; } = snapshotId;

            public string VolumePath { get; } = volumePath;

            public string SnapshotDevicePath { get; } = snapshotDevicePath;

            public DateTimeOffset CreatedUtc { get; } = createdUtc;

            public Task CompleteBackupAsync(CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);

                    if (!_completed)
                    {
                        _completed = true;
                        onComplete();
                    }
                }

                return Task.CompletedTask;
            }

            public void Dispose()
            {
                bool shouldAbort;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    shouldAbort = !_completed;
                }

                if (shouldAbort)
                {
                    onAbort();
                }

                onDispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
