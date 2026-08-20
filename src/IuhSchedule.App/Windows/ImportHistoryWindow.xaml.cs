using System.Windows;
using IuhSchedule.Core.Persistence;

namespace IuhSchedule.App.Windows;

public partial class ImportHistoryWindow : Window
{
    public ImportHistoryWindow(IReadOnlyList<ImportVersionSummary> versions)
    {
        InitializeComponent();
        HistoryGrid.ItemsSource = versions;
        UndoButton.IsEnabled = versions.Count > 1;
    }

    public bool UndoRequested { get; private set; }

    private void UndoButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Quay về phiên bản PDF trước?", "Hoàn tác nhập PDF", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        UndoRequested = true;
        DialogResult = true;
    }
}
