using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using IuhSchedule.Core.Models;

namespace IuhSchedule.Infrastructure.Reminders;

public static class WindowsReminderScheduler
{
    private const string TaskFolder = "\\IUH Schedule\\";

    public static async Task<ReminderScheduleReport> SynchronizeAsync(
        IEnumerable<ScheduleEvent> events,
        string executablePath,
        DateTimeOffset now,
        DateTimeOffset horizon,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (!OperatingSystem.IsWindows())
        {
            return new ReminderScheduleReport(0, 0, ["Task Scheduler chỉ có trên Windows."]);
        }

        var errors = new List<string>();
        var scheduled = 0;
        var skipped = 0;
        await RemoveManagedTasksAsync(cancellationToken).ConfigureAwait(false);
        foreach (var scheduleEvent in events.Where(item => !item.IsDeleted).OrderBy(item => item.Start))
        {
            foreach (var offset in scheduleEvent.ReminderOffsets.Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var trigger = scheduleEvent.Start - offset;
                if (trigger <= now.AddSeconds(20) || trigger > horizon)
                {
                    skipped++;
                    continue;
                }

                var taskName = $"{TaskFolder}{scheduleEvent.Id:N}-{(int)offset.TotalMinutes}";
                var result = await CreateTaskAsync(
                    taskName,
                    trigger.LocalDateTime,
                    executablePath,
                    $"--remind {scheduleEvent.Id:D}",
                    $"Nhắc lịch {scheduleEvent.CourseName}",
                    cancellationToken).ConfigureAwait(false);
                if (result is null) scheduled++;
                else errors.Add(result);
            }
        }

        return new ReminderScheduleReport(scheduled, skipped, errors);
    }

    public static async Task<string?> CreateTestTaskAsync(
        string executablePath,
        DateTimeOffset trigger,
        CancellationToken cancellationToken = default) =>
        await CreateTaskAsync(
            $"{TaskFolder}Test-{Guid.NewGuid():N}",
            trigger.LocalDateTime,
            executablePath,
            "--test-reminder",
            "Kiểm tra popup IUH Schedule",
            cancellationToken).ConfigureAwait(false);

    public static string BuildTaskXml(
        DateTime triggerLocal,
        string executablePath,
        string arguments,
        string description)
    {
        var command = SecurityElement.Escape(Path.GetFullPath(executablePath));
        var workingDirectory = SecurityElement.Escape(Path.GetDirectoryName(Path.GetFullPath(executablePath)) ?? string.Empty);
        var escapedArguments = SecurityElement.Escape(arguments);
        var escapedDescription = SecurityElement.Escape(description);
        var boundary = triggerLocal.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>{escapedDescription}</Description>
                <URI>{TaskFolder}</URI>
              </RegistrationInfo>
              <Triggers>
                <TimeTrigger>
                  <StartBoundary>{boundary}</StartBoundary>
                  <Enabled>true</Enabled>
                </TimeTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <WakeToRun>true</WakeToRun>
                <ExecutionTimeLimit>PT1H</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{command}</Command>
                  <Arguments>{escapedArguments}</Arguments>
                  <WorkingDirectory>{workingDirectory}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static async Task<string?> CreateTaskAsync(
        string taskName,
        DateTime triggerLocal,
        string executablePath,
        string arguments,
        string description,
        CancellationToken cancellationToken)
    {
        var temporaryXml = Path.Combine(Path.GetTempPath(), $"iuh-schedule-task-{Guid.NewGuid():N}.xml");
        try
        {
            var xml = BuildTaskXml(triggerLocal, executablePath, arguments, description);
            await File.WriteAllTextAsync(temporaryXml, xml, Encoding.Unicode, cancellationToken).ConfigureAwait(false);
            var startInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("/Create");
            startInfo.ArgumentList.Add("/TN");
            startInfo.ArgumentList.Add(taskName);
            startInfo.ArgumentList.Add("/XML");
            startInfo.ArgumentList.Add(temporaryXml);
            startInfo.ArgumentList.Add("/F");
            using var process = Process.Start(startInfo);
            if (process is null) return "Không khởi động được schtasks.exe.";
            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var output = await outputTask.ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            return process.ExitCode == 0
                ? null
                : $"{taskName}: {string.Join(' ', error, output).Trim()}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return $"{taskName}: {exception.Message}";
        }
        finally
        {
            if (File.Exists(temporaryXml)) File.Delete(temporaryXml);
        }
    }

    private static async Task RemoveManagedTasksAsync(CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add("Get-ScheduledTask -TaskPath '\\IUH Schedule\\' -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false");
        using var process = Process.Start(startInfo);
        if (process is null) return;
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
    }
}
