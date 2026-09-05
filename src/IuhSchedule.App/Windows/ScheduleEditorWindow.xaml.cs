using System.Windows;
using IuhSchedule.Core.Models;
using IuhSchedule.Core.Scheduling;

namespace IuhSchedule.App.Windows;

public partial class ScheduleEditorWindow : Window
{
    private readonly ScheduleEvent? _original;

    public ScheduleEditorWindow(ScheduleEvent? scheduleEvent = null, DateOnly? suggestedDate = null)
    {
        InitializeComponent();
        _original = scheduleEvent;
        TypeCombo.ItemsSource = new[]
        {
            new TypeOption("Học thường", ScheduleEventType.Regular),
            new TypeOption("Học online", ScheduleEventType.Online),
            new TypeOption("Thực hành / thí nghiệm", ScheduleEventType.Practice),
            new TypeOption("Thi / kiểm tra", ScheduleEventType.Exam)
        };
        TypeCombo.SelectedIndex = 0;
        var periods = Enumerable.Range(1, 16).Select(CreatePeriodOption).ToArray();
        FirstPeriodCombo.ItemsSource = periods;
        FirstPeriodCombo.DisplayMemberPath = nameof(PeriodOption.Name);
        LastPeriodCombo.ItemsSource = periods;
        LastPeriodCombo.DisplayMemberPath = nameof(PeriodOption.Name);
        FirstPeriodCombo.SelectedIndex = 0;
        LastPeriodCombo.SelectedIndex = 2;
        ReminderCombo.ItemsSource = new[]
        {
            new ReminderOption("5 phút", TimeSpan.FromMinutes(5)),
            new ReminderOption("10 phút", TimeSpan.FromMinutes(10)),
            new ReminderOption("15 phút", TimeSpan.FromMinutes(15)),
            new ReminderOption("30 phút", TimeSpan.FromMinutes(30)),
            new ReminderOption("1 giờ", TimeSpan.FromHours(1))
        };
        ReminderCombo.SelectedIndex = 2;
        DatePicker.SelectedDate = suggestedDate?.ToDateTime(TimeOnly.MinValue) ?? DateTime.Today;
        RepeatUntilPicker.SelectedDate = DateTime.Today.AddMonths(3);
        if (scheduleEvent is not null)
        {
            Populate(scheduleEvent);
        }
    }

    public IReadOnlyList<ScheduleEvent> GeneratedEvents { get; private set; } = [];

    public bool DeleteRequested { get; private set; }

    private static PeriodOption CreatePeriodOption(int period)
    {
        IuhTimeSlots.TryGetRange(period, period, out var start, out var end);
        return new PeriodOption($"Tiết {period}  ·  {start:HH:mm}–{end:HH:mm}", period);
    }

    private void Populate(ScheduleEvent scheduleEvent)
    {
        Title = "Chỉnh sửa lịch";
        HeadingText.Text = "Chỉnh sửa lịch";
        DeleteButton.Visibility = Visibility.Visible;
        RepeatWeeklyCheck.IsEnabled = false;
        CourseNameText.Text = scheduleEvent.CourseName;
        CourseCodeText.Text = scheduleEvent.CourseCode;
        ClassCodeText.Text = scheduleEvent.ClassCode;
        RoomText.Text = scheduleEvent.Room;
        LecturerText.Text = scheduleEvent.Lecturer;
        GroupText.Text = scheduleEvent.Group;
        NotesText.Text = scheduleEvent.Notes;
        DatePicker.SelectedDate = scheduleEvent.Start.LocalDateTime.Date;
        TypeCombo.SelectedItem = TypeCombo.Items.Cast<TypeOption>().First(item => item.Value == scheduleEvent.Type);
        ReminderCombo.SelectedItem = ReminderCombo.Items.Cast<ReminderOption>()
            .OrderBy(item => Math.Abs((item.Value - scheduleEvent.ReminderOffsets.FirstOrDefault(TimeSpan.FromMinutes(15))).TotalMinutes))
            .First();
        FirstPeriodCombo.SelectedItem = FirstPeriodCombo.Items.Cast<PeriodOption>()
            .FirstOrDefault(item => IsPeriodStart(item.Value, TimeOnly.FromDateTime(scheduleEvent.Start.LocalDateTime)));
        LastPeriodCombo.SelectedItem = LastPeriodCombo.Items.Cast<PeriodOption>()
            .FirstOrDefault(item => IsPeriodEnd(item.Value, TimeOnly.FromDateTime(scheduleEvent.End.LocalDateTime)));
    }

