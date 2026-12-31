using System.Xml.Linq;
using Stilldisk.Scheduler;

namespace Stilldisk.Scheduler.Tests;

public sealed class TaskSchedulerServiceTests
{
    private static BackupScheduleConfig ValidConfig() => new()
    {
        TaskName = BackupScheduleConfig.DefaultTaskName,
        ExecutablePath = @"C:\Program Files\Stilldisk\stilldisk.exe",
        SourceDiskIdentifier = "3f2504e0-4f89-11d3-9a0c-0305e82c3301",
        DestinationDirectory = @"D:\Backups\Weekly",
        Frequency = ScheduleFrequency.Weekly,
        TimeOfDay = new TimeOnly(2, 0),
        DaysOfWeek = [DayOfWeek.Sunday],
    };

    [Fact]
    public void InstallWritesValidXmlInvokesSchtasksAndDeletesTempFile()
    {
        string? capturedTempPath = null;
        byte[]? capturedBytes = null;
        string? capturedXml = null;
        IReadOnlyList<string>? capturedArgs = null;

        FakeRunner runner = new(args =>
        {
            capturedArgs = args;
            int xmlIndex = args.ToList().IndexOf("/XML");
            Assert.True(xmlIndex >= 0 && xmlIndex + 1 < args.Count);
            capturedTempPath = args[xmlIndex + 1];
            Assert.True(File.Exists(capturedTempPath));
            capturedBytes = File.ReadAllBytes(capturedTempPath);
            capturedXml = File.ReadAllText(capturedTempPath);
            return new TaskSchedulerCommandResult(0, "SUCCESS: The scheduled task has been created.", string.Empty);
        });

        TaskSchedulerService service = new(runner);
        service.Install(ValidConfig());

        Assert.NotNull(capturedBytes);
        Assert.True(capturedBytes!.Length >= 2);
        Assert.Equal(0xFF, capturedBytes[0]);
        Assert.Equal(0xFE, capturedBytes[1]);

        Assert.NotNull(capturedArgs);
        Assert.Equal(6, capturedArgs!.Count);
        Assert.Equal("/Create", capturedArgs[0]);
        Assert.Equal("/TN", capturedArgs[1]);
        Assert.Equal(BackupScheduleConfig.DefaultTaskName, capturedArgs[2]);
        Assert.Equal("/XML", capturedArgs[3]);
        Assert.Equal(capturedTempPath, capturedArgs[4]);
        Assert.Equal("/F", capturedArgs[5]);

        Assert.NotNull(capturedXml);
        XDocument doc = XDocument.Parse(capturedXml!);
        Assert.Equal(TaskXmlBuilder.TaskNamespace + "Task", doc.Root!.Name);
        Assert.False(File.Exists(capturedTempPath));
    }

    [Fact]
    public void InstallDeletesTempFileEvenWhenRunnerThrows()
    {
        string? capturedTempPath = null;
        FakeRunner runner = new(args =>
        {
            capturedTempPath = args[4];
            Assert.True(File.Exists(capturedTempPath));
            throw new IOException("simulated failure");
        });

        TaskSchedulerService service = new(runner);
        Assert.Throws<IOException>(() => service.Install(ValidConfig()));

        Assert.NotNull(capturedTempPath);
        Assert.False(File.Exists(capturedTempPath));
    }

    [Fact]
    public void InstallDeletesTempFileAndThrowsOnNonZeroExitCode()
    {
        string? capturedTempPath = null;
        FakeRunner runner = new(args =>
        {
            capturedTempPath = args[4];
            return new TaskSchedulerCommandResult(1, string.Empty, "ERROR: Invalid XML.");
        });

        TaskSchedulerService service = new(runner);
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => service.Install(ValidConfig()));

        Assert.Contains("exit code 1", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Invalid XML", ex.Message, StringComparison.Ordinal);
        Assert.NotNull(capturedTempPath);
        Assert.False(File.Exists(capturedTempPath));
    }

