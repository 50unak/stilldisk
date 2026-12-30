using System.Xml.Linq;
using Stilldisk.Scheduler;

namespace Stilldisk.Scheduler.Tests;

public sealed class TaskXmlBuilderTests
{
    private static readonly XNamespace Ns = TaskXmlBuilder.TaskNamespace;

    private static BackupScheduleConfig BaseConfig() => new()
    {
        TaskName = BackupScheduleConfig.DefaultTaskName,
        ExecutablePath = @"C:\Program Files\Stilldisk\stilldisk.exe",
        SourceDiskIdentifier = "3f2504e0-4f89-11d3-9a0c-0305e82c3301",
        DestinationDirectory = @"D:\Backups\Weekly",
        Frequency = ScheduleFrequency.Weekly,
        TimeOfDay = new TimeOnly(3, 15, 45),
        DaysOfWeek = [DayOfWeek.Friday, DayOfWeek.Monday],
    };

    [Fact]
    public void BuildXmlProducesValidWeeklyTaskXmlWithRequiredSettings()
    {
        string xml = TaskXmlBuilder.BuildXml(BaseConfig(), new DateOnly(2026, 5, 1));
        XDocument doc = XDocument.Parse(xml);

        Assert.NotNull(doc.Declaration);
        Assert.Equal("utf-16", doc.Declaration!.Encoding, ignoreCase: true);

        XElement root = doc.Root!;
        Assert.Equal(Ns + "Task", root.Name);
        Assert.Equal("1.2", (string?)root.Attribute("version"));

        Assert.Null(root.Descendants(Ns + "LogonType").SingleOrDefault());
        Assert.Equal("HighestAvailable", (string?)root.Descendants(Ns + "RunLevel").Single());
        Assert.Equal("IgnoreNew", (string?)root.Descendants(Ns + "MultipleInstancesPolicy").Single());
        Assert.Equal("true", (string?)root.Descendants(Ns + "DisallowStartIfOnBatteries").Single());
        Assert.Equal("false", (string?)root.Descendants(Ns + "StopIfGoingOnBatteries").Single());
        Assert.Equal("true", (string?)root.Descendants(Ns + "StartWhenAvailable").Single());
        Assert.Equal("false", (string?)root.Descendants(Ns + "WakeToRun").Single());

        XElement trigger = root.Descendants(Ns + "CalendarTrigger").Single();
        Assert.Equal("2026-05-01T03:15:45", (string?)trigger.Element(Ns + "StartBoundary"));

        XElement weekly = trigger.Element(Ns + "ScheduleByWeek")!;
        Assert.Equal("1", (string?)weekly.Element(Ns + "WeeksInterval"));
        string[] dayNames = weekly.Element(Ns + "DaysOfWeek")!.Elements().Select(e => e.Name.LocalName).ToArray();
        Assert.Equal(["Monday", "Friday"], dayNames);

        XElement exec = root.Descendants(Ns + "Exec").Single();
        Assert.Equal(@"C:\Program Files\Stilldisk\stilldisk.exe", (string?)exec.Element(Ns + "Command"));
        Assert.Equal(
            @"backup --source 3f2504e0-4f89-11d3-9a0c-0305e82c3301 --dest D:\Backups\Weekly",
            (string?)exec.Element(Ns + "Arguments"));
    }

