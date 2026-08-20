using System.Globalization;
using System.Windows;
using IuhSchedule.Core.Models;
using IuhSchedule.Infrastructure.Reminders;

namespace IuhSchedule.App.Windows;

public partial class ReminderSettingsWindow : Window
{
    private readonly IReadOnlyList<ScheduleEvent> _events;

    public ReminderSettingsWindow(IReadOnlyList<ScheduleEvent> events)
    {
        InitializeComponent();
        _events = events;
        var now = DateTimeOffset.Now;
        UpcomingList.ItemsSource = events.Where(item => item.Start > now)
            .OrderBy(item => item.Start)
            .Take(30)
            .Select(item => $"{item.Start.ToString("ddd dd/MM · HH:mm", CultureInfo.GetCultureInfo("vi-VN"))}  ·  {item.CourseName}  ·  nhắc {string.Join(", ", item.ReminderOffsets.Select(offset => $"{offset.TotalMinutes:0} phút"))}")
            .ToArray();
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
            var report = await WindowsReminderScheduler.SynchronizeAsync(_events, executable, now, now.AddDays(120));
            StatusText.Text = report.Success
                ? $"Đã tạo {report.ScheduledCount} nhắc lịch; bỏ qua {report.SkippedCount} lịch đã qua hoặc ngoài 120 ngày."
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
        var error = await WindowsReminderScheduler.CreateTestTaskAsync(executable, trigger);
        StatusText.Text = error is null
            ? $"Đã tạo Task thử lúc {trigger:HH:mm:ss}. Bạn có thể đóng app và chờ popup."
            : $"Không tạo được Task thử: {error}";
    }
}
