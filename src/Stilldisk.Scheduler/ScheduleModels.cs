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
/// Configures a Windows Task Scheduler backup job for Stilldisk.
/// </summary>
public sealed record BackupScheduleConfig
{
    /// <summary>
    /// Recommended default Task Scheduler path for weekly backups.
    /// </summary>
    public const string DefaultTaskName = @"Stilldisk\WeeklyBackup";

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
    /// Reserved for future incremental backup support; currently rejected by <see cref="ScheduleValidator"/>
    /// because the CLI does not yet accept <c>--parent</c>.
    /// </summary>
    public string? ParentBackupDirectory { get; init; }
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
