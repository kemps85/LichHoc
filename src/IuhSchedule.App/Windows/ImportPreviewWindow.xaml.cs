using System.Globalization;
using System.Windows;
using IuhSchedule.Core.Changes;
using IuhSchedule.Core.Persistence;

namespace IuhSchedule.App.Windows;

public partial class ImportPreviewWindow : Window
{
    public ImportPreviewWindow(ImportPreview preview)
    {
        InitializeComponent();
        SummaryText.Text = $"{preview.Import.Events.Count} buổi · +{preview.AddedCount} mới · {preview.ModifiedCount} thay đổi · {preview.RemovedCount} bị bỏ · {preview.ConflictCount} cần chọn";
        ChangesGrid.ItemsSource = preview.Changes
            .Where(change => change.Kind != ScheduleChangeKind.Unchanged)
            .Select(change =>
            {
                var item = change.Incoming ?? change.Current;
                return new ChangeRow(
                    GetKindName(change.Kind),
                    item?.CourseName ?? "—",
                    item is null ? "—" : item.Start.ToString("ddd dd/MM · HH:mm", CultureInfo.GetCultureInfo("vi-VN")),
                    change.ChangedFields.Count == 0 ? item?.Room ?? string.Empty : string.Join(", ", change.ChangedFields));
            })
            .ToArray();
        var warnings = preview.Import.Issues.Where(issue => issue.Severity != IuhSchedule.Core.Importing.ImportIssueSeverity.Information).ToArray();
        if (preview.IsSameDocument)
        {
            WarningBox.Visibility = Visibility.Visible;
            WarningText.Text = "Đây là đúng file PDF đang dùng; không có phiên bản mới để áp dụng.";
            ApplyButton.IsEnabled = false;
        }
        else if (warnings.Length > 0)
        {
            WarningBox.Visibility = Visibility.Visible;
            WarningText.Text = string.Join(Environment.NewLine, warnings.Select(issue => $"• {issue.Message}"));
        }
    }

    private static string GetKindName(ScheduleChangeKind kind) => kind switch
    {
        ScheduleChangeKind.Added => "Mới",
        ScheduleChangeKind.Modified => "Thay đổi",
        ScheduleChangeKind.Removed => "Bị bỏ",
        ScheduleChangeKind.Conflict => "Cần chọn",
        _ => "Không đổi"
    };

    private void ApplyButton_OnClick(object sender, RoutedEventArgs e) => DialogResult = true;

    private sealed record ChangeRow(string Kind, string CourseName, string TimeText, string Details);
}
