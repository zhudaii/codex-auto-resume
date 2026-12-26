using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CodexAutoResume;

public static class AutoStartRegistry
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "CodexAutoResume";

    public static bool CanChange => !CommandLine.IsolatedTest && !CommandLine.NoAutoResume &&
        CommandLine.ScopeThreadId == null && CommandLine.DataDir == null && CommandLine.CodexHome == null && CommandLine.CodexPath == null;

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            return key?.GetValue(ValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch { return false; }
    }

    public static bool SetEnabled(bool enabled)
    {
        if (!CanChange) return false;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (key == null) return false;
            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe)) return false;
                key.SetValue(ValueName, "\"" + exe + "\" --minimized", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, false);
            }
            Logger.Info(enabled ? "已启用开机自启（当前用户 Run 项）" : "已关闭开机自启");
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"更新开机自启失败：{ex.Message}");
            return false;
        }
    }
}

public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly Runner _runner;
    private readonly AppSettings _settings;
    private readonly string _dataDir;
    private readonly NotifyIcon _notify;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Dictionary<string, string> _lastStatuses = new(StringComparer.Ordinal);
    private bool _initialized, _exiting;
    private PersistentState? _rendered;
    private long _nextRegistryCheck;
    private StatusForm? _form;

    public TrayApplicationContext(Runner runner, AppSettings settings, string dataDir, bool showOnStart = false)
    {
        _runner = runner;
        _settings = settings;
        _dataDir = dataDir;
        _settings.AutoStart = AutoStartRegistry.IsEnabled();

        _menu = new ContextMenuStrip();
        StyleMenu(Appearance.IsDay(dataDir));
        var openItem = new ToolStripMenuItem("打开状态面板");
        openItem.Font = new Font(openItem.Font, FontStyle.Bold);
        openItem.Click += (_, _) => OpenStatus();
        _menu.Items.Add(openItem);
        _menu.Items.Add(new ToolStripSeparator());
        var refreshItem = new ToolStripMenuItem("立即刷新官方额度");
        refreshItem.Click += (_, _) => _runner.RequestImmediateRefresh();
        _menu.Items.Add(refreshItem);
        _pauseItem = new ToolStripMenuItem("暂停自动续跑") { Enabled = !CommandLine.NoAutoResume };
        _pauseItem.Click += (_, _) => _runner.RequestPause(!_runner.GetSnapshot().Paused);
        _menu.Items.Add(_pauseItem);
        _autoStartItem = new ToolStripMenuItem("开机自启") { Checked = AutoStartRegistry.IsEnabled(), Enabled = AutoStartRegistry.CanChange };
        _autoStartItem.Click += (_, _) => ToggleAutoStart();
        _menu.Items.Add(_autoStartItem);
        var logsItem = new ToolStripMenuItem("打开本地日志目录");
        logsItem.Click += (_, _) => OpenLogs();
        _menu.Items.Add(logsItem);
        _menu.Items.Add(new ToolStripSeparator());
        var exitItem = new ToolStripMenuItem("退出（不再自动续跑）");
        exitItem.Click += (_, _) => ExitApplication();
        _menu.Items.Add(exitItem);

        int gap = Math.Max(4, _menu.DeviceDpi / 22);
        foreach (ToolStripItem action in _menu.Items)
            if (action is ToolStripMenuItem) action.Padding = new Padding(4, gap, 10, gap);

        _notify = new NotifyIcon
        {
            Icon = AppDesign.Icon,
            Text = "Codex Auto Resume",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _notify.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) OpenStatus(); };
        _notify.BalloonTipClicked += (_, _) => OpenStatus();

        _timer = new System.Windows.Forms.Timer { Interval = 700 };
        _timer.Tick += (_, _) => RefreshTray();
        _timer.Start();
        RefreshTray();
        if (showOnStart)
        {
            var openTimer = new System.Windows.Forms.Timer { Interval = 250 };
            openTimer.Tick += (_, _) =>
            {
                openTimer.Stop();
                openTimer.Dispose();
                OpenStatus();
            };
            openTimer.Start();
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool ShowWindow(IntPtr window, int command);

    public void OpenStatus()
    {
        if (_exiting) return;
        if (_form == null || _form.IsDisposed)
        {
            _form = new StatusForm(_runner, _settings, _dataDir);
            _form.ThemeChanged += StyleMenu;
            _form.Closed += (_, _) => _form = null;
        }
        _form.Show();
        if (_form.WindowState == System.Windows.WindowState.Minimized) _form.WindowState = System.Windows.WindowState.Normal;
        // The launcher's STARTUPINFO may suppress the first native ShowWindow, even if
        // the window already reports Visible. A tray click or duplicate launch must still work.
        if (!IsWindowVisible(_form.Handle)) ShowWindow(_form.Handle, 5);
        _form.Activate();
        _form.Focus();
    }

    private void StyleMenu(bool day)
    {
        if (SystemInformation.HighContrast) _menu.RenderMode = ToolStripRenderMode.System;
        else _menu.Renderer = new TrayTheme(day);
    }

    private void ToggleAutoStart()
    {
        var target = !AutoStartRegistry.IsEnabled();
        if (AutoStartRegistry.SetEnabled(target))
        {
            _settings.AutoStart = target;
            _autoStartItem.Checked = target;
            _form?.RefreshStartup();
        }
        else
        {
            MessageBox.Show("无法更新开机自启设置（当前用户启动项不可写）。", "Codex Auto Resume",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OpenLogs()
    {
        try
        {
            Directory.CreateDirectory(_settings.LogDir);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + _settings.LogDir + "\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Warn($"无法打开日志目录：{ex.Message}");
        }
    }

    private void RefreshTray()
    {
        if (_exiting) return;
        try
        {
            var s = _runner.GetSnapshot();
            if (Environment.TickCount64 >= _nextRegistryCheck)
            {
                _autoStartItem.Checked = AutoStartRegistry.IsEnabled();
                _nextRegistryCheck = Environment.TickCount64 + 10000;
            }
            if (ReferenceEquals(s, _rendered)) return;
            _rendered = s;
            _pauseItem.Enabled = !s.ObserveOnly && !CommandLine.NoAutoResume;
            _pauseItem.Text = s.ObserveOnly ? "只读监控" : s.Paused ? "恢复自动续跑" : "暂停自动续跑";
            int waiting = s.Items.Count(i => i.Status == WorkStatus.Waiting);
            int desktop = s.Items.Count(i => i.Status == WorkStatus.WaitingDesktop);
            int queued = s.Items.Count(i => i.Status is WorkStatus.Queued or WorkStatus.Resuming or WorkStatus.Running or WorkStatus.DesktopRunning);
            int manual = s.Items.Count(i => i.Status == WorkStatus.NeedsAttention);
            string tip;
            if (s.LastError != null) tip = "连接或设置异常";
            else if (s.ObserveOnly) tip = "只读监控";
            else if (s.Paused) tip = "已暂停";
            else if (!s.Connected) tip = "正在连接";
            else if (s.ScanError != null) tip = "扫描需要检查";
            else if (queued > 0) tip = $"续跑中 {queued}";
            else if (desktop > 0) tip = $"等待桌面端释放 {desktop}";
            else if (waiting > 0) tip = $"等待额度恢复 {waiting}";
            else if (manual > 0) tip = $"需人工处理 {manual}";
            else tip = "监控中";
            var text = (s.ScopeThreadId == null ? "Codex Auto Resume · " : "Codex Auto Resume · 仅本会话 · ") + tip;
            text += Dashboard.TrayCapacity(s.Limits);
            _notify.Text = text.Length > 63 ? text[..63] : text;

            foreach (var item in s.Items)
            {
                var prev = _lastStatuses.TryGetValue(item.Id, out var p) ? p : null;
                if (_initialized && prev != item.Status && !CommandLine.IsolatedTest &&
                    (prev != null || WorkStatus.IsActive(item.Status) || item.Status == WorkStatus.NeedsAttention))
                {
                    if (item.Status == WorkStatus.WaitingDesktop)
                        Balloon("会话暂时被占用", Runner.WriterBusy, ToolTipIcon.Warning);
                    else if (item.Status == WorkStatus.NeedsAttention)
                        Balloon("需要人工处理", string.IsNullOrWhiteSpace(item.ManualReason) ? "有会话无法安全自动续跑，请打开状态面板查看。" : item.ManualReason, ToolTipIcon.Warning);
                    else if (item.Status == WorkStatus.Completed)
                        Balloon("自动续跑完成", $"会话 {Short(item.ThreadId)} 已正常完成。", ToolTipIcon.Info);
                    else if (item.Status == WorkStatus.Stopped && prev is WorkStatus.Running or WorkStatus.DesktopRunning)
                        Balloon("会话已中断", $"会话 {Short(item.ThreadId)} 被中断或停止，工具不会自动重启。", ToolTipIcon.Info);
                    else if (item.Status == WorkStatus.Superseded)
                        Balloon("已取消旧续跑计划", $"会话 {Short(item.ThreadId)} 出现新的用户进展，无需重复续跑。", ToolTipIcon.Info);
                }
                _lastStatuses[item.Id] = item.Status;
            }
            _lastStatuses.KeepKeys(s.Items.Select(i => i.Id));
            _initialized = true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"刷新托盘状态失败：{ex.Message}");
        }
    }

    private void Balloon(string title, string text, ToolTipIcon icon)
    {
        if (text.Length > 250) text = text[..250] + "…";
        _notify.ShowBalloonTip(7000, title, text, icon);
    }

    private static string Short(string id) => id.Length > 8 ? id[^8..] : id;

    public void ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;
        _timer.Stop();
        _timer.Dispose();
        _notify.Visible = false;
        _form?.ForceClose();
        _notify.Dispose();
        _menu.Dispose();
        ExitThread();
    }
}

internal static class DictionaryExtensions
{
    public static void KeepKeys<TKey>(this Dictionary<TKey, string> dict, IEnumerable<TKey> keys) where TKey : notnull
    {
        var set = new HashSet<TKey>(keys);
        foreach (var k in dict.Keys.Where(k => !set.Contains(k)).ToList())
            dict.Remove(k);
    }
}
