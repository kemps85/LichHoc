using System.Globalization;
using System.IO;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Effects;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using IuhSchedule.App.Windows;
using IuhSchedule.Core.Models;
using IuhSchedule.Core.Persistence;
using IuhSchedule.Core.Scheduling;
using IuhSchedule.Core.Themes;
using IuhSchedule.Infrastructure.Importing;
using IuhSchedule.Infrastructure.Pdf;
using IuhSchedule.Infrastructure.Persistence;
using IuhSchedule.Infrastructure.Reminders;
using IuhSchedule.Infrastructure.Themes;
using Microsoft.Win32;
using DrawingIcon = System.Drawing.Icon;
using Forms = System.Windows.Forms;

namespace IuhSchedule.App;

public partial class MainWindow : Window, IDisposable
{
    private const double TimeColumnWidth = 78d;
    private const double MinimumCalendarWidth = TimeColumnWidth + (7d * 72d);
    private const double InspectorPreferredWidth = 374d;
    private const double InspectorMinimumWidth = 300d;
    private const double MinimumScheduleWorkspaceWidth = 640d;
    private const double ExpandedSidebarWidth = 226d;
    private const double IconSidebarWidth = 70d;
    private const double InspectorTransitionOffset = 20d;
    private const double CanvasTopPadding = 10d;
    private const double CalendarBaseHeight = 940d;
    private const double CalendarZoomMinimum = 0.75d;
    private const double CalendarZoomMaximum = 1.75d;
    private const double CalendarZoomStep = 0.1d;
    private const int DayStartMinutes = 390;
    private const int DayEndMinutes = 1290;
    private readonly string _dataRoot;
    private readonly UserDataResourceStore _resources;
    private readonly SqliteScheduleStore _store;
    private readonly ScheduleImportService _importer;
    private IReadOnlyList<ScheduleEvent> _events = [];
    private UiThemeDefinition _theme = UiThemeDefinition.Default;
    private DateOnly _weekStart = GetWeekStart(DateOnly.FromDateTime(DateTime.Today));
    private Guid? _selectedLayerId;
    private Guid? _dragLayerId;
    private Point _dragStart;
    private double _dragStartX;
    private double _dragStartY;
    private double _dragStartAnchorDay;
    private double _dragStartAnchorMinutes;
    private bool _isApplyingTheme;
    private bool _isLoaded;
    private bool _isRenderingCalendar;
    private bool _isSyncingCalendarScroll;
    private bool _workspaceRefreshQueued;
    private bool _isThemeEditing;
    private bool _dragMoved;
    private bool _toggleSelectionOnMouseUp;
    private bool _allowClose;
    private bool _closeChoiceOpen;
    private bool _inspectorVisible;
    private bool _inspectorClosing;
    private bool _sidebarTemporarilyCompacted;
    private UiThemeDefinition? _themeEditingSnapshot;
    private Guid? _decorationEntryAnimationId;
    private Storyboard? _inspectorTransition;
    private TranslateTransform? _inspectorTranslation;
    private readonly Stack<UiThemeDefinition> _themeUndo = new();
    private readonly Stack<UiThemeDefinition> _themeRedo = new();
    private Forms.NotifyIcon? _trayIcon;
    private double _calendarZoom = 1d;
    private ThemeImageAnchorMode? _dropAnchorMode;

    private readonly record struct CalendarMetrics(double Width, double Height, double DayWidth, double PixelsPerMinute);
    private readonly record struct LayerAnchor(double Day, double Minutes);
    private readonly record struct EventColumn(int Index, int Count);

    public MainWindow(string? dataDirectory = null)
    {
        _isApplyingTheme = true;
        InitializeComponent();
        _isApplyingTheme = false;
        _inspectorTranslation = CustomizationInspector.RenderTransform as TranslateTransform;
        _dataRoot = AppStoragePaths.NormalizeDataDirectory(dataDirectory ?? AppStoragePaths.GetConfiguredDataDirectory());
        _resources = new UserDataResourceStore(_dataRoot);
        _store = new SqliteScheduleStore(AppStoragePaths.GetDatabasePath(_dataRoot));
        _importer = new ScheduleImportService(new PdfTextExtractor(), ScheduleParserCatalog.CreateDefault());
        Loaded += MainWindow_OnLoaded;
        SizeChanged += MainWindow_OnSizeChanged;
        Closed += MainWindow_OnClosed;
        InterfaceGrid.MouseMove += InterfaceGrid_OnMouseMove;
        SidebarSurface.MouseEnter += SidebarSurface_OnMouseEnter;
        SidebarSurface.MouseLeave += SidebarSurface_OnMouseLeave;
    }

