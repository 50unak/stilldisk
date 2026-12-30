using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Stilldisk.Scheduler;

/// <summary>
/// Builds Windows Task Scheduler 1.2 XML definitions using <see cref="XDocument"/>
/// and <c>CommandLineToArgvW</c>-compatible argument quoting.
/// </summary>
/// <remarks>
/// Emits <c>LogonType</c> explicitly whenever <c>UserId</c> is specified (<c>InteractiveToken</c>
/// or <c>S4U</c>). When <c>LogonType</c> is <see cref="ScheduleLogonType.Interactive"/> and
/// <c>UserId</c> is omitted, <c>LogonType</c> is omitted so Task Scheduler binds the creating
/// user's interactive token. <c>S4U</c> requires a non-empty <c>UserId</c> and runs without an
/// active desktop session or stored password, so it cannot authenticate to network shares or
/// access EFS-encrypted files. Companion <see cref="TaskSchedulerService"/> status and error
/// classification targets English-locale <c>schtasks.exe</c> output.
/// </remarks>
public static class TaskXmlBuilder
{
    public static readonly XNamespace TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private static readonly DateOnly DefaultStartDate = new(2026, 1, 1);

    /// <summary>
    /// Builds a validated Task Scheduler 1.2 <see cref="XDocument"/> for the given schedule.
    /// </summary>
    public static XDocument BuildDocument(BackupScheduleConfig config, DateOnly? startDate = null)
    {
        ScheduleValidator.Validate(config);

        if (config.LogonType == ScheduleLogonType.S4U && string.IsNullOrWhiteSpace(config.UserId))
        {
            throw new ArgumentException(
                "S4U logon type requires a non-empty UserId.",
                nameof(config));
        }

        DateOnly effectiveDate = startDate ?? DefaultStartDate;
        string startBoundary = string.Create(
            CultureInfo.InvariantCulture,
            $"{effectiveDate:yyyy-MM-dd}T{config.TimeOfDay:HH\\:mm\\:ss}");

        IReadOnlyList<string> backupArgs = BuildBackupArguments(config);
        string quotedArguments = JoinArguments(backupArgs);

        XElement principal = new(
            TaskNamespace + "Principal",
            new XAttribute("id", "Author"));
        if (config.UserId is not null)
        {
            principal.Add(new XElement(TaskNamespace + "UserId", config.UserId));
            principal.Add(new XElement(TaskNamespace + "LogonType", FormatLogonType(config.LogonType)));
        }

        principal.Add(new XElement(TaskNamespace + "RunLevel", "HighestAvailable"));

        XElement trigger = new(
            TaskNamespace + "CalendarTrigger",
            new XElement(TaskNamespace + "StartBoundary", startBoundary),
            new XElement(TaskNamespace + "Enabled", "true"),
            BuildScheduleElement(config));

        XElement root = new(
            TaskNamespace + "Task",
            new XAttribute("version", "1.2"),
            new XElement(
                TaskNamespace + "RegistrationInfo",
                new XElement(TaskNamespace + "Description", "Stilldisk scheduled live disk backup")),
            new XElement(TaskNamespace + "Triggers", trigger),
            new XElement(TaskNamespace + "Principals", principal),
            new XElement(
                TaskNamespace + "Settings",
                new XElement(TaskNamespace + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(
                    TaskNamespace + "DisallowStartIfOnBatteries",
                    config.AllowOnBatteries ? "false" : "true"),
                new XElement(TaskNamespace + "StopIfGoingOnBatteries", "false"),
                new XElement(TaskNamespace + "AllowStartOnDemand", "true"),
                new XElement(
                    TaskNamespace + "StartWhenAvailable",
                    config.StartWhenAvailable ? "true" : "false"),
                new XElement(TaskNamespace + "Enabled", "true"),
                new XElement(TaskNamespace + "Hidden", "false"),
                new XElement(TaskNamespace + "RunOnlyIfIdle", "false"),
                new XElement(TaskNamespace + "WakeToRun", "false")),
            new XElement(
                TaskNamespace + "Actions",
                new XAttribute("Context", "Author"),
                new XElement(
                    TaskNamespace + "Exec",
                    new XElement(TaskNamespace + "Command", config.ExecutablePath),
                    new XElement(TaskNamespace + "Arguments", quotedArguments))));

        return new XDocument(new XDeclaration("1.0", "utf-16", null), root);
    }

    /// <summary>
    /// Builds a validated UTF-16 XML string suitable for <c>schtasks.exe /Create /XML</c>.
    /// </summary>
    public static string BuildXml(BackupScheduleConfig config, DateOnly? startDate = null)
    {
        XDocument document = BuildDocument(config, startDate);

        XmlWriterSettings settings = new()
        {
            Indent = true,
            OmitXmlDeclaration = false,
            Encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: false),
        };

        using StringWriter stringWriter = new(CultureInfo.InvariantCulture);
        using (XmlWriter xmlWriter = XmlWriter.Create(stringWriter, settings))
        {
            document.Save(xmlWriter);
        }

        return stringWriter.ToString();
    }

