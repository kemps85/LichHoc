using System.Diagnostics;
using System.Text.Json;
using IuhSchedule.Infrastructure.Persistence;
using Xunit.Sdk;

namespace IuhSchedule.Tests;

public sealed class CliProcessContractTests
{
    [Fact]
    public async Task InvalidPageAndMissingInputUseStderrAndControlledExitCodes()
    {
        var cli = FindCliDll();
        var invalidPage = await RunCliAsync(cli, "words", "missing file.pdf", "0");
        var missingInput = await RunCliAsync(cli, "import", Path.Combine(Path.GetTempPath(), "missing iuh schedule.pdf"));

        Assert.Equal(2, invalidPage.ExitCode);
        Assert.Empty(invalidPage.Stdout);
        Assert.Contains("Số trang", invalidPage.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, missingInput.ExitCode);
        Assert.Empty(missingInput.Stdout);
        Assert.Contains("Không tìm thấy", missingInput.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidImportReturnsMachineReadableJsonOnStdout()
    {
        var pdf = @"C:\Users\ASUS\Downloads\download.pdf";
        if (!File.Exists(pdf))
        {
            throw SkipException.ForSkip($"Thiếu fixture local: {pdf}");
        }

        var result = await RunCliAsync(FindCliDll(), "import", pdf);
        using var json = JsonDocument.Parse(result.Stdout);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Stderr);
        Assert.Equal(127, json.RootElement.GetProperty("EventCount").GetInt32());
        Assert.Equal("iuh-credit-schedule-v1", json.RootElement.GetProperty("ParserId").GetString());
        Assert.False(json.RootElement.GetProperty("RequiresReview").GetBoolean());
    }

    [Fact]
    public async Task BackupAndRestoreCommandsRequireConfirmationAndRestoreTheSnapshot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"iuh-cli-recovery-{Guid.NewGuid():N}");
        var dataRoot = Path.Combine(root, "UserData");
        var backup = Path.Combine(root, "profile.iuhbackup");
        Directory.CreateDirectory(dataRoot);
        try
        {
            var store = new SqliteScheduleStore(Path.Combine(dataRoot, "iuh-schedule.db"));
            await store.InitializeAsync();
            await File.WriteAllTextAsync(Path.Combine(dataRoot, "note.txt"), "before");

            var created = await RunCliAsync(FindCliDll(), "backup", backup, "--data-root", dataRoot);
            Assert.Equal(0, created.ExitCode);
            Assert.Empty(created.Stderr);
            Assert.True(File.Exists(backup));

            await File.WriteAllTextAsync(Path.Combine(dataRoot, "note.txt"), "after");
            var withoutConfirmation = await RunCliAsync(FindCliDll(), "restore", backup, "--data-root", dataRoot);
            Assert.Equal(1, withoutConfirmation.ExitCode);
            Assert.Empty(withoutConfirmation.Stdout);
            Assert.Contains("--confirm", withoutConfirmation.Stderr, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("after", await File.ReadAllTextAsync(Path.Combine(dataRoot, "note.txt")));

            var restored = await RunCliAsync(FindCliDll(), "restore", backup, "--confirm", "--data-root", dataRoot);
            using var json = JsonDocument.Parse(restored.Stdout);
            Assert.Equal(0, restored.ExitCode);
            Assert.Empty(restored.Stderr);
            Assert.True(File.Exists(json.RootElement.GetProperty("SafetyBackupPath").GetString()));
            Assert.Equal("before", await File.ReadAllTextAsync(Path.Combine(dataRoot, "note.txt")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static string FindCliDll()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "tools", "IuhSchedule.Cli", "bin", "Release", "net10.0", "IuhSchedule.Cli.dll");
            if (File.Exists(candidate)) return candidate;
            current = current.Parent;
        }

        throw new FileNotFoundException("Không tìm thấy IuhSchedule.Cli.dll; hãy build solution trước khi chạy contract test.");
    }

    private static async Task<CliResult> RunCliAsync(string cliDll, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(cliDll);
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Không khởi động được dotnet cho CLI contract test.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new CliResult(process.ExitCode, await stdout, await stderr);
    }

    private sealed record CliResult(int ExitCode, string Stdout, string Stderr);
}
