using System.Diagnostics;
using System.IO;
using System.Windows;
using IuhSchedule.Core.Changes;
using IuhSchedule.Core.Models;
using IuhSchedule.Infrastructure.Importing;
using IuhSchedule.Infrastructure.Persistence;
using Microsoft.Win32;

namespace IuhSchedule.App.Windows;

public partial class PerformanceTestWindow : Window
{
    private readonly SqliteScheduleStore _store;
    private readonly ScheduleImportService _importer;
    private readonly List<TestRow> _rows = [];

    public PerformanceTestWindow(SqliteScheduleStore store, ScheduleImportService importer)
    {
        InitializeComponent();
        _store = store;
        _importer = importer;
        Loaded += async (_, _) => await RunAllAsync();
    }

    private async void RunButton_OnClick(object sender, RoutedEventArgs e) => await RunAllAsync();

    private async Task RunAllAsync()
    {
        RunButton.IsEnabled = false;
        SummaryText.Text = "Đang chạy test…";
        _rows.Clear();
        ResultsGrid.ItemsSource = null;
        try
        {
            var stopwatch = Stopwatch.StartNew();
            var events = await _store.GetEventsAsync();
            stopwatch.Stop();
            AddTiming("Đọc dữ liệu cục bộ", stopwatch.Elapsed, TimeSpan.FromMilliseconds(500), $"{events.Count} buổi");

            stopwatch.Restart();
            var current = Enumerable.Range(0, 1000).Select(index => CreateSyntheticEvent(index, room: "A1")).ToArray();
            var incoming = current.Select((item, index) => index % 10 == 0 ? item with { Room = "B2" } : item).ToArray();
            var changes = ScheduleDiffService.Compare(current, incoming);
            stopwatch.Stop();
            AddTiming("So sánh 1.000 buổi", stopwatch.Elapsed, TimeSpan.FromMilliseconds(500), $"{changes.Count(change => change.Kind == ScheduleChangeKind.Modified)} thay đổi");

            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            foreach (var file in new[] { "download.pdf", "LichHocVy.pdf" })
            {
                var path = Path.Combine(downloads, file);
                if (File.Exists(path)) await TestPdfAsync(path);
                else _rows.Add(new TestRow($"Parser {file}", "Không có file", "Bỏ qua", "Có thể chọn PDF khác bên dưới"));
            }

            var scheduler = File.Exists(Path.Combine(Environment.SystemDirectory, "schtasks.exe"));
            _rows.Add(new TestRow("Windows Task Scheduler", scheduler ? "Sẵn sàng" : "Không tìm thấy", scheduler ? "Tốt" : "Lỗi", "Dùng cho popup khi app đang tắt"));
            ResultsGrid.ItemsSource = _rows.ToArray();
            var failures = _rows.Count(row => row.Status == "Chậm" || row.Status == "Lỗi");
            SummaryText.Text = failures == 0
                ? $"Tất cả {_rows.Count} bài test đều đạt. Đây là phép đo trên máy hiện tại."
                : $"Có {failures} mục cần chú ý. Hãy xem cột Chi tiết.";
        }
        catch (Exception exception)
        {
            SummaryText.Text = $"Test bị dừng: {exception.Message}";
        }
        finally
        {
            RunButton.IsEnabled = true;
        }
    }

    private async void ChoosePdfButton_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "File PDF (*.pdf)|*.pdf" };
        if (dialog.ShowDialog(this) != true) return;
        await TestPdfAsync(dialog.FileName);
        ResultsGrid.ItemsSource = null;
        ResultsGrid.ItemsSource = _rows.ToArray();
    }

    private async Task TestPdfAsync(string path)
    {
        var memoryBefore = GC.GetTotalMemory(forceFullCollection: false);
        var stopwatch = Stopwatch.StartNew();
        var result = await _importer.ImportAsync(path);
        stopwatch.Stop();
        var memoryDelta = Math.Max(0L, GC.GetTotalMemory(forceFullCollection: false) - memoryBefore);
        var status = result.Events.Count == 0 ? "Lỗi" : stopwatch.Elapsed < TimeSpan.FromSeconds(2) ? "Tốt" : "Chậm";
        _rows.Add(new TestRow(
            $"Parser {Path.GetFileName(path)}",
            $"{stopwatch.Elapsed.TotalMilliseconds:F0} ms",
            status,
            $"{result.Events.Count} buổi · +{memoryDelta / 1024d / 1024d:F1} MB · {result.ParserId}"));
    }

    private void AddTiming(string name, TimeSpan elapsed, TimeSpan budget, string details) =>
        _rows.Add(new TestRow(name, $"{elapsed.TotalMilliseconds:F1} ms", elapsed <= budget ? "Tốt" : "Chậm", details));

    private static ScheduleEvent CreateSyntheticEvent(int index, string room)
    {
        var start = new DateTimeOffset(2026, 1, 1, 6, 30, 0, TimeSpan.FromHours(7)).AddDays(index);
        return new ScheduleEvent
        {
            CourseName = $"Môn {index}",
            CourseCode = $"C{index}",
            Start = start,
            End = start.AddMinutes(150),
            Room = room,
            SourceKind = ScheduleSourceKind.Pdf
        };
    }

    private sealed record TestRow(string Name, string Result, string Status, string Details);
}
