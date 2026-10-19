using System.Diagnostics;
using System.Windows;
using Forms = System.Windows.Forms;

namespace DeskWidget;

public partial class App : Application
{
    const string MutexName = @"Local\DeskWidget.Desktop";
    const string ShowEvent = @"Local\DeskWidget.Show";
    const string SettingsEvent = @"Local\DeskWidget.Settings";

    Mutex? single;
    Forms.NotifyIcon? tray;
    MainWindow? win;

    /// <summary>시험용 실행 옵션 (--data, --ics, --today, --snapshot)</summary>
    public static TestOptions? Test { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;
        bool openSettings = args.Contains("--settings");
        Test = TestOptions.Parse(args);

        if (Test == null)
        {
            single = new Mutex(true, MutexName, out bool first);
            if (!first)
            {
                // 이미 떠 있으면 그 창을 불러내고 끝낸다
                Signal(openSettings ? SettingsEvent : ShowEvent);
                Shutdown();
                return;
            }
            Listen(ShowEvent, () => win?.ShowFromTray());
            Listen(SettingsEvent, () => win?.ShowSettings());
        }

        win = new MainWindow(Test);
        if (Test == null) CreateTray();
        win.Show();
        if (openSettings) win.ShowSettings();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (tray != null) { tray.Visible = false; tray.Dispose(); }
        single?.Dispose();
        base.OnExit(e);
    }

    public void Quit()
    {
        win?.SaveBounds();
        win?.AllowClose();
        Shutdown();
    }

    /// <summary>Look이 바뀌면 XAML 스타일(입력칸 · 스크롤바)이 쓰는 붓도 바꾼다</summary>
    public static void ApplyBrushes(Look l)
    {
        var r = Current.Resources;
        r["C.Card"] = l.CardSolid;
        r["C.Line"] = l.Line;
        r["C.Line2"] = l.Line2;
        r["C.Text"] = l.Text;
        r["C.Muted"] = l.Muted;
        r["C.Accent"] = l.AccentBrush;
        r["C.Soft"] = l.Soft;
        r["C.Font"] = l.Font;
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    static void Signal(string name)
    {
        try { using var ev = EventWaitHandle.OpenExisting(name); ev.Set(); }
        catch (WaitHandleCannotBeOpenedException) { }
    }

    void Listen(string name, Action action)
    {
        var ev = new EventWaitHandle(false, EventResetMode.AutoReset, name);
        var t = new Thread(() =>
        {
            while (ev.WaitOne()) Dispatcher.BeginInvoke(action);
        }) { IsBackground = true, Name = name };
        t.Start();
    }

    /* ===== 트레이 (MoodTodo main.js의 buildTrayMenu와 같은 구성) ===== */

    void CreateTray()
    {
        using var stream = GetResourceStream(new Uri("pack://application:,,,/desk.ico"))!.Stream;
        tray = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize),
            Text = "Desk 위젯",
            Visible = true,
            ContextMenuStrip = new Forms.ContextMenuStrip(),
        };
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) win?.ToggleFromTray(); };
        tray.ContextMenuStrip.Opening += (_, _) => BuildTrayMenu(tray.ContextMenuStrip);
        BuildTrayMenu(tray.ContextMenuStrip);
    }

    void BuildTrayMenu(Forms.ContextMenuStrip m)
    {
        if (win == null) return;
        var s = win.Settings;
        m.Items.Clear();
        m.Items.Add("열기 / 숨기기", null, (_, _) => win.ToggleFromTray());
        m.Items.Add(new Forms.ToolStripSeparator());
        m.Items.Add(new Forms.ToolStripMenuItem("항상 위에 띄우기", null, (_, _) => win.SetMode("top")) { Checked = s.Mode == "top" });
        m.Items.Add(new Forms.ToolStripMenuItem("바탕화면에 고정", null, (_, _) => win.SetMode("desktop")) { Checked = s.Mode == "desktop" });
        m.Items.Add(new Forms.ToolStripSeparator());
        m.Items.Add("지금 새로고침", null, (_, _) => _ = win.RefreshAsync());
        m.Items.Add("Desk 열기", null, (_, _) => win.OpenDesk());
        m.Items.Add("설정", null, (_, _) => win.ShowSettings());
        m.Items.Add(new Forms.ToolStripSeparator());
        m.Items.Add(new Forms.ToolStripMenuItem("컴퓨터 시작 시 자동 실행", null, (_, _) => Autostart.Set(!Autostart.IsOn)) { Checked = Autostart.IsOn });
        m.Items.Add("창 위치 초기화", null, (_, _) => win.ResetPosition());
        m.Items.Add(new Forms.ToolStripSeparator());
        m.Items.Add("종료", null, (_, _) => Quit());
    }
}

/// <summary>로그인할 때 자동 실행 (HKCU Run)</summary>
static class Autostart
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "DeskWidget";

    public static bool IsOn
    {
        get
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key);
            return k?.GetValue(Name) is string;
        }
    }

    public static void Set(bool on)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key);
        if (on) k.SetValue(Name, $"\"{Environment.ProcessPath}\"");
        else k.DeleteValue(Name, false);
    }
}

public sealed record TestOptions(string? DeskFile, string[] IcsFiles, string? HolidayFile, DateOnly? Today, string? Snapshot, string? Theme, Size? Size)
{
    public static TestOptions? Parse(string[] args)
    {
        string? Get(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var desk = Get("--data");
        var ics = args.Select((a, i) => (a, i)).Where(x => x.a == "--ics" && x.i + 1 < args.Length).Select(x => args[x.i + 1]).ToArray();
        var snap = Get("--snapshot");
        if (desk == null && ics.Length == 0 && snap == null) return null;
        var size = Get("--size")?.Split('x') is [var w, var h] && double.TryParse(w, out var sw) && double.TryParse(h, out var sh) ? new Size(sw, sh) : (Size?)null;
        return new TestOptions(desk, ics, Get("--holidays"), DeskState.ParseKey(Get("--today") ?? ""), snap, Get("--theme"), size);
    }
}
