namespace Stilldisk.Scheduler;

/// <summary>
/// Selects the recurrence cadence for a scheduled backup task.
/// </summary>
public enum ScheduleFrequency
{
    Daily,
    Weekly,
}

/// <summary>
/// Selects the Windows Task Scheduler logon type for a scheduled backup task.
/// </summary>
public enum ScheduleLogonType
{
    Interactive,
    S4U,
}

/// <summary>
/// Selects whether scheduled backups write directly into the destination directory or into
/// UTC timestamped subdirectories beneath it.
/// </summary>
public enum ScheduleDestinationLayout
{
    Direct,
    Timestamped,
}

/// <summary>
/// Configures a Windows Task Scheduler backup job for Stilldisk.
/// </summary>
public sealed record BackupScheduleConfig
{
    /// <summary>
    /// Recommended default Task Scheduler path for weekly backups.
    /// </summary>
    public const string DefaultTaskName = @"Stilldisk\WeeklyBackup";
    public const string AutoParentToken = "auto";

    public required string TaskName { get; init; }

    public required string ExecutablePath { get; init; }

    public required string SourceDiskIdentifier { get; init; }

    public required string DestinationDirectory { get; init; }

    public required ScheduleFrequency Frequency { get; init; }

    public required TimeOnly TimeOfDay { get; init; }

    public IReadOnlyList<DayOfWeek> DaysOfWeek { get; init; } = [];

    public bool CopyMode { get; init; }

    public bool IncludeRawPartitions { get; init; } = true;

    public int? ChunkSizeMiB { get; init; }

    /// <summary>
    /// Optional previous backup directory passed to <c>stilldisk backup --parent</c> for chunk reuse.
    /// </summary>
    public string? ParentBackupDirectory { get; init; }

    /// <summary>
    /// Selects whether the task runs only when the user is signed in (<see cref="ScheduleLogonType.Interactive"/>)
    /// or whether the user is signed in or not without storing a password (<see cref="ScheduleLogonType.S4U"/>).
    /// </summary>
    public ScheduleLogonType LogonType { get; init; } = ScheduleLogonType.Interactive;

    /// <summary>
    /// Optional Windows account name or SID written to <c>&lt;UserId&gt;</c>.
    /// Required for <see cref="ScheduleLogonType.S4U"/>; <see cref="TaskSchedulerService.Install"/>
    /// resolves the current user SID automatically when omitted.
    /// </summary>
    public string? UserId { get; init; }

    /// <summary>
    /// When <see langword="true"/>, allows the scheduled backup to start while running on battery power.
    /// </summary>
    public bool AllowOnBatteries { get; init; }

    /// <summary>
    /// When <see langword="true"/>, runs a missed backup as soon as possible after a scheduled start is skipped.
    /// </summary>
    public bool StartWhenAvailable { get; init; } = true;

    public ScheduleDestinationLayout DestinationLayout { get; init; } = ScheduleDestinationLayout.Direct;

    public int? KeepCount { get; init; }

    public int? MinFreeSpaceMiB { get; init; }

    public string? LogFilePath { get; init; }
}

/// <summary>
/// Summarizes the status of a scheduled task returned by Windows Task Scheduler.
/// </summary>
public sealed record ScheduleStatus(
    bool Exists,
    string TaskName,
    string? State,
    string RawOutput);

/// <summary>
/// Captures the exit code and standard streams from a Task Scheduler command invocation.
/// </summary>
public sealed record TaskSchedulerCommandResult(
    int ExitCode,
    string StdOut,
    string StdErr);

/// <summary>
/// Abstracts invocation of Windows Task Scheduler (<c>schtasks.exe</c>) behind a testable boundary.
/// </summary>
public interface ITaskSchedulerRunner
{
    TaskSchedulerCommandResult Run(IReadOnlyList<string> arguments);
}
