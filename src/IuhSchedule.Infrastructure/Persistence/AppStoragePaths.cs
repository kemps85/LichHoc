using System.Security.Cryptography;
using System.Text;

namespace IuhSchedule.Infrastructure.Persistence;

/// <summary>
/// Resolves the stable per-Windows-account UserData root. The root is
/// intentionally independent from the executable location so both installed
/// and extracted builds share data safely.
/// </summary>
public static class AppStoragePaths
{
    public const string DataRootEnvironmentVariable = "IUH_SCHEDULE_DATA_ROOT";

    public static string GetInstanceMutexName(string dataDirectory)
    {
        var normalized = NormalizeDataDirectory(dataDirectory);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16];
        // Global keeps the one-instance invariant across terminal/RDP sessions
        // for the same Windows account and canonical data root.
        return $"Global\\IUHSchedule-{hash}";
    }

    public static string GetDefaultDataDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IUHSchedule");

    public static string GetConfiguredDataDirectory(IEnumerable<string>? args = null)
    {
        var values = args?.ToArray() ?? [];
        for (var index = 0; index < values.Length - 1; index++)
        {
            if (string.Equals(values[index], "--data-root", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(values[index + 1]))
                {
                    throw new ArgumentException("--data-root cần một thư mục không rỗng.", nameof(args));
                }

                return NormalizeDataDirectory(values[index + 1]);
            }
        }

        if (values.Length > 0 && string.Equals(values[^1], "--data-root", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("--data-root cần một thư mục không rỗng.", nameof(args));
        }

        var configured = Environment.GetEnvironmentVariable(DataRootEnvironmentVariable);
        return string.IsNullOrWhiteSpace(configured)
            ? NormalizeDataDirectory(GetDefaultDataDirectory())
            : NormalizeDataDirectory(configured);
    }

    public static string GetDefaultDatabasePath() => Path.Combine(GetDefaultDataDirectory(), "iuh-schedule.db");

    public static string GetDatabasePath(string dataDirectory) =>
        Path.Combine(NormalizeDataDirectory(dataDirectory), "iuh-schedule.db");

    public static string NormalizeDataDirectory(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            throw new ArgumentException("Data root không hợp lệ.", nameof(dataDirectory));
        }

        RejectReparsePointPath(fullPath);

        // Windows paths are case-insensitive. Hashing one canonical spelling
        // prevents two sessions using the same root with different casing or
        // trailing separators from bypassing the mutex.
        return OperatingSystem.IsWindows() ? fullPath.ToUpperInvariant() : fullPath;
    }

    public static string GetDataRootIdentity(string dataDirectory) => NormalizeDataDirectory(dataDirectory);

    public static IReadOnlyList<string> GetKnownLegacyDataDirectories(string? executableDirectory = null)
    {
        var executable = Path.GetFullPath(executableDirectory ?? AppContext.BaseDirectory);
        var candidates = new[]
        {
            Path.Combine(executable, "Data"),
            Path.Combine(executable, "data")
        };

        return candidates
            .Select(NormalizeDataDirectory)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static bool LooksLikeInitializedDataRoot(string dataDirectory) =>
        File.Exists(GetDatabasePath(dataDirectory));

    private static void RejectReparsePointPath(string path)
    {
        var current = path;
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                var attributes = File.GetAttributes(current);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new IOException($"Data root hoặc thư mục cha là junction/symlink; từ chối dùng alias vật lý: {current}");
                }
            }

            var parent = Directory.GetParent(current)?.FullName;
            if (string.IsNullOrWhiteSpace(parent)
                || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = parent;
        }
    }
}
