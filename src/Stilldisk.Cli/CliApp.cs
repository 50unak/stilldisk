using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Stilldisk.Disk;
using Stilldisk.Engine;
using Stilldisk.Format;
using Stilldisk.Scheduler;
using Stilldisk.Vss;

namespace Stilldisk.Cli;

/// <summary>
/// Testable command-line entry point wrapping Stilldisk engine, disk, VSS, and format layers.
/// </summary>
public sealed class CliApp
{
    public const int ExitSuccess = 0;
    public const int ExitFailure = 1;
    public const int ExitInvalidArgs = 2;
    public const int ExitCancelled = 130;

    private const long BytesPerMiB = 1024L * 1024L;
    private const double BytesPerGiB = 1024d * 1024d * 1024d;
    private const int DefaultChunkSizeMiB = BackupRequest.DefaultChunkSizeBytes / (1024 * 1024);
    private const int MinVssTimeoutSeconds = 1;
    private const int MaxVssTimeoutSeconds = 86400;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly IDiskDiscovery _diskDiscovery;
    private readonly IVssProvider _vssProvider;
    private readonly Func<TimeSpan?, IVssProvider>? _vssProviderFactory;
    private readonly IPartitionStreamOpener _streamOpener;
    private readonly Func<string, CancellationToken, Task<VssSmokeResult>>? _customSmokeProbe;
    private readonly TaskSchedulerService? _schedulerService;
    private readonly Func<string?> _processPathProvider;
    private readonly IFreeSpaceProvider? _freeSpaceProvider;

    public CliApp(
        TextWriter stdout,
        TextWriter stderr,
        IDiskDiscovery diskDiscovery,
        IVssProvider vssProvider,
        IPartitionStreamOpener streamOpener,
        Func<string, CancellationToken, Task<VssSmokeResult>>? smokeProbe = null,
        TaskSchedulerService? schedulerService = null,
        Func<string?>? processPathProvider = null,
        Func<TimeSpan?, IVssProvider>? vssProviderFactory = null,
        IFreeSpaceProvider? freeSpaceProvider = null)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        ArgumentNullException.ThrowIfNull(diskDiscovery);
        ArgumentNullException.ThrowIfNull(vssProvider);
        ArgumentNullException.ThrowIfNull(streamOpener);

