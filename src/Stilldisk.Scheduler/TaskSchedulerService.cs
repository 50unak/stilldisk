using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;

namespace Stilldisk.Scheduler;

/// <summary>
/// Manages Windows Task Scheduler entries for Stilldisk via an injectable <see cref="ITaskSchedulerRunner"/>.
/// </summary>
/// <remarks>
/// Status and error classification matches English <c>schtasks.exe</c> messages, standard HRESULT hex codes,
/// and dynamic OS-localized Win32 error messages returned by Windows.
/// </remarks>
public sealed class TaskSchedulerService
{
    private static readonly UnicodeEncoding Utf16LeWithBom = new(bigEndian: false, byteOrderMark: true);

    private readonly ITaskSchedulerRunner _runner;
    private readonly Func<string?> _userSidProvider;

    public TaskSchedulerService(
        ITaskSchedulerRunner? runner = null,
        Func<string?>? userSidProvider = null)
    {
        _runner = runner ?? new SchtasksRunner();
        _userSidProvider = userSidProvider ?? GetCurrentWindowsUserSid;
    }

    /// <summary>
    /// Validates the schedule configuration, writes Task Scheduler XML to a temporary file,
    /// registers the task via <c>schtasks.exe /Create</c>, and removes the temporary file.
    /// </summary>
    public void Install(BackupScheduleConfig config)
    {
        ScheduleValidator.Validate(config);

        BackupScheduleConfig effectiveConfig = config;
        if (config.LogonType == ScheduleLogonType.S4U && config.UserId is null)
        {
            string? currentUserSid = _userSidProvider();
            if (string.IsNullOrWhiteSpace(currentUserSid))
            {
                throw new InvalidOperationException(
                    "Unable to determine the current Windows user SID required for S4U scheduled tasks.");
            }

            effectiveConfig = config with { UserId = currentUserSid };
            ScheduleValidator.Validate(effectiveConfig);
        }

        string xml = TaskXmlBuilder.BuildXml(effectiveConfig);
        string tempXmlPath = Path.Combine(
            Path.GetTempPath(),
            $"stilldisk-task-{Guid.NewGuid():N}.xml");

        try
        {
            File.WriteAllText(tempXmlPath, xml, Utf16LeWithBom);

            TaskSchedulerCommandResult result = _runner.Run(
                ["/Create", "/TN", config.TaskName, "/XML", tempXmlPath, "/F"]);

            if (result.ExitCode != 0)
            {
                string rawOutput = FormatCommandOutput(result);
                if (IsAccessDenied(result))
                {
                    throw new UnauthorizedAccessException(
                        $"Access denied while installing scheduled task '{config.TaskName}': {rawOutput}");
                }

                throw new InvalidOperationException(
                    $"Failed to install scheduled task '{config.TaskName}' (exit code {result.ExitCode}): {rawOutput}");
            }
        }
        finally
        {
            TryDeleteFile(tempXmlPath);
        }
    }

    /// <summary>
    /// Queries Windows Task Scheduler for the given task name without throwing when the task is missing.
    /// </summary>
    public ScheduleStatus GetStatus(string taskName)
    {
        ScheduleValidator.ValidateTaskName(taskName);

        TaskSchedulerCommandResult result = _runner.Run(
            ["/Query", "/TN", taskName, "/FO", "CSV", "/NH"]);

        string rawOutput = FormatCommandOutput(result);
        if (result.ExitCode != 0)
        {
            if (IsAccessDenied(result))
            {
                throw new UnauthorizedAccessException(
                    $"Access denied while querying scheduled task '{taskName}': {rawOutput}");
            }

            if (IsTaskNotFound(result))
            {
                return new ScheduleStatus(
                    Exists: false,
                    TaskName: taskName,
                    State: null,
                    RawOutput: rawOutput);
            }

            throw new InvalidOperationException(
                $"Failed to query scheduled task '{taskName}' (exit code {result.ExitCode}): {rawOutput}");
        }

        string? firstLine = result.StdOut
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();

        if (firstLine is null)
        {
            return new ScheduleStatus(
                Exists: false,
                TaskName: taskName,
                State: null,
                RawOutput: result.StdOut);
        }

        IReadOnlyList<string> fields = ParseCsvLine(firstLine);
        string? state = fields.Count >= 3 && !string.IsNullOrWhiteSpace(fields[2])
            ? fields[2]
            : null;

        return new ScheduleStatus(
            Exists: true,
            TaskName: taskName,
            State: state,
            RawOutput: result.StdOut.Trim());
    }