    [Fact]
    public void BuildXmlProducesValidDailyTaskXmlWithOptionalFlags()
    {
        BackupScheduleConfig config = BaseConfig() with
        {
            Frequency = ScheduleFrequency.Daily,
            DaysOfWeek = [],
            CopyMode = true,
            IncludeRawPartitions = false,
            ChunkSizeMiB = 8,
            DestinationDirectory = @"D:\Backups\Base 1\",
        };

        string xml = TaskXmlBuilder.BuildXml(config, new DateOnly(2026, 2, 10));
        XDocument doc = XDocument.Parse(xml);

        XElement trigger = doc.Root!.Descendants(Ns + "CalendarTrigger").Single();
        Assert.Equal("2026-02-10T03:15:45", (string?)trigger.Element(Ns + "StartBoundary"));
        Assert.Null(trigger.Element(Ns + "ScheduleByWeek"));
        Assert.Equal("1", (string?)trigger.Element(Ns + "ScheduleByDay")!.Element(Ns + "DaysInterval"));

        string? arguments = (string?)doc.Root.Descendants(Ns + "Arguments").Single();
        Assert.Equal(
            "backup --source 3f2504e0-4f89-11d3-9a0c-0305e82c3301 --dest \"D:\\Backups\\Base 1\\\\\" --chunk-size-mib 8 --copy --no-raw",
            arguments);
        Assert.DoesNotContain("--parent", arguments, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildXmlEscapesXmlSpecialCharactersInPaths()
    {
        BackupScheduleConfig config = BaseConfig() with
        {
            ExecutablePath = @"C:\Tools\A&B <dev>\stilldisk.exe",
            DestinationDirectory = @"D:\Backups\R&D <1>\",
        };

        string xml = TaskXmlBuilder.BuildXml(config);
        Assert.Contains("&amp;", xml, StringComparison.Ordinal);
        Assert.Contains("&lt;", xml, StringComparison.Ordinal);
        Assert.Contains("&gt;", xml, StringComparison.Ordinal);

        XDocument doc = XDocument.Parse(xml);
        XElement exec = doc.Root!.Descendants(Ns + "Exec").Single();
        Assert.Equal(@"C:\Tools\A&B <dev>\stilldisk.exe", (string?)exec.Element(Ns + "Command"));
        Assert.Equal(
            "backup --source 3f2504e0-4f89-11d3-9a0c-0305e82c3301 --dest \"D:\\Backups\\R&D <1>\\\\\"",
            (string?)exec.Element(Ns + "Arguments"));
    }

    [Fact]
    public void BuildXmlSupportsS4UWithUserIdBatteryAndCatchUpSettings()
    {
        BackupScheduleConfig config = BaseConfig() with
        {
            LogonType = ScheduleLogonType.S4U,
            UserId = "S-1-5-21-1000-2000-3000-1001",
            AllowOnBatteries = true,
            StartWhenAvailable = false,
        };

        string xml = TaskXmlBuilder.BuildXml(config);
        XDocument doc = XDocument.Parse(xml);
        XElement principal = doc.Root!.Descendants(Ns + "Principal").Single();

        string[] principalChildren = principal.Elements().Select(e => e.Name.LocalName).ToArray();
        Assert.Equal(["UserId", "LogonType", "RunLevel"], principalChildren);
        Assert.Equal("S-1-5-21-1000-2000-3000-1001", (string?)principal.Element(Ns + "UserId"));
        Assert.Equal("S4U", (string?)principal.Element(Ns + "LogonType"));
        Assert.Equal("HighestAvailable", (string?)principal.Element(Ns + "RunLevel"));

        Assert.Equal("false", (string?)doc.Root.Descendants(Ns + "DisallowStartIfOnBatteries").Single());
        Assert.Equal("false", (string?)doc.Root.Descendants(Ns + "StartWhenAvailable").Single());
    }

    [Fact]
    public void BuildXmlEmitsInteractiveTokenWhenUserIdIsSpecified()
    {
        BackupScheduleConfig config = BaseConfig() with
        {
            LogonType = ScheduleLogonType.Interactive,
            UserId = "S-1-5-21-1000-2000-3000-1001",
        };

        string xml = TaskXmlBuilder.BuildXml(config);
        XDocument doc = XDocument.Parse(xml);
        XElement principal = doc.Root!.Descendants(Ns + "Principal").Single();

        Assert.Equal(["UserId", "LogonType", "RunLevel"], principal.Elements().Select(e => e.Name.LocalName).ToArray());
        Assert.Equal("InteractiveToken", (string?)principal.Element(Ns + "LogonType"));
    }

    [Fact]
    public void BuildXmlRejectsS4UWithoutUserId()
    {
        BackupScheduleConfig missingUser = BaseConfig() with
        {
            LogonType = ScheduleLogonType.S4U,
            UserId = null,
        };

        Assert.Throws<ArgumentException>(() => TaskXmlBuilder.BuildXml(missingUser));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" S-1-5-21-1000")]
    [InlineData("bad\"user")]
    [InlineData("bad\nuser")]
    public void BuildXmlRejectsInvalidUserId(string userId)
    {
        BackupScheduleConfig invalid = BaseConfig() with { UserId = userId };
        Assert.Throws<ArgumentException>(() => TaskXmlBuilder.BuildXml(invalid));
    }

    [Fact]
    public void BuildXmlRejectsUndefinedLogonType()
    {
        BackupScheduleConfig invalid = BaseConfig() with { LogonType = (ScheduleLogonType)99 };
        Assert.Throws<ArgumentException>(() => TaskXmlBuilder.BuildXml(invalid));
    }

    [Fact]
    public void BuildBackupArgumentsEmitsTimestampedRetentionPreflightAndLogOptions()
    {
        BackupScheduleConfig config = BaseConfig() with
        {
            DestinationLayout = ScheduleDestinationLayout.Timestamped,
            ParentBackupDirectory = "auto",
            KeepCount = 7,
            MinFreeSpaceMiB = 512,
            LogFilePath = @"D:\Backups\My Logs\history.jsonl",
        };

        IReadOnlyList<string> args = TaskXmlBuilder.BuildBackupArguments(config);
        Assert.Contains("--dest-layout", args);
        Assert.Contains("timestamped", args);
        Assert.Contains("--keep", args);
        Assert.Contains("7", args);
        Assert.Contains("--min-free-mib", args);
        Assert.Contains("512", args);
        Assert.Contains("--log-file", args);
        Assert.Contains(@"D:\Backups\My Logs\history.jsonl", args);

        string xml = TaskXmlBuilder.BuildXml(config);
        XDocument doc = XDocument.Parse(xml);
        string? xmlArgs = (string?)doc.Root!.Descendants(Ns + "Arguments").Single();
        Assert.Contains("--dest-layout timestamped", xmlArgs, StringComparison.Ordinal);
        Assert.Contains("--keep 7", xmlArgs, StringComparison.Ordinal);
        Assert.Contains("--min-free-mib 512", xmlArgs, StringComparison.Ordinal);
        Assert.Contains("--log-file \"D:\\Backups\\My Logs\\history.jsonl\"", xmlArgs, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => TaskXmlBuilder.BuildBackupArguments(BaseConfig() with
        {
            ParentBackupDirectory = "auto",
            DestinationLayout = ScheduleDestinationLayout.Direct,
        }));
        Assert.Throws<ArgumentException>(() => TaskXmlBuilder.BuildBackupArguments(BaseConfig() with
        {
            KeepCount = 3,
            DestinationLayout = ScheduleDestinationLayout.Direct,
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => TaskXmlBuilder.BuildBackupArguments(config with
        {
            KeepCount = 0,
        }));
        Assert.Throws<ArgumentException>(() => TaskXmlBuilder.BuildBackupArguments(config with
        {
            LogFilePath = @"relative\log.jsonl",
        }));
    }

    [Fact]
    public void BuildXmlRejectsInvalidConfig()
    {
        BackupScheduleConfig invalid = BaseConfig() with { SourceDiskIdentifier = "PhysicalDrive0" };
        Assert.Throws<ArgumentException>(() => TaskXmlBuilder.BuildXml(invalid));
    }

    [Fact]
    public void BuildBackupArgumentsEmitsQuotedParentOption()
    {
        BackupScheduleConfig invalid = BaseConfig() with { DestinationDirectory = @"relative\path" };
        Assert.Throws<ArgumentException>(() => TaskXmlBuilder.BuildBackupArguments(invalid));

        BackupScheduleConfig withParent = BaseConfig() with
        {
            ParentBackupDirectory = @"D:\Backups\Base 1\",
            ChunkSizeMiB = 4,
            CopyMode = true,
            IncludeRawPartitions = false,
        };

        IReadOnlyList<string> args = TaskXmlBuilder.BuildBackupArguments(withParent);
        Assert.Equal(
            [
                "backup",
                "--source",
                "3f2504e0-4f89-11d3-9a0c-0305e82c3301",
                "--dest",
                @"D:\Backups\Weekly",
                "--parent",
                @"D:\Backups\Base 1\",
                "--chunk-size-mib",
                "4",
                "--copy",
                "--no-raw",
            ],
            args);

        string xml = TaskXmlBuilder.BuildXml(withParent);
        XDocument doc = XDocument.Parse(xml);
        string? arguments = (string?)doc.Root!.Descendants(Ns + "Arguments").Single();
        Assert.Equal(
            "backup --source 3f2504e0-4f89-11d3-9a0c-0305e82c3301 --dest D:\\Backups\\Weekly --parent \"D:\\Backups\\Base 1\\\\\" --chunk-size-mib 4 --copy --no-raw",
            arguments);
    }

    [Theory]
    [InlineData("simple", "simple")]
    [InlineData("", "\"\"")]
    [InlineData(@"D:\Backups\", @"D:\Backups\")]
    [InlineData(@"D:\My Backups", "\"D:\\My Backups\"")]
    [InlineData(@"D:\My Backups\", "\"D:\\My Backups\\\\\"")]
    [InlineData(@"D:\My Backups\\", "\"D:\\My Backups\\\\\\\\\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]
    [InlineData("foo\tbar", "\"foo\tbar\"")]
    public void QuoteArgumentFollowsCommandLineToArgvWRules(string input, string expected)
    {
        Assert.Equal(expected, TaskXmlBuilder.QuoteArgument(input));
    }
}