        _stdout = stdout;
        _stderr = stderr;
        _diskDiscovery = diskDiscovery;
        _vssProvider = vssProvider;
        _vssProviderFactory = vssProviderFactory;
        _streamOpener = streamOpener;
        _customSmokeProbe = smokeProbe;
        _schedulerService = schedulerService;
        _processPathProvider = processPathProvider ?? (() => Environment.ProcessPath);
        _freeSpaceProvider = freeSpaceProvider;
    }

    public async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0)
        {
            await WriteHelpAsync(_stderr).ConfigureAwait(false);
            return ExitInvalidArgs;
        }

        string command = args[0];
        if (IsHelpToken(command))
        {
            await WriteHelpAsync(_stdout).ConfigureAwait(false);
            return ExitSuccess;
        }

        string[] commandArgs = args[1..];
        if (commandArgs.Any(IsHelpFlag))
        {
            await WriteHelpAsync(_stdout).ConfigureAwait(false);
            return ExitSuccess;
        }

        bool isRestoreCommand = string.Equals(command, "restore", StringComparison.OrdinalIgnoreCase);
        bool json = HasJsonFlag(commandArgs, GetValueOptionNames(command, commandArgs));

        try
        {
            ct.ThrowIfCancellationRequested();

            return command.ToLowerInvariant() switch
            {
                "list" => await RunListAsync(commandArgs).ConfigureAwait(false),
                "probe-vss" => await RunProbeVssAsync(commandArgs).ConfigureAwait(false),
                "smoke-vss" => await RunSmokeVssAsync(commandArgs, ct).ConfigureAwait(false),
                "backup" => await RunBackupAsync(commandArgs, ct).ConfigureAwait(false),
                "verify" => await RunVerifyAsync(commandArgs, ct).ConfigureAwait(false),
                "gc" => await RunGcAsync(commandArgs, ct).ConfigureAwait(false),
                "restore" => await RunRestoreAsync(commandArgs, ct).ConfigureAwait(false),
                "schedule" => await RunScheduleAsync(commandArgs).ConfigureAwait(false),
                _ => await WriteErrorAsync($"Unknown command '{command}'.", ExitInvalidArgs, json, includeHelpHint: true).ConfigureAwait(false),
            };
        }
        catch (CliArgumentException ex)
        {
            return await WriteErrorAsync(ex.Message, ExitInvalidArgs, json, includeHelpHint: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return await WriteErrorAsync("Operation cancelled.", ExitCancelled, json).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            return await WriteErrorAsync($"Administrator privileges required: {ex.Message}", ExitFailure, json, prefixError: false).ConfigureAwait(false);
        }
        catch (NotSupportedException ex) when (isRestoreCommand)
        {
            return await WriteErrorAsync($"{ex.Message} Use recovery/restore.py on the Linux recovery ISO.", ExitFailure, json).ConfigureAwait(false);
        }
        catch (AggregateException ex)
        {
            string details = string.Join("; ", ex.Flatten().InnerExceptions.Select(static e => e.Message));
            return await WriteErrorAsync(details, ExitFailure, json).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is
            ArgumentException or
            COMException or
            InvalidDataException or
            InvalidOperationException or
            IOException or
            JsonException or
            NotSupportedException or
            System.ComponentModel.Win32Exception)
        {
            return await WriteErrorAsync(ex.Message, ExitFailure, json).ConfigureAwait(false);
        }
    }

    private async Task<int> RunListAsync(string[] args)
    {
        ParsedOptions options = ParseOptions(args, flagNames: ["--json"], valueOptionNames: []);
        bool json = options.HasFlag("--json");

        IReadOnlyList<DiskDescriptor> disks = _diskDiscovery.ListDisks();
        if (json)
        {
            await WriteJsonAsync(disks).ConfigureAwait(false);
            return ExitSuccess;
        }

        if (disks.Count == 0)
        {
            await _stdout.WriteLineAsync("No disks found.").ConfigureAwait(false);
            return ExitSuccess;
        }

        foreach (DiskDescriptor disk in disks)
        {
            List<string> tags = [];
            if (disk.IsOsDisk)
            {
                tags.Add("OS");
            }

            if (disk.IsRemovable)
            {
                tags.Add("Removable");
            }

            string tagSuffix = tags.Count > 0 ? $" [{string.Join(", ", tags)}]" : string.Empty;
            string model = string.IsNullOrWhiteSpace(disk.Model) ? "(unknown model)" : disk.Model;
            double gib = disk.SizeBytes / BytesPerGiB;

            await _stdout.WriteLineAsync($"Disk {disk.Number}: {model}{tagSuffix}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  GPT Disk ID: {DisplayOrNone(disk.GptDiskId)}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Serial:      {DisplayOrNone(disk.SerialNumber)}").ConfigureAwait(false);
            await _stdout.WriteLineAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"  Size:        {disk.SizeBytes} bytes ({gib:F1} GiB), Sector: {disk.SectorSizeBytes} bytes, Style: {disk.PartitionStyle}"))
                .ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Device:      {disk.DevicePath}").ConfigureAwait(false);

            foreach (PartitionDescriptor partition in disk.Partitions)
            {
                string name = string.IsNullOrWhiteSpace(partition.Name) ? "(unnamed)" : partition.Name;
                string fileSystem = string.IsNullOrWhiteSpace(partition.FileSystem) ? "raw" : partition.FileSystem;
                string letters = partition.DriveLetters.Count > 0
                    ? string.Join(", ", partition.DriveLetters)
                    : "no letter";

                await _stdout.WriteLineAsync(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"  Partition {partition.Index}: {name} ({fileSystem}, {partition.SizeBytes} bytes, offset {partition.StartOffsetBytes}) [{letters}]"))
                    .ConfigureAwait(false);
            }
        }

        return ExitSuccess;
    }

    private async Task<int> RunProbeVssAsync(string[] args)
    {
        ParsedOptions options = ParseOptions(args, flagNames: ["--json"], valueOptionNames: []);
        bool json = options.HasFlag("--json");

        VssProbeResult result = _vssProvider.Probe();
        if (json)
        {
            await WriteJsonAsync(result).ConfigureAwait(false);
        }
        else if (result.IsAvailable)
        {
            await _stdout
                .WriteLineAsync($"VSS available ({result.ImplementationName}): {result.Details}")
                .ConfigureAwait(false);
        }
        else
        {
            await _stderr
                .WriteLineAsync($"VSS unavailable ({result.ImplementationName}): {result.Details}")
                .ConfigureAwait(false);
        }

        return result.IsAvailable ? ExitSuccess : ExitFailure;
    }

    private async Task<int> RunSmokeVssAsync(string[] args, CancellationToken ct)
    {
        ParsedOptions options = ParseOptions(
            args,
            flagNames: ["--json"],
            valueOptionNames: ["--volume", "--vss-timeout-seconds"]);
        bool json = options.HasFlag("--json");
        string rawVolume = options.RequireValue("--volume");

        TimeSpan? vssTimeout = null;
        if (options.TryGetValue("--vss-timeout-seconds", out string? rawVssTimeout))
        {
            vssTimeout = ParseVssTimeoutSeconds(rawVssTimeout);
        }

        string normalizedVolume;
        try
        {
            normalizedVolume = VssPathHelper.NormalizeVolumePath(rawVolume);
        }
        catch (ArgumentException ex)
        {
            throw new CliArgumentException(ex.Message);
        }

        IVssProvider vssProvider = ResolveVssProvider(vssTimeout);
        VssSmokeResult result = _customSmokeProbe is not null
            ? await _customSmokeProbe(normalizedVolume, ct).ConfigureAwait(false)
            : await VssSmokeProbe.RunAsync(vssProvider, normalizedVolume, ct).ConfigureAwait(false);
        if (json)
        {
            await WriteJsonAsync(result).ConfigureAwait(false);
        }
        else if (result.Succeeded)
        {
            await _stdout
                .WriteLineAsync($"VSS smoke check passed: {result.Details}")
                .ConfigureAwait(false);
            if (result.SnapshotId.HasValue)
            {
                await _stdout
                    .WriteLineAsync($"  Snapshot ID: {result.SnapshotId.Value}")
                    .ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(result.SnapshotDevicePath))
            {
                await _stdout
                    .WriteLineAsync($"  Device path: {result.SnapshotDevicePath}")
                    .ConfigureAwait(false);
            }
        }
        else
        {
            await _stderr
                .WriteLineAsync($"VSS smoke check failed: {result.Details}")
                .ConfigureAwait(false);
        }

        return result.Succeeded ? ExitSuccess : ExitFailure;
    }

    private async Task<int> RunBackupAsync(string[] args, CancellationToken ct)
    {
        ParsedOptions options = ParseOptions(
            args,
            flagNames: ["--copy", "--no-raw", "--allow-bitlocker-unlocked", "--allow-overwrite", "--json"],
            valueOptionNames:
            [
                "--source",
                "--dest",
                "--dest-layout",
                "--keep",
                "--min-free-mib",
                "--log-file",
                "--parent",
                "--chunk-size-mib",
                "--partitions",
                "--vss-timeout-seconds",
            ]);

        bool json = options.HasFlag("--json");
        string source = options.RequireValue("--source");
        string destination = options.RequireValue("--dest");
        VssBackupMode backupMode = options.HasFlag("--copy") ? VssBackupMode.Copy : VssBackupMode.Full;
        bool includeRaw = !options.HasFlag("--no-raw");
        bool allowBitLockerUnlocked = options.HasFlag("--allow-bitlocker-unlocked");
        bool allowOverwrite = options.HasFlag("--allow-overwrite");

        DestinationLayout destinationLayout = DestinationLayout.Direct;
        if (options.TryGetValue("--dest-layout", out string? rawLayout))
        {
            destinationLayout = ParseDestinationLayout(rawLayout);
        }

        int? keepCount = null;
        if (options.TryGetValue("--keep", out string? rawKeep))
        {
            keepCount = ParsePositiveInt(rawKeep, "--keep");
            if (destinationLayout != DestinationLayout.Timestamped)
            {
                throw new CliArgumentException("Option '--keep' requires '--dest-layout timestamped'.");
            }
        }

        long? minFreeSpaceBytes = null;
        if (options.TryGetValue("--min-free-mib", out string? rawMinFreeMiB))
        {
            int minFreeMiB = ParsePositiveInt(rawMinFreeMiB, "--min-free-mib");
            minFreeSpaceBytes = checked((long)minFreeMiB * BytesPerMiB);
        }

        string? logFilePath = null;
        if (options.TryGetValue("--log-file", out string? rawLogFile))
        {
            logFilePath = ValidateLogFilePathOrThrow(rawLogFile);
        }

        string? parentBackupDir = null;
        if (options.TryGetValue("--parent", out string? rawParent))
        {
            parentBackupDir = rawParent;
            if (string.Equals(rawParent, BackupRequest.AutoParentToken, StringComparison.OrdinalIgnoreCase) &&
                destinationLayout != DestinationLayout.Timestamped)
            {
                throw new CliArgumentException("Option '--parent auto' requires '--dest-layout timestamped'.");
            }
        }

        if (destinationLayout == DestinationLayout.Timestamped && allowOverwrite)
        {
            throw new CliArgumentException("Option '--allow-overwrite' cannot be combined with '--dest-layout timestamped'.");
        }

        int chunkSizeBytes = BackupRequest.DefaultChunkSizeBytes;
        if (options.TryGetValue("--chunk-size-mib", out string? rawChunkSizeMiB))
        {
            chunkSizeBytes = ParseChunkSizeMiB(rawChunkSizeMiB);
        }

        IReadOnlyList<int>? partitionIndices = null;
        if (options.TryGetValue("--partitions", out string? rawPartitions))
        {
            partitionIndices = ParsePartitionIndices(rawPartitions);
        }

        TimeSpan? vssTimeout = null;
        if (options.TryGetValue("--vss-timeout-seconds", out string? rawVssTimeout))
        {
            vssTimeout = ParseVssTimeoutSeconds(rawVssTimeout);
        }

        IVssProvider vssProvider = ResolveVssProvider(vssTimeout);
        BackupEngine engine = new(_diskDiscovery, vssProvider, _streamOpener, freeSpaceProvider: _freeSpaceProvider);
        IProgress<ProgressReport>? progress = json
            ? null
            : new DirectProgress<ProgressReport>(report => WriteProgress(report));

        BackupRequest request = new()
        {
            SourceDiskIdentifier = source,
            DestinationDirectory = destination,
            ChunkSizeBytes = chunkSizeBytes,
            BackupMode = backupMode,
            IncludeRawPartitions = includeRaw,
            PartitionIndices = partitionIndices,
            ParentBackupDirectory = parentBackupDir,
            AllowBitLockerUnlocked = allowBitLockerUnlocked,
            AllowOverwrite = allowOverwrite,
            DestinationLayout = destinationLayout,
            KeepCount = keepCount,
            MinFreeSpaceBytes = minFreeSpaceBytes,
        };

        System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
        BackupResult result;
        try
        {
            result = await engine.BackupAsync(request, progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            await AppendRunLogBestEffortAsync(
                logFilePath,
                new BackupRunLogEntry
                {
                    TimestampUtc = DateTimeOffset.UtcNow,
                    ExitCode = ExitCancelled,
                    SourceDiskIdentifier = source,
                    DestinationDirectory = destination,
                    ParentBackupDirectory = parentBackupDir,
                    Error = "Operation cancelled.",
                    ElapsedMs = stopwatch.ElapsedMilliseconds,
                },
                json).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            await AppendRunLogBestEffortAsync(
                logFilePath,
                new BackupRunLogEntry
                {
                    TimestampUtc = DateTimeOffset.UtcNow,
                    ExitCode = ExitFailure,
                    SourceDiskIdentifier = source,
                    DestinationDirectory = destination,
                    ParentBackupDirectory = parentBackupDir,
                    Error = ex.Message,
                    ElapsedMs = stopwatch.ElapsedMilliseconds,
                },
                json).ConfigureAwait(false);
            throw;
        }

        stopwatch.Stop();
        string? logWarning = await AppendRunLogBestEffortAsync(
            logFilePath,
            new BackupRunLogEntry
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                ExitCode = ExitSuccess,
                SourceDiskIdentifier = source,
                DestinationDirectory = destination,
                BackupDirectory = result.BackupDirectory,
                BackupId = result.Manifest.BackupId,
                ParentBackupDirectory = result.ResolvedParentBackupDirectory,
                ChunkCount = result.ChunkCount,
                ReusedChunkCount = result.ReusedChunkCount,
                NewChunkCount = result.NewChunkCount,
                TotalRawBytes = result.TotalRawBytes,
                TotalCompressedBytes = result.TotalCompressedBytes,
                PrunedCount = result.PrunedBackupDirectories.Count,
                Warnings = result.Warnings,
                ElapsedMs = stopwatch.ElapsedMilliseconds,
            },
            json).ConfigureAwait(false);

        IReadOnlyList<string> finalWarnings = logWarning is null
            ? result.Warnings
            : [.. result.Warnings, logWarning];

        if (json)
        {
            BackupSummary summary = new(
                BackupId: result.Manifest.BackupId,
                CreatedUtc: result.Manifest.CreatedUtc,
                BackupDirectory: result.BackupDirectory,
                ManifestPath: result.ManifestPath,
                BackupMode: backupMode,
                IncludeRawPartitions: includeRaw,
                ChunkSizeBytes: result.Manifest.ChunkSizeBytes,
                DiskGptId: result.Manifest.Disk.GptDiskId,
                DiskModel: result.Manifest.Disk.Model,
                PartitionCount: result.Manifest.Partitions.Count,
                ChunkCount: result.ChunkCount,
                ReusedChunkCount: result.ReusedChunkCount,
                NewChunkCount: result.NewChunkCount,
                BytesWrittenCompressed: result.BytesWrittenCompressed,
                TotalRawBytes: result.TotalRawBytes,
                TotalCompressedBytes: result.TotalCompressedBytes,
                ResolvedParentBackupDirectory: result.ResolvedParentBackupDirectory,
                PrunedBackupDirectories: result.PrunedBackupDirectories,
                Warnings: finalWarnings);
            await WriteJsonAsync(summary).ConfigureAwait(false);
        }
        else
        {
            await _stdout.WriteLineAsync("Backup complete.").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Backup ID:  {result.Manifest.BackupId}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Manifest:   {result.ManifestPath}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Mode:       {backupMode}").ConfigureAwait(false);
            if (result.ResolvedParentBackupDirectory is not null)
            {
                await _stdout.WriteLineAsync($"  Parent:     {result.ResolvedParentBackupDirectory}").ConfigureAwait(false);
            }

            await _stdout.WriteLineAsync(
                string.Create(CultureInfo.InvariantCulture, $"  Partitions: {result.Manifest.Partitions.Count}"))
                .ConfigureAwait(false);
            await _stdout.WriteLineAsync(
                string.Create(CultureInfo.InvariantCulture, $"  Chunks:     {result.ChunkCount}"))
                .ConfigureAwait(false);
            await _stdout.WriteLineAsync(
                string.Create(CultureInfo.InvariantCulture, $"  Reused:     {result.ReusedChunkCount}"))
                .ConfigureAwait(false);
            await _stdout.WriteLineAsync(
                string.Create(CultureInfo.InvariantCulture, $"  New chunks: {result.NewChunkCount}"))
                .ConfigureAwait(false);
            await _stdout.WriteLineAsync(
                string.Create(CultureInfo.InvariantCulture, $"  Raw bytes:  {result.TotalRawBytes}"))
                .ConfigureAwait(false);
            await _stdout.WriteLineAsync(
                string.Create(CultureInfo.InvariantCulture, $"  Compressed: {result.TotalCompressedBytes}"))
                .ConfigureAwait(false);
            await _stdout.WriteLineAsync(
                string.Create(CultureInfo.InvariantCulture, $"  Written:    {result.BytesWrittenCompressed}"))
                .ConfigureAwait(false);
            if (result.PrunedBackupDirectories.Count > 0)
            {
                await _stdout.WriteLineAsync(
                    string.Create(CultureInfo.InvariantCulture, $"  Pruned:     {result.PrunedBackupDirectories.Count}"))
                    .ConfigureAwait(false);
            }

            foreach (string warning in result.Warnings)
            {
                await _stderr.WriteLineAsync($"Warning: {warning}").ConfigureAwait(false);
            }
        }

        return ExitSuccess;
    }

    private async Task<int> RunVerifyAsync(string[] args, CancellationToken ct)
    {
        ParsedOptions options = ParseOptions(args, flagNames: ["--json"], valueOptionNames: ["--backup"]);
        bool json = options.HasFlag("--json");
        string backupDir = options.RequireValue("--backup");

        BackupEngine engine = new(_diskDiscovery, _vssProvider, _streamOpener);
        VerificationResult result = await engine.VerifyAsync(backupDir, ct).ConfigureAwait(false);

        if (json)
        {
            await WriteJsonAsync(result).ConfigureAwait(false);
        }
        else if (result.IsValid)
        {
            await _stdout.WriteLineAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Backup is valid. Verified {result.VerifiedChunks} chunks ({result.TotalRawBytes} raw bytes)."))
                .ConfigureAwait(false);
        }
        else
        {
            await _stderr.WriteLineAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Backup verification failed ({result.Errors.Count} error(s)):"))
                .ConfigureAwait(false);
            foreach (string error in result.Errors)
            {
                await _stderr.WriteLineAsync($"  - {error}").ConfigureAwait(false);
            }
        }

        return result.IsValid ? ExitSuccess : ExitFailure;
    }

    private async Task<int> RunGcAsync(string[] args, CancellationToken ct)
    {
        ParsedOptions options = ParseOptions(args, flagNames: ["--apply", "--json"], valueOptionNames: ["--backup"]);
        bool json = options.HasFlag("--json");
        bool apply = options.HasFlag("--apply");
        string backupDir = options.RequireValue("--backup");

        GarbageCollectionResult result = await BackupStore
            .CollectGarbageAsync(backupDir, apply, ct)
            .ConfigureAwait(false);

        if (json)
        {
            await WriteJsonAsync(result).ConfigureAwait(false);
        }
        else if (result.Applied)
        {
            await _stdout.WriteLineAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Garbage collection complete. Deleted {result.DeletedChunkCount}/{result.OrphanChunkCount} orphan chunk(s), reclaimed {result.ReclaimedBytes} byte(s), removed {result.DeletedEmptyDirectories} empty directory(ies)."))
                .ConfigureAwait(false);
        }
        else if (result.OrphanChunkCount == 0)
        {
            await _stdout.WriteLineAsync("Dry run: found 0 orphan chunk(s). Nothing to delete.").ConfigureAwait(false);
        }
        else
        {
            await _stdout.WriteLineAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Dry run: found {result.OrphanChunkCount} orphan chunk(s) ({result.ReclaimableBytes} byte(s) reclaimable). Re-run with --apply to delete."))
                .ConfigureAwait(false);
        }

        if (!json)
        {
            foreach (string warning in result.Warnings)
            {
                await _stderr.WriteLineAsync($"Warning: {warning}").ConfigureAwait(false);
            }
        }

        return ExitSuccess;
    }

    private async Task<int> RunRestoreAsync(string[] args, CancellationToken ct)
    {
        ParsedOptions options = ParseOptions(
            args,
            flagNames: ["--confirm-non-os", "--json"],
            valueOptionNames: ["--backup", "--target", "--partition"]);

        bool json = options.HasFlag("--json");
        string backupDir = options.RequireValue("--backup");
        string target = options.RequireValue("--target");
        int partitionIndex = ParseNonNegativeInt(options.RequireValue("--partition"), "--partition");
        bool confirmNonOs = options.HasFlag("--confirm-non-os");

        BackupEngine engine = new(_diskDiscovery, _vssProvider, _streamOpener);
        RestoreRequest request = new()
        {
            BackupDirectory = backupDir,
            TargetDiskIdentifier = target,
            ConfirmNonOsDisk = confirmNonOs,
            PartitionIndex = partitionIndex,
        };

        await engine.RestorePartitionAsync(request, ct).ConfigureAwait(false);
        if (json)
        {
            RestoreSummary summary = new(
                Restored: true,
                BackupDirectory: Path.GetFullPath(backupDir),
                TargetDiskIdentifier: target,
                PartitionIndex: partitionIndex);
            await WriteJsonAsync(summary).ConfigureAwait(false);
        }
        else
        {
            await _stdout.WriteLineAsync(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Restored partition {partitionIndex} from '{backupDir}' to target '{target}'."))
                .ConfigureAwait(false);
        }

        return ExitSuccess;
    }

    private Task<int> RunScheduleAsync(string[] args)
    {
        if (args.Length == 0 || args[0].StartsWith('-'))
        {
            throw new CliArgumentException(
                "Missing schedule action. Expected 'install', 'status', or 'remove'.");
        }

        string action = args[0];
        string[] actionArgs = args[1..];

        return action.ToLowerInvariant() switch
        {
            "install" => RunScheduleInstallAsync(actionArgs),
            "status" => RunScheduleStatusAsync(actionArgs),
            "remove" => RunScheduleRemoveAsync(actionArgs),
            _ => throw new CliArgumentException(
                $"Unknown schedule action '{action}'. Expected 'install', 'status', or 'remove'."),
        };
    }

    private async Task<int> RunScheduleInstallAsync(string[] args)
    {
        ParsedOptions options = ParseOptions(
            args,
            flagNames: ["--copy", "--no-raw", "--allow-on-battery", "--no-start-when-available", "--json"],
            valueOptionNames:
            [
                "--source",
                "--dest",
                "--dest-layout",
                "--keep",
                "--min-free-mib",
                "--log-file",
                "--frequency",
                "--time",
                "--days",
                "--task-name",
                "--exe",
                "--chunk-size-mib",
                "--parent",
                "--logon-type",
            ]);

        bool json = options.HasFlag("--json");
        string source = options.RequireValue("--source");
        string destination = options.RequireValue("--dest");
        ScheduleFrequency frequency = ParseScheduleFrequency(options.RequireValue("--frequency"));
        TimeOnly timeOfDay = ParseScheduleTime(options.RequireValue("--time"));

        IReadOnlyList<DayOfWeek> daysOfWeek = [];
        if (options.TryGetValue("--days", out string? rawDays))
        {
            if (frequency != ScheduleFrequency.Weekly)
            {
                throw new CliArgumentException(
                    "Option '--days' is only valid when --frequency is 'weekly'.");
            }

            daysOfWeek = ParseDaysOfWeek(rawDays);
        }
        else if (frequency == ScheduleFrequency.Weekly)
        {
            throw new CliArgumentException(
                "Missing required option '--days' for weekly schedule.");
        }

        string taskName = options.TryGetValue("--task-name", out string? rawTaskName)
            ? rawTaskName
            : BackupScheduleConfig.DefaultTaskName;

        string executablePath;
        if (options.TryGetValue("--exe", out string? rawExe))
        {
            executablePath = rawExe;
        }
        else
        {
            string? processPath = _processPathProvider();
            if (string.IsNullOrWhiteSpace(processPath) ||
                !processPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(processPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new CliArgumentException(
                    "Unable to determine a standalone stilldisk.exe path for the current process. Pass --exe <path>.");
            }

            executablePath = processPath;
        }

        int? chunkSizeMiB = null;
        if (options.TryGetValue("--chunk-size-mib", out string? rawChunkSizeMiB))
        {
            chunkSizeMiB = ParseChunkSizeMiBValue(rawChunkSizeMiB);
        }

        string? parentBackupDir = null;
        if (options.TryGetValue("--parent", out string? rawParent))
        {
            parentBackupDir = rawParent;
        }

        bool copyMode = options.HasFlag("--copy");
        bool includeRaw = !options.HasFlag("--no-raw");
        bool allowOnBatteries = options.HasFlag("--allow-on-battery");
        bool startWhenAvailable = !options.HasFlag("--no-start-when-available");
        ScheduleLogonType logonType = ScheduleLogonType.Interactive;
        if (options.TryGetValue("--logon-type", out string? rawLogonType))
        {
            logonType = ParseScheduleLogonType(rawLogonType);
        }

        ScheduleDestinationLayout destLayout = ScheduleDestinationLayout.Direct;
        if (options.TryGetValue("--dest-layout", out string? rawDestLayout))
        {
            destLayout = ParseScheduleDestinationLayout(rawDestLayout);
        }

        int? keepCount = null;
        if (options.TryGetValue("--keep", out string? rawKeep))
        {
            keepCount = ParsePositiveInt(rawKeep, "--keep");
        }

        int? minFreeSpaceMiB = null;
        if (options.TryGetValue("--min-free-mib", out string? rawMinFreeMiB))
        {
            minFreeSpaceMiB = ParsePositiveInt(rawMinFreeMiB, "--min-free-mib");
        }

        string? logFilePath = null;
        if (options.TryGetValue("--log-file", out string? rawLogFile))
        {
            logFilePath = ValidateLogFilePathOrThrow(rawLogFile);
        }

        BackupScheduleConfig config = new()
        {
            TaskName = taskName,
            ExecutablePath = executablePath,
            SourceDiskIdentifier = source,
            DestinationDirectory = destination,
            Frequency = frequency,
            TimeOfDay = timeOfDay,
            DaysOfWeek = daysOfWeek,
            CopyMode = copyMode,
            IncludeRawPartitions = includeRaw,
            ChunkSizeMiB = chunkSizeMiB,
            ParentBackupDirectory = parentBackupDir,
            LogonType = logonType,
            AllowOnBatteries = allowOnBatteries,
            StartWhenAvailable = startWhenAvailable,
            DestinationLayout = destLayout,
            KeepCount = keepCount,
            MinFreeSpaceMiB = minFreeSpaceMiB,
            LogFilePath = logFilePath,
        };

        try
        {
            ScheduleValidator.Validate(config);
        }
        catch (ArgumentException ex)
        {
            throw new CliArgumentException(ex.Message);
        }

        TaskSchedulerService scheduler = RequireSchedulerService();
        scheduler.Install(config);

        string formattedTime = timeOfDay.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (json)
        {
            ScheduleInstallSummary summary = new(
                Installed: true,
                TaskName: config.TaskName,
                ExecutablePath: config.ExecutablePath,
                SourceDiskIdentifier: config.SourceDiskIdentifier,
                DestinationDirectory: config.DestinationDirectory,
                Frequency: config.Frequency,
                TimeOfDay: formattedTime,
                DaysOfWeek: config.DaysOfWeek,
                CopyMode: config.CopyMode,
                IncludeRawPartitions: config.IncludeRawPartitions,
                ChunkSizeMiB: config.ChunkSizeMiB,
                ParentBackupDirectory: config.ParentBackupDirectory,
                LogonType: FormatCliLogonType(config.LogonType),
                AllowOnBatteries: config.AllowOnBatteries,
                StartWhenAvailable: config.StartWhenAvailable,
                DestinationLayout: FormatCliDestinationLayout(config.DestinationLayout),
                KeepCount: config.KeepCount,
                MinFreeSpaceMiB: config.MinFreeSpaceMiB,
                LogFilePath: config.LogFilePath);
            await WriteJsonAsync(summary).ConfigureAwait(false);
        }
        else
        {
            await _stdout.WriteLineAsync("Scheduled backup task installed.").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Task name:   {config.TaskName}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Executable:  {config.ExecutablePath}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Source:      {config.SourceDiskIdentifier}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Destination: {config.DestinationDirectory}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Layout:      {config.DestinationLayout}").ConfigureAwait(false);
            if (config.KeepCount.HasValue)
            {
                await _stdout.WriteLineAsync(
                    string.Create(CultureInfo.InvariantCulture, $"  Keep:        {config.KeepCount.Value}"))
                    .ConfigureAwait(false);
            }

            if (config.MinFreeSpaceMiB.HasValue)
            {
                await _stdout.WriteLineAsync(
                    string.Create(CultureInfo.InvariantCulture, $"  Min free:    {config.MinFreeSpaceMiB.Value} MiB"))
                    .ConfigureAwait(false);
            }

            if (config.LogFilePath is not null)
            {
                await _stdout.WriteLineAsync($"  Log file:    {config.LogFilePath}").ConfigureAwait(false);
            }
            await _stdout.WriteLineAsync($"  Frequency:   {config.Frequency} at {formattedTime}").ConfigureAwait(false);
            if (config.DaysOfWeek.Count > 0)
            {
                string daysText = string.Join(", ", config.DaysOfWeek);
                await _stdout.WriteLineAsync($"  Days:        {daysText}").ConfigureAwait(false);
            }

            if (config.ParentBackupDirectory is not null)
            {
                await _stdout.WriteLineAsync($"  Parent:      {config.ParentBackupDirectory}").ConfigureAwait(false);
            }

            if (config.ChunkSizeMiB.HasValue)
            {
                await _stdout.WriteLineAsync(
                    string.Create(CultureInfo.InvariantCulture, $"  Chunk size:  {config.ChunkSizeMiB.Value} MiB"))
                    .ConfigureAwait(false);
            }

            await _stdout.WriteLineAsync($"  Copy mode:   {config.CopyMode}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Include raw: {config.IncludeRawPartitions}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Logon type:  {config.LogonType}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  On battery:  {config.AllowOnBatteries}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Catch up:    {config.StartWhenAvailable}").ConfigureAwait(false);
        }

        return ExitSuccess;
    }

    private async Task<int> RunScheduleStatusAsync(string[] args)
    {
        ParsedOptions options = ParseOptions(
            args,
            flagNames: ["--json"],
            valueOptionNames: ["--task-name"]);

        bool json = options.HasFlag("--json");
        string taskName = options.TryGetValue("--task-name", out string? rawTaskName)
            ? rawTaskName
            : BackupScheduleConfig.DefaultTaskName;

        try
        {
            ScheduleValidator.ValidateTaskName(taskName);
        }
        catch (ArgumentException ex)
        {
            throw new CliArgumentException(ex.Message);
        }

        TaskSchedulerService scheduler = RequireSchedulerService();
        ScheduleStatus status = scheduler.GetStatus(taskName);

        if (json)
        {
            await WriteJsonAsync(status).ConfigureAwait(false);
        }
        else if (status.Exists)
        {
            await _stdout.WriteLineAsync("Scheduled task found.").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Task name: {status.TaskName}").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  State:     {DisplayOrNone(status.State)}").ConfigureAwait(false);
        }
        else
        {
            await _stdout.WriteLineAsync("Scheduled task not found.").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Task name: {status.TaskName}").ConfigureAwait(false);
        }

        return ExitSuccess;
    }

    private async Task<int> RunScheduleRemoveAsync(string[] args)
    {
        ParsedOptions options = ParseOptions(
            args,
            flagNames: ["--json"],
            valueOptionNames: ["--task-name"]);

        bool json = options.HasFlag("--json");
        string taskName = options.TryGetValue("--task-name", out string? rawTaskName)
            ? rawTaskName
            : BackupScheduleConfig.DefaultTaskName;

        try
        {
            ScheduleValidator.ValidateTaskName(taskName);
        }
        catch (ArgumentException ex)
        {
            throw new CliArgumentException(ex.Message);
        }

        TaskSchedulerService scheduler = RequireSchedulerService();
        scheduler.Remove(taskName);

        if (json)
        {
            await WriteJsonAsync(new ScheduleRemoveSummary(Removed: true, TaskName: taskName)).ConfigureAwait(false);
        }
        else
        {
            await _stdout.WriteLineAsync("Scheduled task removed.").ConfigureAwait(false);
            await _stdout.WriteLineAsync($"  Task name: {taskName}").ConfigureAwait(false);
        }

        return ExitSuccess;
    }

    private TaskSchedulerService RequireSchedulerService()
    {
        return _schedulerService
            ?? throw new InvalidOperationException("Task scheduler service is not configured.");
    }

    private void WriteProgress(ProgressReport report)
    {
        string line = report.PartitionIndex.HasValue
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"[{report.Stage}] partition {report.PartitionIndex.Value}: {report.BytesProcessed}/{report.TotalBytes} bytes")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"[{report.Stage}] {report.BytesProcessed}/{report.TotalBytes} bytes");
        _stderr.WriteLine(line);
    }

    private async Task WriteJsonAsync<T>(T value)
    {
        string json = JsonSerializer.Serialize(value, JsonOptions);
        await _stdout.WriteLineAsync(json).ConfigureAwait(false);
    }

    private async Task<int> WriteErrorAsync(
        string message,
        int exitCode,
        bool json,
        bool includeHelpHint = false,
        bool prefixError = true)
    {
        if (json)
        {
            await WriteJsonAsync(new ErrorResponse(message, exitCode)).ConfigureAwait(false);
            return exitCode;
        }

        string text = prefixError && exitCode != ExitCancelled
            ? $"Error: {message}"
            : message;
        await _stderr.WriteLineAsync(text).ConfigureAwait(false);
        if (includeHelpHint)
        {
            await _stderr.WriteLineAsync("Run 'stilldisk --help' for usage.").ConfigureAwait(false);
        }

        return exitCode;
    }

    private static string[] GetValueOptionNames(string command, string[] commandArgs)
    {
        return command.ToLowerInvariant() switch
        {
            "smoke-vss" => ["--volume", "--vss-timeout-seconds"],
            "backup" =>
            [
                "--source",
                "--dest",
                "--dest-layout",
                "--keep",
                "--min-free-mib",
                "--log-file",
                "--parent",
                "--chunk-size-mib",
                "--partitions",
                "--vss-timeout-seconds",
            ],
            "verify" => ["--backup"],
            "gc" => ["--backup"],
            "restore" => ["--backup", "--target", "--partition"],
            "schedule" when commandArgs.Length > 0 => commandArgs[0].ToLowerInvariant() switch
            {
                "install" =>
                [
                    "--source",
                    "--dest",
                    "--dest-layout",
                    "--keep",
                    "--min-free-mib",
                    "--log-file",
                    "--frequency",
                    "--time",
                    "--days",
                    "--task-name",
                    "--exe",
                    "--chunk-size-mib",
                    "--parent",
                    "--logon-type",
                ],
                "status" => ["--task-name"],
                "remove" => ["--task-name"],
                _ => [],
            },
            _ => [],
        };
    }

    private static bool HasJsonFlag(string[] args, string[] valueOptionNames)
    {
        HashSet<string> valueOptions = new(valueOptionNames, StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (string.Equals(token, "--json", StringComparison.Ordinal))
            {
                return true;
            }

            if (valueOptions.Contains(token) &&
                i + 1 < args.Length &&
                !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                i++;
            }
        }

        return false;
    }

    private static Task WriteHelpAsync(TextWriter writer)
    {
        string help =
            """
            stilldisk - Standalone Windows live disk-imaging backup tool

            Usage:
              stilldisk list [--json]
              stilldisk probe-vss [--json]
              stilldisk smoke-vss --volume <C:> [--vss-timeout-seconds <n>] [--json]
              stilldisk backup --source <gpt-guid-or-serial> --dest <dir> [--dest-layout <direct|timestamped>] [--keep <n>] [--min-free-mib <n>] [--log-file <path>] [--parent <dir|auto>] [--chunk-size-mib <n>] [--copy] [--no-raw] [--partitions <0,1,2>] [--allow-bitlocker-unlocked] [--allow-overwrite] [--vss-timeout-seconds <n>] [--json]
              stilldisk verify --backup <dir> [--json]
              stilldisk gc --backup <dir> [--apply] [--json]
              stilldisk restore --backup <dir> --target <gpt-guid-or-serial> --partition <n> [--confirm-non-os] [--json]
              stilldisk schedule install --source <gpt-guid-or-serial> --dest <dir> [--dest-layout <direct|timestamped>] [--keep <n>] [--min-free-mib <n>] [--log-file <path>] --frequency <daily|weekly> --time <HH:mm> [--days <mon,wed,fri>] [--task-name <name>] [--exe <path>] [--chunk-size-mib <n>] [--parent <dir|auto>] [--copy] [--no-raw] [--logon-type <interactive|s4u>] [--allow-on-battery] [--no-start-when-available] [--json]
                Note: --keep and --parent auto require --dest-layout timestamped.
                Note: s4u runs without a stored password or active desktop session and cannot access authenticated network shares.
              stilldisk schedule status [--task-name <name>] [--json]
              stilldisk schedule remove [--task-name <name>] [--json]
              stilldisk --help | -h | help

            Exit codes:
              0    Success
              1    Runtime or verification failure
              2    Invalid arguments
              130  Cancelled
            """;
        return writer.WriteLineAsync(help);
    }

    private static bool IsHelpToken(string token)
    {
        return IsHelpFlag(token) ||
               string.Equals(token, "help", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHelpFlag(string token)
    {
        return string.Equals(token, "--help", StringComparison.Ordinal) ||
               string.Equals(token, "-h", StringComparison.Ordinal);
    }

    private static string DisplayOrNone(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? "(none)" : value;
    }

    private IVssProvider ResolveVssProvider(TimeSpan? asyncTimeout)
    {
        if (!asyncTimeout.HasValue)
        {
            return _vssProvider;
        }

        if (_vssProviderFactory is null)
        {
            throw new InvalidOperationException(
                "Option '--vss-timeout-seconds' is not supported because no VSS provider factory is configured.");
        }

        return _vssProviderFactory(asyncTimeout);
    }

    private static TimeSpan ParseVssTimeoutSeconds(string rawValue)
    {
        if (!int.TryParse(rawValue, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) ||
            seconds < MinVssTimeoutSeconds ||
            seconds > MaxVssTimeoutSeconds)
        {
            throw new CliArgumentException(
                $"Invalid --vss-timeout-seconds value '{rawValue}'. Expected an integer in [{MinVssTimeoutSeconds}, {MaxVssTimeoutSeconds}].");
        }

        return TimeSpan.FromSeconds(seconds);
    }

    private static int ParseChunkSizeMiB(string rawValue)
    {
        return (int)(ParseChunkSizeMiBValue(rawValue) * BytesPerMiB);
    }

    private static int ParseChunkSizeMiBValue(string rawValue)
    {
        if (!int.TryParse(rawValue, NumberStyles.None, CultureInfo.InvariantCulture, out int mib) || mib <= 0)
        {
            throw new CliArgumentException(
                $"Invalid --chunk-size-mib value '{rawValue}'. Expected a positive integer (default {DefaultChunkSizeMiB}).");
        }

        long bytes = mib * BytesPerMiB;
        if (bytes > int.MaxValue)
        {
            throw new CliArgumentException(
                $"Invalid --chunk-size-mib value '{rawValue}'. Maximum supported value is {int.MaxValue / BytesPerMiB} MiB.");
        }

        return mib;
    }

    private static string ValidateLogFilePathOrThrow(string rawLogFile)
    {
        try
        {
            ScheduleValidator.ValidateLogFilePath(rawLogFile);
            return rawLogFile;
        }
        catch (ArgumentException ex)
        {
            throw new CliArgumentException(ex.Message);
        }
    }

    private async Task<string?> AppendRunLogBestEffortAsync(string? logFilePath, BackupRunLogEntry entry, bool json)
    {
        if (string.IsNullOrWhiteSpace(logFilePath))
        {
            return null;
        }

        try
        {
            await BackupRunLog.AppendAsync(logFilePath, entry, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            string warning = $"Failed to append run log '{logFilePath}': {ex.Message}";
            if (!json)
            {
                await _stderr.WriteLineAsync($"Warning: {warning}").ConfigureAwait(false);
            }

            return warning;
        }
    }

    private static DestinationLayout ParseDestinationLayout(string rawValue)
    {
        return rawValue.ToLowerInvariant() switch
        {
            "direct" => DestinationLayout.Direct,
            "timestamped" => DestinationLayout.Timestamped,
            _ => throw new CliArgumentException(
                $"Invalid --dest-layout value '{rawValue}'. Expected 'direct' or 'timestamped'."),
        };
    }

    private static ScheduleDestinationLayout ParseScheduleDestinationLayout(string rawValue)
    {
        return rawValue.ToLowerInvariant() switch
        {
            "direct" => ScheduleDestinationLayout.Direct,
            "timestamped" => ScheduleDestinationLayout.Timestamped,
            _ => throw new CliArgumentException(
                $"Invalid --dest-layout value '{rawValue}'. Expected 'direct' or 'timestamped'."),
        };
    }

    private static string FormatCliDestinationLayout(ScheduleDestinationLayout layout)
    {
        return layout switch
        {
            ScheduleDestinationLayout.Direct => "direct",
            ScheduleDestinationLayout.Timestamped => "timestamped",
            _ => throw new ArgumentException(
                $"Unsupported destination layout '{layout}'.",
                nameof(layout)),
        };
    }

    private static int ParsePositiveInt(string rawValue, string optionName)
    {
        if (!int.TryParse(rawValue, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value <= 0)
        {
            throw new CliArgumentException(
                $"Invalid {optionName} value '{rawValue}'. Expected a positive integer.");
        }

        return value;
    }

    private static string FormatCliLogonType(ScheduleLogonType logonType)
    {
        return logonType switch
        {
            ScheduleLogonType.Interactive => "interactive",
            ScheduleLogonType.S4U => "s4u",
            _ => throw new ArgumentException(
                $"Unsupported schedule logon type '{logonType}'.",
                nameof(logonType)),
        };
    }

    private static ScheduleLogonType ParseScheduleLogonType(string rawValue)
    {
        return rawValue.ToLowerInvariant() switch
        {
            "interactive" => ScheduleLogonType.Interactive,
            "s4u" => ScheduleLogonType.S4U,
            _ => throw new CliArgumentException(
                $"Invalid --logon-type value '{rawValue}'. Expected 'interactive' or 's4u'."),
        };
    }

    private static ScheduleFrequency ParseScheduleFrequency(string rawValue)
    {
        return rawValue.ToLowerInvariant() switch
        {
            "daily" => ScheduleFrequency.Daily,
            "weekly" => ScheduleFrequency.Weekly,
            _ => throw new CliArgumentException(
                $"Invalid --frequency value '{rawValue}'. Expected 'daily' or 'weekly'."),
        };
    }

    private static TimeOnly ParseScheduleTime(string rawValue)
    {
        if (!TimeOnly.TryParseExact(
                rawValue,
                "HH:mm",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out TimeOnly timeOfDay))
        {
            throw new CliArgumentException(
                $"Invalid --time value '{rawValue}'. Expected 24-hour HH:mm format (for example '02:30').");
        }

        return timeOfDay;
    }

    private static List<DayOfWeek> ParseDaysOfWeek(string rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            throw new CliArgumentException(
                "Invalid --days value. Expected a comma-separated list such as 'mon,wed,fri'.");
        }

        string[] parts = rawValue.Split(',');
        List<DayOfWeek> days = new(parts.Length);
        HashSet<DayOfWeek> seen = [];

        foreach (string part in parts)
        {
            string trimmed = part.Trim();
            DayOfWeek day = trimmed.ToLowerInvariant() switch
            {
                "sun" => DayOfWeek.Sunday,
                "mon" => DayOfWeek.Monday,
                "tue" => DayOfWeek.Tuesday,
                "wed" => DayOfWeek.Wednesday,
                "thu" => DayOfWeek.Thursday,
                "fri" => DayOfWeek.Friday,
                "sat" => DayOfWeek.Saturday,
                _ => throw new CliArgumentException(
                    $"Invalid day '{trimmed}' in --days value '{rawValue}'. Expected sun, mon, tue, wed, thu, fri, or sat."),
            };

            if (!seen.Add(day))
            {
                throw new CliArgumentException(
                    $"Duplicate day '{trimmed}' in --days value '{rawValue}'.");
            }

            days.Add(day);
        }

        return days;
    }

    private static int ParseNonNegativeInt(string rawValue, string optionName)
    {
        if (!int.TryParse(rawValue, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
        {
            throw new CliArgumentException(
                $"Invalid {optionName} value '{rawValue}'. Expected a non-negative integer.");
        }

        return value;
    }

    private static List<int> ParsePartitionIndices(string rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            throw new CliArgumentException("Invalid --partitions value. Expected a comma-separated list such as '0,1,2'.");
        }

        string[] parts = rawValue.Split(',');
        List<int> indices = new(parts.Length);
        HashSet<int> seen = [];
        foreach (string part in parts)
        {
            string trimmed = part.Trim();
            if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            {
                throw new CliArgumentException(
                    $"Invalid --partitions value '{rawValue}'. Every entry must be a non-negative integer.");
            }

            if (!seen.Add(index))
            {
                throw new CliArgumentException(
                    $"Duplicate partition index '{index}' in --partitions value '{rawValue}'.");
            }

            indices.Add(index);
        }

        return indices;
    }

    private static ParsedOptions ParseOptions(
        string[] args,
        string[] flagNames,
        string[] valueOptionNames)
    {
        HashSet<string> allowedFlags = new(flagNames, StringComparer.Ordinal);
        HashSet<string> allowedValues = new(valueOptionNames, StringComparer.Ordinal);
        HashSet<string> seenFlags = new(StringComparer.Ordinal);
        Dictionary<string, string> seenValues = new(StringComparer.Ordinal);

        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (!token.StartsWith('-'))
            {
                throw new CliArgumentException($"Unexpected positional argument '{token}'.");
            }

            string name = token;
            string? inlineValue = null;
            int equalsIndex = token.IndexOf('=', StringComparison.Ordinal);
            if (equalsIndex >= 0)
            {
                name = token[..equalsIndex];
                inlineValue = token[(equalsIndex + 1)..];
            }

            if (allowedFlags.Contains(name))
            {
                if (inlineValue is not null)
                {
                    throw new CliArgumentException($"Flag '{name}' does not accept a value.");
                }

                if (!seenFlags.Add(name))
                {
                    throw new CliArgumentException($"Duplicate flag '{name}'.");
                }

                continue;
            }

            if (allowedValues.Contains(name))
            {
                if (seenValues.ContainsKey(name))
                {
                    throw new CliArgumentException($"Duplicate option '{name}'.");
                }

                string value;
                if (inlineValue is not null)
                {
                    value = inlineValue;
                }
                else
                {
                    if (i + 1 >= args.Length)
                    {
                        throw new CliArgumentException($"Option '{name}' requires a value.");
                    }

                    string next = args[i + 1];
                    int nextEqualsIndex = next.IndexOf('=', StringComparison.Ordinal);
                    string nextName = nextEqualsIndex >= 0 ? next[..nextEqualsIndex] : next;
                    if (allowedFlags.Contains(nextName) ||
                        allowedValues.Contains(nextName) ||
                        nextName.StartsWith("--", StringComparison.Ordinal))
                    {
                        throw new CliArgumentException($"Option '{name}' requires a value.");
                    }

                    value = next;
                    i++;
                }

                if (string.IsNullOrWhiteSpace(value))
                {
                    throw new CliArgumentException($"Option '{name}' requires a non-empty value.");
                }

                seenValues[name] = value;
                continue;
            }

            throw new CliArgumentException($"Unknown flag '{name}'.");
        }

        return new ParsedOptions(seenFlags, seenValues);
    }

    private sealed class ParsedOptions(HashSet<string> flags, Dictionary<string, string> values)
    {
        public bool HasFlag(string name) => flags.Contains(name);

        public bool TryGetValue(string name, out string value) => values.TryGetValue(name, out value!);

        public string RequireValue(string name)
        {
            if (!values.TryGetValue(name, out string? value) || string.IsNullOrWhiteSpace(value))
            {
                throw new CliArgumentException($"Missing required option '{name}'.");
            }

            return value;
        }
    }

    private sealed class DirectProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class CliArgumentException(string message) : Exception(message);

    private sealed record BackupSummary(
        string BackupId,
        DateTimeOffset CreatedUtc,
        string BackupDirectory,
        string ManifestPath,
        VssBackupMode BackupMode,
        bool IncludeRawPartitions,
        int ChunkSizeBytes,
        string DiskGptId,
        string DiskModel,
        int PartitionCount,
        int ChunkCount,
        int ReusedChunkCount,
        int NewChunkCount,
        long BytesWrittenCompressed,
        long TotalRawBytes,
        long TotalCompressedBytes,
        string? ResolvedParentBackupDirectory,
        IReadOnlyList<string> PrunedBackupDirectories,
        IReadOnlyList<string> Warnings);

    private sealed record RestoreSummary(
        bool Restored,
        string BackupDirectory,
        string TargetDiskIdentifier,
        int PartitionIndex);

    private sealed record ScheduleInstallSummary(
        bool Installed,
        string TaskName,
        string ExecutablePath,
        string SourceDiskIdentifier,
        string DestinationDirectory,
        ScheduleFrequency Frequency,
        string TimeOfDay,
        IReadOnlyList<DayOfWeek> DaysOfWeek,
        bool CopyMode,
        bool IncludeRawPartitions,
        int? ChunkSizeMiB,
        string? ParentBackupDirectory,
        string LogonType,
        bool AllowOnBatteries,
        bool StartWhenAvailable,
        string DestinationLayout,
        int? KeepCount,
        int? MinFreeSpaceMiB,
        string? LogFilePath);

    private sealed record ScheduleRemoveSummary(
        bool Removed,
        string TaskName);

    private sealed record ErrorResponse(
        string Error,
        int ExitCode);
}