    /// <summary>
    /// Builds the argument list passed to <c>stilldisk.exe</c> for the scheduled backup.
    /// </summary>
    public static IReadOnlyList<string> BuildBackupArguments(BackupScheduleConfig config)
    {
        ScheduleValidator.Validate(config);

        List<string> args =
        [
            "backup",
            "--source",
            config.SourceDiskIdentifier,
            "--dest",
            config.DestinationDirectory,
        ];

        if (config.ParentBackupDirectory is not null)
        {
            args.Add("--parent");
            args.Add(config.ParentBackupDirectory);
        }

        if (config.ChunkSizeMiB.HasValue)
        {
            args.Add("--chunk-size-mib");
            args.Add(config.ChunkSizeMiB.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (config.DestinationLayout == ScheduleDestinationLayout.Timestamped)
        {
            args.Add("--dest-layout");
            args.Add("timestamped");
        }

        if (config.KeepCount.HasValue)
        {
            args.Add("--keep");
            args.Add(config.KeepCount.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (config.MinFreeSpaceMiB.HasValue)
        {
            args.Add("--min-free-mib");
            args.Add(config.MinFreeSpaceMiB.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (config.LogFilePath is not null)
        {
            args.Add("--log-file");
            args.Add(config.LogFilePath);
        }

        if (config.CopyMode)
        {
            args.Add("--copy");
        }

        if (!config.IncludeRawPartitions)
        {
            args.Add("--no-raw");
        }

        return args;
    }

    /// <summary>
    /// Quotes a single command-line argument according to Windows <c>CommandLineToArgvW</c> rules.
    /// </summary>
    internal static string QuoteArgument(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);

        if (argument.Length == 0)
        {
            return "\"\"";
        }

        bool needsQuoting = false;
        foreach (char ch in argument)
        {
            if (ch is ' ' or '\t' or '\n' or '\v' or '"')
            {
                needsQuoting = true;
                break;
            }
        }

        if (!needsQuoting)
        {
            return argument;
        }

        StringBuilder builder = new(argument.Length + 4);
        builder.Append('"');

        int backslashCount = 0;
        foreach (char ch in argument)
        {
            if (ch == '\\')
            {
                backslashCount++;
                continue;
            }

            if (ch == '"')
            {
                builder.Append('\\', (backslashCount * 2) + 1);
                builder.Append('"');
                backslashCount = 0;
                continue;
            }

            if (backslashCount > 0)
            {
                builder.Append('\\', backslashCount);
                backslashCount = 0;
            }

            builder.Append(ch);
        }

        if (backslashCount > 0)
        {
            builder.Append('\\', backslashCount * 2);
        }

        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>
    /// Joins command-line arguments using Windows <c>CommandLineToArgvW</c> quoting.
    /// </summary>
    internal static string JoinArguments(IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return string.Join(' ', arguments.Select(QuoteArgument));
    }

    private static string FormatLogonType(ScheduleLogonType logonType)
    {
        return logonType switch
        {
            ScheduleLogonType.Interactive => "InteractiveToken",
            ScheduleLogonType.S4U => "S4U",
            _ => throw new ArgumentException(
                $"Unsupported schedule logon type '{logonType}'.",
                nameof(logonType)),
        };
    }

    private static XElement BuildScheduleElement(BackupScheduleConfig config)
    {
        return config.Frequency switch
        {
            ScheduleFrequency.Daily => new XElement(
                TaskNamespace + "ScheduleByDay",
                new XElement(TaskNamespace + "DaysInterval", "1")),
            ScheduleFrequency.Weekly => BuildWeeklyScheduleElement(config.DaysOfWeek),
            _ => throw new ArgumentException(
                $"Unsupported schedule frequency '{config.Frequency}'.",
                nameof(config)),
        };
    }

    private static XElement BuildWeeklyScheduleElement(IReadOnlyList<DayOfWeek> daysOfWeek)
    {
        IEnumerable<XElement> dayElements = daysOfWeek
            .OrderBy(static day => day)
            .Select(static day => new XElement(TaskNamespace + day.ToString()));

        return new XElement(
            TaskNamespace + "ScheduleByWeek",
            new XElement(TaskNamespace + "DaysOfWeek", dayElements),
            new XElement(TaskNamespace + "WeeksInterval", "1"));
    }
}
