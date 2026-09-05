using System.Globalization;
using System.Windows;
using IuhSchedule.Core.Models;
using IuhSchedule.Core.Persistence;
using IuhSchedule.Infrastructure.Persistence;
using IuhSchedule.Infrastructure.Reminders;

namespace IuhSchedule.App.Windows;

public partial class ReminderSettingsWindow : Window
{
    private readonly IReadOnlyList<ScheduleEvent> _events;
    private readonly IScheduleStore _store;
    private readonly string _dataRoot;
    private bool _loadingSettings;

    public ReminderSettingsWindow(IReadOnlyList<ScheduleEvent> events, IScheduleStore store, string? dataRoot = null)
    {
        InitializeComponent();
        _events = events;
        _store = store;
        _dataRoot = AppStoragePaths.NormalizeDataDirectory(dataRoot ?? AppStoragePaths.GetConfiguredDataDirectory());
        Loaded += async (_, _) => await LoadSettingsAsync();
        var now = DateTimeOffset.Now;
        UpcomingList.ItemsSource = events.Where(item => item.Start > now)
            .OrderBy(item => item.Start)
            .Take(30)
            .Select(item => $"{item.Start.ToString("ddd dd/MM · HH:mm", CultureInfo.GetCultureInfo("vi-VN"))}  ·  {item.CourseName}  ·  nhắc {string.Join(", ", item.ReminderOffsets.Select(offset => $"{offset.TotalMinutes:0} phút"))}")
            .ToArray();
    }

    private async Task LoadSettingsAsync()
    {
        _loadingSettings = true;
        try
        {
            var settings = await _store.GetReminderSettingsAsync();
            AutoSyncCheck.IsChecked = settings.AutoSyncOnChanges;
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Không đọc được cấu hình reminder: {exception.Message}";
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private async void AutoSyncCheck_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings)
        {
            return;
        }

        try
        {
            var current = await _store.GetReminderSettingsAsync();
            await _store.SaveReminderSettingsAsync(current with { AutoSyncOnChanges = AutoSyncCheck.IsChecked == true });
            StatusText.Text = AutoSyncCheck.IsChecked == true
                ? "Đã bật tự đồng bộ reminder sau khi lịch thay đổi."
                : "Đã tắt tự đồng bộ reminder; vẫn có thể đồng bộ thủ công.";
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Không lưu được cấu hình reminder: {exception.Message}";
        }
    }

    private async void SyncButton_OnClick(object sender, RoutedEventArgs e)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            StatusText.Text = "Không xác định được file chạy của app.";
            return;
        }

        SyncButton.IsEnabled = false;
        StatusText.Text = "Đang tạo tác vụ Windows…";
        try
        {
            var now = DateTimeOffset.Now;
            var settings = await _store.GetReminderSettingsAsync();
            var revision = await _store.GetScheduleRevisionAsync();
            var report = await WindowsReminderScheduler.SynchronizeAsync(
                _events,
                executable,
                now,
                now.AddDays(settings.HorizonDays),
                _dataRoot,
                scheduleRevision: revision);
            await _store.SaveReminderSettingsAsync(settings with { AutoSyncOnChanges = AutoSyncCheck.IsChecked == true });
            StatusText.Text = report.Success
                ? $"Đã tạo {report.ScheduledCount} nhắc lịch; bỏ qua {report.SkippedCount} lịch đã qua hoặc ngoài {settings.HorizonDays} ngày."
                : $"Tạo được {report.ScheduledCount} nhắc, có {report.Errors.Count} lỗi:\n{string.Join(Environment.NewLine, report.Errors.Take(3))}";
        }
        finally
        {
            SyncButton.IsEnabled = true;
        }
    }

    private void TestPopupButton_OnClick(object sender, RoutedEventArgs e) => new ReminderWindow(null, isTest: true) { Owner = this }.ShowDialog();

    private async void TestTaskButton_OnClick(object sender, RoutedEventArgs e)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable)) return;
        var trigger = DateTimeOffset.Now.AddMinutes(2);
        var error = await WindowsReminderScheduler.CreateTestTaskAsync(executable, trigger, _dataRoot);
        StatusText.Text = error is null
            ? $"Đã tạo Task thử lúc {trigger:HH:mm:ss}. Bạn có thể đóng app và chờ popup."
            : $"Không tạo được Task thử: {error}";
    }
}
