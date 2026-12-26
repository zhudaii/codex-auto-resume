using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Forms.Integration;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MessageBox = System.Windows.MessageBox;
using Path = System.IO.Path;

namespace CodexAutoResume;

internal sealed partial class StatusForm : Window
{
    private readonly Runner _runner;
    private readonly AppSettings _settings;
    private readonly string _appearancePath;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private PersistentState? _lastView;
    private DateTime _localDay;
    private SessionRow[] _rows = [];
    private bool _ready, _history, _closing, _day, _switching, _replacing;
    private string? _detailKey, _overviewKey, _historyKey;
    internal event Action<bool>? ThemeChanged;
    private long _copyUntil, _refreshUntil, _nextStartupRead;
    private DateTime? _priorQuotaRead;

    internal sealed record Shown(SessionRow Row, Brush Ink, Brush Soft, Geometry Symbol, string Third, string Fourth)
    {
        public string Description => Row.Description;
    }

    private SessionRow? Selected => (Sessions.SelectedItem as Shown)?.Row;
    internal IntPtr Handle => new WindowInteropHelper(this).Handle;
    internal bool IsDisposed { get; private set; }

    public StatusForm(Runner runner, AppSettings settings, string dataDir)
    {
        _runner = runner;
        _settings = settings;
        _appearancePath = Path.Combine(dataDir, "theme.txt");
        // This mostly static scene uses substantially less private memory without a persistent GPU surface.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        Width = Math.Clamp(workArea.Width - 48, MinWidth, Width);
        Height = Math.Clamp(workArea.Height - 36, MinHeight, Height);
        // The existing tray owns the message loop. Route WPF keyboard input without a second UI thread.
        ElementHost.EnableModelessKeyboardInterop(this);
        Icon = Imaging.CreateBitmapSourceFromHIcon(AppDesign.Icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        _timer.Tick += (_, _) => RefreshUi();
        VersionNumber.Text = "v" + Runner.AppVersion;
        Logs.ToolTip = _settings.LogDir;
        Scope.Visibility = CommandLine.ScopeThreadId == null ? Visibility.Visible : Visibility.Collapsed;
        Startup.Visibility = CommandLine.ScopeThreadId == null ? Visibility.Visible : Visibility.Collapsed;
        Startup.IsEnabled = AutoStartRegistry.CanChange;
        _ready = true;
        SetDay(Appearance.IsDay(dataDir));
        Adapt();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        int rounded = 2;
        DwmSetWindowAttribute(Handle, 33, ref rounded, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE
    }

    private Brush ColorFor(string name) => (Brush)FindResource(name);
    private Geometry Glyph(string name) => (Geometry)FindResource(name);

    private void SetDay(bool day)
    {
        _day = day;
        DashboardPalette.Apply(Resources, day);
        Landscape.Day = day;
        ThemeChanged?.Invoke(day);
        ThemeSymbol.Data = Glyph(day ? "Moon" : "Sun");
        Theme.ToolTip = day ? "切换到深色" : "切换到浅色";
        AutomationProperties.SetName(Theme, (string)Theme.ToolTip);
        _lastView = null;
        _rows = [];
        RefreshUi();
    }

    private void ThemeClick(object sender, RoutedEventArgs e)
    {
        SetDay(!_day);
        try { AtomicFile.WriteAllText(_appearancePath, _day ? "light" : "dark"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notify("本次已切换主题。无法保存外观偏好，下次会使用原主题。");
        }
    }

    private void SizeUpdated(object sender, SizeChangedEventArgs e) => Adapt();

    private void Adapt()
    {
        if (!_ready) return;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        double w = ActualWidth > 0 ? ActualWidth : Width;
        bool small = h < 635;
        HeroHeight.Height = new GridLength(small ? 128 : 158);
        Landscape.Height = small ? 219 : 250;
        MeterHeight.Height = new GridLength(small ? 110 : 124);
        ToolsHeight.Height = new GridLength(small ? 54 : 68);
        Headline.FontSize = small ? 25 : 29;
        Hero.MaxWidth = Math.Clamp(w * .475, 330, 540);
        Pause.Margin = new Thickness(0, small ? 10 : 17, 0, 0);
        SearchBox.Width = w < 870 ? 152 : 188;
    }

    private void WindowChanged(object? sender, EventArgs e)
    {
        if (!_ready) return;
        var max = WindowState == WindowState.Maximized;
        WindowRoot.Margin = max ? new Thickness(SystemParameters.WindowResizeBorderThickness.Left + 4) : default;
        MaximizeSymbol.Data = Glyph(max ? "Restore" : "Max");
        Maximize.ToolTip = max ? "向下还原" : "最大化";
        AutomationProperties.SetName(Maximize, (string)Maximize.ToolTip);
        UpdateTimer();
    }

    private void ShownChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateTimer();

    private void UpdateTimer()
    {
        if (!_ready) return;
        _timer.IsEnabled = IsVisible && WindowState != WindowState.Minimized;
        if (_timer.IsEnabled) { _nextStartupRead = 0; RefreshUi(); }
    }

    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void DismissClick(object sender, RoutedEventArgs e) => Hide();
    private void LogsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_settings.LogDir);
            Process.Start(new ProcessStartInfo(_settings.LogDir) { UseShellExecute = true });
        }
        catch { Notify("无法打开日志目录。"); }
    }

