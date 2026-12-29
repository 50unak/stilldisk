using System.Runtime.InteropServices;
using System.Text.Json;
using Stilldisk.Disk;
using Stilldisk.Engine;
using Stilldisk.Format;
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
    public async Task SmokeVssUsesDefaultAlphaVssSmokeProbeInCopyModeWithoutComplete()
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
        Func<string, CancellationToken, Task<VssSmokeResult>>? smokeProbe = null)
    {
        StringWriter stdout = new();
        StringWriter stderr = new();
        CliApp app = new(
            stdout,
            stderr,
            diskDiscovery ?? new FakeDiskDiscovery(disks ?? []),
            vssProvider ?? new FakeVssProvider(probeResult),
            opener ?? new FakePartitionStreamOpener([], []),
            smokeProbe);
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

        public Stream OpenRestorePartitionWrite(DiskDescriptor targetDisk, PartitionInfo partition)
        {
            return new RecordingStream(data => RestoredData[partition.Index] = data);
        }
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
