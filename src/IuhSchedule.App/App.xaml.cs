using System.Windows;
using IuhSchedule.App.Windows;
using IuhSchedule.Infrastructure.Persistence;

namespace IuhSchedule.App;

public partial class App : Application
{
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

        if (e.Args.Length == 2
            && string.Equals(e.Args[0], "--remind", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(e.Args[1], out var eventId))
        {
            try
            {
                var store = new SqliteScheduleStore(AppStoragePaths.GetDefaultDatabasePath());
                await store.InitializeAsync();
                var scheduleEvent = (await store.GetEventsAsync()).FirstOrDefault(item => item.Id == eventId);
                new ReminderWindow(scheduleEvent, isTest: scheduleEvent is null).ShowDialog();
            }
            catch (Exception exception)
            {
                MessageBox.Show($"Không mở được nội dung nhắc lịch.\n\n{exception.Message}", "IUH Schedule", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            Shutdown();
            return;
        }

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        try
        {
            MainWindow = new MainWindow();
            MainWindow.Show();
        }
        catch (Exception exception)
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "iuh-schedule-startup-error.txt"), exception.ToString());
            MessageBox.Show(exception.ToString(), "IUH Schedule", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