    private void StartupClick(object sender, RoutedEventArgs e)
    {
        if (!AutoStartRegistry.SetEnabled(Startup.IsChecked == true)) Notify("无法写入当前用户的登录启动项。");
        Startup.IsChecked = AutoStartRegistry.IsEnabled();
    }

    private void PauseClick(object sender, RoutedEventArgs e)
    {
        if (!_runner.GetSnapshot().ObserveOnly && !CommandLine.NoAutoResume)
            _runner.RequestPause(!_runner.GetSnapshot().Paused);
    }

    private void RefreshClick(object sender, RoutedEventArgs e)
    {
        if (!Refresh.IsEnabled) return;
        _priorQuotaRead = _runner.GetSnapshot().Limits?.ReadAtUtc;
        _runner.RequestImmediateRefresh();
        _refreshUntil = Environment.TickCount64 + 12000;
        Refresh.IsEnabled = false;
        Refresh.ToolTip = "正在复核官方额度";
        if (SystemParameters.ClientAreaAnimation)
        {
            var rotation = new RotateTransform(0, 12, 12);
            RefreshSymbol.RenderTransform = rotation;
            rotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(750))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
                FillBehavior = FillBehavior.Stop
            });
        }
    }

    private void ChangeTab(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _history = HistoryTab.IsChecked == true;
        TimeColumn.Text = _history ? "额度窗口" : "最近活动";
        ActionColumn.Text = _history ? "续跑次数" : "下一步";
        _lastView = null;
        _rows = [];
        RefreshUi();
    }

    private void FilterChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        var blank = Search.Text.Length == 0;
        Placeholder.Visibility = blank ? Visibility.Visible : Visibility.Collapsed;
        Clear.Visibility = blank ? Visibility.Collapsed : Visibility.Visible;
        ShowRows(_runner.GetSnapshot());
    }

    private void ClearClick(object sender, RoutedEventArgs e) { Search.Clear(); Search.Focus(); }

    private void OnKeys(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_detailKey != null) CloseSheet();
            else if (Search.Text.Length > 0) Search.Clear();
            else Hide();
        }
        else if (_detailKey != null) return;
        else if (e.Key == Key.F5) RefreshClick(this, e);
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.F or Key.K)
        {
            Search.Focus();
            Search.SelectAll();
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Tab)
            (_history ? SessionsTab : HistoryTab).IsChecked = true;
        else if (e.Key == Key.Enter && (Sessions.IsKeyboardFocusWithin || Search.IsKeyboardFocusWithin) &&
            Keyboard.FocusedElement is not Button && Selected != null) ShowDetails(Selected);
        else return;
        e.Handled = true;
    }

    private void UpdateCapacity(RateWindow? w, bool five, DateTime utc)
    {
        var meter = five ? FiveMeter : WeekMeter;
        var label = five ? FiveNumber : WeekNumber;
        var percent = five ? FivePercent : WeekPercent;
        var reset = five ? FiveReset : WeekReset;
        var clock = five ? FiveTime : WeekTime;
        var card = five ? FiveCard : WeekCard;
        var remaining = QuotaPanel.Remaining(w);
        var color = ColorFor(remaining <= 15 ? "Warning" : five ? "Accent" : "Blue");
        var after = w?.ResetsAtUtc;
        label.Text = remaining?.ToString("0.#") ?? "—";
        percent.Visibility = remaining == null ? Visibility.Collapsed : Visibility.Visible;
        label.Foreground = percent.Foreground = color;
        reset.Text = after == null ? "重置时间待确认" : Dashboard.When(after, true) + " 重置";
        clock.Text = QuotaPanel.Countdown(after, utc);
        meter.Update(remaining, ColorFor("Track"), remaining <= 15 ? color : ColorFor(five ? "FiveFill" : "WeekFill"));
        card.ToolTip = remaining == null ? "暂未获取此窗口的有效用量" : $"已使用 {w!.UsedPercent:0.#}%  ·  {reset.Text}";
    }

    internal void RefreshStartup()
    {
        _nextStartupRead = 0;
        RefreshUi();
    }

    public void RefreshUi()
    {
        if (!_ready || IsDisposed) return;
        var state = _runner.GetSnapshot();
        var now = DateTime.UtcNow;
        long tick = Environment.TickCount64;
        if (_refreshUntil != 0 && (state.Limits?.ReadAtUtc != _priorQuotaRead || state.LastError != null || tick >= _refreshUntil))
        {
            _refreshUntil = 0;
            _lastView = null;
            Refresh.IsEnabled = true;
        }
        if (_copyUntil != 0 && tick >= _copyUntil)
        {
            _copyUntil = 0;
            CopySymbol.Data = Glyph("Copy");
        }
        if (tick >= _nextStartupRead)
        {
            Startup.IsChecked = AutoStartRegistry.IsEnabled();
            _nextStartupRead = tick + 10000;
        }
        var five = QuotaPanel.Find(state.Limits, 300);
        var week = QuotaPanel.Find(state.Limits, 10080);
        if (ReferenceEquals(_lastView, state) && _localDay == DateTime.Today)
        {
            FiveTime.Text = QuotaPanel.Countdown(five?.ResetsAtUtc, now);
            WeekTime.Text = QuotaPanel.Countdown(week?.ResetsAtUtc, now);
            return;
        }

        _lastView = state;
        _localDay = DateTime.Today;
        UpdateCapacity(five, true, now);
        UpdateCapacity(week, false, now);
        var history = Dashboard.History(state);
        var banner = Dashboard.Describe(state, history, now);
        Headline.Text = banner.Title;
        Landscape.Lit = banner.Lit;
        Halo.Fill = Indicator.Fill = ColorFor(banner.Tone);
        Explanation.Text = banner.Note;
        Explanation.ToolTip = banner.Note;
        Pause.IsEnabled = !state.ObserveOnly && !CommandLine.NoAutoResume;
        PauseLabel.Text = state.ObserveOnly ? "只读监控" : state.Paused ? "恢复自动续跑" : "暂停自动续跑";
        AutomationProperties.SetName(Pause, PauseLabel.Text);
        PauseSymbol.Data = Glyph(state.Paused ? "Play" : "Pause");

        var plan = state.Limits?.PlanType;
        Account.Text = string.IsNullOrWhiteSpace(plan) ? "ChatGPT" :
            "ChatGPT " + char.ToUpperInvariant(plan[0]) + plan[1..].Replace('_', ' ');
        Account.MaxWidth = 158;
        ConnectionText.Text = state.Connected ? "Codex 已连接" : "等待连接";
        Online.Fill = ColorFor(state.Connected ? "Accent" : "Warning");
        LastScan.Text = state.LastScanUtc is DateTime scan ? $"上次扫描 {scan.ToLocalTime():HH:mm:ss}" : "尚未扫描";
        var readAt = state.Limits?.ReadAtUtc.ToLocalTime().ToString("HH:mm:ss") ?? "尚未获取";
        Connection.ToolTip = $"Codex {state.CodexVersion ?? "正在检测"}  ·  额度更新 {readAt}";
        if (Refresh.IsEnabled) Refresh.ToolTip = $"刷新额度  ·  F5\n上次获取 {readAt}";

        SessionCount.Text = state.MonitoredCount.ToString();
        SessionsTab.ToolTip = state.MonitoredCount > 100 ? "列表显示最近 100 个会话和全部待处理任务，监控范围不变" :
            state.ScopeThreadId == null ? $"监控最近 {_settings.ResumeLookbackHours} 小时的桌面会话" :
            $"单会话监控  ·  {Dashboard.ShortId(state.ScopeThreadId)}";
        HistoryCount.Text = history.Length.ToString();
        var next = Dashboard.Rows(state, history, _history);
        if (!_rows.SequenceEqual(next) || Sessions.ItemsSource == null ||
            (next.Length == 0 && Sessions.Items.Count > 0))
        {
            _rows = next;
            ShowRows(state);
        }
        else { UpdateEmpty(state); UpdateActions(state); }
    }

    private Shown Display(SessionRow row) => new(row, ColorFor(row.Tone), ColorFor(row.Tone + "Soft"),
        Glyph(row.Icon), _history ? row.Limit : row.Recent, _history ? row.Started + " 次" : row.Next);

    private void ShowRows(PersistentState state)
    {
        string filter = Search.Text.Trim();
        var items = _rows.Where(r => r.Matches(filter)).Select(Display).ToArray();
        string? selected = _history ? _historyKey : _overviewKey;
        var scroll = FindScroll(Sessions);
        var position = scroll?.VerticalOffset ?? 0;
        _replacing = true;
        try
        {
            Sessions.ItemsSource = items;
            Sessions.SelectedItem = items.FirstOrDefault(i => i.Row.Key == selected) ?? items.FirstOrDefault();
            scroll?.ScrollToVerticalOffset(position);
        }
        finally { _replacing = false; }
        RememberSelection();
        UpdateEmpty(state);
        UpdateActions(state);
    }

    private static ScrollViewer? FindScroll(DependencyObject element)
    {
        if (element is ScrollViewer bar) return bar;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindScroll(VisualTreeHelper.GetChild(element, i)) is { } found) return found;
        return null;
    }

    private void UpdateEmpty(PersistentState state)
    {
        Empty.Visibility = Sessions.Items.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (Sessions.Items.Count > 0) return;
        bool filtering = Search.Text.Trim().Length > 0;
        EmptyIcon.Data = Glyph(filtering ? "Search" : _history ? "Clock" : "Message");
        EmptyTitle.Text = filtering ? "没有匹配的会话" : _history ? "暂无续跑记录" :
            !state.Connected ? "正在连接桌面端" : "暂无可监控的会话";
        EmptyHint.Text = filtering ? "尝试搜索标题、工作目录或会话编号" :
            _history ? "因额度中断的任务和接续结果会出现在这里" :
            state.ScopeThreadId != null ? "请检查指定会话是否已归档，或切回全部会话" :
            $"显示最近 {_settings.ResumeLookbackHours} 小时的桌面会话，已排队任务会持续跟踪";
    }

    private void RememberSelection()
    {
        if (_history) _historyKey = Selected?.Key;
        else _overviewKey = Selected?.Key;
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _replacing) return;
        RememberSelection();
        UpdateActions(_runner.GetSnapshot());
    }

    private void UpdateActions(PersistentState state)
    {
        bool single = state.ScopeThreadId != null;
        Scope.Visibility = CommandLine.ScopeThreadId != null || (_history && !single) ? Visibility.Collapsed : Visibility.Visible;
        SearchBox.Margin = new Thickness(0, 0, Scope.Visibility == Visibility.Visible ? 10 : 0, 0);
        ScopeLabel.Text = single ? "监控全部会话" : "只监控所选";
        ScopeSymbol.Data = Glyph(single ? "All" : "Focus");
        Scope.ToolTip = single ? "当前仅监控会话 " + Dashboard.ShortId(state.ScopeThreadId!) :
            "仅自动续跑选中的会话，选择会在重启后保留";
        AutomationProperties.SetName(Scope, ScopeLabel.Text);
        Scope.IsEnabled = !_switching && !state.ObserveOnly && CommandLine.ScopeThreadId == null &&
            (single || (Selected != null && !_history));
        if (_detailKey == null) return;
        var row = _rows.FirstOrDefault(r => r.Key == _detailKey);
        if (row == null) CloseSheet();
        else FillSheet(row);
    }

    private async void ScopeClick(object sender, RoutedEventArgs e)
    {
        var state = _runner.GetSnapshot();
        if (_switching || state.ObserveOnly || CommandLine.ScopeThreadId != null) return;
        string? target = null;
        if (state.ScopeThreadId == null)
        {
            if (_history || Selected == null) return;
            target = Selected.ThreadId;
        }
        else if (!Confirm($"恢复监控最近 {_settings.ResumeLookbackHours} 小时内的全部会话？\n符合条件的额度中断将按当前设置处理。")) return;
        _switching = true;
        Scope.IsEnabled = false;
        try
        {
            string? error = await _runner.SelectScopeAsync(target);
            if (IsDisposed) return;
            if (error != null) Notify(error);
            else Search.Clear();
        }
        finally
        {
            _switching = false;
            _lastView = null;
            RefreshUi();
        }
    }

    private void DetailsClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Shown shown }) ShowDetails(shown.Row);
    }

    private void RowMenu(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: Shown item })
        {
            e.Handled = true;
            ShowDetails(item.Row);
        }
    }

    private void ShowDetails(SessionRow row)
    {
        Sessions.SelectedItem = Sessions.Items.OfType<Shown>().FirstOrDefault(s => s.Row.Key == row.Key);
        _detailKey = row.Key;
        FillSheet(row);
        Main.IsEnabled = false;
        Drawer.Visibility = Visibility.Visible;
        DetailsScroll.ScrollToTop();
        if (SystemParameters.ClientAreaAnimation)
        {
            var enter = new DoubleAnimation(42, 0, TimeSpan.FromMilliseconds(175))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            Slide.BeginAnimation(TranslateTransform.XProperty, enter);
        }
        CloseDetails.Focus();
    }

    private void FillSheet(SessionRow item)
    {
        JobTitle.Text = item.Title;
        DetailState.Text = item.Label;
        DetailState.Foreground = ColorFor(item.Tone);
        DetailPlate.Background = ColorFor(item.Tone + "Soft");
        DetailWhy.Text = item.Reason;
        DetailId.Text = item.ThreadId;
        DetailModel.Text = item.Model;
        DetailPath.Text = item.Cwd;
        DetailUpdated.Text = item.Recent;
        DetailLimit.Text = item.Limit;
        DetailReset.Text = item.Reset;
        DetailNext.Text = item.Checks;
        DetailRuns.Text = $"{item.Started} 次";
        JobInfo.Visibility = item.ThreadId == item.Id ? Visibility.Collapsed : Visibility.Visible;
        Open.IsEnabled = !CommandLine.IsolatedTest && Guid.TryParseExact(item.ThreadId, "D", out _);
        Stop.Visibility = item.Active ? Visibility.Visible : Visibility.Collapsed;
        Stop.IsEnabled = item.Active && !_runner.GetSnapshot().ObserveOnly;
        Stop.Content = item.Status == WorkStatus.DesktopRunning ? "停止跟踪" :
            item.Status is WorkStatus.Running or WorkStatus.Resuming ? "停止续跑" : "取消等待";
        Stop.Tag = item;
    }

    private void CloseSheet()
    {
        _detailKey = null;
        Drawer.Visibility = Visibility.Collapsed;
        Main.IsEnabled = true;
        Sessions.Focus();
    }

    private void CloseClick(object sender, RoutedEventArgs e) => CloseSheet();
    private void ShadeClick(object sender, MouseButtonEventArgs e) => CloseSheet();

    private void CopyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(DetailId.Text);
            CopySymbol.Data = Glyph("Check");
            _copyUntil = Environment.TickCount64 + 1500;
        }
        catch (ExternalException) { Notify("剪贴板暂时不可用，请稍后重试。"); }
    }

    private void OpenRow(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: Shown shown } && _detailKey == null)
            OpenThread(shown.Row.ThreadId);
    }

    private void OpenClick(object sender, RoutedEventArgs e) => OpenThread(DetailId.Text);

    private void OpenThread(string value)
    {
        if (CommandLine.IsolatedTest || !Guid.TryParseExact(value, "D", out var id)) return;
        try { Process.Start(new ProcessStartInfo($"codex://threads/{id:D}") { UseShellExecute = true }); }
        catch { Notify("请在 Codex 桌面端手动打开原会话。"); }
    }

    private void StopClick(object sender, RoutedEventArgs e)
    {
        if (Stop.Tag is not SessionRow item || !item.Active || _runner.GetSnapshot().ObserveOnly) return;
        var question = item.Status switch
        {
            WorkStatus.DesktopRunning => "要停止跟踪这个会话吗？已开始的任务仍由桌面端执行。如需中断，请回到原会话。",
            WorkStatus.Running or WorkStatus.Resuming when item.ViaDesktop =>
                "要停止跟踪并尝试撤回尚未接收的消息吗？已开始的轮次请在桌面端停止。",
            WorkStatus.Running or WorkStatus.Resuming => "要中断本工具正在执行的轮次吗？已完成的操作会保留。",
            _ => "取消这个会话的等待？本次额度中断将不再自动续跑。"
        };
        if (!Confirm(question)) return;
        var state = _runner.GetSnapshot();
        if (state.ObserveOnly || !state.Items.Any(i => i.Id == item.Id && i.ThreadId == item.ThreadId &&
            i.Status == item.Status && i.ViaDesktop == item.ViaDesktop && i.StartedTurns == item.Started))
        {
            RefreshUi();
            Notify("任务状态已经变化，请核对后再操作。");
            return;
        }
        _runner.RequestStop(item.Id);
        Stop.IsEnabled = false;
        CloseSheet();
    }

    private void Notify(string message) => MessageBox.Show(this, message, Title,
        MessageBoxButton.OK, MessageBoxImage.Information);

    private bool Confirm(string message) => MessageBox.Show(this, message, Title,
        MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closing) { e.Cancel = true; Hide(); }
        base.OnClosing(e);
    }

    public void ForceClose()
    {
        _closing = true;
        _timer.Stop();
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        IsDisposed = true;
        _timer.Stop();
        base.OnClosed(e);
    }
}