    [Fact]
    public void InstallThrowsUnauthorizedAccessAndDeletesTempFileWhenAccessDenied()
    {
        string? capturedTempPath = null;
        FakeRunner runner = new(args =>
        {
            capturedTempPath = args[4];
            return new TaskSchedulerCommandResult(1, string.Empty, "ERROR: Access is denied.");
        });

        TaskSchedulerService service = new(runner);
        UnauthorizedAccessException ex = Assert.Throws<UnauthorizedAccessException>(() => service.Install(ValidConfig()));

        Assert.Contains("Access is denied", ex.Message, StringComparison.Ordinal);
        Assert.NotNull(capturedTempPath);
        Assert.False(File.Exists(capturedTempPath));
    }

    [Fact]
    public void InstallValidatesBeforeCallingRunner()
    {
        int calls = 0;
        FakeRunner runner = new(_ =>
        {
            calls++;
            return new TaskSchedulerCommandResult(0, string.Empty, string.Empty);
        });

        TaskSchedulerService service = new(runner);
        BackupScheduleConfig invalid = ValidConfig() with { TaskName = @"Bad Name" };

        Assert.Throws<ArgumentException>(() => service.Install(invalid));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void GetStatusReturnsExistsTrueAndParsedState()
    {
        const string csv = "\"\\Stilldisk\\WeeklyBackup\",\"12/30/2026 2:00:00 AM\",\"Ready\"\r\n";
        FakeRunner runner = new(args =>
        {
            Assert.Equal(["/Query", "/TN", BackupScheduleConfig.DefaultTaskName, "/FO", "CSV", "/NH"], args);
            return new TaskSchedulerCommandResult(0, csv, string.Empty);
        });

        TaskSchedulerService service = new(runner);
        ScheduleStatus status = service.GetStatus(BackupScheduleConfig.DefaultTaskName);

        Assert.True(status.Exists);
        Assert.Equal(BackupScheduleConfig.DefaultTaskName, status.TaskName);
        Assert.Equal("Ready", status.State);
        Assert.Equal(csv.Trim(), status.RawOutput);
    }

    [Theory]
    [InlineData("ERROR: The system cannot find the file specified.")]
    [InlineData("ERROR: The specified task name does not exist in the system.")]
    [InlineData("Task not found.")]
    public void GetStatusReturnsExistsFalseWhenTaskNotFound(string stdErr)
    {
        FakeRunner runner = new(_ => new TaskSchedulerCommandResult(1, string.Empty, stdErr));

        TaskSchedulerService service = new(runner);
        ScheduleStatus status = service.GetStatus(BackupScheduleConfig.DefaultTaskName);

        Assert.False(status.Exists);
        Assert.Equal(BackupScheduleConfig.DefaultTaskName, status.TaskName);
        Assert.Null(status.State);
        Assert.Equal(stdErr, status.RawOutput);
    }

    [Fact]
    public void GetStatusThrowsUnauthorizedAccessWhenAccessDenied()
    {
        FakeRunner runner = new(_ => new TaskSchedulerCommandResult(1, string.Empty, "ERROR: Access is denied."));

        TaskSchedulerService service = new(runner);
        Assert.Throws<UnauthorizedAccessException>(() => service.GetStatus(BackupScheduleConfig.DefaultTaskName));
    }

    [Fact]
    public void GetStatusThrowsInvalidOperationOnUnexpectedError()
    {
        FakeRunner runner = new(_ => new TaskSchedulerCommandResult(5, string.Empty, "ERROR: Unexpected failure."));

        TaskSchedulerService service = new(runner);
        Assert.Throws<InvalidOperationException>(() => service.GetStatus(BackupScheduleConfig.DefaultTaskName));
    }

    [Fact]
    public void ParseCsvLineHandlesQuotedCommasAndEscapedQuotes()
    {
        IReadOnlyList<string> fields = TaskSchedulerService.ParseCsvLine("\"Task \"\"A\"\", 1\",\"N/A\",\"Running\"");
        Assert.Equal(["Task \"A\", 1", "N/A", "Running"], fields);
    }

    [Fact]
    public void RemovePassesExactArgumentsAndHandlesFailure()
    {
        IReadOnlyList<string>? capturedArgs = null;
        FakeRunner okRunner = new(args =>
        {
            capturedArgs = args;
            return new TaskSchedulerCommandResult(0, "SUCCESS: The scheduled task was deleted.", string.Empty);
        });

        TaskSchedulerService okService = new(okRunner);
        okService.Remove(BackupScheduleConfig.DefaultTaskName);

        Assert.Equal(["/Delete", "/TN", BackupScheduleConfig.DefaultTaskName, "/F"], capturedArgs);

        FakeRunner failRunner = new(_ => new TaskSchedulerCommandResult(1, string.Empty, "ERROR: Failed."));
        TaskSchedulerService failService = new(failRunner);
        Assert.Throws<InvalidOperationException>(() => failService.Remove(BackupScheduleConfig.DefaultTaskName));
    }

    [Fact]
    public void RemoveThrowsUnauthorizedAccessWhenAccessDenied()
    {
        FakeRunner runner = new(_ => new TaskSchedulerCommandResult(1, string.Empty, "ERROR: Access is denied."));
        TaskSchedulerService service = new(runner);
        Assert.Throws<UnauthorizedAccessException>(() => service.Remove(BackupScheduleConfig.DefaultTaskName));
    }

    [Fact]
    public void InstallResolvesCurrentUserSidForS4UAndThrowsWhenUnavailable()
    {
        string? capturedXml = null;
        FakeRunner runner = new(args =>
        {
            capturedXml = File.ReadAllText(args[4]);
            return new TaskSchedulerCommandResult(0, "SUCCESS", string.Empty);
        });

        TaskSchedulerService service = new(runner, () => "S-1-5-21-123-456-789-1000");
        service.Install(ValidConfig() with { LogonType = ScheduleLogonType.S4U });

        XDocument doc = XDocument.Parse(capturedXml!);
        XNamespace ns = TaskXmlBuilder.TaskNamespace;
        Assert.Equal("S-1-5-21-123-456-789-1000", (string?)doc.Root!.Descendants(ns + "UserId").Single());
        Assert.Equal("S4U", (string?)doc.Root.Descendants(ns + "LogonType").Single());

        int calls = 0;
        FakeRunner neverCalled = new(_ =>
        {
            calls++;
            return new TaskSchedulerCommandResult(0, "SUCCESS", string.Empty);
        });

        TaskSchedulerService missingSidService = new(neverCalled, () => null);
        Assert.Throws<InvalidOperationException>(
            () => missingSidService.Install(ValidConfig() with { LogonType = ScheduleLogonType.S4U }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ErrorClassifiersMatchHresultHexAndLocalizedTokens()
    {
        Assert.True(TaskSchedulerService.IsTaskNotFound(
            new TaskSchedulerCommandResult(1, string.Empty, "ERROR (0x80070002): localized error"),
            []));
        Assert.True(TaskSchedulerService.IsTaskNotFound(
            new TaskSchedulerCommandResult(1, string.Empty, "ERROR (0x80070003): localized error"),
            []));
        Assert.True(TaskSchedulerService.IsTaskNotFound(
            new TaskSchedulerCommandResult(1, string.Empty, "FEHLER: Das System kann die angegebene Datei nicht finden."),
            ["Das System kann die angegebene Datei nicht finden"]));

        Assert.True(TaskSchedulerService.IsAccessDenied(
            new TaskSchedulerCommandResult(1, string.Empty, "ERROR (0x80070005): localized error"),
            []));
        Assert.True(TaskSchedulerService.IsAccessDenied(
            new TaskSchedulerCommandResult(1, string.Empty, "FEHLER: Zugriff verweigert."),
            ["Zugriff verweigert"]));
    }

    [Fact]
    public void GetStatusAndRemoveValidateTaskNameBeforeCallingRunner()
    {
        int calls = 0;
        FakeRunner runner = new(_ =>
        {
            calls++;
            return new TaskSchedulerCommandResult(0, string.Empty, string.Empty);
        });

        TaskSchedulerService service = new(runner);
        Assert.Throws<ArgumentException>(() => service.GetStatus(@"..\evil"));
        Assert.Throws<ArgumentException>(() => service.Remove(@"..\evil"));
        Assert.Equal(0, calls);
    }

    private sealed class FakeRunner(Func<IReadOnlyList<string>, TaskSchedulerCommandResult> handler) : ITaskSchedulerRunner
    {
        public TaskSchedulerCommandResult Run(IReadOnlyList<string> arguments) => handler(arguments);
    }
}
