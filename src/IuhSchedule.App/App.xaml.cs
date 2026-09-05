using System.Windows;
using System.Threading;
using IuhSchedule.App.Windows;
using IuhSchedule.Infrastructure.Persistence;

namespace IuhSchedule.App;

public partial class App : Application, IDisposable
{
    private Mutex? _instanceMutex;

    public App()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "iuh-schedule-startup-error.txt"), args.Exception.ToString());
            MessageBox.Show(args.Exception.ToString(), "IUH Schedule", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
            Shutdown(1);
        };
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        if (e.Args.Length > 0 && string.Equals(e.Args[0], "--test-reminder", StringComparison.OrdinalIgnoreCase))
        {
            new ReminderWindow(null, isTest: true).ShowDialog();
            Shutdown();
            return;
        }

        var reminderIndex = Array.FindIndex(e.Args, arg => string.Equals(arg, "--remind", StringComparison.OrdinalIgnoreCase));
        if (reminderIndex >= 0
            && reminderIndex + 1 < e.Args.Length
            && Guid.TryParse(e.Args[reminderIndex + 1], out var eventId))
        {
            try
            {
                var reminderDataDirectory = AppStoragePaths.GetConfiguredDataDirectory(e.Args);
                var store = new SqliteScheduleStore(AppStoragePaths.GetDatabasePath(reminderDataDirectory));
                await store.InitializeAsync();
                var scheduleEvent = (await store.GetEventsAsync()).FirstOrDefault(item => item.Id == eventId);
                if (scheduleEvent is null)
                {
                    MessageBox.Show(
                        "Reminder này không còn khớp với một buổi lịch hiện tại. Hãy đồng bộ lại reminder sau khi cập nhật lịch.",
                        "IUH Schedule",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
                else
                {
                    new ReminderWindow(scheduleEvent, isTest: false).ShowDialog();
                }
            }
            catch (Exception exception)
            {
                MessageBox.Show($"Không mở được nội dung nhắc lịch.\n\n{exception.Message}", "IUH Schedule", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            Shutdown();
            return;
        }

        var dataDirectory = AppStoragePaths.GetConfiguredDataDirectory(e.Args);
        try
        {
            _instanceMutex = new Mutex(initiallyOwned: true, AppStoragePaths.GetInstanceMutexName(dataDirectory), out var createdNew);
            if (!createdNew)
            {
                MessageBox.Show("IUH Schedule đã đang chạy với cùng thư mục dữ liệu.", "IUH Schedule", MessageBoxButton.OK, MessageBoxImage.Information);
                _instanceMutex.Dispose();
                _instanceMutex = null;
                Shutdown();
                return;
            }

            await UserDataMigrationService.MigrateLegacyIfNeededAsync(
                dataDirectory,
                AppContext.BaseDirectory);
        }
        catch (Exception exception)
        {
            _instanceMutex?.Dispose();
            _instanceMutex = null;
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "iuh-schedule-instance-warning.txt"), exception.ToString());
            MessageBox.Show(
                $"Không khởi tạo an toàn được UserData nên app sẽ không mở.\n\n{exception.Message}",
                "IUH Schedule",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        try
        {
            MainWindow = new MainWindow(dataDirectory);
            MainWindow.Show();
        }
        catch (Exception exception)
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "iuh-schedule-startup-error.txt"), exception.ToString());
            MessageBox.Show(exception.ToString(), "IUH Schedule", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Dispose();
        base.OnExit(e);
    }

    public void Dispose()
    {
        _instanceMutex?.Dispose();
        _instanceMutex = null;
        GC.SuppressFinalize(this);
    }
}
