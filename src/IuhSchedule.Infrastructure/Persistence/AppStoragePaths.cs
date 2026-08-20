namespace IuhSchedule.Infrastructure.Persistence;

public static class AppStoragePaths
{
    public static string GetDefaultDataDirectory()
    {
        var executableDirectory = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(executableDirectory, "portable.flag")))
        {
            return Path.Combine(executableDirectory, "Data");
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "IUHSchedule");
    }

    public static string GetDefaultDatabasePath() => Path.Combine(GetDefaultDataDirectory(), "iuh-schedule.db");
}
