using System.Globalization;
using System.Windows;
using IuhSchedule.Core.Changes;
using IuhSchedule.Core.Persistence;

namespace IuhSchedule.App.Windows;

public partial class ImportPreviewWindow : Window
{
    private readonly bool _requiresWarningAcknowledgement;

    public bool WarningsAcknowledged => !_requiresWarningAcknowledgement
                                        || AcknowledgeWarningsCheckBox.IsChecked.GetValueOrDefault();

    public ImportPreviewWindow(ImportPreview preview)
    {
        InitializeComponent();
        SummaryText.Text = $"{preview.Import.Events.Count} buổi · PDF: +{preview.AddedCount} mới · {preview.ModifiedCount} thay đổi · {preview.RemovedCount} bị bỏ · {preview.ConflictCount} cần chọn · Hiệu lực: {CountChanges(preview.EffectiveChanges)} thay đổi";
        ChangesGrid.ItemsSource = ToRows(preview.Changes);
        EffectiveChangesGrid.ItemsSource = ToRows(preview.EffectiveChanges);
        var warnings = preview.Import.Issues.Where(issue => issue.Severity != IuhSchedule.Core.Importing.ImportIssueSeverity.Information).ToArray();
        var warningMessages = warnings.Select(issue => $"• {issue.Message}").ToList();
        if (preview.ConflictCount > 0)
        {
            warningMessages.Add($"• Có {preview.ConflictCount} xung đột trùng môn/ngày/giờ; chưa thể áp dụng tự động.");
        }
        if (preview.Import.Events.Any(scheduleEvent => scheduleEvent.Confidence < 0.85d))
        {
            warningMessages.Add("• Một hoặc nhiều buổi có độ tin cậy thấp và cần được kiểm tra trước khi áp dụng.");
        }
        if (preview.IsSameDocument)
        {
            WarningBox.Visibility = Visibility.Visible;
            WarningText.Text = "Đây là đúng file PDF đang dùng; không có phiên bản mới để áp dụng.";
            ApplyButton.IsEnabled = false;
        }
        else if (preview.HasBlockingIssues)
        {
            WarningBox.Visibility = Visibility.Visible;
            WarningText.Text = warningMessages.Count > 0
                ? string.Join(Environment.NewLine, warningMessages)
                : "PDF này không có dữ liệu hợp lệ để áp dụng. Lịch hiện tại được giữ nguyên.";
            ApplyButton.IsEnabled = false;
        }
        else if (preview.RequiresWarningAcknowledgement)
        {
            _requiresWarningAcknowledgement = true;
            WarningBox.Visibility = Visibility.Visible;
            WarningText.Text = string.Join(Environment.NewLine, warningMessages);
            AcknowledgeWarningsCheckBox.Visibility = Visibility.Visible;
            ApplyButton.IsEnabled = false;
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

    private static ChangeRow[] ToRows(IReadOnlyList<ScheduleChange> changes) => changes
        .Where(change => change.Kind != ScheduleChangeKind.Unchanged)
        .Select(change =>
        {
            var item = change.Incoming ?? change.Current;
            return new ChangeRow(
                GetKindName(change.Kind),
                item?.CourseName ?? "—",
                GetEventTypeName(item?.Type),
                item is null ? "—" : item.Start.ToString("ddd dd/MM · HH:mm", CultureInfo.GetCultureInfo("vi-VN")),
                change.ChangedFields.Count == 0 ? item?.Room ?? string.Empty : string.Join(", ", change.ChangedFields));
        })
        .ToArray();

    private static int CountChanges(IReadOnlyList<ScheduleChange> changes) =>
        changes.Count(change => change.Kind != ScheduleChangeKind.Unchanged);

    private static string GetEventTypeName(IuhSchedule.Core.Models.ScheduleEventType? type) => type switch
    {
        IuhSchedule.Core.Models.ScheduleEventType.Exam => "Thi / kiểm tra",
        IuhSchedule.Core.Models.ScheduleEventType.Online => "Học online",
        IuhSchedule.Core.Models.ScheduleEventType.Practice => "Thực hành",
        IuhSchedule.Core.Models.ScheduleEventType.Regular => "Học thường",
        _ => "—"
    };

    private void ApplyButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_requiresWarningAcknowledgement && !AcknowledgeWarningsCheckBox.IsChecked.GetValueOrDefault())
        {
            return;
        }

        DialogResult = true;
    }

    private void AcknowledgeWarningsCheckBox_OnChanged(object sender, RoutedEventArgs e)
    {
        ApplyButton.IsEnabled = AcknowledgeWarningsCheckBox.IsChecked.GetValueOrDefault();
    }

    private sealed record ChangeRow(string Kind, string CourseName, string EventType, string TimeText, string Details);
}