    private async void MainWindow_OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _store.InitializeAsync();
            _resources.ValidateManagedResources();
            _theme = _resources.AdoptThemeAssets(await _store.GetThemeAsync());
            _calendarZoom = Math.Clamp(_theme.CalendarZoom, CalendarZoomMinimum, CalendarZoomMaximum);
            ApplyTheme(_theme);
            await LoadEventsAsync();
            _isLoaded = true;
            RenderWeek();
            StatusText.Text = _store.ThemeNeedsRecovery
                ? $"Theme cũ bị lỗi; dữ liệu gốc được giữ nguyên. Hãy bấm Lưu theme sau khi kiểm tra · dữ liệu: {_dataRoot}"
                : _store.LastLoadIssues.Count > 0
                    ? $"Đã tải {_events.Count} buổi; bỏ qua {_store.LastLoadIssues.Count} dòng lịch lỗi, dữ liệu gốc được giữ nguyên · dữ liệu: {_dataRoot}"
                : $"Đã tải {_events.Count} buổi · dữ liệu: {_dataRoot}";
            await TrySynchronizeRemindersAsync();
        }
        catch (Exception exception)
        {
            // Do not leave an enabled but uninitialized window behind. The
            // App startup path has already protected the data root; once the
            // final load fails, close this shell after showing the reason so
            // no action can run against an incomplete in-memory snapshot.
            MessageBox.Show(this, $"Không khởi tạo được ứng dụng.\n\n{exception.Message}", "IUH Schedule", MessageBoxButton.OK, MessageBoxImage.Error);
            _allowClose = true;
            Close();
        }
    }

    private void MainWindow_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        QueueWorkspaceRefresh();
    }

    private async void MainWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        e.Cancel = true;
        if (_closeChoiceOpen)
        {
            return;
        }

        _closeChoiceOpen = true;
        try
        {
            var prompt = new CloseChoiceWindow { Owner = this };
            if (prompt.ShowDialog() != true || prompt.Choice == CloseChoice.Cancel)
            {
                return;
            }

            if (!await PersistThemeOnCloseAsync())
            {
                return;
            }
            if (prompt.Choice == CloseChoice.MinimizeToTray)
            {
                EnsureTrayIcon();
                Hide();
                return;
            }

            _allowClose = true;
            DisposeTrayIcon();
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
        finally
        {
            _closeChoiceOpen = false;
        }
    }

    private async Task<bool> PersistThemeOnCloseAsync()
    {
        if (!_isLoaded)
        {
            return true;
        }

        if (_store.ThemeNeedsRecovery)
        {
            StatusText.Text = "Không tự ghi đè theme bị lỗi. Hãy kiểm tra và bấm Lưu theme, hoặc Hủy để tiếp tục chỉnh sửa.";
            return false;
        }

        while (true)
        {
            try
            {
                var theme = MigrateLegacyCalendarAnchors(_theme with { CalendarZoom = _calendarZoom }).Normalize();
                await _store.SaveThemeAsync(theme);
                _theme = theme;
                _themeEditingSnapshot = null;
                _themeUndo.Clear();
                _themeRedo.Clear();
                _isThemeEditing = false;
                CleanupUnusedThemeAssets(theme);
                CloseCustomizationInspector();
                EditDecorationsCheck.IsChecked = false;
                return true;
            }
            catch (Exception exception)
            {
                StatusText.Text = $"Không lưu được theme khi đóng app: {exception.Message}";
                var retry = MessageBox.Show(
                    this,
                    $"Không lưu được theme trước khi đóng app.\n\n{exception.Message}\n\nChọn Thử lại để giữ draft và ghi lại, hoặc Hủy để tiếp tục chỉnh sửa.",
                    "Lỗi lưu giao diện",
                    MessageBoxButton.RetryCancel,
                    MessageBoxImage.Warning,
                    MessageBoxResult.Retry);
                if (retry != MessageBoxResult.Retry)
                {
                    return false;
                }
            }
        }
    }

    private void EnsureTrayIcon()
    {
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = true;
            return;
        }

        var icon = !string.IsNullOrWhiteSpace(Environment.ProcessPath)
            ? DrawingIcon.ExtractAssociatedIcon(Environment.ProcessPath)
            : null;
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = icon ?? System.Drawing.SystemIcons.Application,
            Text = "IUH Schedule",
            Visible = true
        };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Mở IUH Schedule", null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Tắt app hoàn toàn", null, (_, _) => Dispatcher.Invoke(ExitFromTray));
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);
    }

    private void RestoreFromTray()
    {
        _trayIcon?.Dispose();
        _trayIcon = null;
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private async void ExitFromTray()
    {
        if (!await PersistThemeOnCloseAsync())
        {
            return;
        }
        _allowClose = true;
        DisposeTrayIcon();
        Close();
    }

    private void DisposeTrayIcon()
    {
        if (_trayIcon is null)
        {
            return;
        }

        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _trayIcon = null;
    }

    private void MainWindow_OnClosed(object? sender, EventArgs e) => DisposeTrayIcon();

    private async Task LoadEventsAsync()
    {
        _events = await _store.GetEventsAsync();
    }

    private void RenderWeek()
    {
        var end = _weekStart.AddDays(6);
        WeekRangeText.Text = $"{_weekStart:dd/MM/yyyy} – {end:dd/MM/yyyy}";
        RenderHeader();
        RenderCalendar();
    }

    private void RenderHeader()
    {
        CalendarHeaderGrid.Children.Clear();
        CalendarHeaderGrid.ColumnDefinitions.Clear();
        CalendarHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(TimeColumnWidth) });
        for (var index = 0; index < 7; index++)
        {
            CalendarHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
        }

        CalendarHeaderGrid.Children.Add(new TextBlock
        {
            Text = "Ca học",
            Foreground = FindBrush("MutedBrush"),
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        var culture = CultureInfo.GetCultureInfo("vi-VN");
        for (var index = 0; index < 7; index++)
        {
            var date = _weekStart.AddDays(index);
            var isToday = date == DateOnly.FromDateTime(DateTime.Today);
            var text = new TextBlock
            {
                Text = $"{culture.DateTimeFormat.GetAbbreviatedDayName(date.DayOfWeek)}\n{date:dd/MM}",
                TextAlignment = TextAlignment.Center,
                FontWeight = isToday ? FontWeights.Bold : FontWeights.SemiBold,
                Foreground = isToday ? FindBrush("AccentBrush") : FindBrush("InkBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            Grid.SetColumn(text, index + 1);
            CalendarHeaderGrid.Children.Add(text);
            var separator = new Border
            {
                BorderBrush = new SolidColorBrush(ToColor("#E1E7F0")),
                BorderThickness = new Thickness(1, 0, 0, 0),
                Opacity = _theme.GridLineOpacity
            };
            Grid.SetColumn(separator, index + 1);
            CalendarHeaderGrid.Children.Add(separator);
        }
    }

    private CalendarMetrics GetCalendarMetrics()
    {
        var viewportWidth = CalendarScrollViewer?.ViewportWidth ?? 0d;
        if (double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0d)
        {
            viewportWidth = (CalendarSurface?.ActualWidth ?? 0d) - 2d;
        }

        // A zoomed-out LayoutTransform would otherwise make the rendered calendar
        // narrower than the viewport and expose the background along the right edge.
        var fillWidth = _calendarZoom < 1d ? viewportWidth / _calendarZoom : viewportWidth;
        var width = Math.Max(fillWidth, MinimumCalendarWidth);
        var dayWidth = Math.Max(72d, (width - TimeColumnWidth) / 7d);
        var usableHeight = CalendarBaseHeight - (CanvasTopPadding * 2d);
        return new CalendarMetrics(width, CalendarBaseHeight, dayWidth, usableHeight / (DayEndMinutes - DayStartMinutes));
    }

    private void SetCalendarSurfaceSize(CalendarMetrics metrics)
    {
        CalendarHeaderZoomHost.Width = metrics.Width;
        CalendarHeaderZoomHost.Height = 66d;
        CalendarHeaderGrid.Width = metrics.Width;
        CalendarHeaderGrid.Height = 66d;
        CalendarZoomHost.Width = metrics.Width;
        CalendarZoomHost.Height = metrics.Height;
        CalendarCanvas.Width = metrics.Width;
        CalendarCanvas.Height = metrics.Height;
        CalendarBehindDecorationCanvas.Width = metrics.Width;
        CalendarBehindDecorationCanvas.Height = metrics.Height;
        CalendarAboveDecorationCanvas.Width = metrics.Width;
        CalendarAboveDecorationCanvas.Height = metrics.Height;
    }

    private static bool HasCalendarAnchor(ThemeImageLayer layer) =>
        double.IsFinite(layer.AnchorDay) && layer.AnchorDay >= 0d
        && double.IsFinite(layer.AnchorMinutes) && layer.AnchorMinutes >= DayStartMinutes;

    private static LayerAnchor GetCalendarAnchor(Point point, CalendarMetrics metrics)
    {
        var day = Math.Clamp((point.X - TimeColumnWidth) / Math.Max(metrics.DayWidth, 1d), 0d, 6.99d);
        var minutes = Math.Clamp(
            DayStartMinutes + ((point.Y - CanvasTopPadding) / Math.Max(metrics.PixelsPerMinute, 0.001d)),
            DayStartMinutes,
            DayEndMinutes);
        return new LayerAnchor(day, minutes);
    }

    private static bool IsCalendarAnchored(ThemeImageLayer layer) =>
        layer.Placement != ThemeImagePlacement.Background
        && layer.AnchorMode == ThemeImageAnchorMode.Calendar;

    private static LayerAnchor GetLayerAnchor(ThemeImageLayer layer, CalendarMetrics metrics)
    {
        if (HasCalendarAnchor(layer))
        {
            return new LayerAnchor(
                Math.Clamp(layer.AnchorDay, 0d, 6.99d),
                Math.Clamp(layer.AnchorMinutes, DayStartMinutes, DayEndMinutes));
        }

        return GetCalendarAnchor(new Point(layer.X * metrics.Width, layer.Y * metrics.Height), metrics);
    }

    private UiThemeDefinition MigrateLegacyCalendarAnchors(UiThemeDefinition theme)
    {
        var metrics = GetCalendarMetrics();
        var changed = false;
        var layers = theme.Layers.Select(layer =>
        {
            if (!IsCalendarAnchored(layer) || HasCalendarAnchor(layer))
            {
                return layer;
            }

            var anchor = GetLayerAnchor(layer, metrics);
            changed = true;
            return layer with
            {
                AnchorMode = ThemeImageAnchorMode.Calendar,
                AnchorDay = anchor.Day,
                AnchorMinutes = anchor.Minutes
            };
        }).ToArray();
        return changed ? theme with { Layers = layers } : theme;
    }

    private void RenderCalendar()
    {
        if (_isRenderingCalendar)
        {
            return;
        }

        _isRenderingCalendar = true;
        try
        {
            CalendarCanvas.Children.Clear();
            var metrics = GetCalendarMetrics();
            SetCalendarSurfaceSize(metrics);
            var width = metrics.Width;
            var dayWidth = metrics.DayWidth;
            var pixelsPerMinute = metrics.PixelsPerMinute;
            for (var index = 0; index <= 7; index++)
            {
                AddLine(TimeColumnWidth + (index * dayWidth), 0d, TimeColumnWidth + (index * dayWidth), metrics.Height, "#E5EAF1", 1d, _theme.GridLineOpacity);
            }

            var slotStarts = new[] { 390, 440, 490, 550, 600, 650, 750, 800, 850, 910, 960, 1010, 1080, 1130, 1190, 1240, 1290 };
            foreach (var minute in slotStarts)
            {
                var y = CanvasTopPadding + ((minute - DayStartMinutes) * pixelsPerMinute);
                var major = minute is 390 or 550 or 750 or 910 or 1080 or 1190 or 1290;
                AddLine(TimeColumnWidth, y, width, y, major ? "#D7DFE9" : "#EDF1F6", major ? 1.2d : 0.8d,
                    major ? _theme.GridLineOpacity : _theme.GridLineOpacity * 0.68d);
                if (minute != 1290)
                {
                    var label = new TextBlock
                    {
                        Text = $"{minute / 60:00}:{minute % 60:00}",
                        Foreground = FindBrush("MutedBrush"),
                        FontSize = 11
                    };
                    Canvas.SetLeft(label, 10d);
                    Canvas.SetTop(label, Math.Max(0d, y - 8d));
                    CalendarCanvas.Children.Add(label);
                }
            }

            var visible = _events.Where(item => DateOnly.FromDateTime(item.Start.LocalDateTime.Date) >= _weekStart
                                                && DateOnly.FromDateTime(item.Start.LocalDateTime.Date) <= _weekStart.AddDays(6))
                .OrderBy(item => item.Start)
                .ToArray();
            var collisionLayout = BuildCollisionLayout(visible);
            foreach (var scheduleEvent in visible)
            {
                var day = DateOnly.FromDateTime(scheduleEvent.Start.LocalDateTime.Date).DayNumber - _weekStart.DayNumber;
                var startMinutes = (scheduleEvent.Start.LocalDateTime.Hour * 60) + scheduleEvent.Start.LocalDateTime.Minute;
                var endMinutes = scheduleEvent.End.LocalDateTime.Date > scheduleEvent.Start.LocalDateTime.Date
                    ? DayEndMinutes
                    : (scheduleEvent.End.LocalDateTime.Hour * 60) + scheduleEvent.End.LocalDateTime.Minute;
                var clampedStart = Math.Clamp(startMinutes, DayStartMinutes, DayEndMinutes);
                var clampedEnd = Math.Clamp(Math.Max(endMinutes, startMinutes + 30), DayStartMinutes, DayEndMinutes);
                var y = CanvasTopPadding + ((clampedStart - DayStartMinutes) * pixelsPerMinute);
                var height = Math.Max(44d, (clampedEnd - clampedStart) * pixelsPerMinute);
                var layout = collisionLayout[scheduleEvent.Id];
                var cardWidth = (dayWidth - 8d) / layout.Count;
                var x = TimeColumnWidth + (day * dayWidth) + 4d + (layout.Index * cardWidth);
                var card = CreateEventCard(scheduleEvent, Math.Max(54d, cardWidth - 3d), height - 3d);
                Canvas.SetLeft(card, x);
                Canvas.SetTop(card, y + 1d);
                CalendarCanvas.Children.Add(card);
            }

            if (visible.Length == 0)
            {
                var empty = new TextBlock
                {
                    Text = "Tuần này chưa có lịch. Bạn có thể nhập PDF hoặc thêm lịch thủ công.",
                    Foreground = FindBrush("MutedBrush"),
                    FontSize = 15
                };
                Canvas.SetLeft(empty, TimeColumnWidth + 30d);
                Canvas.SetTop(empty, 38d);
                CalendarCanvas.Children.Add(empty);
            }
        }
        finally
        {
            _isRenderingCalendar = false;
        }
    }

    private static Dictionary<Guid, EventColumn> BuildCollisionLayout(IReadOnlyList<ScheduleEvent> events)
    {
        var result = new Dictionary<Guid, EventColumn>();
        foreach (var dayGroup in events.GroupBy(item => DateOnly.FromDateTime(item.Start.LocalDateTime.Date)))
        {
            var cluster = new List<ScheduleEvent>();
            var clusterEnd = DateTimeOffset.MinValue;
            foreach (var scheduleEvent in dayGroup.OrderBy(item => item.Start).ThenBy(item => item.End))
            {
                if (cluster.Count > 0 && scheduleEvent.Start >= clusterEnd)
                {
                    AssignCollisionCluster(cluster, result);
                    cluster.Clear();
                    clusterEnd = DateTimeOffset.MinValue;
                }

                cluster.Add(scheduleEvent);
                if (scheduleEvent.End > clusterEnd) clusterEnd = scheduleEvent.End;
            }

            AssignCollisionCluster(cluster, result);
        }

        return result;
    }

    private static void AssignCollisionCluster(
        List<ScheduleEvent> cluster,
        Dictionary<Guid, EventColumn> result)
    {
        if (cluster.Count == 0) return;

        var columns = new List<DateTimeOffset>();
        var assigned = new List<(Guid Id, int Column)>();
        foreach (var scheduleEvent in cluster.OrderBy(item => item.Start).ThenBy(item => item.End))
        {
            var column = columns.FindIndex(end => end <= scheduleEvent.Start);
            if (column < 0)
            {
                column = columns.Count;
                columns.Add(scheduleEvent.End);
            }
            else
            {
                columns[column] = scheduleEvent.End;
            }

            assigned.Add((scheduleEvent.Id, column));
        }

        foreach (var item in assigned)
        {
            result[item.Id] = new EventColumn(item.Column, columns.Count);
        }
    }

    private Border CreateEventCard(ScheduleEvent scheduleEvent, double width, double height)
    {
        var palette = GetPalette(scheduleEvent.Type);
        var details = new StackPanel();
        details.Children.Add(new TextBlock
        {
            Text = scheduleEvent.CourseName,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 38d,
            Foreground = new SolidColorBrush(palette.Foreground)
        });
        details.Children.Add(new TextBlock
        {
            Text = $"{scheduleEvent.Start:HH:mm}–{scheduleEvent.End:HH:mm}",
            FontSize = 11,
            Foreground = new SolidColorBrush(palette.Foreground),
            Opacity = 0.82d,
            Margin = new Thickness(0, 3, 0, 0)
        });
        if (height > 72d && !string.IsNullOrWhiteSpace(scheduleEvent.Room))
        {
            details.Children.Add(new TextBlock
            {
                Text = scheduleEvent.Room,
                FontSize = 11,
                Foreground = new SolidColorBrush(palette.Foreground),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 3, 0, 0)
            });
        }

        var card = new Border
        {
            Width = width,
            Height = Math.Max(40d, height),
            Background = new SolidColorBrush(WithAlpha(palette.Background, _theme.CardOpacity)),
            BorderBrush = new SolidColorBrush(WithAlpha(palette.Border, Math.Min(1d, _theme.CardOpacity + 0.04d))),
            BorderThickness = new Thickness(1d),
            CornerRadius = new CornerRadius(8d),
            Padding = new Thickness(8d, 7d, 6d, 5d),
            Cursor = Cursors.Hand,
            Child = details,
            Tag = scheduleEvent,
            ToolTip = $"{GetTypeName(scheduleEvent.Type)}\n{scheduleEvent.CourseName}\n{scheduleEvent.Start:dd/MM/yyyy HH:mm}–{scheduleEvent.End:HH:mm}\n{scheduleEvent.Room}\n{scheduleEvent.Lecturer}"
        };
        card.MouseLeftButtonUp += EventCard_OnMouseLeftButtonUp;
        return card;
    }

    private void AddLine(double x1, double y1, double x2, double y2, string color, double thickness, double opacity = 1d)
    {
        CalendarCanvas.Children.Add(new Line
        {
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Stroke = new SolidColorBrush(ToColor(color)),
            StrokeThickness = thickness,
            Opacity = Math.Clamp(opacity, 0d, 1d)
        });
    }

    private async void ImportPdfButton_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "File PDF (*.pdf)|*.pdf", Title = "Chọn file lịch IUH" };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        SetBusy(true, "Đang đọc và kiểm tra PDF…");
        try
        {
            var import = await _importer.ImportAsync(dialog.FileName);
            var preview = await _store.PreviewImportAsync(import);
            SetBusy(false);
            if (import.Events.Count == 0)
            {
                MessageBox.Show(this, string.Join(Environment.NewLine, import.Issues.Select(issue => issue.Message)), "Không đọc được PDF", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var previewWindow = new ImportPreviewWindow(preview) { Owner = this };
            if (previewWindow.ShowDialog() != true)
            {
                StatusText.Text = "Đã hủy nhập PDF; dữ liệu cũ không thay đổi.";
                return;
            }

            SetBusy(true, "Đang lưu phiên bản lịch…");
            _resources.PreserveImportPdf(import, dialog.FileName);
            await _store.ApplyImportAsync(import, dialog.FileName, preview, previewWindow.WarningsAcknowledged);
            await LoadEventsAsync();
            RenderWeek();
            StatusText.Text = $"Đã nhập {import.Events.Count} buổi từ {System.IO.Path.GetFileName(dialog.FileName)}.";
            await TrySynchronizeRemindersAsync();
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"Không thể nhập PDF.\n\n{exception.Message}", "Lỗi nhập PDF", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void AddEventButton_OnClick(object sender, RoutedEventArgs e)
    {
        var editor = new ScheduleEditorWindow(suggestedDate: _weekStart) { Owner = this };
        if (editor.ShowDialog() != true)
        {
            return;
        }

        try
        {
            await _store.SaveUserEventsAsync(editor.GeneratedEvents);
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"Không lưu được lịch nhập tay.\n\n{exception.Message}", "Lỗi lưu lịch", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        await LoadEventsAsync();
        RenderWeek();
        StatusText.Text = $"Đã thêm {editor.GeneratedEvents.Count} buổi lịch thủ công.";
        await TrySynchronizeRemindersAsync();
    }

    private async void EventCard_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { Tag: ScheduleEvent scheduleEvent })
        {
            return;
        }

        var editor = new ScheduleEditorWindow(scheduleEvent) { Owner = this };
        if (editor.ShowDialog() != true)
        {
            return;
        }

        if (editor.DeleteRequested)
        {
            try
            {
                await _store.DeleteEventAsync(scheduleEvent);
                StatusText.Text = "Đã xóa buổi lịch.";
            }
            catch (Exception exception)
            {
                MessageBox.Show(this, $"Không xóa được buổi lịch.\n\n{exception.Message}", "Lỗi lưu lịch", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        else
        {
            try
            {
                await _store.SaveUserEventsAsync(editor.GeneratedEvents);
            }
            catch (Exception exception)
            {
                MessageBox.Show(this, $"Không lưu được thay đổi lịch.\n\n{exception.Message}", "Lỗi lưu lịch", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            StatusText.Text = "Đã lưu thay đổi.";
        }

        await LoadEventsAsync();
        RenderWeek();
        await TrySynchronizeRemindersAsync();
    }

    private async void HistoryButton_OnClick(object sender, RoutedEventArgs e)
    {
        var history = await _store.GetImportHistoryAsync();
        var window = new ImportHistoryWindow(history) { Owner = this };
        if (window.ShowDialog() != true || !window.UndoRequested)
        {
            return;
        }

        try
        {
            if (await _store.UndoLastImportAsync())
            {
                await LoadEventsAsync();
                RenderWeek();
                StatusText.Text = "Đã quay về phiên bản PDF trước; lịch nhập tay được giữ nguyên.";
                await TrySynchronizeRemindersAsync();
            }
            else
            {
                StatusText.Text = "Không còn phiên bản PDF trước để hoàn tác.";
            }
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"Không hoàn tác được phiên bản PDF.\n\n{exception.Message}", "Lỗi hoàn tác", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void PreviousWeekButton_OnClick(object sender, RoutedEventArgs e) { _weekStart = _weekStart.AddDays(-7); RenderWeek(); }
    private void NextWeekButton_OnClick(object sender, RoutedEventArgs e) { _weekStart = _weekStart.AddDays(7); RenderWeek(); }
    private void TodayButton_OnClick(object sender, RoutedEventArgs e) { _weekStart = GetWeekStart(DateOnly.FromDateTime(DateTime.Today)); RenderWeek(); }
    private void WeekNavButton_OnClick(object sender, RoutedEventArgs e) { CalendarScrollViewer.ScrollToTop(); }
    private void CalendarCanvas_OnSizeChanged(object sender, SizeChangedEventArgs e) { if (_isLoaded) RenderCalendar(); }

    private void CalendarZoomOutButton_OnClick(object sender, RoutedEventArgs e) => ChangeCalendarZoom(-CalendarZoomStep);

    private void CalendarZoomInButton_OnClick(object sender, RoutedEventArgs e) => ChangeCalendarZoom(CalendarZoomStep);

    private void CalendarZoomResetButton_OnClick(object sender, RoutedEventArgs e) => SetCalendarZoom(1d);

    private void CalendarScrollViewer_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control)
        {
            return;
        }

        ChangeCalendarZoom(e.Delta > 0 ? CalendarZoomStep : -CalendarZoomStep, e.GetPosition(CalendarScrollViewer));
        e.Handled = true;
    }

    private void ChangeCalendarZoom(double delta, Point? viewportPoint = null)
    {
        var next = Math.Clamp(Math.Round(_calendarZoom + delta, 2), CalendarZoomMinimum, CalendarZoomMaximum);
        if (Math.Abs(next - _calendarZoom) < 0.001d)
        {
            return;
        }

        var point = viewportPoint ?? new Point(CalendarScrollViewer.ViewportWidth / 2d, CalendarScrollViewer.ViewportHeight / 2d);
        var contentX = (CalendarScrollViewer.HorizontalOffset + point.X) / _calendarZoom;
        var contentY = (CalendarScrollViewer.VerticalOffset + point.Y) / _calendarZoom;
        _calendarZoom = next;
        _theme = _theme with { CalendarZoom = _calendarZoom };
        ApplyCalendarZoom();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            CalendarScrollViewer.ScrollToHorizontalOffset(Math.Max(0d, (contentX * _calendarZoom) - point.X));
            CalendarScrollViewer.ScrollToVerticalOffset(Math.Max(0d, (contentY * _calendarZoom) - point.Y));
        }));
    }

    private void SetCalendarZoom(double zoom)
    {
        _calendarZoom = Math.Clamp(zoom, CalendarZoomMinimum, CalendarZoomMaximum);
        _theme = _theme with { CalendarZoom = _calendarZoom };
        ApplyCalendarZoom();
    }

    private void ApplyCalendarZoom()
    {
        CalendarZoomHost.LayoutTransform = new ScaleTransform(_calendarZoom, _calendarZoom);
        CalendarHeaderZoomHost.LayoutTransform = new ScaleTransform(_calendarZoom, _calendarZoom);
        CalendarZoomResetButton.Content = $"{Math.Round(_calendarZoom * 100d):0}%";
        CalendarZoomOutButton.IsEnabled = _calendarZoom > CalendarZoomMinimum + 0.001d;
        CalendarZoomInButton.IsEnabled = _calendarZoom < CalendarZoomMaximum - 0.001d;
        QueueWorkspaceRefresh();
    }

    private void CalendarScrollViewer_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_isSyncingCalendarScroll || Math.Abs(e.HorizontalChange) < 0.01d)
        {
            return;
        }

        _isSyncingCalendarScroll = true;
        try
        {
            if (ReferenceEquals(sender, CalendarScrollViewer))
            {
                CalendarHeaderScrollViewer.ScrollToHorizontalOffset(e.HorizontalOffset);
            }
            else
            {
                CalendarScrollViewer.ScrollToHorizontalOffset(e.HorizontalOffset);
            }
        }
        finally
        {
            _isSyncingCalendarScroll = false;
        }
    }

    private void ScheduleWorkspace_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        QueueWorkspaceRefresh();
    }

    private void ReminderButton_OnClick(object sender, RoutedEventArgs e) =>
        new ReminderSettingsWindow(_events, _store, _dataRoot) { Owner = this }.ShowDialog();

    private async Task TrySynchronizeRemindersAsync()
    {
        ReminderSettings settings;
        try
        {
            settings = await _store.GetReminderSettingsAsync();
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Lịch đã đổi nhưng không đọc được cấu hình nhắc: {exception.Message}";
            return;
        }

        var pendingState = WindowsReminderScheduler.ReadSyncState(_dataRoot);
        if (!settings.AutoSyncOnChanges)
        {
            if (pendingState?.Pending == true)
            {
                StatusText.Text = "Reminder đang chờ đồng bộ lại; hãy bật tự đồng bộ hoặc đồng bộ thủ công.";
            }
            return;
        }

        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            StatusText.Text = "Lịch đã đổi nhưng không xác định được file chạy để đồng bộ nhắc lịch.";
            return;
        }

        try
        {
            var now = DateTimeOffset.Now;
            var revision = await _store.GetScheduleRevisionAsync();
            var report = await WindowsReminderScheduler.SynchronizeAsync(
                _events,
                executable,
                now,
                now.AddDays(settings.HorizonDays),
                _dataRoot,
                scheduleRevision: revision);
            if (!report.Success)
            {
                StatusText.Text = $"Lịch đã đổi nhưng đồng bộ nhắc có lỗi: {string.Join("; ", report.Errors.Take(2))}";
            }
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Lịch đã đổi nhưng không đồng bộ được nhắc: {exception.Message}";
        }
    }

    private void SelfTestButton_OnClick(object sender, RoutedEventArgs e) =>
        new PerformanceTestWindow(_store, _importer) { Owner = this }.ShowDialog();

    private void CustomizeButton_OnClick(object sender, RoutedEventArgs e)
    {
        _themeEditingSnapshot = _theme;
        _themeUndo.Clear();
        _themeRedo.Clear();
        _isThemeEditing = true;
        SetSelectedLayerControls();
        OpenCustomizationInspector();
    }

    private void CloseCustomizationButton_OnClick(object sender, RoutedEventArgs e)
    {
        CancelThemeButton_OnClick(sender, e);
    }

    private void OpenCustomizationInspector()
    {
        StopInspectorTransitionPreservingVisual(out _, out _);
        _inspectorClosing = false;
        _inspectorVisible = true;

        var inspectorWidth = PrepareInspectorLayout();
        InspectorColumn.Width = new GridLength(inspectorWidth, GridUnitType.Pixel);
        CustomizationInspector.Visibility = Visibility.Visible;
        ThemeEditToolbar.Visibility = Visibility.Visible;

        var translation = _inspectorTranslation ??= CustomizationInspector.RenderTransform as TranslateTransform ?? new TranslateTransform();
        CustomizationInspector.RenderTransform = translation;
        var fromX = CustomizationInspector.Opacity <= 0d ? InspectorTransitionOffset : translation.X;
        var fromOpacity = CustomizationInspector.Opacity <= 0d ? 0d : CustomizationInspector.Opacity;
        if (!SystemParameters.ClientAreaAnimation)
        {
            translation.X = 0d;
            CustomizationInspector.Opacity = 1d;
            RefreshWorkspaceAfterLayout();
            return;
        }

        BeginInspectorTransition(fromX, 0d, fromOpacity, 1d, completed: () =>
        {
            translation.X = 0d;
            CustomizationInspector.Opacity = 1d;
        });
        RefreshWorkspaceAfterLayout();
    }

    private void CloseCustomizationInspector()
    {
        if (_inspectorClosing)
        {
            return;
        }

        if (!_inspectorVisible && CustomizationInspector.Visibility != Visibility.Visible)
        {
            FinishClosingInspector();
            return;
        }

        StopInspectorTransitionPreservingVisual(out var currentX, out var currentOpacity);
        _inspectorVisible = false;
        _inspectorClosing = true;
        ThemeEditToolbar.Visibility = Visibility.Collapsed;

        if (!SystemParameters.ClientAreaAnimation)
        {
            FinishClosingInspector();
            return;
        }

        CustomizationInspector.Visibility = Visibility.Visible;
        BeginInspectorTransition(Math.Max(0d, currentX), InspectorTransitionOffset,
            Math.Clamp(currentOpacity, 0d, 1d), 0d, completed: FinishClosingInspector);
    }

    private void BeginInspectorTransition(double fromX, double toX, double fromOpacity, double toOpacity, Action completed)
    {
        _inspectorTransition?.Stop(this);
        var translation = _inspectorTranslation ??= CustomizationInspector.RenderTransform as TranslateTransform ?? new TranslateTransform();
        CustomizationInspector.RenderTransform = translation;
        translation.X = fromX;
        CustomizationInspector.Opacity = fromOpacity;

        var duration = new Duration(TimeSpan.FromMilliseconds(240d));
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var slide = new DoubleAnimation(fromX, toX, duration) { EasingFunction = easing };
        var fade = new DoubleAnimation(fromOpacity, toOpacity, duration) { EasingFunction = easing };
        Storyboard.SetTarget(slide, translation);
        Storyboard.SetTargetProperty(slide, new PropertyPath(TranslateTransform.XProperty));
        Storyboard.SetTarget(fade, CustomizationInspector);
        Storyboard.SetTargetProperty(fade, new PropertyPath(UIElement.OpacityProperty));

        var storyboard = new Storyboard();
        storyboard.Children.Add(slide);
        storyboard.Children.Add(fade);
        storyboard.Completed += (_, _) =>
        {
            _inspectorTransition = null;
            completed();
        };
        _inspectorTransition = storyboard;
        storyboard.Begin(this, HandoffBehavior.SnapshotAndReplace, isControllable: true);
    }

    private void StopInspectorTransitionPreservingVisual(out double currentX, out double currentOpacity)
    {
        var translation = _inspectorTranslation ??= CustomizationInspector.RenderTransform as TranslateTransform ?? new TranslateTransform();
        currentX = translation.X;
        currentOpacity = CustomizationInspector.Opacity;
        _inspectorTransition?.Stop(this);
        _inspectorTransition = null;
        translation.X = currentX;
        CustomizationInspector.Opacity = currentOpacity;
    }

    private void FinishClosingInspector()
    {
        _inspectorTransition?.Stop(this);
        _inspectorTransition = null;
        _inspectorClosing = false;
        CustomizationInspector.Visibility = Visibility.Collapsed;
        CustomizationInspector.Opacity = 0d;
        (_inspectorTranslation ??= CustomizationInspector.RenderTransform as TranslateTransform ?? new TranslateTransform()).X = InspectorTransitionOffset;
        InspectorColumn.Width = new GridLength(0d);

        if (_sidebarTemporarilyCompacted)
        {
            _sidebarTemporarilyCompacted = false;
            ApplySidebarMode(_theme.SidebarMode);
        }

        RefreshWorkspaceAfterLayout();
    }

    private double PrepareInspectorLayout()
    {
        var windowWidth = ActualWidth > 0d ? ActualWidth : Width;
        _sidebarTemporarilyCompacted = false;
        if (_theme.SidebarMode == SidebarMode.Expanded
            && windowWidth - ExpandedSidebarWidth - InspectorPreferredWidth < MinimumScheduleWorkspaceWidth)
        {
            _sidebarTemporarilyCompacted = true;
            SidebarColumn.Width = new GridLength(IconSidebarWidth);
            SidebarSurface.Visibility = Visibility.Visible;
            SetSidebarTextVisibility(Visibility.Collapsed);
        }

        var sidebarWidth = _theme.SidebarMode switch
        {
            SidebarMode.Expanded when !_sidebarTemporarilyCompacted => ExpandedSidebarWidth,
            SidebarMode.IconOnly => IconSidebarWidth,
            _ => 0d
        };
        return Math.Clamp(windowWidth - sidebarWidth - MinimumScheduleWorkspaceWidth,
            InspectorMinimumWidth, InspectorPreferredWidth);
    }

    private void RefreshWorkspaceAfterLayout()
    {
        QueueWorkspaceRefresh();
    }

    private void QueueWorkspaceRefresh()
    {
        if (!_isLoaded || _workspaceRefreshQueued)
        {
            return;
        }

        _workspaceRefreshQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _workspaceRefreshQueued = false;
            if (_isLoaded)
            {
                RenderHeader();
                RenderCalendar();
                RenderDecorations();
            }
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OpenSidebarOverlay()
    {
        if (_theme.SidebarMode != SidebarMode.AutoHide)
        {
            return;
        }

        Grid.SetColumnSpan(SidebarSurface, 2);
        SidebarSurface.Width = 226d;
        SidebarSurface.Visibility = Visibility.Visible;
        SetSidebarTextVisibility(Visibility.Visible);
    }

    private void CloseSidebarOverlay()
    {
        if (_theme.SidebarMode != SidebarMode.AutoHide)
        {
            return;
        }

        SidebarSurface.Visibility = Visibility.Collapsed;
        SetSidebarTextVisibility(Visibility.Collapsed);
        Grid.SetColumnSpan(SidebarSurface, 1);
    }

    private void ApplyTheme(UiThemeDefinition theme)
    {
        _isApplyingTheme = true;
        try
        {
            _theme = MigrateLegacyCalendarAnchors(theme.Normalize());
            theme = _theme;
            _calendarZoom = Math.Clamp(theme.CalendarZoom, CalendarZoomMinimum, CalendarZoomMaximum);
            BackgroundKindCombo.SelectedIndex = theme.BackgroundKind switch
            {
                ThemeBackgroundKind.Gradient => 1,
                ThemeBackgroundKind.Image => 2,
                _ => 0
            };
            if (theme.BackgroundKind != ThemeBackgroundKind.Image) PrimaryBackgroundText.Text = theme.BackgroundValue;
            SecondaryBackgroundText.Text = theme.SecondaryBackgroundValue;
            BackgroundFitCombo.SelectedIndex = theme.BackgroundFitMode switch
            {
                ThemeBackgroundFitMode.Fit => 1,
                ThemeBackgroundFitMode.Stretch => 2,
                ThemeBackgroundFitMode.Original => 3,
                _ => 0
            };
            BackgroundBlurSlider.Value = theme.BackgroundBlur;
            BackgroundBrightnessSlider.Value = theme.BackgroundBrightness;
            BackgroundOverlaySlider.Value = theme.BackgroundOverlayOpacity;
            UseGlassCheck.IsChecked = theme.UseGlassEffect;
            AppOpacitySlider.Value = theme.AppOpacity;
            CalendarOpacitySlider.Value = theme.CalendarOpacity;
            CardOpacitySlider.Value = theme.CardOpacity;
            GridLineOpacitySlider.Value = theme.GridLineOpacity;
            CalendarOverlayOpacitySlider.Value = theme.CalendarOverlayOpacity;
            SidebarOpacitySlider.Value = theme.SidebarOpacity;
            SidebarModeCombo.SelectedIndex = theme.SidebarMode switch
            {
                SidebarMode.IconOnly => 1,
                SidebarMode.Hidden => 2,
                SidebarMode.AutoHide => 3,
                _ => 0
            };
            ApplyRootBackground(theme);
            ApplySurfaceVisuals(theme);
            UpdateContrastWarning(theme);
            ApplySidebarMode(theme.SidebarMode);
            LayersList.ItemsSource = theme.Layers.OrderByDescending(layer => layer.ZIndex).ToArray();
            SetSelectedLayerControls();
            RenderDecorations();
        }
        finally
        {
            _isApplyingTheme = false;
        }
    }

    private void ApplyRootBackground(UiThemeDefinition theme)
    {
        try
        {
            BitmapImage? backgroundBitmap = null;
            var backgroundPath = theme.BackgroundKind == ThemeBackgroundKind.Image
                ? _resources.ResolveAssetPath(theme.BackgroundValue)
                : string.Empty;
            var hasValidBackgroundImage = theme.BackgroundKind == ThemeBackgroundKind.Image
                && File.Exists(backgroundPath)
                && TryLoadBitmap(backgroundPath, out backgroundBitmap);
            Brush background = theme.BackgroundKind switch
            {
                ThemeBackgroundKind.Gradient => new LinearGradientBrush(
                    ToColor(theme.BackgroundValue),
                    ToColor(theme.SecondaryBackgroundValue),
                    theme.GradientAngle),
                ThemeBackgroundKind.Image when hasValidBackgroundImage && backgroundBitmap is not null => new ImageBrush(backgroundBitmap)
                {
                    Stretch = theme.BackgroundFitMode switch
                    {
                        ThemeBackgroundFitMode.Fit => Stretch.Uniform,
                        ThemeBackgroundFitMode.Stretch => Stretch.Fill,
                        ThemeBackgroundFitMode.Original => Stretch.None,
                        _ => Stretch.UniformToFill
                    },
                    AlignmentX = ToAlignmentX(theme.BackgroundFocalX),
                    AlignmentY = ToAlignmentY(theme.BackgroundFocalY)
                },
                _ => new SolidColorBrush(ToColor(theme.BackgroundValue))
            };
            BackgroundVisual.Background = background;
            RootGrid.Background = background;
            BackgroundVisual.Effect = theme.BackgroundBlur > 0d
                ? new BlurEffect { Radius = theme.BackgroundBlur, RenderingBias = RenderingBias.Performance }
                : null;

            var overlayColor = theme.BackgroundBrightness < 1d ? Colors.Black : Colors.White;
            var brightnessOpacity = Math.Abs(theme.BackgroundBrightness - 1d) * 0.55d;
            if (theme.BackgroundBrightness is >= 0.98d and <= 1.02d)
            {
                overlayColor = ToColor(theme.BackgroundOverlayColor);
                brightnessOpacity = theme.BackgroundOverlayOpacity;
            }

            BackgroundOverlay.Background = new SolidColorBrush(Color.FromArgb(
                (byte)Math.Round(Math.Clamp(brightnessOpacity, 0d, 0.9d) * 255d),
                overlayColor.R,
                overlayColor.G,
                overlayColor.B));
        }
        catch
        {
            var fallback = new SolidColorBrush(ToColor("#F7F8FC"));
            BackgroundVisual.Background = fallback;
            RootGrid.Background = fallback;
            BackgroundOverlay.Background = Brushes.Transparent;
            BackgroundVisual.Effect = null;
        }
    }

    private void ApplySurfaceVisuals(UiThemeDefinition theme)
    {
        ApplyAccent(theme.AccentColor);
        var sidebarAlpha = ToAlpha(theme.SidebarOpacity);
        var calendarAlpha = ToAlpha(theme.CalendarOpacity * (theme.UseGlassEffect ? 0.86d : 1d));
        var inspectorAlpha = ToAlpha(theme.AppOpacity);
        SidebarSurface.Background = new SolidColorBrush(Color.FromArgb(sidebarAlpha, 255, 255, 255));
        CalendarSurface.Background = new SolidColorBrush(Color.FromArgb(calendarAlpha, 255, 255, 255));
        CustomizationInspector.Background = new SolidColorBrush(Color.FromArgb(inspectorAlpha, 255, 255, 255));
        CalendarHeaderGrid.Background = new SolidColorBrush(Color.FromArgb(
            ToAlpha(Math.Min(1d, theme.CalendarOpacity + 0.12d)), 240, 247, 255));
        CalendarCanvas.Background = new SolidColorBrush(Color.FromArgb(
            ToAlpha(theme.CalendarOverlayOpacity), 255, 255, 255));
        CalendarSurface.BorderBrush = new SolidColorBrush(Color.FromArgb(
            ToAlpha(Math.Min(1d, theme.GridLineOpacity + 0.2d)), 216, 228, 242));
        SidebarSurface.BorderBrush = new SolidColorBrush(Color.FromArgb(
            ToAlpha(Math.Min(1d, theme.GridLineOpacity + 0.18d)), 221, 229, 239));
        CustomizationInspector.BorderBrush = new SolidColorBrush(Color.FromArgb(
            ToAlpha(Math.Min(1d, theme.GridLineOpacity + 0.18d)), 221, 229, 239));
        UpdateContrastWarning(_theme);
    }

    private void ApplySidebarMode(SidebarMode mode)
    {
        if (_isThemeEditing && _sidebarTemporarilyCompacted && mode == SidebarMode.Expanded)
        {
            mode = SidebarMode.IconOnly;
        }

        AutoHideHotspot.Visibility = mode == SidebarMode.AutoHide ? Visibility.Visible : Visibility.Collapsed;
        SidebarSurface.Width = double.NaN;
        Grid.SetColumnSpan(SidebarSurface, 1);
        switch (mode)
        {
            case SidebarMode.Expanded:
                SidebarColumn.Width = new GridLength(226d);
                SidebarSurface.Visibility = Visibility.Visible;
                SetSidebarTextVisibility(Visibility.Visible);
                break;
            case SidebarMode.IconOnly:
                SidebarColumn.Width = new GridLength(70d);
                SidebarSurface.Visibility = Visibility.Visible;
                SetSidebarTextVisibility(Visibility.Collapsed);
                break;
            case SidebarMode.Hidden:
                SidebarColumn.Width = new GridLength(0d);
                SidebarSurface.Visibility = Visibility.Collapsed;
                break;
            case SidebarMode.AutoHide:
                SidebarColumn.Width = new GridLength(0d);
                SidebarSurface.Width = 226d;
                Grid.SetColumnSpan(SidebarSurface, 2);
                SidebarSurface.Visibility = Visibility.Collapsed;
                SetSidebarTextVisibility(Visibility.Collapsed);
                break;
        }
    }

    private void SetSidebarTextVisibility(Visibility visibility)
    {
        BrandText.Visibility = visibility;
        OfflineInfo.Visibility = visibility;
        WeekNavText.Visibility = visibility;
        ImportNavText.Visibility = visibility;
        AddNavText.Visibility = visibility;
        HistoryNavText.Visibility = visibility;
        ReminderNavText.Visibility = visibility;
        SelfTestNavText.Visibility = visibility;
        CustomizeNavText.Visibility = visibility;
    }

    private void SidebarSurface_OnMouseEnter(object sender, MouseEventArgs e)
    {
        OpenSidebarOverlay();
    }

    private void SidebarSurface_OnMouseLeave(object sender, MouseEventArgs e)
    {
        CloseSidebarOverlay();
    }

    private void AutoHideHotspot_OnMouseEnter(object sender, MouseEventArgs e) => OpenSidebarOverlay();

    private void InterfaceGrid_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_theme.SidebarMode != SidebarMode.AutoHide)
        {
            return;
        }

        var x = e.GetPosition(InterfaceGrid).X;
        if (x <= 18d)
        {
            OpenSidebarOverlay();
        }
        else if (x >= 245d)
        {
            CloseSidebarOverlay();
        }
    }

    private static AlignmentX ToAlignmentX(double value) => value < 0.34d
        ? AlignmentX.Left
        : value > 0.66d ? AlignmentX.Right : AlignmentX.Center;

    private static AlignmentY ToAlignmentY(double value) => value < 0.34d
        ? AlignmentY.Top
        : value > 0.66d ? AlignmentY.Bottom : AlignmentY.Center;

    private static byte ToAlpha(double value) => (byte)Math.Round(Math.Clamp(value, 0d, 1d) * 255d);

    private void ApplyAccent(string value)
    {
        try
        {
            if (FindResource("AccentBrush") is SolidColorBrush brush)
            {
                brush.Color = ToColor(value);
            }
        }
        catch
        {
            // Giữ accent mặc định nếu theme chứa mã màu không hợp lệ.
        }
    }

    private void ThemeControl_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_isApplyingTheme || BackgroundKindCombo?.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        var kind = Enum.TryParse<ThemeBackgroundKind>(item.Tag?.ToString(), out var parsed) ? parsed : ThemeBackgroundKind.SolidColor;
        var backgroundValue = kind == ThemeBackgroundKind.Image
            ? _theme.BackgroundValue
            : PrimaryBackgroundText.Text.Trim();
        CommitThemeChange(_theme with
        {
            BackgroundKind = kind,
            BackgroundValue = backgroundValue,
            SecondaryBackgroundValue = SecondaryBackgroundText.Text.Trim()
        });
    }

    private void ClearBackgroundButton_OnClick(object sender, RoutedEventArgs e)
    {
        CommitThemeChange(_theme with
        {
            BackgroundKind = ThemeBackgroundKind.SolidColor,
            BackgroundValue = UiThemeDefinition.Default.BackgroundValue,
            SecondaryBackgroundValue = UiThemeDefinition.Default.SecondaryBackgroundValue,
            BackgroundBlur = UiThemeDefinition.Default.BackgroundBlur,
            BackgroundBrightness = UiThemeDefinition.Default.BackgroundBrightness,
            BackgroundOverlayColor = UiThemeDefinition.Default.BackgroundOverlayColor,
            BackgroundOverlayOpacity = UiThemeDefinition.Default.BackgroundOverlayOpacity
        });
        StatusText.Text = "Đã xóa hình nền trong chế độ xem trước. Bấm Lưu theme để giữ thay đổi.";
    }

    private void BackgroundFitCombo_OnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isApplyingTheme || BackgroundFitCombo.SelectedItem is not ComboBoxItem item
                             || !Enum.TryParse<ThemeBackgroundFitMode>(item.Tag?.ToString(), out var mode))
        {
            return;
        }

        CommitThemeChange(_theme with { BackgroundFitMode = mode });
    }

    private void SidebarModeCombo_OnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isApplyingTheme || SidebarModeCombo.SelectedItem is not ComboBoxItem item
                             || !Enum.TryParse<SidebarMode>(item.Tag?.ToString(), out var mode))
        {
            return;
        }

        CommitThemeChange(_theme with { SidebarMode = mode });
    }

    private void BackgroundBlurSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isApplyingTheme) return;
        CommitThemeChange(_theme with { BackgroundBlur = e.NewValue });
    }

    private void BackgroundBrightnessSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isApplyingTheme) return;
        CommitThemeChange(_theme with { BackgroundBrightness = e.NewValue });
    }

    private void BackgroundOverlaySlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isApplyingTheme) return;
        CommitThemeChange(_theme with { BackgroundOverlayOpacity = e.NewValue });
    }

    private void UseGlassCheck_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_isApplyingTheme) return;
        CommitThemeChange(_theme with { UseGlassEffect = UseGlassCheck.IsChecked == true });
    }

    private void AppOpacitySlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isApplyingTheme) return;
        CommitThemeChange(_theme with { AppOpacity = e.NewValue });
    }

    private void CalendarOpacitySlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isApplyingTheme) return;
        CommitThemeChange(_theme with { CalendarOpacity = e.NewValue });
    }

    private void CardOpacitySlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isApplyingTheme) return;
        CommitThemeChange(_theme with { CardOpacity = e.NewValue });
        if (_isLoaded) RenderCalendar();
    }

    private void GridLineOpacitySlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isApplyingTheme) return;
        CommitThemeChange(_theme with { GridLineOpacity = e.NewValue });
        if (_isLoaded) RenderCalendar();
    }

    private void CalendarOverlayOpacitySlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isApplyingTheme) return;
        CommitThemeChange(_theme with { CalendarOverlayOpacity = e.NewValue });
    }

    private void SidebarOpacitySlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isApplyingTheme) return;
        CommitThemeChange(_theme with { SidebarOpacity = e.NewValue });
    }

    private void CommitThemeChange(UiThemeDefinition next)
    {
        next = next.Normalize();
        if (_isApplyingTheme || next == _theme)
        {
            return;
        }

        if (_isThemeEditing)
        {
            _themeUndo.Push(_theme);
            _themeRedo.Clear();
        }

        ApplyTheme(next);
    }

    private void UndoThemeButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_themeUndo.Count == 0)
        {
            return;
        }

        _themeRedo.Push(_theme);
        ApplyTheme(_themeUndo.Pop());
    }

    private void RedoThemeButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_themeRedo.Count == 0)
        {
            return;
        }

        _themeUndo.Push(_theme);
        ApplyTheme(_themeRedo.Pop());
    }

    private void PreviewThemeButton_OnClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "Đang xem trước theme. Bấm Lưu theme để giữ thay đổi hoặc Hủy để hoàn nguyên.";
    }

    private void CancelThemeButton_OnClick(object sender, RoutedEventArgs e)
    {
        UiThemeDefinition? restoredTheme = null;
        if (_themeEditingSnapshot is not null)
        {
            restoredTheme = _themeEditingSnapshot;
            ApplyTheme(restoredTheme);
        }

        _themeEditingSnapshot = null;
        _themeUndo.Clear();
        _themeRedo.Clear();
        _isThemeEditing = false;
        EditDecorationsCheck.IsChecked = false;
        if (restoredTheme is not null)
        {
            CleanupUnusedThemeAssets(restoredTheme);
        }
        CloseCustomizationInspector();
    }

    private void ChooseBackgroundImageButton_OnClick(object sender, RoutedEventArgs e)
    {
        var path = ChooseImage();
        if (path is null) return;
        var asset = CopyThemeAsset(path);
        CommitThemeChange(_theme with { BackgroundKind = ThemeBackgroundKind.Image, BackgroundValue = asset });
    }

    private void AddDecorationButton_OnClick(object sender, RoutedEventArgs e)
    {
        var path = ChooseImage();
        if (path is not null) AddDecoration(path, ThemeImageAnchorMode.Calendar);
    }

    private string? ChooseImage()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Ảnh được hỗ trợ (*.png;*.jpg;*.jpeg;*.bmp;*.gif)|*.png;*.jpg;*.jpeg;*.bmp;*.gif",
            Title = "Chọn ảnh hoặc sticker"
        };
        if (dialog.ShowDialog(this) != true) return null;
        if (!TryLoadBitmap(dialog.FileName, out _))
        {
            MessageBox.Show(
                this,
                "File đã chọn không phải ảnh hợp lệ hoặc định dạng này không được Windows hỗ trợ. Hãy chọn PNG, JPG, JPEG, BMP hoặc GIF.",
                "Không thể mở ảnh",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return null;
        }

        return dialog.FileName;
    }

    private string CopyThemeAsset(string sourcePath)
    {
        return _resources.PreserveThemeAsset(sourcePath).RelativePath;
    }

    private void AddDecoration(string sourcePath, ThemeImageAnchorMode anchorMode, Point? dropPoint = null)
    {
        if (!TryLoadBitmap(sourcePath, out _))
        {
            MessageBox.Show(
                this,
                "File đã chọn không phải ảnh hợp lệ hoặc định dạng này không được Windows hỗ trợ. Sticker chưa được thêm.",
                "Không thể thêm sticker",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var metrics = GetCalendarMetrics();
        var calendarPoint = dropPoint ?? new Point(
            TimeColumnWidth + (3.1d * metrics.DayWidth),
            CanvasTopPadding + (750d - DayStartMinutes) * metrics.PixelsPerMinute);
        var calendarAnchor = GetCalendarAnchor(calendarPoint, metrics);
        var workspaceWidth = Math.Max(ScheduleWorkspace.ActualWidth, 1d);
        var workspaceHeight = Math.Max(ScheduleWorkspace.ActualHeight, 1d);
        var workspacePoint = dropPoint ?? new Point(workspaceWidth * 0.42d, workspaceHeight * 0.42d);
        var asset = CopyThemeAsset(sourcePath);
        var layer = new ThemeImageLayer
        {
            Name = System.IO.Path.GetFileNameWithoutExtension(sourcePath),
            AssetPath = asset,
            Placement = ThemeImagePlacement.AboveInterface,
            AnchorMode = anchorMode,
            AnchorDay = anchorMode == ThemeImageAnchorMode.Calendar ? calendarAnchor.Day : -1d,
            AnchorMinutes = anchorMode == ThemeImageAnchorMode.Calendar ? calendarAnchor.Minutes : -1d,
            X = anchorMode == ThemeImageAnchorMode.Calendar
                ? Math.Clamp(calendarPoint.X / metrics.Width, 0d, 1d)
                : Math.Clamp(workspacePoint.X / workspaceWidth, 0d, 0.82d),
            Y = anchorMode == ThemeImageAnchorMode.Calendar
                ? Math.Clamp(calendarPoint.Y / metrics.Height, 0d, 1d)
                : Math.Clamp(workspacePoint.Y / workspaceHeight, 0d, 0.76d),
            Width = 0.18d,
            Height = 0.24d,
            ZIndex = _theme.Layers.Count == 0 ? 1 : _theme.Layers.Max(item => item.ZIndex) + 1
        };
        _selectedLayerId = layer.Id;
        CommitThemeChange(_theme with { Layers = _theme.Layers.Append(layer).ToArray() });
        EditDecorationsCheck.IsChecked = true;
        _decorationEntryAnimationId = layer.Id;
        RenderDecorations();
    }

    private void EditSelectedDecorationButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_selectedLayerId is null)
        {
            return;
        }

        EditDecorationsCheck.IsChecked = true;
        RenderDecorations();
    }

    private void ReplaceDecorationButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!TryGetSelectedLayer(out var layer))
        {
            return;
        }

        var path = ChooseImage();
        if (path is null)
        {
            return;
        }

        var asset = CopyThemeAsset(path);
        UpdateLayer(layer.Id, item => item with
        {
            Name = System.IO.Path.GetFileNameWithoutExtension(path),
            AssetPath = asset
        });
        StatusText.Text = "Đã thay ảnh trong chế độ xem trước. Bấm Lưu theme để giữ thay đổi.";
    }

    private void DeleteDecorationButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_selectedLayerId is not Guid layerId)
        {
            return;
        }

        RemoveLayer(layerId);
        StatusText.Text = "Đã xóa ảnh/sticker trong chế độ xem trước. Bấm Lưu theme để giữ thay đổi.";
    }

    private bool TryGetSelectedLayer(out ThemeImageLayer layer)
    {
        layer = _selectedLayerId is Guid id
            ? _theme.Layers.FirstOrDefault(item => item.Id == id)!
            : null!;
        return layer is not null;
    }

    private void RemoveLayer(Guid layerId)
    {
        if (_theme.Layers.All(item => item.Id != layerId))
        {
            return;
        }

        var nextSelection = _theme.Layers
            .Where(item => item.Id != layerId)
            .OrderByDescending(item => item.ZIndex)
            .FirstOrDefault();
        CommitThemeChange(_theme with { Layers = _theme.Layers.Where(item => item.Id != layerId).ToArray() });
        _selectedLayerId = nextSelection?.Id;
        SetSelectedLayerControls();
        RenderDecorations();
    }

    private void RenderDecorations()
    {
        BehindDecorationCanvas.Children.Clear();
        AboveDecorationCanvas.Children.Clear();
        BackgroundDecorationCanvas.Children.Clear();
        CalendarBehindDecorationCanvas.Children.Clear();
        CalendarAboveDecorationCanvas.Children.Clear();
        var calendarMetrics = GetCalendarMetrics();
        SetCalendarSurfaceSize(calendarMetrics);
        var width = Math.Max(ScheduleWorkspace.ActualWidth, 1d);
        var height = Math.Max(ScheduleWorkspace.ActualHeight, 1d);
        Border? entryBorder = null;
        foreach (var layer in _theme.Layers.Where(item => item.IsVisible).OrderBy(item => item.ZIndex))
        {
            var assetPath = _resources.ResolveAssetPath(layer.AssetPath);
            if (!File.Exists(assetPath)) continue;
            if (!TryLoadBitmap(assetPath, out var layerBitmap) || layerBitmap is null)
            {
                continue;
            }
            var image = new Image
            {
                Source = layerBitmap,
                Stretch = layer.PreserveAspectRatio ? Stretch.Uniform : Stretch.Fill,
                Opacity = layer.Opacity,
                Tag = layer.Id,
                Cursor = EditDecorationsCheck.IsChecked == true && !layer.IsLocked ? Cursors.SizeAll : Cursors.Arrow,
                RenderTransformOrigin = new Point(0.5d, 0.5d),
                RenderTransform = new RotateTransform(layer.Rotation)
            };
            var isCalendarLayer = IsCalendarAnchored(layer);
            var targetWidth = isCalendarLayer ? calendarMetrics.Width : width;
            var targetHeight = isCalendarLayer ? calendarMetrics.Height : height;
            var layerWidth = Math.Max(30d, layer.Width * targetWidth);
            var layerHeight = Math.Max(30d, layer.Height * targetHeight);
            image.Width = layerWidth;
            image.Height = layerHeight;
            image.Clip = new RectangleGeometry(new Rect(
                layer.CropLeft * layerWidth,
                layer.CropTop * layerHeight,
                Math.Max(1d, (1d - layer.CropLeft - layer.CropRight) * layerWidth),
                Math.Max(1d, (1d - layer.CropTop - layer.CropBottom) * layerHeight)));
            var border = new Border
            {
                Width = layerWidth,
                Height = layerHeight,
                BorderBrush = _selectedLayerId == layer.Id
                    ? FindBrush("AccentBrush")
                    : Brushes.Transparent,
                BorderThickness = new Thickness(2d),
                CornerRadius = new CornerRadius(10d),
                Child = image,
                Tag = layer.Id,
                ContextMenu = CreateLayerContextMenu(layer)
            };
            border.MouseLeftButtonDown += Decoration_OnMouseLeftButtonDown;
            border.MouseMove += Decoration_OnMouseMove;
            border.MouseLeftButtonUp += Decoration_OnMouseLeftButtonUp;
            var canvas = isCalendarLayer
                ? layer.Placement == ThemeImagePlacement.AboveInterface ? CalendarAboveDecorationCanvas : CalendarBehindDecorationCanvas
                : layer.Placement switch
            {
                ThemeImagePlacement.AboveInterface => AboveDecorationCanvas,
                ThemeImagePlacement.Background => BackgroundDecorationCanvas,
                _ => BehindDecorationCanvas
            };
            if (isCalendarLayer)
            {
                var anchor = GetLayerAnchor(layer, calendarMetrics);
                var left = TimeColumnWidth + (anchor.Day * calendarMetrics.DayWidth);
                var top = CanvasTopPadding + ((anchor.Minutes - DayStartMinutes) * calendarMetrics.PixelsPerMinute);
                Canvas.SetLeft(border, Math.Clamp(left, 0d, Math.Max(0d, calendarMetrics.Width - layerWidth)));
                Canvas.SetTop(border, Math.Clamp(top, 0d, Math.Max(0d, calendarMetrics.Height - layerHeight)));
            }
            else
            {
                var canvasWidth = canvas == BackgroundDecorationCanvas ? Math.Max(RootGrid.ActualWidth, 1d) : width;
                var canvasHeight = canvas == BackgroundDecorationCanvas ? Math.Max(RootGrid.ActualHeight, 1d) : height;
                Canvas.SetLeft(border, layer.X * canvasWidth);
                Canvas.SetTop(border, layer.Y * canvasHeight);
            }
            Panel.SetZIndex(border, layer.ZIndex);
            canvas.Children.Add(border);
            if (layer.Id == _decorationEntryAnimationId)
            {
                entryBorder = border;
            }
        }

        LayersList.ItemsSource = _theme.Layers.OrderByDescending(layer => layer.ZIndex).ToArray();
        LayersList.SelectedItem = _selectedLayerId is null ? null : _theme.Layers.FirstOrDefault(layer => layer.Id == _selectedLayerId);
        var edit = EditDecorationsCheck.IsChecked == true;
        BehindDecorationCanvas.IsHitTestVisible = true;
        AboveDecorationCanvas.IsHitTestVisible = true;
        BackgroundDecorationCanvas.IsHitTestVisible = true;
        CalendarBehindDecorationCanvas.IsHitTestVisible = true;
        CalendarAboveDecorationCanvas.IsHitTestVisible = true;
        UpdateDecorationActionState();
        if (entryBorder is not null)
        {
            _decorationEntryAnimationId = null;
            if (edit)
            {
                AnimateNewDecoration(entryBorder);
            }
        }
    }

    private static void AnimateNewDecoration(Border border)
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            return;
        }

        var scale = new ScaleTransform(0.94d, 0.94d);
        border.RenderTransformOrigin = new Point(0.5d, 0.5d);
        border.RenderTransform = scale;
        border.Opacity = 0d;
        var duration = new Duration(TimeSpan.FromMilliseconds(180d));
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(0d, 1d, duration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };
        var scaleX = new DoubleAnimation(0.94d, 1d, duration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };
        var scaleY = new DoubleAnimation(0.94d, 1d, duration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };
        scaleX.Completed += (_, _) =>
        {
            border.Opacity = 1d;
            border.RenderTransform = null;
        };
        border.BeginAnimation(UIElement.OpacityProperty, fade);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
    }

    private ContextMenu CreateLayerContextMenu(ThemeImageLayer layer)
    {
        var menu = new ContextMenu();
        menu.Items.Add(MenuItem("Đưa xuống dưới UI", () => UpdateLayer(layer.Id, item => item with { Placement = ThemeImagePlacement.BehindInterface })));
        menu.Items.Add(MenuItem("Đưa lên trên UI", () => UpdateLayer(layer.Id, item => item with { Placement = ThemeImagePlacement.AboveInterface })));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem("Xoay trái 15°", () => UpdateLayer(layer.Id, item => item with { Rotation = item.Rotation - 15d })));
        menu.Items.Add(MenuItem("Xoay phải 15°", () => UpdateLayer(layer.Id, item => item with { Rotation = item.Rotation + 15d })));
        menu.Items.Add(MenuItem("Cắt 5% mỗi cạnh", () => UpdateLayer(layer.Id, item => item with
        {
            CropLeft = Math.Min(0.4d, item.CropLeft + 0.05d),
            CropTop = Math.Min(0.4d, item.CropTop + 0.05d),
            CropRight = Math.Min(0.4d, item.CropRight + 0.05d),
            CropBottom = Math.Min(0.4d, item.CropBottom + 0.05d)
        })));
        menu.Items.Add(MenuItem("Bỏ cắt ảnh", () => UpdateLayer(layer.Id, item => item with
        {
            CropLeft = 0d,
            CropTop = 0d,
            CropRight = 0d,
            CropBottom = 0d
        })));
        menu.Items.Add(MenuItem("Đưa lên một lớp", () => UpdateLayer(layer.Id, item => item with { ZIndex = item.ZIndex + 1 })));
        menu.Items.Add(MenuItem("Đưa xuống một lớp", () => UpdateLayer(layer.Id, item => item with { ZIndex = item.ZIndex - 1 })));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItem(layer.IsLocked ? "Mở khóa" : "Khóa ảnh", () => UpdateLayer(layer.Id, item => item with { IsLocked = !item.IsLocked })));
        menu.Items.Add(MenuItem("Xóa ảnh", () => RemoveLayer(layer.Id)));
        return menu;
    }

    private static MenuItem MenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private void UpdateLayer(Guid id, Func<ThemeImageLayer, ThemeImageLayer> update)
    {
        CommitThemeChange(_theme with { Layers = _theme.Layers.Select(layer => layer.Id == id ? update(layer) : layer).ToArray() });
        RenderDecorations();
    }

    private void Decoration_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { Tag: Guid id }) return;
        var layer = _theme.Layers.First(item => item.Id == id);
        var wasSelected = _selectedLayerId == id;
        _dragMoved = false;
        _toggleSelectionOnMouseUp = false;

        if (wasSelected && (EditDecorationsCheck.IsChecked != true || layer.IsLocked))
        {
            _selectedLayerId = null;
            SetSelectedLayerControls();
            RenderDecorations();
            e.Handled = true;
            return;
        }

        _selectedLayerId = id;
        SetSelectedLayerControls();
        if (EditDecorationsCheck.IsChecked != true || layer.IsLocked)
        {
            RenderDecorations();
            e.Handled = true;
            return;
        }

        _dragLayerId = id;
        _dragMoved = false;
        _toggleSelectionOnMouseUp = wasSelected;
        var isCalendarLayer = IsCalendarAnchored(layer);
        _dragStart = e.GetPosition(isCalendarLayer ? CalendarZoomHost : ScheduleWorkspace);
        _dragStartX = layer.X;
        _dragStartY = layer.Y;
        if (isCalendarLayer)
        {
            var anchor = GetLayerAnchor(layer, GetCalendarMetrics());
            _dragStartAnchorDay = anchor.Day;
            _dragStartAnchorMinutes = anchor.Minutes;
        }
        ((Border)sender).CaptureMouse();
        e.Handled = true;
        RenderDecorations();
    }

    private void Decoration_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragLayerId is null || e.LeftButton != MouseButtonState.Pressed) return;
        var layer = _theme.Layers.FirstOrDefault(item => item.Id == _dragLayerId);
        if (layer is null) return;
        var isCalendarLayer = IsCalendarAnchored(layer);
        var point = e.GetPosition(isCalendarLayer ? CalendarZoomHost : ScheduleWorkspace);
        if (!_dragMoved)
        {
            var delta = point - _dragStart;
            if (delta.Length < 3d)
            {
                return;
            }

            _dragMoved = true;
        }

        var metrics = GetCalendarMetrics();
        if (isCalendarLayer)
        {
            var dx = (point.X - _dragStart.X) / Math.Max(metrics.DayWidth, 1d);
            var dy = (point.Y - _dragStart.Y) / Math.Max(metrics.PixelsPerMinute, 0.001d);
            var layerWidth = Math.Max(30d, layer.Width * metrics.Width);
            var layerHeight = Math.Max(30d, layer.Height * metrics.Height);
            var maxDay = Math.Max(0d, ((metrics.Width - layerWidth) - TimeColumnWidth) / Math.Max(metrics.DayWidth, 1d));
            var maxMinutes = Math.Max((double)DayStartMinutes, DayEndMinutes - (layerHeight / Math.Max(metrics.PixelsPerMinute, 0.001d)));
            var nextDay = Math.Clamp(_dragStartAnchorDay + dx, 0d, Math.Min(6.99d, maxDay));
            var nextMinutes = Math.Clamp(_dragStartAnchorMinutes + dy, DayStartMinutes, maxMinutes);
            var left = TimeColumnWidth + (nextDay * metrics.DayWidth);
            var top = CanvasTopPadding + ((nextMinutes - DayStartMinutes) * metrics.PixelsPerMinute);
            UpdateLayerWithoutRender(_dragLayerId.Value, item => item with
            {
                AnchorMode = ThemeImageAnchorMode.Calendar,
                AnchorDay = nextDay,
                AnchorMinutes = nextMinutes,
                X = Math.Clamp(left / metrics.Width, 0d, Math.Max(0d, 1d - item.Width)),
                Y = Math.Clamp(top / metrics.Height, 0d, Math.Max(0d, 1d - item.Height))
            });
        }
        else
        {
            var dx = (point.X - _dragStart.X) / Math.Max(ScheduleWorkspace.ActualWidth, 1d);
            var dy = (point.Y - _dragStart.Y) / Math.Max(ScheduleWorkspace.ActualHeight, 1d);
            UpdateLayerWithoutRender(_dragLayerId.Value, item => item with
            {
                AnchorMode = ThemeImageAnchorMode.Workspace,
                AnchorDay = -1d,
                AnchorMinutes = -1d,
                X = Math.Clamp(_dragStartX + dx, 0d, Math.Max(0d, 1d - item.Width)),
                Y = Math.Clamp(_dragStartY + dy, 0d, Math.Max(0d, 1d - item.Height))
            });
        }
        if (sender is Border border)
        {
            var currentLayer = _theme.Layers.First(item => item.Id == _dragLayerId);
            if (IsCalendarAnchored(currentLayer))
            {
                var anchor = GetLayerAnchor(currentLayer, metrics);
                Canvas.SetLeft(border, Math.Clamp(TimeColumnWidth + (anchor.Day * metrics.DayWidth), 0d, Math.Max(0d, metrics.Width - border.Width)));
                Canvas.SetTop(border, Math.Clamp(CanvasTopPadding + ((anchor.Minutes - DayStartMinutes) * metrics.PixelsPerMinute), 0d, Math.Max(0d, metrics.Height - border.Height)));
            }
            else
            {
                Canvas.SetLeft(border, layer.X * ScheduleWorkspace.ActualWidth);
                Canvas.SetTop(border, layer.Y * ScheduleWorkspace.ActualHeight);
            }
        }
    }

    private void Decoration_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border border) border.ReleaseMouseCapture();
        var shouldClearSelection = _toggleSelectionOnMouseUp
            && !_dragMoved
            && _dragLayerId is Guid layerId
            && _selectedLayerId == layerId;
        _dragLayerId = null;
        _dragMoved = false;
        _toggleSelectionOnMouseUp = false;
        if (shouldClearSelection)
        {
            _selectedLayerId = null;
            SetSelectedLayerControls();
            RenderDecorations();
        }
    }

    private void UpdateLayerWithoutRender(Guid id, Func<ThemeImageLayer, ThemeImageLayer> update) =>
        _theme = _theme with { Layers = _theme.Layers.Select(layer => layer.Id == id ? update(layer) : layer).ToArray() };

    private void EditDecorationsCheck_OnChanged(object sender, RoutedEventArgs e) => RenderDecorations();

    private void LayersList_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isApplyingTheme || LayersList.SelectedItem is not ThemeImageLayer layer) return;
        _selectedLayerId = layer.Id;
        SetSelectedLayerControls();
        RenderDecorations();
    }

    private void SelectedLayerOpacitySlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isApplyingTheme || _selectedLayerId is null) return;
        UpdateLayer(_selectedLayerId.Value, item => item with { Opacity = e.NewValue });
    }

    private void LayerPlacementCombo_OnChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isApplyingTheme || _selectedLayerId is null || LayerPlacementCombo.SelectedItem is not ComboBoxItem item
                             || !Enum.TryParse<ThemeImagePlacement>(item.Tag?.ToString(), out var placement))
        {
            return;
        }

        UpdateLayer(_selectedLayerId.Value, layer => layer with { Placement = placement });
    }

    private void SelectedLayerSizeSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isApplyingTheme || _selectedLayerId is null) return;
        UpdateLayer(_selectedLayerId.Value, layer => layer with
        {
            Width = e.NewValue,
            Height = Math.Clamp(e.NewValue * (layer.Height / Math.Max(layer.Width, 0.001d)), 0.03d, 1d),
            X = Math.Clamp(layer.X, 0d, Math.Max(0d, 1d - e.NewValue)),
            Y = Math.Clamp(layer.Y, 0d, Math.Max(0d, 1d - layer.Height))
        });
    }

    private void SelectedLayerRotationSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isApplyingTheme || _selectedLayerId is null) return;
        UpdateLayer(_selectedLayerId.Value, layer => layer with { Rotation = e.NewValue });
    }

    private void SetSelectedLayerControls()
    {
        var wasApplying = _isApplyingTheme;
        _isApplyingTheme = true;
        try
        {
            var layer = _selectedLayerId is null
                ? null
                : _theme.Layers.FirstOrDefault(item => item.Id == _selectedLayerId);
            if (_selectedLayerId is not null && layer is null)
            {
                _selectedLayerId = null;
            }

            var hasSelection = layer is not null;
            EditSelectedDecorationButton.IsEnabled = hasSelection;
            ReplaceDecorationButton.IsEnabled = hasSelection;
            DeleteDecorationButton.IsEnabled = hasSelection;
            LayerPlacementCombo.IsEnabled = hasSelection;
            SelectedLayerOpacitySlider.IsEnabled = hasSelection;
            SelectedLayerSizeSlider.IsEnabled = hasSelection;
            SelectedLayerRotationSlider.IsEnabled = hasSelection;
            SelectedLayerOpacitySlider.Value = layer?.Opacity ?? 1d;
            SelectedLayerSizeSlider.Value = layer?.Width ?? 0.2d;
            SelectedLayerRotationSlider.Value = layer?.Rotation ?? 0d;
            LayerPlacementCombo.SelectedIndex = layer?.Placement switch
            {
                ThemeImagePlacement.AboveInterface => 1,
                ThemeImagePlacement.Background => 2,
                _ => 0
            };
        }
        finally
        {
            _isApplyingTheme = wasApplying;
        }

        UpdateBackgroundActionState();
    }

    private void UpdateDecorationActionState()
    {
        var hasSelection = _selectedLayerId is Guid id && _theme.Layers.Any(item => item.Id == id);
        EditSelectedDecorationButton.IsEnabled = hasSelection;
        ReplaceDecorationButton.IsEnabled = hasSelection;
        DeleteDecorationButton.IsEnabled = hasSelection;
    }

    private void UpdateBackgroundActionState()
    {
        ClearBackgroundButton.IsEnabled = HasCustomBackground(_theme);
    }

    private static bool HasCustomBackground(UiThemeDefinition theme) =>
        theme.BackgroundKind != ThemeBackgroundKind.SolidColor
        || !string.Equals(theme.BackgroundValue, UiThemeDefinition.Default.BackgroundValue, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(theme.SecondaryBackgroundValue, UiThemeDefinition.Default.SecondaryBackgroundValue, StringComparison.OrdinalIgnoreCase)
        || theme.BackgroundBlur > 0d
        || Math.Abs(theme.BackgroundBrightness - 1d) > 0.001d
        || theme.BackgroundOverlayOpacity > UiThemeDefinition.Default.BackgroundOverlayOpacity;

    private async void SaveThemeButton_OnClick(object sender, RoutedEventArgs e)
    {
        var theme = MigrateLegacyCalendarAnchors((_theme with { CalendarZoom = _calendarZoom }).Normalize());
        try
        {
            await _store.SaveThemeAsync(theme);
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"Không lưu được giao diện.\n\n{exception.Message}", "Lỗi lưu giao diện", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _theme = theme;
        _themeEditingSnapshot = null;
        _themeUndo.Clear();
        _themeRedo.Clear();
        _isThemeEditing = false;
        CleanupUnusedThemeAssets(theme);
        _selectedLayerId = null;
        _dragLayerId = null;
        _dragMoved = false;
        _toggleSelectionOnMouseUp = false;
        EditDecorationsCheck.IsChecked = false;
        CloseCustomizationInspector();
        RenderDecorations();
        StatusText.Text = "Đã lưu giao diện; dữ liệu lịch không bị thay đổi.";
    }

    private void CleanupUnusedThemeAssets(UiThemeDefinition theme)
    {
        // A corrupt persisted theme may still reference assets that cannot be
        // parsed. Never garbage-collect those files until the user explicitly
        // saves a replacement theme.
        if (_store.ThemeNeedsRecovery)
        {
            return;
        }

        var assetsDirectory = System.IO.Path.Combine(_dataRoot, "ThemeAssets");
        ThemeAssetReferenceService.CleanupUnusedAssets(assetsDirectory, _dataRoot, theme);
        _resources.PruneMissingResources();
    }

    private void ResetThemeButton_OnClick(object sender, RoutedEventArgs e)
    {
        CommitThemeChange(UiThemeDefinition.Default);
        StatusText.Text = "Đã khôi phục theme mặc định trong chế độ xem trước.";
    }

    private async void ExportThemeButton_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "IUH theme (*.iuhtheme)|*.iuhtheme", FileName = "iuh-schedule-theme.iuhtheme" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await ThemePackageService.ExportAsync(_resources.ResolveThemeAssets((_theme with { CalendarZoom = _calendarZoom }).Normalize()), dialog.FileName);
            StatusText.Text = "Đã xuất theme. Dữ liệu lịch không nằm trong file theme.";
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"Không xuất được theme.\n\n{exception.Message}", "Lỗi xuất theme", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ImportThemeButton_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "IUH theme (*.iuhtheme)|*.iuhtheme" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var imported = await ThemePackageService.ImportAsync(
                dialog.FileName,
                _resources.ImportedThemesDirectory);
            var adopted = _resources.AdoptThemeAssets(imported.Normalize());
            _calendarZoom = Math.Clamp(adopted.CalendarZoom, CalendarZoomMinimum, CalendarZoomMaximum);
            CommitThemeChange(adopted);
            StatusText.Text = "Đã nhập theme trong chế độ xem trước; dữ liệu lịch giữ nguyên.";
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "Không nhập được theme", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RootGrid_OnDragOver(object sender, DragEventArgs e)
    {
        var files = GetImageFiles(e);
        if (EditDecorationsCheck.IsChecked != true || files.Length == 0)
        {
            HideDropZoneIndicators();
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        SetDropZone(IsCalendarDropTarget() ? ThemeImageAnchorMode.Calendar : ThemeImageAnchorMode.Workspace);
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void RootGrid_OnDrop(object sender, DragEventArgs e)
    {
        var mode = _dropAnchorMode ?? (IsCalendarDropTarget() ? ThemeImageAnchorMode.Calendar : ThemeImageAnchorMode.Workspace);
        HandleImageDrop(e, mode);
    }

    private void CalendarScrollViewer_OnDragOver(object sender, DragEventArgs e)
    {
        var files = GetImageFiles(e);
        if (EditDecorationsCheck.IsChecked != true || files.Length == 0)
        {
            HideDropZoneIndicators();
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        SetDropZone(ThemeImageAnchorMode.Calendar);
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void CalendarScrollViewer_OnDrop(object sender, DragEventArgs e)
    {
        HandleImageDrop(e, ThemeImageAnchorMode.Calendar);
    }

    private bool IsCalendarDropTarget() => CalendarScrollViewer.IsMouseOver || CalendarHeaderScrollViewer.IsMouseOver;

    private void RootGrid_OnDragLeave(object sender, DragEventArgs e)
    {
        if (!RootGrid.IsMouseOver)
        {
            HideDropZoneIndicators();
        }
    }

    private void HandleImageDrop(DragEventArgs e, ThemeImageAnchorMode mode)
    {
        if (EditDecorationsCheck.IsChecked != true)
        {
            HideDropZoneIndicators();
            e.Handled = true;
            return;
        }

        var files = GetImageFiles(e);
        if (files.Length == 0)
        {
            HideDropZoneIndicators();
            e.Handled = true;
            return;
        }

        var point = mode == ThemeImageAnchorMode.Calendar
            ? e.GetPosition(CalendarZoomHost)
            : e.GetPosition(ScheduleWorkspace);
        foreach (var file in files)
        {
            AddDecoration(file, mode, point);
        }

        HideDropZoneIndicators();
        e.Handled = true;
    }

    private static string[] GetImageFiles(DragEventArgs e) => e.Data.GetData(DataFormats.FileDrop) is string[] files
        ? files.Where(IsImageFile).ToArray()
        : [];

    private void SetDropZone(ThemeImageAnchorMode mode)
    {
        _dropAnchorMode = mode;
        CalendarDropZoneIndicator.Visibility = mode == ThemeImageAnchorMode.Calendar ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceDropZoneIndicator.Visibility = mode == ThemeImageAnchorMode.Workspace ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HideDropZoneIndicators()
    {
        _dropAnchorMode = null;
        CalendarDropZoneIndicator.Visibility = Visibility.Collapsed;
        WorkspaceDropZoneIndicator.Visibility = Visibility.Collapsed;
    }

    private static bool IsImageFile(string path) => new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif" }
        .Contains(System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private void SetBusy(bool busy, string? text = null)
    {
        BusyOverlay.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(text)) BusyText.Text = text;
    }

    private static DateOnly GetWeekStart(DateOnly date)
    {
        var offset = ((int)date.DayOfWeek + 6) % 7;
        return date.AddDays(-offset);
    }

    private static (Color Background, Color Border, Color Foreground) GetPalette(ScheduleEventType type) => type switch
    {
        ScheduleEventType.Online => (ToColor("#DCEEFF"), ToColor("#67A8E4"), ToColor("#0D4F8A")),
        ScheduleEventType.Practice => (ToColor("#DDF5E6"), ToColor("#62B782"), ToColor("#185D38")),
        ScheduleEventType.Exam => (ToColor("#FFF3B8"), ToColor("#D9AD15"), ToColor("#654D00")),
        _ => (ToColor("#E9EEF4"), ToColor("#B7C2CF"), ToColor("#314153"))
    };

    private static string GetTypeName(ScheduleEventType type) => type switch
    {
        ScheduleEventType.Online => "Học online",
        ScheduleEventType.Practice => "Thực hành",
        ScheduleEventType.Exam => "Thi",
        _ => "Học thường"
    };

    private static Color ToColor(string value) => (Color)ColorConverter.ConvertFromString(value)!;

    private static Color WithAlpha(Color color, double opacity) => Color.FromArgb(
        ToAlpha(opacity), color.R, color.G, color.B);

    private void UpdateContrastWarning(UiThemeDefinition theme)
    {
        if (ContrastWarningText is null) return;
        var warn = theme.AppOpacity < 0.65d
            || theme.CalendarOpacity < 0.55d
            || theme.CardOpacity < 0.72d
            || theme.GridLineOpacity < 0.2d;
        try
        {
            if (theme.BackgroundKind != ThemeBackgroundKind.Image)
            {
                var color = ToColor(theme.BackgroundValue);
                var luminance = ((0.2126d * color.R) + (0.7152d * color.G) + (0.0722d * color.B)) / 255d;
                warn |= theme.CalendarOpacity < 0.8d && luminance < 0.25d;
            }
            else
            {
                warn |= theme.CalendarOpacity < 0.78d && theme.CalendarOverlayOpacity < 0.12d;
            }
        }
        catch
        {
            warn = true;
        }

        ContrastWarningText.Visibility = warn ? Visibility.Visible : Visibility.Collapsed;
    }

    private Brush FindBrush(string key) => (Brush)FindResource(key);

    private static BitmapImage LoadBitmap(string path)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.UriSource = new Uri(path, UriKind.Absolute);
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static bool TryLoadBitmap(string path, out BitmapImage? bitmap)
    {
        try
        {
            bitmap = LoadBitmap(path);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException
            or NotSupportedException
            or ArgumentException
            or System.Runtime.InteropServices.COMException)
        {
            bitmap = null;
            return false;
        }
    }

    public void Dispose()
    {
        DisposeTrayIcon();
        GC.SuppressFinalize(this);
    }
}