    private static bool IsPeriodStart(int period, TimeOnly time)
    {
        IuhTimeSlots.TryGetRange(period, period, out var start, out _);
        return start == time;
    }

    private static bool IsPeriodEnd(int period, TimeOnly time)
    {
        IuhTimeSlots.TryGetRange(period, period, out _, out var end);
        return end == time;
    }

    private void RepeatWeeklyCheck_OnChanged(object sender, RoutedEventArgs e)
    {
        if (RepeatUntilPanel is not null)
        {
            RepeatUntilPanel.Visibility = RepeatWeeklyCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void SaveButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(CourseNameText.Text)
            || DatePicker.SelectedDate is null
            || FirstPeriodCombo.SelectedItem is not PeriodOption first
            || LastPeriodCombo.SelectedItem is not PeriodOption last
            || TypeCombo.SelectedItem is not TypeOption type
            || ReminderCombo.SelectedItem is not ReminderOption reminder)
        {
            MessageBox.Show(this, "Hãy nhập tên môn, ngày, loại lịch và tiết học.", "Thiếu thông tin", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (last.Value < first.Value)
        {
            MessageBox.Show(this, "Tiết kết thúc phải bằng hoặc sau tiết bắt đầu.", "Thời gian chưa đúng", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var startDate = DateOnly.FromDateTime(DatePicker.SelectedDate.Value);
        var endDate = RepeatWeeklyCheck.IsChecked == true && RepeatUntilPicker.SelectedDate is not null
            ? DateOnly.FromDateTime(RepeatUntilPicker.SelectedDate.Value)
            : startDate;
        if (endDate < startDate || endDate.DayNumber - startDate.DayNumber > 730)
        {
            MessageBox.Show(this, "Khoảng lặp phải sau ngày bắt đầu và không quá 2 năm.", "Khoảng lặp chưa đúng", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var generated = new List<ScheduleEvent>();
        foreach (var date in WeeklyDateSeries.Expand(startDate, endDate))
        {
            var range = IuhTimeSlots.ToDateTimeRange(date, first.Value, last.Value);
            var isOriginal = _original is not null && date == startDate;
            var sourceKind = _original?.SourceKind == ScheduleSourceKind.Pdf
                ? ScheduleSourceKind.UserOverride
                : _original?.SourceKind ?? ScheduleSourceKind.Manual;
            generated.Add(new ScheduleEvent
            {
                Id = isOriginal ? _original!.Id : Guid.NewGuid(),
                CourseName = CourseNameText.Text.Trim(),
                CourseCode = CourseCodeText.Text.Trim(),
                ClassCode = ClassCodeText.Text.Trim(),
                Start = range.Start,
                End = range.End,
                Type = type.Value,
                Room = RoomText.Text.Trim(),
                Lecturer = LecturerText.Text.Trim(),
                Group = GroupText.Text.Trim(),
                Notes = NotesText.Text.Trim(),
                SourceKind = sourceKind,
                IsUserModified = _original is not null,
                SourceDocumentHash = _original?.SourceDocumentHash ?? string.Empty,
                SourceEntryKey = _original?.SourceEntryKey ?? string.Empty,
                SourcePage = _original?.SourcePage,
                Confidence = _original?.Confidence ?? 1d,
                OverridesMatchKey = _original?.SourceKind == ScheduleSourceKind.Pdf
                    ? _original.MatchKey
                    : _original?.OverridesMatchKey ?? string.Empty,
                OverridesReconciliationKey = _original?.SourceKind == ScheduleSourceKind.Pdf
                    ? _original.ReconciliationKey
                    : _original?.OverridesReconciliationKey ?? string.Empty,
                ReminderOffsets = [reminder.Value]
            });
        }

        GeneratedEvents = generated;
        DialogResult = true;
    }

    private void DeleteButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Xóa buổi lịch này?", "Xác nhận xóa", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        DeleteRequested = true;
        DialogResult = true;
    }

    private sealed record TypeOption(string Name, ScheduleEventType Value);
    private sealed record PeriodOption(string Name, int Value);
    private sealed record ReminderOption(string Name, TimeSpan Value);
}
