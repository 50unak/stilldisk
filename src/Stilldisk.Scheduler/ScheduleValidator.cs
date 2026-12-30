using System.Text.RegularExpressions;

namespace Stilldisk.Scheduler;

/// <summary>
/// Validates scheduled backup settings before generating task XML or invoking <c>schtasks.exe</c>.
/// </summary>
public static partial class ScheduleValidator
{
    public const int MaxTaskNameLength = 128;
    public const int MinChunkSizeMiB = 1;
    public const int MaxChunkSizeMiB = 2047;

    /// <summary>
    /// Validates a full <see cref="BackupScheduleConfig"/> instance.
    /// </summary>
    public static void Validate(BackupScheduleConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        ValidateTaskName(config.TaskName);
        ValidateExecutablePath(config.ExecutablePath);
        ValidateSourceDiskIdentifier(config.SourceDiskIdentifier);
        ValidateDirectory(config.DestinationDirectory, nameof(config.DestinationDirectory));

        if (!Enum.IsDefined(config.DestinationLayout))
        {
            throw new ArgumentException(
                $"Unsupported destination layout '{config.DestinationLayout}'.",
                nameof(config));
        }

        if (config.KeepCount.HasValue)
        {
            if (config.DestinationLayout != ScheduleDestinationLayout.Timestamped)
            {
                throw new ArgumentException(
                    "KeepCount requires timestamped destination layout.",
                    nameof(config));
            }

            if (config.KeepCount.Value <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(config),
                    config.KeepCount.Value,
                    "KeepCount must be greater than zero.");
            }
        }

