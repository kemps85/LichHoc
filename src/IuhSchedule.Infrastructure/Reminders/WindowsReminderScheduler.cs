using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using IuhSchedule.Core.Models;
using IuhSchedule.Infrastructure.Persistence;

namespace IuhSchedule.Infrastructure.Reminders;

public static class WindowsReminderScheduler
{
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SynchronizationGates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions StateJsonOptions = new() { WriteIndented = true };

    public sealed record ReminderSyncState(
        int Version,
        bool Pending,
        DateTimeOffset UpdatedAt,
        IReadOnlyList<string> DesiredTaskNames,
        long? DesiredRevision,
        long? AppliedRevision,
        IReadOnlyList<string> Errors);

    public static async Task<ReminderScheduleReport> SynchronizeAsync(
        IEnumerable<ScheduleEvent> events,
        string executablePath,
        DateTimeOffset now,
        DateTimeOffset horizon,
        string? dataRoot = null,
        long? scheduleRevision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (!OperatingSystem.IsWindows())
        {
            return new ReminderScheduleReport(0, 0, ["Task Scheduler chỉ có trên Windows."]);
        }

        var snapshot = events.ToArray();
        var effectiveDataRoot = AppStoragePaths.NormalizeDataDirectory(
            dataRoot ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(executablePath)) ?? AppContext.BaseDirectory, "Data"));
        var gate = SynchronizationGates.GetOrAdd(effectiveDataRoot, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                return await SynchronizeCoreAsync(snapshot, executablePath, now, horizon, effectiveDataRoot, scheduleRevision, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await WriteSyncStateAsync(
                    effectiveDataRoot,
                    pending: true,
                    [],
                    ["Đồng bộ reminder bị hủy; lần chạy sau sẽ thử lại."],
                    scheduleRevision,
                    appliedRevision: null,
                    cancellationToken: CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<ReminderScheduleReport> SynchronizeCoreAsync(
        IEnumerable<ScheduleEvent> events,
        string executablePath,
        DateTimeOffset now,
        DateTimeOffset horizon,
        string dataRoot,
        long? scheduleRevision,
        CancellationToken cancellationToken)
    {
        var taskFolder = ReminderTaskNamespace.ForDataRoot(dataRoot);
        var errors = new List<string>();
        ReminderPlan plan;
        try
        {
            plan = ReminderPlanner.Build(events, now, horizon, taskFolder);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            var stateError = await WriteSyncStateAsync(dataRoot, pending: true, [], [exception.Message], scheduleRevision, appliedRevision: null, cancellationToken).ConfigureAwait(false);
            return new ReminderScheduleReport(0, 0, stateError is null ? [exception.Message] : [exception.Message, stateError]);
        }

        errors.AddRange(plan.Errors ?? []);
        if (errors.Count > 0)
        {
            var stateError = await WriteSyncStateAsync(dataRoot, pending: true, plan.Tasks.Select(item => item.TaskName).ToArray(), errors, scheduleRevision, appliedRevision: null, cancellationToken).ConfigureAwait(false);
            if (stateError is not null) errors.Add(stateError);
            return new ReminderScheduleReport(0, plan.SkippedCount, errors);
        }

        // Create/update the desired set before removing stale tasks. A failed
        // create or cancellation therefore leaves the last known good tasks in
        // place instead of turning a transient error into an empty schedule.
        var scheduled = 0;
        foreach (var task in plan.Tasks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await CreateTaskAsync(
                task.TaskName,
                task.Trigger.LocalDateTime,
                executablePath,
                BuildReminderArguments(task.EventId, dataRoot),
                $"Nhắc lịch {task.CourseName}",
                cancellationToken).ConfigureAwait(false);
            if (result is null) scheduled++;
            else errors.Add(result);
        }

        if (errors.Count > 0)
        {
            var stateError = await WriteSyncStateAsync(dataRoot, pending: true, plan.Tasks.Select(item => item.TaskName).ToArray(), errors, scheduleRevision, appliedRevision: null, cancellationToken).ConfigureAwait(false);
            if (stateError is not null) errors.Add(stateError);
            return new ReminderScheduleReport(scheduled, plan.SkippedCount, errors);
        }

        var removalError = await RemoveManagedTasksAsync(
            taskFolder,
            plan.Tasks.Select(item => item.TaskName).ToHashSet(StringComparer.OrdinalIgnoreCase),
            cancellationToken).ConfigureAwait(false);
        if (removalError is not null)
        {
            var stateError = await WriteSyncStateAsync(dataRoot, pending: true, plan.Tasks.Select(item => item.TaskName).ToArray(), [removalError], scheduleRevision, appliedRevision: null, cancellationToken).ConfigureAwait(false);
            return new ReminderScheduleReport(
                scheduled,
                plan.SkippedCount,
                stateError is null ? [removalError] : [removalError, stateError]);
        }

        var finalStateError = await WriteSyncStateAsync(dataRoot, pending: false, plan.Tasks.Select(item => item.TaskName).ToArray(), [], scheduleRevision, appliedRevision: scheduleRevision, cancellationToken).ConfigureAwait(false);
        return finalStateError is null
            ? new ReminderScheduleReport(scheduled, plan.SkippedCount, [])
            : new ReminderScheduleReport(scheduled, plan.SkippedCount, [finalStateError]);
    }

    public static async Task<string?> CreateTestTaskAsync(
        string executablePath,
        DateTimeOffset trigger,
        string? dataRoot = null,
        CancellationToken cancellationToken = default) =>
        await CreateTaskAsync(
            $"{ReminderTaskNamespace.ForDataRoot(dataRoot ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(executablePath)) ?? AppContext.BaseDirectory, "Data"))}Test-{Guid.NewGuid():N}",
            trigger.LocalDateTime,
            executablePath,
            "--test-reminder",
            "Kiểm tra popup IUH Schedule",
            cancellationToken).ConfigureAwait(false);

    public static string BuildReminderArguments(Guid eventId, string dataRoot)
    {
        var normalizedRoot = AppStoragePaths.NormalizeDataDirectory(dataRoot);
        return $"--remind {eventId:D} --data-root {QuoteWindowsArgument(normalizedRoot)}";
    }

    public static ReminderSyncState? ReadSyncState(string dataRoot)
    {
        var root = AppStoragePaths.NormalizeDataDirectory(dataRoot);
        var path = Path.Combine(root, "reminder-sync-state.json");
        if (!File.Exists(path)) return null;
        try
        {
            var state = JsonSerializer.Deserialize<ReminderSyncState>(File.ReadAllText(path), StateJsonOptions);
            return state is null || state.Version != 1
                ? new ReminderSyncState(1, true, DateTimeOffset.UtcNow, [], null, null, ["Trạng thái reminder không tương thích; cần đồng bộ lại."])
                : state with { DesiredTaskNames = state.DesiredTaskNames ?? [], Errors = state.Errors ?? [] };
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return new ReminderSyncState(1, true, DateTimeOffset.UtcNow, [], null, null, ["Trạng thái reminder bị hỏng; cần đồng bộ lại."]);
        }
    }

    public static string BuildTaskXml(
        DateTime triggerLocal,
        string executablePath,
        string arguments,
        string description) => BuildTaskXml(
            triggerLocal,
            executablePath,
            arguments,
            description,
            ReminderTaskNamespace.DefaultTaskFolder);

    public static string BuildTaskXml(
        DateTime triggerLocal,
        string executablePath,
        string arguments,
        string description,
        string taskFolder)
    {
        taskFolder = ReminderTaskNamespace.NormalizeFolder(taskFolder);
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
                <URI>{SecurityElement.Escape(taskFolder)}</URI>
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
            var folder = taskName[..(taskName.LastIndexOf('\\') + 1)];
            var xml = BuildTaskXml(triggerLocal, executablePath, arguments, description, folder);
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
            var result = await RunProcessAsync(startInfo, cancellationToken).ConfigureAwait(false);
            return result.ExitCode == 0
                ? null
                : $"{taskName}: {string.Join(' ', result.Error, result.Output).Trim()}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            return $"{taskName}: {exception.Message}";
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryXml)) File.Delete(temporaryXml);
            }
            catch (IOException)
            {
                // The temp file is isolated and does not affect the task state.
            }
        }
    }

    private static async Task<string?> RemoveManagedTasksAsync(
        string taskFolder,
        HashSet<string> desiredTaskNames,
        CancellationToken cancellationToken)
    {
        taskFolder = ReminderTaskNamespace.NormalizeFolder(taskFolder);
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
        var escapedTaskFolder = taskFolder.Replace("'", "''", StringComparison.Ordinal);
        startInfo.ArgumentList.Add($"$ErrorActionPreference='Stop'; $items=@(Get-ScheduledTask -TaskPath '{escapedTaskFolder}' -ErrorAction Stop); $names=@($items | ForEach-Object {{ $_.TaskName }}); if ($names.Count -eq 0) {{ '[]' }} else {{ ConvertTo-Json -InputObject $names -Compress }}");
        try
        {
            var result = await RunProcessAsync(startInfo, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                if (result.Error.Contains("cannot find", StringComparison.OrdinalIgnoreCase)
                    || result.Error.Contains("not find", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                return $"Không đọc được reminder cũ: {string.Join(' ', result.Error, result.Output).Trim()}";
            }

            foreach (var name in ParseTaskNames(result.Output))
            {
                var fullName = $"{taskFolder}{name}";
                if (desiredTaskNames.Contains(fullName)) continue;
                var deleteResult = await DeleteTaskAsync(fullName, cancellationToken).ConfigureAwait(false);
                if (deleteResult is not null) return deleteResult;
            }

            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or TimeoutException)
        {
            return $"Không xóa được reminder cũ: {exception.Message}";
        }
    }

    private static string[] ParseTaskNames(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return [];
        try
        {
            using var document = JsonDocument.Parse(output.Trim());
            return document.RootElement switch
            {
                { ValueKind: JsonValueKind.Array } root => root.EnumerateArray()
                    .Select(item => item.GetString() ?? string.Empty)
                    .Where(item => item.Length > 0 && !item.Contains('\\') && !item.Any(char.IsControl))
                    .ToArray(),
                { ValueKind: JsonValueKind.String } root when root.GetString() is { } value && value.Length > 0 && !value.Contains('\\') => [value],
                _ => []
            };
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("PowerShell trả về danh sách reminder không hợp lệ.", exception);
        }
    }

    private static async Task<string?> DeleteTaskAsync(string taskName, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/Delete");
        startInfo.ArgumentList.Add("/TN");
        startInfo.ArgumentList.Add(taskName);
        startInfo.ArgumentList.Add("/F");
        try
        {
            var result = await RunProcessAsync(startInfo, cancellationToken).ConfigureAwait(false);
            return result.ExitCode == 0 ? null : $"Không xóa được reminder {taskName}: {string.Join(' ', result.Error, result.Output).Trim()}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            return $"Không xóa được reminder {taskName}: {exception.Message}";
        }
    }

    private static async Task<string?> WriteSyncStateAsync(
        string dataRoot,
        bool pending,
        IReadOnlyList<string> taskNames,
        IReadOnlyList<string> errors,
        long? desiredRevision,
        long? appliedRevision,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(dataRoot, "reminder-sync-state.json");
        var temporary = path + $".{Guid.NewGuid():N}.staged";
        try
        {
            Directory.CreateDirectory(dataRoot);
            var state = new ReminderSyncState(
                1,
                pending,
                DateTimeOffset.UtcNow,
                taskNames,
                desiredRevision,
                appliedRevision,
                errors);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, state, StateJsonOptions, cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporary, path, overwrite: true);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (IOException)
            {
            }

            return $"Không ghi được trạng thái reminder bền vững: {exception.Message}";
        }
    }

    private static string QuoteWindowsArgument(string value) =>
        $"\"{value.Replace("\\\"", "\\\\\"", StringComparison.Ordinal)}\"";

    private static async Task<ProcessResult> RunProcessAsync(
        ProcessStartInfo startInfo,
        CancellationToken cancellationToken)
    {
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Không khởi động được process {startInfo.FileName}.");
        var outputTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errorTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProcessTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            _ = await outputTask.ConfigureAwait(false);
            _ = await errorTask.ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested) throw;
            throw new TimeoutException($"Process {startInfo.FileName} vượt thời gian {ProcessTimeout.TotalSeconds:0} giây.");
        }

        return new ProcessResult(
            process.ExitCode,
            await outputTask.ConfigureAwait(false),
            await errorTask.ConfigureAwait(false));
    }

    private sealed record ProcessResult(int ExitCode, string Output, string Error);
}
