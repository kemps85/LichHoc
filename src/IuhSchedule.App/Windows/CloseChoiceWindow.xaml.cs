using System.Windows;

namespace IuhSchedule.App.Windows;

public enum CloseChoice
{
    Cancel,
    MinimizeToTray,
    Exit
}

public partial class CloseChoiceWindow : Window
{
    public CloseChoice Choice { get; private set; } = CloseChoice.Cancel;

    public CloseChoiceWindow()
    {
        InitializeComponent();
    }

    private void MinimizeButton_OnClick(object sender, RoutedEventArgs e)
    {
        Choice = CloseChoice.MinimizeToTray;
        DialogResult = true;
    }

    private void ExitButton_OnClick(object sender, RoutedEventArgs e)
    {
        Choice = CloseChoice.Exit;
        DialogResult = true;
    }
}