        if (config.MinFreeSpaceMiB.HasValue && config.MinFreeSpaceMiB.Value <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(config),
                config.MinFreeSpaceMiB.Value,
                "MinFreeSpaceMiB must be greater than zero.");
        }

        if (config.LogFilePath is not null)
        {
            ValidateLogFilePath(config.LogFilePath);
        }

        if (config.ParentBackupDirectory is not null)
        {
            bool isAutoParent = string.Equals(
                config.ParentBackupDirectory,
                BackupScheduleConfig.AutoParentToken,
                StringComparison.OrdinalIgnoreCase);
            if (isAutoParent)
            {
                if (config.DestinationLayout != ScheduleDestinationLayout.Timestamped)
                {
                    throw new ArgumentException(
                        "ParentBackupDirectory 'auto' requires timestamped destination layout.",
                        nameof(config));
                }
            }
            else
            {
                ValidateDirectory(config.ParentBackupDirectory, nameof(config.ParentBackupDirectory));
                if (AreSameDirectory(config.ParentBackupDirectory, config.DestinationDirectory))
                {
                    throw new ArgumentException(
                        "Parent backup directory must not be the same as the destination directory.",
                        nameof(config));
                }
            }
        }

        if (!Enum.IsDefined(config.Frequency))
        {
            throw new ArgumentException(
                $"Unsupported schedule frequency '{config.Frequency}'.",
                nameof(config));
        }

        if (config.Frequency == ScheduleFrequency.Weekly)
        {
            ValidateDaysOfWeek(config.DaysOfWeek);
        }

        if (!Enum.IsDefined(config.LogonType))
        {
            throw new ArgumentException(
                $"Unsupported schedule logon type '{config.LogonType}'.",
                nameof(config));
        }

        if (config.UserId is not null)
        {
            ValidateUserId(config.UserId);
        }

        if (config.ChunkSizeMiB.HasValue &&
            (config.ChunkSizeMiB.Value < MinChunkSizeMiB || config.ChunkSizeMiB.Value > MaxChunkSizeMiB))
        {
            throw new ArgumentOutOfRangeException(
                nameof(config),
                config.ChunkSizeMiB.Value,
                $"Chunk size must be between {MinChunkSizeMiB} and {MaxChunkSizeMiB} MiB.");
        }
    }

    /// <summary>
    /// Validates a Windows Task Scheduler task name (for example <c>Stilldisk\WeeklyBackup</c>).
    /// </summary>
    public static void ValidateTaskName(string? taskName)
    {
        if (string.IsNullOrWhiteSpace(taskName))
        {
            throw new ArgumentException("Task name must not be empty.", nameof(taskName));
        }

        RejectControlCharsAndQuotes(taskName, nameof(taskName), "Task name");

        if (taskName.Length > MaxTaskNameLength)
        {
            throw new ArgumentException(
                $"Task name must not exceed {MaxTaskNameLength} characters.",
                nameof(taskName));
        }

        if (taskName.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Task name must not contain '..'.", nameof(taskName));
        }

        if (taskName.StartsWith('\\') || taskName.EndsWith('\\'))
        {
            throw new ArgumentException(
                "Task name must not start or end with '\\'.",
                nameof(taskName));
        }

        if (taskName.Contains(@"\\", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Task name must not contain empty folder segments ('\\\\').",
                nameof(taskName));
        }

        if (!TaskNameRegex().IsMatch(taskName))
        {
            throw new ArgumentException(
                "Task name may contain only ASCII letters, digits, '-', '_', and '\\'.",
                nameof(taskName));
        }
    }

    /// <summary>
    /// Validates the target executable path invoked by the scheduled task.
    /// </summary>
    public static void ValidateExecutablePath(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("Executable path must not be empty.", nameof(executablePath));
        }

        RejectControlCharsAndQuotes(executablePath, nameof(executablePath), "Executable path");

        if (!string.Equals(executablePath, executablePath.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Executable path must not have leading or trailing whitespace.",
                nameof(executablePath));
        }

        if (!Path.IsPathFullyQualified(executablePath))
        {
            throw new ArgumentException(
                $"Executable path '{executablePath}' must be an absolute rooted path.",
                nameof(executablePath));
        }

        if (!executablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Executable path '{executablePath}' must end with '.exe'.",
                nameof(executablePath));
        }
    }

    /// <summary>
    /// Validates the source disk identifier, rejecting volatile <c>PhysicalDriveN</c> paths.
    /// </summary>
    public static void ValidateSourceDiskIdentifier(string? sourceDiskIdentifier)
    {
        if (string.IsNullOrWhiteSpace(sourceDiskIdentifier))
        {
            throw new ArgumentException(
                "Source disk identifier must not be empty.",
                nameof(sourceDiskIdentifier));
        }

        RejectControlCharsAndQuotes(sourceDiskIdentifier, nameof(sourceDiskIdentifier), "Source disk identifier");

        if (!string.Equals(sourceDiskIdentifier, sourceDiskIdentifier.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Source disk identifier must not have leading or trailing whitespace.",
                nameof(sourceDiskIdentifier));
        }

        if (sourceDiskIdentifier.StartsWith('-'))
        {
            throw new ArgumentException(
                "Source disk identifier must not start with '-'.",
                nameof(sourceDiskIdentifier));
        }

        if (PhysicalDriveNameRegex().IsMatch(sourceDiskIdentifier))
        {
            throw new ArgumentException(
                $"Source disk identifier '{sourceDiskIdentifier}' is a disk number path. Supply a GPT disk GUID or serial number.",
                nameof(sourceDiskIdentifier));
        }
    }

    /// <summary>
    /// Validates a backup destination or parent backup directory path.
    /// </summary>
    public static void ValidateDirectory(string? directory, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("Directory path must not be empty.", parameterName);
        }

        RejectControlCharsAndQuotes(directory, parameterName, "Directory path");

        if (!string.Equals(directory, directory.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Directory path must not have leading or trailing whitespace.",
                parameterName);
        }

        if (directory.StartsWith('-'))
        {
            throw new ArgumentException(
                "Directory path must not start with '-'.",
                parameterName);
        }

        if (!Path.IsPathFullyQualified(directory))
        {
            throw new ArgumentException(
                $"Directory path '{directory}' must be an absolute rooted path.",
                parameterName);
        }
    }

    /// <summary>
    /// Validates an optional JSON-lines run log file path.
    /// </summary>
    public static void ValidateLogFilePath(string? logFilePath)
    {
        if (string.IsNullOrWhiteSpace(logFilePath))
        {
            throw new ArgumentException("Log file path must not be empty.", nameof(logFilePath));
        }

        RejectControlCharsAndQuotes(logFilePath, nameof(logFilePath), "Log file path");

        if (!string.Equals(logFilePath, logFilePath.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Log file path must not have leading or trailing whitespace.",
                nameof(logFilePath));
        }

        if (logFilePath.StartsWith('-'))
        {
            throw new ArgumentException(
                "Log file path must not start with '-'.",
                nameof(logFilePath));
        }

        if (!Path.IsPathFullyQualified(logFilePath))
        {
            throw new ArgumentException(
                $"Log file path '{logFilePath}' must be an absolute rooted path.",
                nameof(logFilePath));
        }

        if (logFilePath.EndsWith('\\') || logFilePath.EndsWith('/'))
        {
            throw new ArgumentException(
                $"Log file path '{logFilePath}' must point to a file, not a directory.",
                nameof(logFilePath));
        }

        try
        {
            _ = Path.GetFullPath(logFilePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new ArgumentException($"Log file path '{logFilePath}' is invalid: {ex.Message}", nameof(logFilePath));
        }
    }

    /// <summary>
    /// Validates an optional Windows account name or SID written to <c>&lt;UserId&gt;</c>.
    /// </summary>
    public static void ValidateUserId(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("User ID must not be empty.", nameof(userId));
        }

        RejectControlCharsAndQuotes(userId, nameof(userId), "User ID");

        if (!string.Equals(userId, userId.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "User ID must not have leading or trailing whitespace.",
                nameof(userId));
        }
    }

    private static void ValidateDaysOfWeek(IReadOnlyList<DayOfWeek>? daysOfWeek)
    {
        if (daysOfWeek is null || daysOfWeek.Count == 0)
        {
            throw new ArgumentException(
                "Weekly schedules require at least one DayOfWeek.",
                nameof(daysOfWeek));
        }

        HashSet<DayOfWeek> seen = [];
        foreach (DayOfWeek day in daysOfWeek)
        {
            if (!Enum.IsDefined(day))
            {
                throw new ArgumentException(
                    $"Invalid day of week '{day}'.",
                    nameof(daysOfWeek));
            }

            if (!seen.Add(day))
            {
                throw new ArgumentException(
                    $"Duplicate day of week '{day}' in weekly schedule.",
                    nameof(daysOfWeek));
            }
        }
    }

    private static bool AreSameDirectory(string firstDir, string secondDir)
    {
        string normalizedFirst = NormalizeComparisonPath(firstDir);
        string normalizedSecond = NormalizeComparisonPath(secondDir);
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(normalizedFirst, normalizedSecond, comparison);
    }

    private static string NormalizeComparisonPath(string path)
    {
        string normalized = path;
        if (OperatingSystem.IsWindows())
        {
            normalized = normalized.Replace('/', '\\');

            if (normalized.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                normalized = @"\\" + normalized[8..];
            }
            else if (normalized.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                     normalized.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                string remainder = normalized[4..];
                if (remainder.Length >= 2 &&
                    char.IsAsciiLetter(remainder[0]) &&
                    remainder[1] == ':')
                {
                    if (remainder.Length == 2)
                    {
                        normalized = $"{remainder}\\";
                    }
                    else if (remainder[2] == '\\')
                    {
                        normalized = remainder;
                    }
                }
            }
        }

        normalized = Path.GetFullPath(normalized);
        string? root = Path.GetPathRoot(normalized);
        int rootLength = root?.Length ?? 0;

        while (normalized.Length > rootLength &&
               (normalized[^1] == Path.DirectorySeparatorChar ||
                normalized[^1] == Path.AltDirectorySeparatorChar))
        {
            normalized = normalized[..^1];
        }

        return normalized;
    }

    private static void RejectControlCharsAndQuotes(string value, string parameterName, string displayName)
    {
        foreach (char ch in value)
        {
            if (char.IsControl(ch))
            {
                throw new ArgumentException(
                    $"{displayName} must not contain control characters.",
                    parameterName);
            }

            if (ch == '"')
            {
                throw new ArgumentException(
                    $"{displayName} must not contain double quotes.",
                    parameterName);
            }
        }
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_\\-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex TaskNameRegex();

    [GeneratedRegex(@"^(?:\\\\\.\\)?PhysicalDrive\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PhysicalDriveNameRegex();
}
