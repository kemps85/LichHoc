using System.Security.Cryptography;
using System.Text;
using IuhSchedule.Infrastructure.Persistence;

namespace IuhSchedule.Infrastructure.Reminders;

/// <summary>
/// Gives each IUH Schedule data root a deterministic Task Scheduler namespace.
/// This prevents a portable copy from deleting tasks owned by another copy or
/// by an unrelated application that happens to use the old shared folder.
/// </summary>
public static class ReminderTaskNamespace
{
    public const string RootFolder = "\\IUH Schedule\\";
    public const string DefaultTaskFolder = "\\IUH Schedule\\Default\\";

    public static string ForDataRoot(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var fullPath = AppStoragePaths.NormalizeDataDirectory(dataRoot);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath)))[..12];
        return $"{RootFolder}Profile-{hash}\\";
    }

    public static string NormalizeFolder(string taskFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskFolder);
        var normalized = taskFolder.Trim().Replace('/', '\\');
        if (!normalized.StartsWith(RootFolder, StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("..", StringComparison.Ordinal)
            || normalized.Any(char.IsControl))
        {
            throw new ArgumentException("Task folder không hợp lệ.", nameof(taskFolder));
        }

        return normalized.EndsWith('\\') ? normalized : $"{normalized}\\";
    }
}
