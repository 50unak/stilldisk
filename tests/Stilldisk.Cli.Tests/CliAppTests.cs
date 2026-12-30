using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml.Linq;
using Stilldisk.Disk;
using Stilldisk.Engine;
using Stilldisk.Format;
using Stilldisk.Scheduler;
using Stilldisk.Vss;

namespace Stilldisk.Cli.Tests;

public sealed class CliAppTests : IDisposable
{
    private const string SourceDiskGuid = "11111111-2222-3333-4444-555555555555";
    private const string TargetDiskGuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    private readonly string _tempDir;
    private readonly string _backupDir;

    public CliAppTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"stilldisk-cli-tests-{Guid.NewGuid():N}");
        _backupDir = Path.Combine(_tempDir, "backup");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("help")]
    public async Task HelpReturnsZeroAndWritesUsage(string helpToken)
    {
        var (app, stdout, stderr) = CreateHarness();

        int exitCode = await app.RunAsync([helpToken]);

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Contains("Usage:", stdout.ToString());
        Assert.Contains("probe-vss", stdout.ToString());
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public async Task SubcommandHelpFlagReturnsZero()
    {
        var (app, stdout, stderr) = CreateHarness();

        int exitCode = await app.RunAsync(["backup", "--help"]);

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Contains("stilldisk backup", stdout.ToString());
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public async Task EmptyArgsReturnsInvalidArgs()
    {
        var (app, _, stderr) = CreateHarness();

        int exitCode = await app.RunAsync([]);

        Assert.Equal(CliApp.ExitInvalidArgs, exitCode);
        Assert.Contains("Usage:", stderr.ToString());
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("list", "--unknown")]
    [InlineData("list", "extra")]
    [InlineData("list", "--json", "--json")]
    [InlineData("probe-vss", "--bad")]
    [InlineData("smoke-vss")]
    [InlineData("smoke-vss", "--volume")]
    [InlineData("smoke-vss", "--volume", "not-a-volume")]
    [InlineData("smoke-vss", "--volume", "C:", "--volume", "D:")]
    [InlineData("backup", "--source", SourceDiskGuid)]
    [InlineData("backup", "--dest", "C:\\out")]
    [InlineData("backup", "--source", SourceDiskGuid, "--dest", "D:\\out", "--copy", "--copy")]
    [InlineData("backup", "--source", SourceDiskGuid, "--dest", "D:\\out", "--chunk-size-mib", "0")]
    [InlineData("backup", "--source", SourceDiskGuid, "--dest", "D:\\out", "--chunk-size-mib", "-2")]
    [InlineData("backup", "--source", SourceDiskGuid, "--dest", "D:\\out", "--chunk-size-mib", "abc")]
    [InlineData("backup", "--source", SourceDiskGuid, "--dest", "D:\\out", "--chunk-size-mib", "2048")]
    [InlineData("backup", "--source", SourceDiskGuid, "--dest", "D:\\out", "--partitions", "")]
    [InlineData("backup", "--source", SourceDiskGuid, "--dest", "D:\\out", "--partitions", "0,,1")]
    [InlineData("backup", "--source", SourceDiskGuid, "--dest", "D:\\out", "--partitions", "-1")]
    [InlineData("backup", "--source", "--dest", "D:\\out")]
    [InlineData("backup", "--source", "--dest=D:\\out")]
    [InlineData("backup", "--source", "--unknown")]
    [InlineData("backup", "--source", "")]
    [InlineData("backup", "--source", SourceDiskGuid, "--dest", "D:\\out", "--chunk-size-mib", "+4")]
    [InlineData("backup", "--source", SourceDiskGuid, "--dest", "D:\\out", "--chunk-size-mib", " 4 ")]
    [InlineData("backup", "--source", SourceDiskGuid, "--dest", "D:\\out", "--partitions", "0,0")]
    [InlineData("backup", "--source", SourceDiskGuid, "--dest", "D:\\out", "--partitions", "0, +1")]
    [InlineData("backup", "--source", SourceDiskGuid, "--dest", "D:\\out", "--partitions", "0,foo")]
    [InlineData("verify")]
    [InlineData("restore", "--backup", "b", "--target", TargetDiskGuid)]
    [InlineData("restore", "--backup", "b", "--target", TargetDiskGuid, "--partition", "-1")]
    [InlineData("restore", "--backup", "b", "--target", TargetDiskGuid, "--partition", "+0")]
    [InlineData("restore", "--backup", "b", "--target", TargetDiskGuid, "--partition", "x")]
    [InlineData("schedule")]
    [InlineData("schedule", "--json")]
    [InlineData("schedule", "bogus")]
    [InlineData("schedule", "bogus", "--json")]
    [InlineData("schedule", "status", "--bad")]
    [InlineData("schedule", "remove", "extra")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", "D:\\out", "--frequency", "daily")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", "D:\\out", "--frequency", "hourly", "--time", "02:30")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", "D:\\out", "--frequency", "daily", "--time", "2:30")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", "D:\\out", "--frequency", "daily", "--time", "25:00")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", "D:\\out", "--frequency", "daily", "--time", "02:30:00")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", "D:\\out", "--frequency", "daily", "--time", "02:30", "--days", "mon")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", "D:\\out", "--frequency", "weekly", "--time", "02:30")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", "D:\\out", "--frequency", "weekly", "--time", "02:30", "--days", "mon,MON")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", "D:\\out", "--frequency", "weekly", "--time", "02:30", "--days", "mon,,fri")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", "D:\\out", "--frequency", "weekly", "--time", "02:30", "--days", "monday")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", "D:\\out", "--frequency", "weekly", "--time", "02:30", "--json")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", "D:\\out", "--frequency", "daily", "--time", "25:00", "--json")]
    public async Task InvalidArgumentsReturnExitCodeTwo(params string[] args)
    {
        var (app, stdout, stderr) = CreateHarness();

        int exitCode = await app.RunAsync(args);

        Assert.Equal(CliApp.ExitInvalidArgs, exitCode);
        if (args.Contains("--json", StringComparer.Ordinal))
        {
            Assert.Equal(string.Empty, stderr.ToString());
            using JsonDocument doc = JsonDocument.Parse(stdout.ToString());
            Assert.Equal(CliApp.ExitInvalidArgs, doc.RootElement.GetProperty("exitCode").GetInt32());
            Assert.NotEmpty(doc.RootElement.GetProperty("error").GetString()!);
        }
        else
        {
            Assert.Equal(string.Empty, stdout.ToString());
            Assert.NotEmpty(stderr.ToString());
        }
    }

    [Fact]
    public async Task ListPrintsDisksWithOsMarkerAndPartitions()
    {
        DiskDescriptor osDisk = CreateSourceDisk(4096, 8192);
        DiskDescriptor dataDisk = CreateTargetDisk(16384);
        var (app, stdout, stderr) = CreateHarness(disks: [osDisk, dataDisk]);

        int exitCode = await app.RunAsync(["list"]);

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        string output = stdout.ToString();
        Assert.Contains("[OS]", output);
        Assert.Contains(SourceDiskGuid, output);
        Assert.Contains(TargetDiskGuid, output);
        Assert.Contains("Partition 1: EFI", output);
        Assert.Contains(@"Q:\", output);
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public async Task ListJsonOutputsStructuredDiskArray()
    {
        DiskDescriptor osDisk = CreateSourceDisk(4096, 8192);
        var (app, stdout, stderr) = CreateHarness(disks: [osDisk]);

        int exitCode = await app.RunAsync(["list", "--json"]);

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());

        using JsonDocument doc = JsonDocument.Parse(stdout.ToString());
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(1, doc.RootElement.GetArrayLength());
        JsonElement first = doc.RootElement[0];
        Assert.True(first.GetProperty("isOsDisk").GetBoolean());
        Assert.Equal(SourceDiskGuid, first.GetProperty("gptDiskId").GetString());
        Assert.Equal("gpt", first.GetProperty("partitionStyle").GetString());
    }

    [Fact]
    public async Task ProbeVssReturnsZeroWhenAvailableAndOneWhenUnavailable()
    {
        var (availableApp, availableOut, availableErr) = CreateHarness(
            probeResult: new VssProbeResult(true, "Loaded ok.", "FakeVSS"));
        int okCode = await availableApp.RunAsync(["probe-vss"]);
        Assert.Equal(CliApp.ExitSuccess, okCode);
        Assert.Contains("VSS available", availableOut.ToString());
        Assert.Equal(string.Empty, availableErr.ToString());

        var (unavailableApp, unavailableOut, unavailableErr) = CreateHarness(
            probeResult: new VssProbeResult(false, "Missing DLL.", "FakeVSS"));
        int failCode = await unavailableApp.RunAsync(["probe-vss"]);
        Assert.Equal(CliApp.ExitFailure, failCode);
        Assert.Equal(string.Empty, unavailableOut.ToString());
        Assert.Contains("VSS unavailable", unavailableErr.ToString());

        var (jsonApp, jsonOut, _) = CreateHarness(
            probeResult: new VssProbeResult(true, "Loaded ok.", "FakeVSS"));
        int jsonCode = await jsonApp.RunAsync(["probe-vss", "--json"]);
        Assert.Equal(CliApp.ExitSuccess, jsonCode);
        using JsonDocument doc = JsonDocument.Parse(jsonOut.ToString());
        Assert.True(doc.RootElement.GetProperty("isAvailable").GetBoolean());
        Assert.Equal("FakeVSS", doc.RootElement.GetProperty("implementationName").GetString());
    }

    [Fact]
    public async Task SmokeVssHandlesSuccessFailureAndNormalizedVolume()
    {
        string? observedVolume = null;
        Guid snapshotId = Guid.NewGuid();
        var (okApp, okOut, okErr) = CreateHarness(
            smokeProbe: (volume, _) =>
            {
                observedVolume = volume;
                return Task.FromResult(new VssSmokeResult(
                    new VssProbeResult(true, "ok", "FakeVSS"),
                    Succeeded: true,
                    SnapshotId: snapshotId,
                    SnapshotDevicePath: @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy1",
                    Details: "Smoke passed."));
            });

        int okCode = await okApp.RunAsync(["smoke-vss", "--volume", "c:"]);
        Assert.Equal(CliApp.ExitSuccess, okCode);
        Assert.Equal(@"C:\", observedVolume);
        Assert.Contains(snapshotId.ToString(), okOut.ToString());
        Assert.Equal(string.Empty, okErr.ToString());

        var (failApp, failOut, _) = CreateHarness(
            smokeProbe: (_, _) => Task.FromResult(new VssSmokeResult(
                new VssProbeResult(false, "bad", "FakeVSS"),
                Succeeded: false,
                SnapshotId: null,
                SnapshotDevicePath: null,
                Details: "Probe failed.")));

        int failCode = await failApp.RunAsync(["smoke-vss", "--volume", "C:", "--json"]);
        Assert.Equal(CliApp.ExitFailure, failCode);
        using JsonDocument doc = JsonDocument.Parse(failOut.ToString());
        Assert.False(doc.RootElement.GetProperty("succeeded").GetBoolean());
    }

    [Fact]
    public async Task SmokeVssUsesDefaultVssSmokeProbeInCopyModeWithoutComplete()
    {
        FakeVssProvider vss = new(new VssProbeResult(true, "ok", "FakeVSS"));
        var (app, stdout, stderr) = CreateHarness(vssProvider: vss);

        int exitCode = await app.RunAsync(["smoke-vss", "--volume", "C:"]);

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Equal(VssBackupMode.Copy, vss.LastBackupMode);
        Assert.Equal(1, vss.CreateCount);
        Assert.Equal(0, vss.CompleteCount);
        Assert.Equal(1, vss.DisposeCount);
        Assert.Contains("passed", stdout.ToString());
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public async Task BackupCapturesLetteredAndRawPartitionsWithProgressAndVerifies()
    {
        byte[] efiBytes = CreatePattern(4096, seed: 1);
        byte[] osBytes = CreatePattern(8192, seed: 2);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length);
        FakeVssProvider vss = new();
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });

        var (app, stdout, stderr) = CreateHarness(disks: [sourceDisk], vssProvider: vss, opener: opener);

        int backupExit = await app.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
            "--chunk-size-mib", "1",
            "--copy",
        ]);

        Assert.Equal(CliApp.ExitSuccess, backupExit);
        Assert.Equal(VssBackupMode.Copy, vss.LastBackupMode);
        Assert.Equal(1, vss.CompleteCount);
        Assert.Contains("[snapshot]", stderr.ToString());
        Assert.Contains("[capture]", stderr.ToString());
        Assert.Contains("[complete]", stderr.ToString());
        Assert.Contains("Backup complete.", stdout.ToString());
        Assert.Contains("Partitions: 2", stdout.ToString());

        var (verifyApp, verifyOut, verifyErr) = CreateHarness();
        int verifyExit = await verifyApp.RunAsync(["verify", "--backup", _backupDir]);
        Assert.Equal(CliApp.ExitSuccess, verifyExit);
        Assert.Contains("Backup is valid.", verifyOut.ToString());
        Assert.Equal(string.Empty, verifyErr.ToString());
    }

    [Fact]
    public async Task BackupSupportsNoRawPartitionsAndJsonOutput()
    {
        byte[] efiBytes = CreatePattern(4096, seed: 3);
        byte[] osBytes = CreatePattern(4096, seed: 4);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length);
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });

        var (app, stdout, stderr) = CreateHarness(disks: [sourceDisk], opener: opener);

        int exitCode = await app.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
            "--no-raw",
            "--partitions", "2",
            "--json",
        ]);

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());

        using JsonDocument doc = JsonDocument.Parse(stdout.ToString());
        Assert.Equal(1, doc.RootElement.GetProperty("partitionCount").GetInt32());
        Assert.Equal(4096, doc.RootElement.GetProperty("totalRawBytes").GetInt64());
        Assert.False(doc.RootElement.GetProperty("includeRawPartitions").GetBoolean());
        Assert.Equal("full", doc.RootElement.GetProperty("backupMode").GetString());
    }

    [Fact]
    public async Task VerifyReturnsOneAndPrintsErrorsForCorruptBackup()
    {
        await CreateSampleBackupAsync();

        string chunkFile = Directory.EnumerateFiles(
            Path.Combine(_backupDir, BackupStore.ChunksDirectoryName),
            "*.zst",
            SearchOption.AllDirectories).First();
        byte[] bytes = await File.ReadAllBytesAsync(chunkFile);
        bytes[0] ^= 0xFF;
        await File.WriteAllBytesAsync(chunkFile, bytes);

        var (app, stdout, stderr) = CreateHarness();
        int exitCode = await app.RunAsync(["verify", "--backup", _backupDir]);

        Assert.Equal(CliApp.ExitFailure, exitCode);
        Assert.Equal(string.Empty, stdout.ToString());
        Assert.Contains("Backup verification failed", stderr.ToString());

        var (jsonApp, jsonOut, _) = CreateHarness();
        int jsonExit = await jsonApp.RunAsync(["verify", "--backup", _backupDir, "--json"]);
        Assert.Equal(CliApp.ExitFailure, jsonExit);
        using JsonDocument doc = JsonDocument.Parse(jsonOut.ToString());
        Assert.False(doc.RootElement.GetProperty("isValid").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("errors").GetArrayLength() > 0);
    }

    [Fact]
    public async Task RestoreRejectsUnconfirmedAndOsDiskAndSucceedsForConfirmedNonOsTarget()
    {
        byte[] osBytes = await CreateSampleBackupAsync();
        DiskDescriptor osDisk = CreateSourceDisk(4096, osBytes.Length);
        DiskDescriptor targetDisk = CreateTargetDisk(osDisk.SizeBytes);

        // Unconfirmed
        var (unconfirmedApp, _, unconfirmedErr) = CreateHarness(disks: [osDisk, targetDisk]);
        int unconfirmedExit = await unconfirmedApp.RunAsync([
            "restore",
            "--backup", _backupDir,
            "--target", TargetDiskGuid,
            "--partition", "2",
        ]);
        Assert.Equal(CliApp.ExitFailure, unconfirmedExit);
        Assert.Contains("confirmation", unconfirmedErr.ToString(), StringComparison.OrdinalIgnoreCase);

        // OS disk target
        var (osTargetApp, _, osTargetErr) = CreateHarness(disks: [osDisk, targetDisk]);
        int osTargetExit = await osTargetApp.RunAsync([
            "restore",
            "--backup", _backupDir,
            "--target", SourceDiskGuid,
            "--partition", "2",
            "--confirm-non-os",
        ]);
        Assert.Equal(CliApp.ExitFailure, osTargetExit);
        Assert.Contains("OS disk", osTargetErr.ToString(), StringComparison.OrdinalIgnoreCase);

        // Confirmed non-OS target
        FakePartitionStreamOpener targetOpener = new([], []);
        var (okApp, okOut, okErr) = CreateHarness(disks: [osDisk, targetDisk], opener: targetOpener);
        int okExit = await okApp.RunAsync([
            "restore",
            "--backup", _backupDir,
            "--target", TargetDiskGuid,
            "--partition", "2",
            "--confirm-non-os",
            "--json",
        ]);
        Assert.Equal(CliApp.ExitSuccess, okExit);
        Assert.Equal(string.Empty, okErr.ToString());
        Assert.Equal(osBytes, targetOpener.RestoredData[2]);

        using JsonDocument doc = JsonDocument.Parse(okOut.ToString());
        Assert.True(doc.RootElement.GetProperty("restored").GetBoolean());
        Assert.Equal(2, doc.RootElement.GetProperty("partitionIndex").GetInt32());
    }

    [Fact]
    public async Task RestoreWithWindowsOpenerReportsRecoveryIsoHint()
    {
        byte[] osBytes = await CreateSampleBackupAsync();
        DiskDescriptor osDisk = CreateSourceDisk(4096, osBytes.Length);
        DiskDescriptor targetDisk = CreateTargetDisk(osDisk.SizeBytes);

        var (app, _, stderr) = CreateHarness(
            disks: [osDisk, targetDisk],
            opener: new WindowsPartitionStreamOpener());

        int exitCode = await app.RunAsync([
            "restore",
            "--backup", _backupDir,
            "--target", TargetDiskGuid,
            "--partition", "2",
            "--confirm-non-os",
        ]);

        Assert.Equal(CliApp.ExitFailure, exitCode);
        Assert.Contains("recovery/restore.py", stderr.ToString());
    }

    [Fact]
    public async Task UnauthorizedAccessExceptionPrintsAdminHintAndReturnsOne()
    {
        var (app, stdout, stderr) = CreateHarness(
            diskDiscovery: new ThrowingDiskDiscovery(new UnauthorizedAccessException("Access denied.")));

        int exitCode = await app.RunAsync(["list"]);

        Assert.Equal(CliApp.ExitFailure, exitCode);
        Assert.Equal(string.Empty, stdout.ToString());
        Assert.Contains("Administrator privileges required:", stderr.ToString());
        Assert.Contains("Access denied.", stderr.ToString());
    }

    [Fact]
    public async Task BackupAllowsWhitespaceAroundCommaSeparatedPartitionIndices()
    {
        byte[] efiBytes = CreatePattern(4096, seed: 5);
        byte[] osBytes = CreatePattern(4096, seed: 6);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length);
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });

        var (app, stdout, stderr) = CreateHarness(disks: [sourceDisk], opener: opener);

        int exitCode = await app.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
            "--partitions", "1, 2",
            "--json",
        ]);

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        using JsonDocument doc = JsonDocument.Parse(stdout.ToString());
        Assert.Equal(2, doc.RootElement.GetProperty("partitionCount").GetInt32());
    }

    [Fact]
    public async Task RestoreWithCorruptManifestReturnsExitCodeOne()
    {
        Directory.CreateDirectory(_backupDir);
        await File.WriteAllTextAsync(Path.Combine(_backupDir, BackupStore.ManifestFileName), "{ invalid json");

        var (app, _, stderr) = CreateHarness();
        int exitCode = await app.RunAsync([
            "restore",
            "--backup", _backupDir,
            "--target", TargetDiskGuid,
            "--partition", "2",
            "--confirm-non-os",
        ]);

        Assert.Equal(CliApp.ExitFailure, exitCode);
        Assert.Contains("Error:", stderr.ToString());
    }

    [Fact]
    public async Task ComExceptionReturnsExitCodeOne()
    {
        Exception comError = Marshal.GetExceptionForHR(unchecked((int)0x80042306))!;
        var (app, _, stderr) = CreateHarness(
            diskDiscovery: new ThrowingDiskDiscovery(comError));

        int exitCode = await app.RunAsync(["list"]);

        Assert.Equal(CliApp.ExitFailure, exitCode);
        Assert.Contains("0x80042306", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task JsonErrorOutputIsWrittenToStdoutForArgumentRuntimeUnauthorizedAndCancelledErrors()
    {
        // Argument error
        var (argApp, argOut, argErr) = CreateHarness();
        int argExit = await argApp.RunAsync(["backup", "--source", SourceDiskGuid, "--json"]);
        Assert.Equal(CliApp.ExitInvalidArgs, argExit);
        Assert.Equal(string.Empty, argErr.ToString());
        using (JsonDocument doc = JsonDocument.Parse(argOut.ToString()))
        {
            Assert.Equal(CliApp.ExitInvalidArgs, doc.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Contains("--dest", doc.RootElement.GetProperty("error").GetString());
        }

        // Runtime error
        Exception comError = Marshal.GetExceptionForHR(unchecked((int)0x80042306))!;
        var (rtApp, rtOut, rtErr) = CreateHarness(
            diskDiscovery: new ThrowingDiskDiscovery(comError));
        int rtExit = await rtApp.RunAsync(["list", "--json"]);
        Assert.Equal(CliApp.ExitFailure, rtExit);
        Assert.Equal(string.Empty, rtErr.ToString());
        using (JsonDocument doc = JsonDocument.Parse(rtOut.ToString()))
        {
            Assert.Equal(CliApp.ExitFailure, doc.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Contains("0x80042306", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        }

        // Unauthorized error
        var (authApp, authOut, authErr) = CreateHarness(
            diskDiscovery: new ThrowingDiskDiscovery(new UnauthorizedAccessException("Access denied.")));
        int authExit = await authApp.RunAsync(["list", "--json"]);
        Assert.Equal(CliApp.ExitFailure, authExit);
        Assert.Equal(string.Empty, authErr.ToString());
        using (JsonDocument doc = JsonDocument.Parse(authOut.ToString()))
        {
            Assert.Equal(CliApp.ExitFailure, doc.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Contains("Administrator privileges required:", doc.RootElement.GetProperty("error").GetString());
        }

        // Cancelled error
        using CancellationTokenSource cts = new();
        cts.Cancel();
        var (cancelApp, cancelOut, cancelErr) = CreateHarness();
        int cancelExit = await cancelApp.RunAsync(["list", "--json"], cts.Token);
        Assert.Equal(CliApp.ExitCancelled, cancelExit);
        Assert.Equal(string.Empty, cancelErr.ToString());
        using (JsonDocument doc = JsonDocument.Parse(cancelOut.ToString()))
        {
            Assert.Equal(CliApp.ExitCancelled, doc.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Contains("cancelled", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task CancelledTokenReturnsExitCode130()
    {
        using CancellationTokenSource cts = new();
        cts.Cancel();
        var (app, _, stderr) = CreateHarness();

        int exitCode = await app.RunAsync(["list"], cts.Token);

        Assert.Equal(CliApp.ExitCancelled, exitCode);
        Assert.Contains("cancelled", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BackupWithParentReusesChunksAndReportsIncrementalStats()
    {
        byte[] efiBytes = CreatePattern(4096, seed: 11);
        byte[] osBytes = CreatePattern(8192, seed: 22);
        string parentDir = Path.Combine(_tempDir, "parent");
        string childDir = Path.Combine(_tempDir, "child");
        string textChildDir = Path.Combine(_tempDir, "child-text");
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length);
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });

        var (baseApp, _, _) = CreateHarness(disks: [sourceDisk], opener: opener);
        int baseExit = await baseApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", parentDir,
            "--chunk-size-mib", "1",
        ]);
        Assert.Equal(CliApp.ExitSuccess, baseExit);

        var (jsonApp, jsonOut, jsonErr) = CreateHarness(disks: [sourceDisk], opener: opener);
        int jsonExit = await jsonApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", childDir,
            "--parent", parentDir,
            "--chunk-size-mib", "1",
            "--json",
        ]);
        Assert.Equal(CliApp.ExitSuccess, jsonExit);
        Assert.Equal(string.Empty, jsonErr.ToString());

        using (JsonDocument doc = JsonDocument.Parse(jsonOut.ToString()))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("reusedChunkCount").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("newChunkCount").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("bytesWrittenCompressed").GetInt64());
        }

        var (textApp, textOut, _) = CreateHarness(disks: [sourceDisk], opener: opener);
        int textExit = await textApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", textChildDir,
            "--parent", parentDir,
            "--chunk-size-mib", "1",
        ]);
        Assert.Equal(CliApp.ExitSuccess, textExit);
        string text = textOut.ToString();
        Assert.Contains("Reused:     2", text);
        Assert.Contains("New chunks: 0", text);
        Assert.Contains("Written:    0", text);
    }

    [Fact]
    public async Task BackupWithSameOrMissingParentReturnsExitCodeOne()
    {
        byte[] efiBytes = CreatePattern(4096, seed: 31);
        byte[] osBytes = CreatePattern(4096, seed: 32);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length);
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });

        var (sameApp, _, sameErr) = CreateHarness(disks: [sourceDisk], opener: opener);
        int sameExit = await sameApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
            "--parent", _backupDir,
        ]);
        Assert.Equal(CliApp.ExitFailure, sameExit);
        Assert.Contains("same", sameErr.ToString(), StringComparison.OrdinalIgnoreCase);

        string missingParent = Path.Combine(_tempDir, "does-not-exist");
        var (missingApp, _, missingErr) = CreateHarness(disks: [sourceDisk], opener: opener);
        int missingExit = await missingApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
            "--parent", missingParent,
        ]);
        Assert.Equal(CliApp.ExitFailure, missingExit);
        Assert.Contains("not found", missingErr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ScheduleInstallDailyAndWeeklyPassExpectedXmlToRunner()
    {
        string? capturedXml = null;
        IReadOnlyList<string>? capturedArgs = null;
        FakeTaskSchedulerRunner runner = new(args =>
        {
            capturedArgs = args;
            if (args.Count >= 5 && string.Equals(args[3], "/XML", StringComparison.Ordinal))
            {
                capturedXml = File.ReadAllText(args[4]);
            }

            return new TaskSchedulerCommandResult(0, "SUCCESS", string.Empty);
        });

        var (weeklyApp, weeklyOut, weeklyErr) = CreateHarness(
            schedulerService: new TaskSchedulerService(runner));
        int weeklyExit = await weeklyApp.RunAsync([
            "schedule",
            "install",
            "--source", SourceDiskGuid,
            "--dest", @"D:\Backups\Weekly",
            "--frequency", "weekly",
            "--time", "02:30",
            "--days", "mon,wed,fri",
            "--exe", @"C:\Tools\stilldisk.exe",
            "--chunk-size-mib", "8",
            "--parent", @"D:\Backups\Base",
            "--copy",
            "--no-raw",
            "--json",
        ]);

        Assert.Equal(CliApp.ExitSuccess, weeklyExit);
        Assert.Equal(string.Empty, weeklyErr.ToString());
        Assert.Equal(BackupScheduleConfig.DefaultTaskName, capturedArgs![2]);

        using (JsonDocument doc = JsonDocument.Parse(weeklyOut.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("installed").GetBoolean());
            Assert.Equal(BackupScheduleConfig.DefaultTaskName, doc.RootElement.GetProperty("taskName").GetString());
            Assert.Equal("weekly", doc.RootElement.GetProperty("frequency").GetString());
            Assert.Equal("02:30", doc.RootElement.GetProperty("timeOfDay").GetString());
            Assert.Equal(@"D:\Backups\Base", doc.RootElement.GetProperty("parentBackupDirectory").GetString());
            Assert.Equal(8, doc.RootElement.GetProperty("chunkSizeMiB").GetInt32());
            Assert.True(doc.RootElement.GetProperty("copyMode").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("includeRawPartitions").GetBoolean());
            Assert.Equal("interactive", doc.RootElement.GetProperty("logonType").GetString());
            Assert.False(doc.RootElement.GetProperty("allowOnBatteries").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("startWhenAvailable").GetBoolean());
        }

        XDocument xmlDoc = XDocument.Parse(capturedXml!);
        XNamespace ns = TaskXmlBuilder.TaskNamespace;
        string? taskArguments = (string?)xmlDoc.Root!.Descendants(ns + "Arguments").Single();
        Assert.Contains("--parent D:\\Backups\\Base", taskArguments, StringComparison.Ordinal);
        Assert.Contains("--chunk-size-mib 8", taskArguments, StringComparison.Ordinal);
        Assert.Contains("--copy", taskArguments, StringComparison.Ordinal);
        Assert.Contains("--no-raw", taskArguments, StringComparison.Ordinal);

        var (dailyApp, dailyOut, dailyErr) = CreateHarness(
            schedulerService: new TaskSchedulerService(runner));
        int dailyExit = await dailyApp.RunAsync([
            "schedule",
            "install",
            "--source", SourceDiskGuid,
            "--dest", @"D:\Backups\Daily",
            "--frequency", "daily",
            "--time", "23:15",
            "--task-name", @"Stilldisk\DailyBackup",
            "--exe", @"C:\Tools\stilldisk.exe",
        ]);

        Assert.Equal(CliApp.ExitSuccess, dailyExit);
        Assert.Equal(string.Empty, dailyErr.ToString());
        Assert.Contains("Scheduled backup task installed.", dailyOut.ToString());
        Assert.Contains(@"Stilldisk\DailyBackup", dailyOut.ToString());
        Assert.Contains("Daily at 23:15", dailyOut.ToString());
        Assert.Contains("Logon type:  Interactive", dailyOut.ToString());
        Assert.Contains("On battery:  False", dailyOut.ToString());
        Assert.Contains("Catch up:    True", dailyOut.ToString());
        Assert.Equal(@"Stilldisk\DailyBackup", capturedArgs![2]);
    }

    [Fact]
    public async Task ScheduleInstallSupportsS4UAndBatteryAndCatchUpFlags()
    {
        string? capturedXml = null;
        FakeTaskSchedulerRunner runner = new(args =>
        {
            if (args.Count >= 5 && string.Equals(args[3], "/XML", StringComparison.Ordinal))
            {
                capturedXml = File.ReadAllText(args[4]);
            }

            return new TaskSchedulerCommandResult(0, "SUCCESS", string.Empty);
        });

        var (app, stdout, stderr) = CreateHarness(
            schedulerService: new TaskSchedulerService(runner, () => "S-1-5-21-100-200-300-1000"));
        int exit = await app.RunAsync([
            "schedule",
            "install",
            "--source", SourceDiskGuid,
            "--dest", @"D:\Backups\Daily",
            "--frequency", "daily",
            "--time", "03:00",
            "--exe", @"C:\Tools\stilldisk.exe",
            "--logon-type", "S4U",
            "--allow-on-battery",
            "--no-start-when-available",
            "--json",
        ]);

        Assert.Equal(CliApp.ExitSuccess, exit);
        Assert.Equal(string.Empty, stderr.ToString());

        using (JsonDocument doc = JsonDocument.Parse(stdout.ToString()))
        {
            Assert.Equal("s4u", doc.RootElement.GetProperty("logonType").GetString());
            Assert.True(doc.RootElement.GetProperty("allowOnBatteries").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("startWhenAvailable").GetBoolean());
        }

        XDocument xmlDoc = XDocument.Parse(capturedXml!);
        XNamespace ns = TaskXmlBuilder.TaskNamespace;
        Assert.Equal("S-1-5-21-100-200-300-1000", (string?)xmlDoc.Root!.Descendants(ns + "UserId").Single());
        Assert.Equal("S4U", (string?)xmlDoc.Root.Descendants(ns + "LogonType").Single());
        Assert.Equal("false", (string?)xmlDoc.Root.Descendants(ns + "DisallowStartIfOnBatteries").Single());
        Assert.Equal("false", (string?)xmlDoc.Root.Descendants(ns + "StartWhenAvailable").Single());

        var (badApp, _, badErr) = CreateHarness(schedulerService: new TaskSchedulerService(runner));
        int badExit = await badApp.RunAsync([
            "schedule",
            "install",
            "--source", SourceDiskGuid,
            "--dest", @"D:\Backups\Daily",
            "--frequency", "daily",
            "--time", "03:00",
            "--exe", @"C:\Tools\stilldisk.exe",
            "--logon-type", "password",
        ]);

        Assert.Equal(CliApp.ExitInvalidArgs, badExit);
        Assert.Contains("--logon-type", badErr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScheduleStatusHandlesExistingAndMissingTasks()
    {
        FakeTaskSchedulerRunner existsRunner = new(_ =>
            new TaskSchedulerCommandResult(0, "\"\\Stilldisk\\WeeklyBackup\",\"12/30/2026 2:00:00 AM\",\"Ready\"\r\n", string.Empty));
        var (existsApp, existsOut, existsErr) = CreateHarness(
            schedulerService: new TaskSchedulerService(existsRunner));
        int existsExit = await existsApp.RunAsync(["schedule", "status", "--json"]);
        Assert.Equal(CliApp.ExitSuccess, existsExit);
        Assert.Equal(string.Empty, existsErr.ToString());
        using (JsonDocument doc = JsonDocument.Parse(existsOut.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("exists").GetBoolean());
            Assert.Equal("Ready", doc.RootElement.GetProperty("state").GetString());
        }

        FakeTaskSchedulerRunner missingRunner = new(_ =>
            new TaskSchedulerCommandResult(1, string.Empty, "ERROR: The system cannot find the file specified."));
        var (missingApp, missingOut, missingErr) = CreateHarness(
            schedulerService: new TaskSchedulerService(missingRunner));
        int missingExit = await missingApp.RunAsync(["schedule", "status"]);
        Assert.Equal(CliApp.ExitSuccess, missingExit);
        Assert.Equal(string.Empty, missingErr.ToString());
        Assert.Contains("Scheduled task not found.", missingOut.ToString());
    }

    [Fact]
    public async Task ScheduleRemoveAndAccessDeniedErrorsBehaveAsExpected()
    {
        FakeTaskSchedulerRunner okRunner = new(_ =>
            new TaskSchedulerCommandResult(0, "SUCCESS: Deleted.", string.Empty));
        var (okApp, okOut, okErr) = CreateHarness(
            schedulerService: new TaskSchedulerService(okRunner));
        int okExit = await okApp.RunAsync(["schedule", "remove", "--task-name", @"Stilldisk\Custom", "--json"]);
        Assert.Equal(CliApp.ExitSuccess, okExit);
        Assert.Equal(string.Empty, okErr.ToString());
        using (JsonDocument doc = JsonDocument.Parse(okOut.ToString()))
        {
            Assert.True(doc.RootElement.GetProperty("removed").GetBoolean());
            Assert.Equal(@"Stilldisk\Custom", doc.RootElement.GetProperty("taskName").GetString());
        }

        FakeTaskSchedulerRunner deniedRunner = new(_ =>
            new TaskSchedulerCommandResult(1, string.Empty, "ERROR: Access is denied."));
        var (deniedInstallApp, _, deniedInstallErr) = CreateHarness(
            schedulerService: new TaskSchedulerService(deniedRunner));
        int deniedInstallExit = await deniedInstallApp.RunAsync([
            "schedule",
            "install",
            "--source", SourceDiskGuid,
            "--dest", @"D:\Backups\Daily",
            "--frequency", "daily",
            "--time", "01:00",
            "--exe", @"C:\Tools\stilldisk.exe",
        ]);
        Assert.Equal(CliApp.ExitFailure, deniedInstallExit);
        Assert.Contains("Administrator privileges required:", deniedInstallErr.ToString());

        var (deniedRemoveApp, _, deniedRemoveErr) = CreateHarness(
            schedulerService: new TaskSchedulerService(deniedRunner));
        int deniedRemoveExit = await deniedRemoveApp.RunAsync(["schedule", "remove"]);
        Assert.Equal(CliApp.ExitFailure, deniedRemoveExit);
        Assert.Contains("Administrator privileges required:", deniedRemoveErr.ToString());
    }

    [Fact]
    public async Task ScheduleWithoutInjectedServiceReturnsFailure()
    {
        var (app, stdout, stderr) = CreateHarness();
        int exitCode = await app.RunAsync(["schedule", "status"]);
        Assert.Equal(CliApp.ExitFailure, exitCode);
        Assert.Equal(string.Empty, stdout.ToString());
        Assert.Contains("not configured", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ScheduleInstallDefaultExeAcceptsStilldiskAndRejectsDotnet()
    {
        string? capturedCommand = null;
        FakeTaskSchedulerRunner runner = new(args =>
        {
            if (args.Count >= 5 && string.Equals(args[3], "/XML", StringComparison.Ordinal))
            {
                XDocument doc = XDocument.Parse(File.ReadAllText(args[4]));
                capturedCommand = (string?)doc.Root!.Descendants(TaskXmlBuilder.TaskNamespace + "Command").Single();
            }

            return new TaskSchedulerCommandResult(0, "SUCCESS", string.Empty);
        });

        var (okApp, okOut, okErr) = CreateHarness(
            schedulerService: new TaskSchedulerService(runner),
            processPathProvider: () => @"C:\Program Files\Stilldisk\stilldisk.exe");
        int okExit = await okApp.RunAsync([
            "schedule",
            "install",
            "--source", SourceDiskGuid,
            "--dest", @"D:\Backups\Daily",
            "--frequency", "daily",
            "--time", "02:30",
            "--json",
        ]);
        Assert.Equal(CliApp.ExitSuccess, okExit);
        Assert.Equal(string.Empty, okErr.ToString());
        Assert.Equal(@"C:\Program Files\Stilldisk\stilldisk.exe", capturedCommand);
        using (JsonDocument doc = JsonDocument.Parse(okOut.ToString()))
        {
            Assert.Equal(@"C:\Program Files\Stilldisk\stilldisk.exe", doc.RootElement.GetProperty("executablePath").GetString());
        }

        var (dotnetApp, dotnetOut, dotnetErr) = CreateHarness(
            schedulerService: new TaskSchedulerService(runner),
            processPathProvider: () => @"C:\Program Files\dotnet\dotnet.exe");
        int dotnetExit = await dotnetApp.RunAsync([
            "schedule",
            "install",
            "--source", SourceDiskGuid,
            "--dest", @"D:\Backups\Daily",
            "--frequency", "daily",
            "--time", "02:30",
        ]);
        Assert.Equal(CliApp.ExitInvalidArgs, dotnetExit);
        Assert.Equal(string.Empty, dotnetOut.ToString());
        Assert.Contains("stilldisk.exe", dotnetErr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--exe", dotnetErr.ToString(), StringComparison.Ordinal);

        var (dllApp, _, dllErr) = CreateHarness(
            schedulerService: new TaskSchedulerService(runner),
            processPathProvider: () => @"C:\Tools\stilldisk.dll");
        int dllExit = await dllApp.RunAsync([
            "schedule",
            "install",
            "--source", SourceDiskGuid,
            "--dest", @"D:\Backups\Daily",
            "--frequency", "daily",
            "--time", "02:30",
        ]);
        Assert.Equal(CliApp.ExitInvalidArgs, dllExit);
        Assert.Contains("--exe", dllErr.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("schedule", "install", "--source", "PhysicalDrive0", "--dest", @"D:\Backups\Daily", "--frequency", "daily", "--time", "02:30", "--exe", @"C:\Tools\stilldisk.exe")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", @"D:\Backups\Daily", "--parent", @"D:\Backups\Daily\", "--frequency", "daily", "--time", "02:30", "--exe", @"C:\Tools\stilldisk.exe")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", @"relative\dir", "--frequency", "daily", "--time", "02:30", "--exe", @"C:\Tools\stilldisk.exe")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", @"D:\Backups\Daily", "--frequency", "daily", "--time", "02:30", "--exe", @"stilldisk.exe")]
    [InlineData("schedule", "install", "--source", SourceDiskGuid, "--dest", @"D:\Backups\Daily", "--frequency", "daily", "--time", "02:30", "--task-name", @"Bad Name", "--exe", @"C:\Tools\stilldisk.exe")]
    [InlineData("schedule", "status", "--task-name", @"..\evil")]
    [InlineData("schedule", "remove", "--task-name", @"..\evil", "--json")]
    public async Task ScheduleValidatorErrorsReturnExitCodeTwo(params string[] args)
    {
        var (app, stdout, stderr) = CreateHarness();
        int exitCode = await app.RunAsync(args);

        Assert.Equal(CliApp.ExitInvalidArgs, exitCode);
        if (args.Contains("--json", StringComparer.Ordinal))
        {
            Assert.Equal(string.Empty, stderr.ToString());
            using JsonDocument doc = JsonDocument.Parse(stdout.ToString());
            Assert.Equal(CliApp.ExitInvalidArgs, doc.RootElement.GetProperty("exitCode").GetInt32());
            Assert.NotEmpty(doc.RootElement.GetProperty("error").GetString()!);
        }
        else
        {
            Assert.Equal(string.Empty, stdout.ToString());
            Assert.NotEmpty(stderr.ToString());
        }
    }

    [Fact]
    public async Task GcDryRunAndApplyWorkAndRejectCorruptBackup()
    {
        byte[] efiBytes = CreatePattern(4096, seed: 51);
        byte[] osBytes = CreatePattern(8192, seed: 52);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length);
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });

        var (bkpApp, _, _) = CreateHarness(disks: [sourceDisk], opener: opener);
        Assert.Equal(CliApp.ExitSuccess, await bkpApp.RunAsync([
            "backup", "--source", SourceDiskGuid, "--dest", _backupDir, "--chunk-size-mib", "1",
        ]));

        string orphanHash = new('c', 64);
        string orphanPath = BackupStore.GetChunkPath(_backupDir, orphanHash);
        Directory.CreateDirectory(Path.GetDirectoryName(orphanPath)!);
        await File.WriteAllBytesAsync(orphanPath, [1, 2, 3, 4]);

        var (dryApp, dryOut, dryErr) = CreateHarness();
        Assert.Equal(CliApp.ExitSuccess, await dryApp.RunAsync(["gc", "--backup", _backupDir, "--json"]));
        Assert.Equal(string.Empty, dryErr.ToString());
        using (JsonDocument dryDoc = JsonDocument.Parse(dryOut.ToString()))
        {
            Assert.False(dryDoc.RootElement.GetProperty("applied").GetBoolean());
            Assert.Equal(1, dryDoc.RootElement.GetProperty("orphanChunkCount").GetInt32());
            Assert.Equal(0, dryDoc.RootElement.GetProperty("deletedChunkCount").GetInt32());
        }

        Assert.True(File.Exists(orphanPath));

        var (applyApp, applyOut, applyErr) = CreateHarness();
        Assert.Equal(CliApp.ExitSuccess, await applyApp.RunAsync(["gc", "--backup", _backupDir, "--apply"]));
        Assert.Equal(string.Empty, applyErr.ToString());
        Assert.Contains("Deleted 1/1", applyOut.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(orphanPath));

        var (helpApp, helpOut, _) = CreateHarness();
        Assert.Equal(CliApp.ExitSuccess, await helpApp.RunAsync(["--help"]));
        Assert.Contains("stilldisk gc", helpOut.ToString(), StringComparison.Ordinal);

        var (missingArgApp, _, _) = CreateHarness();
        Assert.Equal(CliApp.ExitInvalidArgs, await missingArgApp.RunAsync(["gc"]));

        // Corrupt a live chunk and confirm gc fails loudly in both plain and --json modes.
        BackupManifest manifest = await BackupStore.ReadManifestAsync(_backupDir);
        string livePath = BackupStore.GetChunkPath(_backupDir, manifest.Partitions[0].Chunks[0].Hash);
        byte[] liveBytes = await File.ReadAllBytesAsync(livePath);
        liveBytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(livePath, liveBytes);

        var (corruptApp, _, corruptErr) = CreateHarness();
        Assert.Equal(CliApp.ExitFailure, await corruptApp.RunAsync(["gc", "--backup", _backupDir, "--apply"]));
        Assert.Contains("verification failed", corruptErr.ToString(), StringComparison.OrdinalIgnoreCase);

        var (corruptJsonApp, corruptJsonOut, corruptJsonErr) = CreateHarness();
        Assert.Equal(CliApp.ExitFailure, await corruptJsonApp.RunAsync(["gc", "--backup", _backupDir, "--json"]));
        Assert.Equal(string.Empty, corruptJsonErr.ToString());
        using JsonDocument errDoc = JsonDocument.Parse(corruptJsonOut.ToString());
        Assert.Equal(CliApp.ExitFailure, errDoc.RootElement.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task BackupSupportsTimestampedLayoutAutoParentRetentionAndRunLog()
    {
        byte[] efiBytes = CreatePattern(4096, seed: 41);
        byte[] osBytes = CreatePattern(8192, seed: 42);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length);
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });
        string logPath = Path.Combine(_tempDir, "run-history.jsonl");
        string backupRoot = Path.Combine(_tempDir, "daily-root");

        var (firstApp, firstOut, firstErr) = CreateHarness(disks: [sourceDisk], opener: opener);
        int firstExit = await firstApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", backupRoot,
            "--dest-layout", "timestamped",
            "--parent", "auto",
            "--keep", "2",
            "--log-file", logPath,
            "--json",
        ]);
        Assert.Equal(CliApp.ExitSuccess, firstExit);
        Assert.Equal(string.Empty, firstErr.ToString());

        await Task.Delay(1100);

        var (secondApp, secondOut, secondErr) = CreateHarness(disks: [sourceDisk], opener: opener);
        int secondExit = await secondApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", backupRoot,
            "--dest-layout", "timestamped",
            "--parent", "auto",
            "--keep", "2",
            "--log-file", logPath,
            "--json",
        ]);
        Assert.Equal(CliApp.ExitSuccess, secondExit);
        Assert.Equal(string.Empty, secondErr.ToString());

        using (JsonDocument firstJson = JsonDocument.Parse(firstOut.ToString()))
        using (JsonDocument secondJson = JsonDocument.Parse(secondOut.ToString()))
        {
            Assert.Equal(
                firstJson.RootElement.GetProperty("backupDirectory").GetString(),
                secondJson.RootElement.GetProperty("resolvedParentBackupDirectory").GetString());
            Assert.True(secondJson.RootElement.GetProperty("reusedChunkCount").GetInt32() > 0);
        }

        // Failure case appends exitCode=1 to run log without masking error.
        var (badApp, _, badErr) = CreateHarness(disks: [sourceDisk], opener: opener);
        int badExit = await badApp.RunAsync([
            "backup",
            "--source", "nonexistent-guid",
            "--dest", backupRoot,
            "--dest-layout", "timestamped",
            "--log-file", logPath,
        ]);
        Assert.Equal(CliApp.ExitFailure, badExit);
        Assert.NotEmpty(badErr.ToString());

        string[] logLines = await File.ReadAllLinesAsync(logPath);
        Assert.Equal(3, logLines.Length);
        using (JsonDocument errLog = JsonDocument.Parse(logLines[2]))
        {
            Assert.Equal(CliApp.ExitFailure, errLog.RootElement.GetProperty("exitCode").GetInt32());
            Assert.NotNull(errLog.RootElement.GetProperty("error").GetString());
        }

        // Invalid option combinations return exit code 2.
        var (invalidApp, _, _) = CreateHarness(disks: [sourceDisk], opener: opener);
        Assert.Equal(CliApp.ExitInvalidArgs, await invalidApp.RunAsync([
            "backup", "--source", SourceDiskGuid, "--dest", backupRoot, "--keep", "2",
        ]));
        Assert.Equal(CliApp.ExitInvalidArgs, await invalidApp.RunAsync([
            "backup", "--source", SourceDiskGuid, "--dest", backupRoot, "--parent", "auto",
        ]));
        Assert.Equal(CliApp.ExitInvalidArgs, await invalidApp.RunAsync([
            "backup", "--source", SourceDiskGuid, "--dest", backupRoot, "--log-file", @"relative\history.jsonl",
        ]));
        Assert.Equal(CliApp.ExitInvalidArgs, await invalidApp.RunAsync([
            "backup", "--source", SourceDiskGuid, "--dest", backupRoot, "--log-file", @"C:\Logs\",
        ]));

        // Run-log write failure (pointing --log-file at an existing directory) surfaces in JSON warnings and once on stderr in text mode.
        string dirAsLog = Path.Combine(_tempDir, "log-is-a-dir");
        Directory.CreateDirectory(dirAsLog);
        string warnRoot = Path.Combine(_tempDir, "warn-root");
        var (jsonWarnApp, jsonWarnOut, jsonWarnErr) = CreateHarness(disks: [sourceDisk], opener: opener);
        Assert.Equal(CliApp.ExitSuccess, await jsonWarnApp.RunAsync([
            "backup", "--source", SourceDiskGuid, "--dest", warnRoot, "--dest-layout", "timestamped", "--log-file", dirAsLog, "--json",
        ]));
        Assert.Equal(string.Empty, jsonWarnErr.ToString());
        using (JsonDocument warnDoc = JsonDocument.Parse(jsonWarnOut.ToString()))
        {
            Assert.Contains(
                warnDoc.RootElement.GetProperty("warnings").EnumerateArray().Select(static e => e.GetString()),
                static w => w is not null && w.Contains("Failed to append run log", StringComparison.Ordinal));
        }

        string textWarnRoot = Path.Combine(_tempDir, "text-warn-root");
        var (textWarnApp, _, textWarnErr) = CreateHarness(disks: [sourceDisk], opener: opener);
        Assert.Equal(CliApp.ExitSuccess, await textWarnApp.RunAsync([
            "backup", "--source", SourceDiskGuid, "--dest", textWarnRoot, "--dest-layout", "timestamped", "--log-file", dirAsLog,
        ]));
        int warningOccurrences = textWarnErr.ToString().Split("Failed to append run log", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, warningOccurrences);
    }

    [Fact]
    public async Task BackupRefusesExistingManifestUnlessAllowOverwriteFlagPassed()
    {
        byte[] efiBytes = CreatePattern(4096, seed: 31);
        byte[] osBytes = CreatePattern(8192, seed: 32);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length);
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });

        var (app, _, _) = CreateHarness(disks: [sourceDisk], opener: opener);
        int firstExit = await app.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
            "--chunk-size-mib", "1",
        ]);
        Assert.Equal(CliApp.ExitSuccess, firstExit);
        string firstBackupId = (await BackupStore.ReadManifestAsync(_backupDir)).BackupId;

        var (refuseApp, _, refuseErr) = CreateHarness(disks: [sourceDisk], opener: opener);
        int secondExit = await refuseApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
            "--chunk-size-mib", "1",
        ]);
        Assert.Equal(CliApp.ExitFailure, secondExit);
        Assert.Contains("--allow-overwrite", refuseErr.ToString(), StringComparison.Ordinal);
        Assert.Equal(firstBackupId, (await BackupStore.ReadManifestAsync(_backupDir)).BackupId);

        var (overwriteApp, overwriteOut, overwriteErr) = CreateHarness(disks: [sourceDisk], opener: opener);
        int thirdExit = await overwriteApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
            "--chunk-size-mib", "1",
            "--allow-overwrite",
        ]);
        Assert.Equal(CliApp.ExitSuccess, thirdExit);
        Assert.DoesNotContain("Error:", overwriteErr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Backup complete.", overwriteOut.ToString(), StringComparison.Ordinal);
        Assert.NotEqual(firstBackupId, (await BackupStore.ReadManifestAsync(_backupDir)).BackupId);

        var (helpApp, helpOut, _) = CreateHarness();
        int helpExit = await helpApp.RunAsync(["--help"]);
        Assert.Equal(CliApp.ExitSuccess, helpExit);
        Assert.Contains("--allow-overwrite", helpOut.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task BackupBitLockerUnlockedRequiresFlagAndSucceedsWhenSpecified()
    {
        byte[] efiBytes = CreatePattern(4096, seed: 10);
        byte[] osBytes = CreatePattern(8192, seed: 20);
        DiskDescriptor baseDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length);
        DiskDescriptor bitLockerDisk = baseDisk with
        {
            Partitions =
            [
                baseDisk.Partitions[0],
                baseDisk.Partitions[1] with { BitLockerStatus = BitLockerStatus.EncryptedUnlocked },
            ],
        };

        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });

        var (rejectedApp, _, rejectedErr) = CreateHarness(disks: [bitLockerDisk], opener: opener);
        int rejectedExit = await rejectedApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
        ]);
        Assert.Equal(CliApp.ExitFailure, rejectedExit);
        Assert.Contains("allow-bitlocker-unlocked", rejectedErr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(_backupDir, BackupStore.ManifestFileName)));

        var (allowedApp, allowedOut, allowedErr) = CreateHarness(disks: [bitLockerDisk], opener: opener);
        int allowedExit = await allowedApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
            "--allow-bitlocker-unlocked",
        ]);
        Assert.Equal(CliApp.ExitSuccess, allowedExit);
        Assert.DoesNotContain("Error:", allowedErr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[complete]", allowedErr.ToString(), StringComparison.Ordinal);
        Assert.Contains("Backup complete", allowedOut.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_backupDir, BackupStore.ManifestFileName)));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("120")]
    [InlineData("86400")]
    public async Task VssTimeoutSecondsValidValueIsPassedToProviderFactory(string timeoutSeconds)
    {
        byte[] efiBytes = CreatePattern(4096, seed: 10);
        byte[] osBytes = CreatePattern(8192, seed: 20);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length);
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });

        TimeSpan? backupTimeout = null;
        var (backupApp, _, backupErr) = CreateHarness(
            disks: [sourceDisk],
            opener: opener,
            vssProviderFactory: timeout =>
            {
                backupTimeout = timeout;
                return new FakeVssProvider();
            });
        int backupExit = await backupApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
            "--vss-timeout-seconds", timeoutSeconds,
        ]);
        Assert.Equal(CliApp.ExitSuccess, backupExit);
        Assert.DoesNotContain("Error:", backupErr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[complete]", backupErr.ToString(), StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(int.Parse(timeoutSeconds, System.Globalization.CultureInfo.InvariantCulture)), backupTimeout);

        TimeSpan? smokeTimeout = null;
        var (smokeApp, smokeOut, smokeErr) = CreateHarness(
            vssProviderFactory: timeout =>
            {
                smokeTimeout = timeout;
                return new FakeVssProvider();
            });
        int smokeExit = await smokeApp.RunAsync([
            "smoke-vss",
            "--volume", "C:",
            "--vss-timeout-seconds", timeoutSeconds,
            "--json",
        ]);
        Assert.Equal(CliApp.ExitSuccess, smokeExit);
        Assert.Equal(string.Empty, smokeErr.ToString());
        Assert.Equal(TimeSpan.FromSeconds(int.Parse(timeoutSeconds, System.Globalization.CultureInfo.InvariantCulture)), smokeTimeout);
        using JsonDocument doc = JsonDocument.Parse(smokeOut.ToString());
        Assert.True(doc.RootElement.GetProperty("succeeded").GetBoolean());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("abc")]
    [InlineData("86401")]
    [InlineData("1.5")]
    [InlineData("+10")]
    public async Task VssTimeoutSecondsInvalidValueReturnsExitCodeTwoWithJsonSupport(string badTimeout)
    {
        var (backupApp, backupOut, backupErr) = CreateHarness();
        int backupExit = await backupApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
            "--vss-timeout-seconds", badTimeout,
            "--json",
        ]);
        Assert.Equal(CliApp.ExitInvalidArgs, backupExit);
        Assert.Equal(string.Empty, backupErr.ToString());
        using (JsonDocument doc = JsonDocument.Parse(backupOut.ToString()))
        {
            Assert.Equal(CliApp.ExitInvalidArgs, doc.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Contains("vss-timeout-seconds", doc.RootElement.GetProperty("error").GetString()!, StringComparison.OrdinalIgnoreCase);
        }

        var (smokeApp, smokeOut, smokeErr) = CreateHarness();
        int smokeExit = await smokeApp.RunAsync([
            "smoke-vss",
            "--volume", "C:",
            "--vss-timeout-seconds", badTimeout,
            "--json",
        ]);
        Assert.Equal(CliApp.ExitInvalidArgs, smokeExit);
        Assert.Equal(string.Empty, smokeErr.ToString());
        using (JsonDocument doc = JsonDocument.Parse(smokeOut.ToString()))
        {
            Assert.Equal(CliApp.ExitInvalidArgs, doc.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Contains("vss-timeout-seconds", doc.RootElement.GetProperty("error").GetString()!, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task VssTimeoutSecondsMissingValueBeforeJsonReturnsExitCodeTwoJsonError()
    {
        var (backupApp, backupOut, backupErr) = CreateHarness();
        int backupExit = await backupApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
            "--vss-timeout-seconds",
            "--json",
        ]);
        Assert.Equal(CliApp.ExitInvalidArgs, backupExit);
        Assert.Equal(string.Empty, backupErr.ToString());
        using (JsonDocument doc = JsonDocument.Parse(backupOut.ToString()))
        {
            Assert.Equal(CliApp.ExitInvalidArgs, doc.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Contains("vss-timeout-seconds", doc.RootElement.GetProperty("error").GetString()!, StringComparison.OrdinalIgnoreCase);
        }

        var (smokeApp, smokeOut, smokeErr) = CreateHarness();
        int smokeExit = await smokeApp.RunAsync([
            "smoke-vss",
            "--volume", "C:",
            "--vss-timeout-seconds",
            "--json",
        ]);
        Assert.Equal(CliApp.ExitInvalidArgs, smokeExit);
        Assert.Equal(string.Empty, smokeErr.ToString());
        using (JsonDocument doc = JsonDocument.Parse(smokeOut.ToString()))
        {
            Assert.Equal(CliApp.ExitInvalidArgs, doc.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Contains("vss-timeout-seconds", doc.RootElement.GetProperty("error").GetString()!, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task VssTimeoutSecondsWithoutProviderFactoryFailsLoudly()
    {
        var (backupApp, _, backupErr) = CreateHarness();
        int backupExit = await backupApp.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
            "--vss-timeout-seconds", "60",
        ]);
        Assert.Equal(CliApp.ExitFailure, backupExit);
        Assert.Contains("vss-timeout-seconds", backupErr.ToString(), StringComparison.OrdinalIgnoreCase);

        var (smokeApp, _, smokeErr) = CreateHarness();
        int smokeExit = await smokeApp.RunAsync([
            "smoke-vss",
            "--volume", "C:",
            "--vss-timeout-seconds", "60",
        ]);
        Assert.Equal(CliApp.ExitFailure, smokeExit);
        Assert.Contains("vss-timeout-seconds", smokeErr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private async Task<byte[]> CreateSampleBackupAsync()
    {
        byte[] efiBytes = CreatePattern(4096, seed: 10);
        byte[] osBytes = CreatePattern(8192, seed: 20);
        DiskDescriptor sourceDisk = CreateSourceDisk(efiBytes.Length, osBytes.Length);
        FakePartitionStreamOpener opener = new(
            snapshotData: new() { [2] = osBytes },
            rawData: new() { [1] = efiBytes });
        var (app, _, _) = CreateHarness(disks: [sourceDisk], opener: opener);

        int exitCode = await app.RunAsync([
            "backup",
            "--source", SourceDiskGuid,
            "--dest", _backupDir,
        ]);
        Assert.Equal(CliApp.ExitSuccess, exitCode);
        return osBytes;
    }

    private static (CliApp App, StringWriter Stdout, StringWriter Stderr) CreateHarness(
        IReadOnlyList<DiskDescriptor>? disks = null,
        IDiskDiscovery? diskDiscovery = null,
        VssProbeResult? probeResult = null,
        IVssProvider? vssProvider = null,
        IPartitionStreamOpener? opener = null,
        Func<string, CancellationToken, Task<VssSmokeResult>>? smokeProbe = null,
        TaskSchedulerService? schedulerService = null,
        Func<string?>? processPathProvider = null,
        Func<TimeSpan?, IVssProvider>? vssProviderFactory = null)
    {
        StringWriter stdout = new();
        StringWriter stderr = new();
        CliApp app = new(
            stdout,
            stderr,
            diskDiscovery ?? new FakeDiskDiscovery(disks ?? []),
            vssProvider ?? new FakeVssProvider(probeResult),
            opener ?? new FakePartitionStreamOpener([], []),
            smokeProbe,
            schedulerService,
            processPathProvider,
            vssProviderFactory);
        return (app, stdout, stderr);
    }

    private static DiskDescriptor CreateSourceDisk(long efiSize, long osSize)
    {
        return new DiskDescriptor
        {
            Number = 0,
            DevicePath = @"\\.\PhysicalDrive0",
            Model = "Test NVMe OS",
            SerialNumber = "SRC-1234",
            GptDiskId = SourceDiskGuid,
            SizeBytes = 1_048_576 + efiSize + osSize,
            SectorSizeBytes = 512,
            PartitionStyle = PartitionStyle.Gpt,
            IsOsDisk = true,
            IsRemovable = false,
            Partitions =
            [
                new PartitionDescriptor
                {
                    Index = 1,
                    GptPartitionId = "00000000-0000-0000-0000-000000000001",
                    GptTypeId = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b",
                    Name = "EFI",
                    StartOffsetBytes = 1_048_576,
                    SizeBytes = efiSize,
                    FileSystem = "FAT32",
                    DriveLetters = [],
                },
                new PartitionDescriptor
                {
                    Index = 2,
                    GptPartitionId = "00000000-0000-0000-0000-000000000002",
                    GptTypeId = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
                    Name = "Windows",
                    StartOffsetBytes = 1_048_576 + efiSize,
                    SizeBytes = osSize,
                    FileSystem = "NTFS",
                    DriveLetters = [@"Q:\"],
                },
            ],
        };
    }

    private static DiskDescriptor CreateTargetDisk(long sizeBytes)
    {
        return new DiskDescriptor
        {
            Number = 1,
            DevicePath = @"\\.\PhysicalDrive1",
            Model = "Test Target SSD",
            SerialNumber = "TGT-5678",
            GptDiskId = TargetDiskGuid,
            SizeBytes = sizeBytes,
            SectorSizeBytes = 512,
            PartitionStyle = PartitionStyle.Gpt,
            IsOsDisk = false,
            IsRemovable = true,
            Partitions = [],
        };
    }

    private static byte[] CreatePattern(int length, byte seed)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 31 + seed) % 251);
        }

        return data;
    }

    private sealed class FakeDiskDiscovery(IReadOnlyList<DiskDescriptor> disks) : IDiskDiscovery
    {
        public IReadOnlyList<DiskDescriptor> ListDisks() => disks;
    }

    private sealed class ThrowingDiskDiscovery(Exception exception) : IDiskDiscovery
    {
        public IReadOnlyList<DiskDescriptor> ListDisks() => throw exception;
    }

    private sealed class FakeVssProvider(VssProbeResult? probeResult = null) : IVssProvider
    {
        private readonly VssProbeResult _probeResult = probeResult ?? new VssProbeResult(true, "Fake ok.", "FakeVSS");

        public int CreateCount { get; private set; }

        public int CompleteCount { get; private set; }

        public int DisposeCount { get; private set; }

        public VssBackupMode? LastBackupMode { get; private set; }

        public VssProbeResult Probe() => _probeResult;

        public Task<IVssSnapshotHandle> CreateSnapshotAsync(
            string volumePath,
            VssBackupMode backupMode = VssBackupMode.Full,
            CancellationToken cancellationToken = default)
        {
            CreateCount++;
            LastBackupMode = backupMode;
            IVssSnapshotHandle handle = new FakeSnapshotHandle(
                this,
                Guid.NewGuid(),
                volumePath,
                @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy99");
            return Task.FromResult(handle);
        }

        private sealed class FakeSnapshotHandle(
            FakeVssProvider owner,
            Guid snapshotId,
            string volumePath,
            string devicePath) : IVssSnapshotHandle
        {
            public Guid SnapshotId { get; } = snapshotId;

            public string VolumePath { get; } = volumePath;

            public string SnapshotDevicePath { get; } = devicePath;

            public DateTimeOffset CreatedUtc { get; } = DateTimeOffset.UtcNow;

            public Task CompleteBackupAsync(CancellationToken cancellationToken = default)
            {
                owner.CompleteCount++;
                return Task.CompletedTask;
            }

            public void Dispose() => owner.DisposeCount++;

            public ValueTask DisposeAsync()
            {
                owner.DisposeCount++;
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FakePartitionStreamOpener(
        Dictionary<int, byte[]> snapshotData,
        Dictionary<int, byte[]> rawData) : IPartitionStreamOpener
    {
        public Dictionary<int, byte[]> RestoredData { get; } = [];

        public Stream OpenSnapshotRead(IVssSnapshotHandle snapshot, PartitionDescriptor partition)
        {
            return new MemoryStream(snapshotData[partition.Index], writable: false);
        }

        public Stream OpenRawPartitionRead(DiskDescriptor disk, PartitionDescriptor partition)
        {
            return new MemoryStream(rawData[partition.Index], writable: false);
        }

        public Stream OpenRawPartitionRangeRead(
            DiskDescriptor disk,
            PartitionDescriptor partition,
            long offsetWithinPartition,
            long length)
        {
            byte[] data = rawData[partition.Index];
            return new MemoryStream(data, (int)offsetWithinPartition, (int)length, writable: false);
        }

        public Stream OpenRestorePartitionWrite(DiskDescriptor targetDisk, PartitionInfo partition)
        {
            return new RecordingStream(data => RestoredData[partition.Index] = data);
        }
    }

    private sealed class FakeTaskSchedulerRunner(
        Func<IReadOnlyList<string>, TaskSchedulerCommandResult> handler) : ITaskSchedulerRunner
    {
        public TaskSchedulerCommandResult Run(IReadOnlyList<string> arguments) => handler(arguments);
    }

    private sealed class RecordingStream(Action<byte[]> onDispose) : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                onDispose(ToArray());
            }

            base.Dispose(disposing);
        }
    }
}
