namespace CodexAutoResume;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            CommandLine.Parse(args);
            if (CommandLine.SelfTest) return SelfTests.Run();
            return Start();
        }
        catch (Exception ex)
        {
            var type = ex.GetType().Name;
            var explanation = $"Codex Auto Resume 无法启动或已停止（{type}）。请检查启动参数、数据目录和本地日志。";
            Logger.Error(explanation);
            if (CommandLine.Headless || args.Contains("--headless") || args.Contains("--self-test")) Console.Error.WriteLine(explanation);
            else MessageBox.Show(explanation, "Codex Auto Resume", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static int Start()
    {
        var data = CommandLine.ResolveDataDir();
        var settings = AppSettings.Load(data);
        if (CommandLine.NoPause && settings.LoadError == null) settings.Paused = false;
        var home = CommandLine.ResolveCodexHome(settings);
        if (CommandLine.ProbeWriter != null)
        {
            if (CommandLine.IsolatedTest || !Guid.TryParseExact(CommandLine.ProbeWriter, "D", out _)) return 4;
            var install = CodexLocator.DiscoverAsync(settings, home, CancellationToken.None).GetAwaiter().GetResult();
            var owned = DesktopWriter.OwnsLock(home, CommandLine.ProbeWriter, install.Path);
            Console.WriteLine(owned ? "Official desktop writer verified" : "Desktop owner not verified");
            return owned ? 0 : 4;
        }
        var dataHash = CodexProtocol.Digest(CodexProtocol.NormalizePath(data))[..20];
        var homeHash = CodexProtocol.Digest(CodexProtocol.NormalizePath(home))[..20];
        using var dataLock = new Mutex(false, @"Local\CodexAutoResume_Data_" + dataHash, out var newData);
        using var homeLock = new Mutex(false, @"Local\CodexAutoResume_Home_" + homeHash, out var newHome);
        var showName = @"Local\CodexAutoResume_Show_" + homeHash;
        if (!newData || !newHome)
        {
            if (!CommandLine.Headless && CommandLine.Show)
            {
                if (EventWaitHandle.TryOpenExisting(showName, out var e))
                {
                    using (e) e.Set();
                }
                else MessageBox.Show("该数据目录或会话目录已有守护进程。", "Codex Auto Resume",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            return 2;
        }
        Logger.Init(settings.LogDir);
        var runner = new Runner(settings, home);
        using var cancel = new CancellationTokenSource();
        if (CommandLine.ExitAfterSeconds > 0) cancel.CancelAfter(TimeSpan.FromSeconds(CommandLine.ExitAfterSeconds));

        if (CommandLine.Headless)
        {
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
            runner.RunAsync(cancel.Token).GetAwaiter().GetResult();
            return runner.GetSnapshot().LastScanUtc == null ? 3 : 0;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Logger.Error($"界面异常 {e.Exception.GetType().Name}");
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, showName);
        using var tray = new TrayApplicationContext(runner, settings, data, CommandLine.Show);
        using var activation = new System.Windows.Forms.Timer { Interval = 250 };
        var task = Task.Run(() => runner.RunAsync(cancel.Token));
        activation.Tick += (_, _) =>
        {
            if (cancel.IsCancellationRequested || task.IsFaulted) tray.ExitApplication();
            else if (show.WaitOne(0)) tray.OpenStatus();
        };
        activation.Start();
        try { Application.Run(tray); }
        finally
        {
            activation.Stop();
            cancel.Cancel();
            task.GetAwaiter().GetResult();
        }
        return 0;
    }
}
