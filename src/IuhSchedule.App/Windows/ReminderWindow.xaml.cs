using System.Media;
using System.Windows;
using IuhSchedule.Core.Models;

namespace IuhSchedule.App.Windows;

public partial class ReminderWindow : Window
{
    public ReminderWindow(ScheduleEvent? scheduleEvent, bool isTest = false)
    {
        InitializeComponent();
        if (scheduleEvent is null)
        {
            CourseNameText.Text = isTest ? "Thông báo thử hoạt động" : "Lịch đã thay đổi";
            TimeText.Text = $"{DateTime.Now:HH:mm · dd/MM/yyyy}";
            RoomText.Text = "Popup và âm thanh đã được kích hoạt.";
            TypeText.Text = isTest ? "Đây là thông báo thử." : "Hãy mở IUH Schedule để kiểm tra lịch mới.";
        }
        else
        {
            CourseNameText.Text = scheduleEvent.CourseName;
            TimeText.Text = $"{scheduleEvent.Start:HH:mm}–{scheduleEvent.End:HH:mm} · {scheduleEvent.Start:dddd, dd/MM/yyyy}";
            RoomText.Text = string.IsNullOrWhiteSpace(scheduleEvent.Room) ? "Chưa có phòng học" : scheduleEvent.Room;
            TypeText.Text = scheduleEvent.Type switch
            {
                ScheduleEventType.Online => "Học online",
                ScheduleEventType.Practice => "Thực hành / thí nghiệm",
                ScheduleEventType.Exam => "Thi / kiểm tra",
                _ => "Học thường"
            };
        }

        Loaded += (_, _) => SystemSounds.Exclamation.Play();
    }

    private void CloseButton_OnClick(object sender, RoutedEventArgs e) => Close();
}