    /// <summary>
    /// Removes a scheduled task via <c>schtasks.exe /Delete</c>.
    /// </summary>
    public void Remove(string taskName)
    {
        ScheduleValidator.ValidateTaskName(taskName);

        TaskSchedulerCommandResult result = _runner.Run(
            ["/Delete", "/TN", taskName, "/F"]);

        if (result.ExitCode != 0)
        {
            string rawOutput = FormatCommandOutput(result);
            if (IsAccessDenied(result))
            {
                throw new UnauthorizedAccessException(
                    $"Access denied while removing scheduled task '{taskName}': {rawOutput}");
            }

            throw new InvalidOperationException(
                $"Failed to remove scheduled task '{taskName}' (exit code {result.ExitCode}): {rawOutput}");
        }
    }

    private static string? GetCurrentWindowsUserSid()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value;
    }

    private static readonly string[] LocalizedNotFoundTokens = BuildLocalizedTokens(2, 3);
    private static readonly string[] LocalizedAccessDeniedTokens = BuildLocalizedTokens(5);

    internal static bool IsTaskNotFound(TaskSchedulerCommandResult result)
    {
        return IsTaskNotFound(result, LocalizedNotFoundTokens);
    }

    internal static bool IsTaskNotFound(TaskSchedulerCommandResult result, IReadOnlyList<string> extraLocalizedTokens)
    {
        string combined = $"{result.StdErr}\n{result.StdOut}";
        if (combined.Contains("cannot find", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("0x80070002", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("0x80070003", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ContainsAnyToken(combined, extraLocalizedTokens);
    }

    internal static bool IsAccessDenied(TaskSchedulerCommandResult result)
    {
        return IsAccessDenied(result, LocalizedAccessDeniedTokens);
    }

    internal static bool IsAccessDenied(TaskSchedulerCommandResult result, IReadOnlyList<string> extraLocalizedTokens)
    {
        string combined = $"{result.StdErr}\n{result.StdOut}";
        if (combined.Contains("access is denied", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("0x80070005", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ContainsAnyToken(combined, extraLocalizedTokens);
    }

    private static string[] BuildLocalizedTokens(params int[] win32ErrorCodes)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        List<string> tokens = [];
        foreach (int code in win32ErrorCodes)
        {
            string message = new Win32Exception(code).Message.Trim().TrimEnd('.');
            if (message.Length >= 6)
            {
                tokens.Add(message);
            }
        }

        return [.. tokens];
    }

    private static bool ContainsAnyToken(string haystack, IReadOnlyList<string> tokens)
    {
        foreach (string token in tokens)
        {
            if (token.Length >= 6 && haystack.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string FormatCommandOutput(TaskSchedulerCommandResult result)
    {
        string stdErr = result.StdErr.Trim();
        string stdOut = result.StdOut.Trim();

        if (stdErr.Length > 0 && stdOut.Length > 0)
        {
            return $"{stdErr} {stdOut}";
        }

        return stdErr.Length > 0 ? stdErr : stdOut;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort temp file cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort temp file cleanup.
        }
    }

    internal static IReadOnlyList<string> ParseCsvLine(string line)
    {
        List<string> fields = [];
        StringBuilder current = new();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch == '"')
            {
                inQuotes = true;
            }
            else if (ch == ',')
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        fields.Add(current.ToString());
        return fields;
    }
}

/// <summary>
/// Real <see cref="ITaskSchedulerRunner"/> implementation backed by <c>System32\schtasks.exe</c>.
/// </summary>
public sealed class SchtasksRunner : ITaskSchedulerRunner
{
    private readonly string _schtasksPath;

    public SchtasksRunner()
    {
        _schtasksPath = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
    }

    public TaskSchedulerCommandResult Run(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        ProcessStartInfo startInfo = new()
        {
            FileName = _schtasksPath,
            Arguments = TaskXmlBuilder.JoinArguments(arguments),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start '{_schtasksPath}'.");

        Task<string> stdOutTask = process.StandardOutput.ReadToEndAsync();
        string stdErr = process.StandardError.ReadToEnd();
        string stdOut = stdOutTask.GetAwaiter().GetResult();
        process.WaitForExit();

        return new TaskSchedulerCommandResult(process.ExitCode, stdOut, stdErr);
    }
}
