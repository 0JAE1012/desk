using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DeskWidget;

public partial class MainWindow : Window
{
    // 오늘 카드의 'OO Friday' 수식어 (MoodTodo의 GREETS). 날마다 바뀐다.
    static readonly string[] Greets = { "Happy", "Lovely", "Sweet", "Cozy", "Sunny", "Dreamy", "Gentle", "Bright", "Peaceful", "Golden", "Precious", "Soft", "Brave", "Calm", "Wonderful", "Little", "Shiny", "Blooming", "Fluffy", "Magical", "Breezy", "Tender" };
    const double TwoColumnWidth = 500;

    readonly TestOptions? test;
    readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromMinutes(10) };
    readonly DispatcherTimer clockTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };

    public DesktopSettings Settings { get; }
    WidgetConfig config = WidgetConfig.Load();
    Look look = null!;
    Ui ui = null!;

    Agenda agenda = Agenda.Empty;
    DateTimeOffset? syncedAt;
    IReadOnlyList<string> errors = Array.Empty<string>();
    bool needsSetup, syncing, twoColumns;
    int saving;              // Gist에 체크 · 추가를 올리는 중인 개수 (그동안은 새로고침을 미룬다)
    string? testDeskJson;    // 시험 모드에서 체크 · 추가를 흉내 낼 때 쓰는 Desk 데이터
    DateOnly today, selected;
    int viewYear, viewMonth;
    string tab = "today";
    IntPtr hwnd;
    uint taskbarCreated;
    bool allowClose;

    public MainWindow(TestOptions? test)
    {
        InitializeComponent();
        this.test = test;
        Settings = DesktopSettings.Load();
        if (test?.Theme is { } theme) Settings.Theme = theme;
        today = Today();
        selected = today;
        (viewYear, viewMonth) = (today.Year, today.Month);

        Width = Math.Max(MinWidth, test?.Size?.Width ?? Settings.Width);
        Height = Math.Max(MinHeight, test?.Size?.Height ?? Settings.Height);
        PlaceWindow();
        ApplyLook();

        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Native.MakeToolWindow(hwnd);
            taskbarCreated = Native.RegisterWindowMessageW("TaskbarCreated");
            HwndSource.FromHwnd(hwnd).AddHook(WndProc);
            ApplyMode();
        };
        Loaded += (_, _) => Start();
        Deactivated += (_, _) =>
        {
            if (Settings.Mode == "desktop") Delay(30, () => Native.SendToBottom(hwnd));
            // 비어 있는 추가 줄은 다른 데로 가면 닫는다 (MoodTodo처럼)
            if (adding && addBox?.Text.Length == 0) CloseAdd();
        };
        Inner.SizeChanged += (_, _) => Inner.Clip = new RectangleGeometry(new Rect(Inner.RenderSize), 21, 21);
        SizeChanged += (_, _) =>
        {
            if (WantTwoColumns() != twoColumns && tab == "today") RenderBody();
            QueueSave();
        };
        LocationChanged += (_, _) => QueueSave();
        // 위젯이라 최대화하지 않는다 (Win+↑ 등)
        StateChanged += (_, _) => { if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal; };
        Nav.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        Grip.DragDelta += (_, e) =>
        {
            Width = Math.Max(MinWidth, Width + e.HorizontalChange);
            Height = Math.Max(MinHeight, Height + e.VerticalChange);
        };
        saveTimer.Tick += (_, _) => { saveTimer.Stop(); SaveBounds(); };
        refreshTimer.Tick += (_, _) => _ = RefreshAsync();
        clockTimer.Tick += (_, _) => CheckDayChange();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Closing += OnClosing;
    }

    DateOnly Today() => test?.Today ?? DateOnly.FromDateTime(DateTime.Now);

    /* ===== 시작 · 데이터 ===== */

    void Start()
    {
        if (test != null)
        {
            LoadTestData();
            Render();
            if (test.Snapshot != null) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => Snapshot(test.Snapshot));
            return;
        }
        var cached = DeskSync.LoadCached(config, today);
        Apply(cached);
        Render();
        refreshTimer.Start();
        clockTimer.Start();
        _ = RefreshAsync();
    }

    void LoadTestData()
    {
        testDeskJson = test!.DeskFile != null ? File.ReadAllText(test.DeskFile) : null;
        var desk = testDeskJson != null ? DeskState.Parse(testDeskJson) : null;
        var feeds = test.IcsFiles.Select((f, i) => CalendarFeed.Parse(File.ReadAllText(f), i, today)).ToList();
        var hol = test.HolidayFile != null ? CalendarFeed.ParseHolidays(File.ReadAllText(test.HolidayFile), today) : new Dictionary<DateOnly, Holiday>();
        agenda = new Agenda(desk, feeds, hol);
        syncedAt = DateTimeOffset.Now;
        needsSetup = !agenda.HasData;
    }

    void Apply(SyncResult r)
    {
        agenda = r.Agenda;
        syncedAt = r.SyncedAt;
        errors = r.Errors;
        needsSetup = r.NeedsSetup;
    }

    public async Task RefreshAsync()
    {
        if (test != null || syncing || saving > 0) return;
        syncing = true;
        RenderNav();
        try
        {
            config = WidgetConfig.Load();
            var cfg = config;
            var day = Today();
            var r = await Task.Run(() => DeskSync.RefreshAsync(cfg, day));
            // 받는 사이에 체크 · 추가를 시작했으면 Desk 쪽은 지금 화면(그 변경이 들어간 것)을 그대로 둔다
            if (saving > 0 && agenda.Desk is { } mine) r = r with { Agenda = r.Agenda.WithDesk(mine) };
            Apply(r);
        }
        catch (Exception e)
        {
            errors = new[] { "새로고침 실패: " + e.Message };
        }
        finally
        {
            syncing = false;
            Render();
        }
    }

    void CheckDayChange()
    {
        var now = Today();
        if (now == today) return;
        if (selected == today) selected = now;
        if (viewYear == today.Year && viewMonth == today.Month) (viewYear, viewMonth) = (now.Year, now.Month);
        today = now;
        Render();
    }

    /* ===== 창 ===== */

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void ToggleFromTray()
    {
        if (IsVisible) Hide();
        else ShowFromTray();
    }

    public void ShowSettings()
    {
        ShowFromTray();
        OpenTab("settings");
    }

    void OpenTab(string id)
    {
        if (id == "settings" && tab != "settings") ResetForm();
        tab = id;
        Scroll.ScrollToTop();
        Render();
    }

    public void SetMode(string mode)
    {
        Settings.Mode = mode == "top" ? "top" : "desktop";
        SaveSettings();
        ApplyMode();
        RenderNav();
    }

    // 항상 위 = 맨 위에 고정 · 바탕화면 고정 = Progman 소유 + 맨 아래 (MoodTodo applyMode)
    void ApplyMode()
    {
        if (hwnd == IntPtr.Zero) return;
        if (Settings.Mode == "top")
        {
            Native.SetOwner(hwnd, IntPtr.Zero);
            Topmost = true;
        }
        else
        {
            Topmost = false;
            var progman = Native.Progman();
            if (progman != IntPtr.Zero) Native.SetOwner(hwnd, progman);
            Native.SendToBottom(hwnd);
        }
    }

    IntPtr WndProc(IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 탐색기가 다시 시작되면 바탕화면 창도 새로 생기므로 모드를 다시 건다
        if (taskbarCreated != 0 && msg == taskbarCreated) Delay(800, ApplyMode);
        return IntPtr.Zero;
    }

    void PlaceWindow()
    {
        var wa = SystemParameters.WorkArea;
        double x = Settings.X ?? wa.Right - Width - 24, y = Settings.Y ?? wa.Top + 24;
        bool visible = x + 80 > SystemParameters.VirtualScreenLeft
            && x < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80
            && y >= SystemParameters.VirtualScreenTop - 20
            && y < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 80;
        if (!visible) (x, y) = (wa.Right - Width - 24, wa.Top + 24);
        Left = x;
        Top = y;
    }

    public void ResetPosition()
    {
        Settings.X = Settings.Y = null;
        Width = 620;
        Height = 700;
        PlaceWindow();
        ShowFromTray();
        SaveBounds();
    }

    void QueueSave()
    {
        saveTimer.Stop();
        saveTimer.Start();
    }

    public void SaveBounds()
    {
        if (!IsLoaded) return;
        Settings.X = Left;
        Settings.Y = Top;
        Settings.Width = Width;
        Settings.Height = Height;
        SaveSettings();
    }

    void SaveSettings()
    {
        if (test == null) Settings.Save();
    }

    public void AllowClose() => allowClose = true;

    void OnClosing(object? sender, CancelEventArgs e)
    {
        // 닫기는 트레이로 숨기기 (종료는 트레이 메뉴에서)
        if (!allowClose && test == null)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
    }

    void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General && Settings.Theme == "system")
            Dispatcher.BeginInvoke(() => { ApplyLook(); Render(); });
    }

    void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) Dispatcher.BeginInvoke(() => { CheckDayChange(); Delay(5000, () => _ = RefreshAsync()); });
    }

    public void OpenDesk() => App.OpenUrl(string.IsNullOrWhiteSpace(config.DeskUrl) ? WidgetConfig.DefaultDeskUrl : config.DeskUrl);

    void Delay(int ms, Action a)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { t.Stop(); a(); };
        t.Start();
    }

    // 시험용: 창을 PNG로 저장하고 끝낸다
    void Snapshot(string path)
    {
        UpdateLayout();
        double scale = 2;
        var bmp = new RenderTargetBitmap((int)(ActualWidth * scale), (int)(ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(this);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using (var f = File.Create(path)) enc.Save(f);
        allowClose = true;
        Application.Current.Shutdown();
    }

    /* ===== 그리기 ===== */

    void ApplyLook()
    {
        look = Look.From(Settings);
        ui = new Ui(look);
        App.ApplyBrushes(look);
        Frame.Background = look.Bg;
        Frame.BorderBrush = look.Line;
        Pattern.Fill = look.Pattern;
        Nav.Background = look.Nav;
        Nav.BorderBrush = look.Line;
        FontFamily = look.Font;
        Root.LayoutTransform = Math.Abs(Settings.Zoom - 1) < 0.01 ? Transform.Identity : new ScaleTransform(Settings.Zoom, Settings.Zoom);
    }

    void Render()
    {
        RenderNav();
        RenderBody();
    }

    void RenderNav()
    {
        NavLinks.Children.Clear();
        AddLink("Today", "today");
        NavLinks.Children.Add(ui.T("|", 11, look.Line));
        AddLink("Settings", "settings");

        NavRight.Children.Clear();
        var status = SyncPill();
        status.Margin = new Thickness(0, 0, 6, 0);
        NavRight.Children.Add(status);
        bool desk = Settings.Mode == "desktop";
        NavRight.Children.Add(ui.IconButton(desk ? "" : "",
            desk ? "바탕화면 고정 중 · 누르면 항상 위로" : "항상 위 · 누르면 바탕화면에 고정",
            () => SetMode(desk ? "top" : "desktop"), on: desk));
        if (test == null) NavRight.Children.Add(ui.IconButton("", "트레이로 숨기기", Hide));

        void AddLink(string text, string id)
        {
            bool on = tab == id;
            var t = ui.T(Ui.Spaced(text), 10.5, on ? look.Hi : look.Muted);
            if (on) t.TextDecorations = new TextDecorationCollection
            {
                new TextDecoration(TextDecorationLocation.Underline, new Pen(look.AccentBrush, 1), 4, TextDecorationUnit.FontRecommended, TextDecorationUnit.Pixel),
            };
            var b = new Border
            {
                Child = t, Padding = new Thickness(0, 2, 0, 2), Background = Brushes.Transparent,
                Margin = id == "today" ? new Thickness(0, 0, 10, 0) : new Thickness(10, 0, 0, 0),
            };
            NavLinks.Children.Add(Ui.Clickable(b, () => OpenTab(id)));
        }
    }

    // 위쪽 주소창 모양 알약 (.search) 안에 동기화 상태를 보여 준다
    Border SyncPill()
    {
        string text; Brush dot;
        if (syncing) (text, dot) = ("동기화 중…", look.Muted);
        else if (errors.Count > 0) (text, dot) = ("확인 필요", Look.Freeze(Look.Hex("#e2737f")));
        else if (syncedAt is { } at) (text, dot) = ($"desk / {at:HH:mm}", look.AccentBrush);
        else (text, dot) = ("desk / 연결 전", look.Line);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = dot, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(ui.T(text, 10, look.Muted));
        var b = new Border
        {
            Child = row, BorderBrush = look.Line, BorderThickness = new Thickness(1),
            Background = look.CardSolid, Padding = new Thickness(10, 3, 13, 4), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = errors.Count > 0 ? string.Join("\n", errors) : "누르면 지금 새로고침",
        };
        Ui.Round(b);
        return test == null ? Ui.Clickable(b, () => _ = RefreshAsync(), hoverBorder: look.AccentBrush) : b;
    }

    // 배율을 키우면 같은 창에서도 내용이 차지하는 폭이 줄어든다
    double ContentWidth() => (ActualWidth > 0 ? ActualWidth : Width) / Settings.Zoom;

    bool WantTwoColumns() => ContentWidth() - 54 >= TwoColumnWidth;

    void RenderBody()
    {
        if (tab == "settings") { Body.Content = BuildSettings(); return; }
        var refocus = addBox?.IsKeyboardFocused == true ? addBox : editBox?.IsKeyboardFocused == true ? editBox : null;
        twoColumns = WantTwoColumns();
        var page = new StackPanel();
        page.Children.Add(Head());
        if (needsSetup && !agenda.HasData) page.Children.Add(SetupCard());

        var left = new List<UIElement>();
        var right = new List<UIElement>();
        if (Settings.ShowDday) left.Add(DdayCard());
        if (Settings.ShowCalendar) left.Add(CalendarCard());
        right.Add(DayCard());
        if (Settings.ShowUpcoming) right.Add(UpcomingCard());

        if (twoColumns && left.Count > 0)
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(236) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var l = new StackPanel();
            var r = new StackPanel();
            left.ForEach(x => l.Children.Add(x));
            right.ForEach(x => r.Children.Add(x));
            Grid.SetColumn(r, 2);
            g.Children.Add(l);
            g.Children.Add(r);
            page.Children.Add(g);
        }
        else
        {
            foreach (var x in left.Concat(right)) page.Children.Add(x);
        }
        page.Children.Add(Footer());
        Body.Content = page;
        FocusBox(refocus);
    }

    // 가운데 머리 (.head): 왼쪽·오른쪽 작은 라벨, 가운데 인사말과 날짜
    UIElement Head()
    {
        var g = new Grid { Margin = new Thickness(4, 18, 4, 16) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var l = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        l.Children.Add(ui.Label("Desk", gray: true));
        l.Children.Add(ui.Label("Schedule", gray: true));

        var c = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var dow = today.DayOfWeek.ToString();
        var greet = ui.T($"{Greets[today.DayNumber % Greets.Length]} {dow}", 22, look.AccentBrush);
        greet.FontStyle = FontStyles.Italic;
        greet.HorizontalAlignment = HorizontalAlignment.Center;
        c.Children.Add(greet);
        var date = ui.T(Ko.Header(today) + (agenda.HolidayOf(today) is { } h ? " · " + h.Name : ""), 11.5, look.Muted);
        date.HorizontalAlignment = HorizontalAlignment.Center;
        date.Margin = new Thickness(0, 4, 0, 0);
        c.Children.Add(date);
        Grid.SetColumn(c, 1);

        var r = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        var y = ui.Label(today.Year.ToString(), gray: true);
        y.HorizontalAlignment = HorizontalAlignment.Right;
        var week = ui.Label("Week " + System.Globalization.ISOWeek.GetWeekOfYear(today.ToDateTime(TimeOnly.MinValue)), gray: true);
        week.HorizontalAlignment = HorizontalAlignment.Right;
        r.Children.Add(y);
        r.Children.Add(week);
        Grid.SetColumn(r, 2);

        g.Children.Add(l);
        g.Children.Add(c);
        g.Children.Add(r);
        return g;
    }

    UIElement SetupCard()
    {
        var s = new StackPanel();
        s.Children.Add(ui.CardHead(ui.Label("Welcome")));
        var t = ui.Wrap("Desk 일정(GitHub Gist)이나 구글 캘린더를 연결하면 여기에 일정이 떠요.", 12);
        t.Margin = new Thickness(0, 0, 0, 10);
        s.Children.Add(t);
        var p = ui.Pill("연결하러 가기", true, ShowSettings);
        p.HorizontalAlignment = HorizontalAlignment.Left;
        s.Children.Add(p);
        return ui.Card(s);
    }

    UIElement DdayCard()
    {
        var s = new StackPanel();
        var d = agenda.Dday(today);
        if (d == null)
        {
            s.Children.Add(ui.CardHead(ui.Label("D-day")));
            var e = ui.T("예정된 일정이 없어요", 12, look.Muted);
            e.HorizontalAlignment = HorizontalAlignment.Center;
            e.Margin = new Thickness(0, 6, 0, 8);
            s.Children.Add(e);
            return ui.Card(s);
        }
        var tag = ui.T(d.Label.Contains(" · ") ? d.Label[(d.Label.IndexOf(" · ", StringComparison.Ordinal) + 3)..] : "", 10, look.Muted);
        tag.MaxWidth = 130;
        s.Children.Add(ui.CardHead(ui.Label(d.Pinned ? "Pinned" : "D-day"), tag));
        var big = ui.T(Ko.Dday(d.Days), 34, look.Hi);
        big.HorizontalAlignment = HorizontalAlignment.Center;
        s.Children.Add(big);
        var title = ui.T(d.Title, 14.5);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        title.Margin = new Thickness(0, 2, 0, 0);
        s.Children.Add(title);
        var date = ui.T(Ko.Range(d.Start, d.End) + (d.Time.Length > 0 ? " · " + d.Time : ""), 11, look.Muted);
        date.HorizontalAlignment = HorizontalAlignment.Center;
        date.Margin = new Thickness(0, 3, 0, 2);
        s.Children.Add(date);
        var card = ui.Card(s);
        card.ToolTip = "누르면 Desk 열기";
        return Ui.Clickable(card, OpenDesk, hoverBorder: look.AccentBrush);
    }

    UIElement CalendarCard()
    {
        var s = new StackPanel();
        var nav = new StackPanel { Orientation = Orientation.Horizontal };
        var prev = ui.IconButton("", "이전 달", () => MoveMonth(-1));
        var next = ui.IconButton("", "다음 달", () => MoveMonth(1));
        prev.Width = prev.Height = next.Width = next.Height = 22;
        var label = ui.T(Ui.Spaced($"{viewYear}. {viewMonth:00}"), 10, look.Text);
        var lb = Ui.Clickable(new Border { Child = label, Padding = new Thickness(4, 0, 4, 0), Background = Brushes.Transparent, ToolTip = "오늘로" }, GoToday);
        nav.Children.Add(prev);
        nav.Children.Add(lb);
        nav.Children.Add(next);
        s.Children.Add(ui.CardHead(ui.Label("Calendar"), nav));

        int ws = agenda.WeekStart;
        var first = new DateOnly(viewYear, viewMonth, 1);
        int lead = ((int)first.DayOfWeek - ws + 7) % 7;
        var start = first.AddDays(-lead);
        int days = lead + DateTime.DaysInMonth(viewYear, viewMonth);
        int weeks = (days + 6) / 7;
        var end = start.AddDays(weeks * 7 - 1);

        // 점은 칸마다 다시 계산하지 않고 한 번에 모은다. 매일 반복은 모든 칸에 찍히니 뺀다.
        var busy = new HashSet<DateOnly>();
        foreach (var it in agenda.Items(start, end))
            if (!it.Done && !it.Daily)
                for (var d = it.Start < start ? start : it.Start; d <= it.End && d <= end; d = d.AddDays(1)) busy.Add(d);

        var grid = new UniformGrid { Columns = 7 };
        string[] wd = { "일", "월", "화", "수", "목", "금", "토" };
        for (int i = 0; i < 7; i++)
        {
            int w = (ws + i) % 7;
            var t = ui.T(wd[w], 9.5, w == 0 ? look.Hi : look.Muted);
            t.HorizontalAlignment = HorizontalAlignment.Center;
            t.Margin = new Thickness(0, 0, 0, 4);
            grid.Children.Add(t);
        }
        for (var d = start; d <= end; d = d.AddDays(1)) grid.Children.Add(DayCell(d, busy.Contains(d)));
        s.Children.Add(grid);
        return ui.Card(s, new Thickness(16, 14, 16, 12));
    }

    UIElement DayCell(DateOnly d, bool busy)
    {
        bool isToday = d == today, isSel = d == selected && !isToday, other = d.Month != viewMonth;
        var hol = agenda.HolidayOf(d);
        bool red = d.DayOfWeek == DayOfWeek.Sunday || hol?.IsOff == true;
        var num = ui.T(d.Day.ToString(), 11, isToday ? look.OnAcc : red ? look.Hi : look.Text);
        num.HorizontalAlignment = HorizontalAlignment.Center;
        var inner = new Grid();
        inner.Children.Add(num);
        if (busy)
            inner.Children.Add(new Ellipse
            {
                Width = 4, Height = 4, Fill = isToday ? look.OnAcc : look.AccentBrush,
                VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 2.5),
            });
        var circle = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(14),
            Background = isToday ? look.AccentBrush : isSel ? look.Soft : Brushes.Transparent,
            Child = inner,
            Opacity = other ? 0.35 : 1,
            Margin = new Thickness(0, 1, 0, 1),
            ToolTip = hol != null ? hol.Name : null,
        };
        return Ui.Clickable(circle, () =>
        {
            selected = d;
            if (d.Month != viewMonth || d.Year != viewYear) (viewYear, viewMonth) = (d.Year, d.Month);
            RenderBody();
        }, hoverBg: isToday || isSel ? null : look.Line2);
    }

    void MoveMonth(int delta)
    {
        var m = new DateOnly(viewYear, viewMonth, 1).AddMonths(delta);
        (viewYear, viewMonth) = (m.Year, m.Month);
        RenderBody();
    }

    void GoToday()
    {
        selected = today;
        (viewYear, viewMonth) = (today.Year, today.Month);
        RenderBody();
    }

    UIElement DayCard()
    {
        var s = new StackPanel();
        bool isToday = selected == today;
        var items = agenda.Day(selected);
        var head = isToday ? ui.Label("Today") : ui.Label($"{selected.Month}.{selected.Day:00} {selected.DayOfWeek.ToString()[..3]}");
        UIElement right;
        if (isToday) right = ui.T(items.Count > 0 ? $"{items.Count}개" : "", 10, look.Muted);
        else
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(ui.T(Ko.Rel(selected.DayNumber - today.DayNumber), 10, look.Muted));
            var back = ui.Pill("Today", false, GoToday, 9.5, spaced: true);
            back.Margin = new Thickness(8, 0, 0, 0);
            back.Padding = new Thickness(10, 2, 10, 3);
            row.Children.Add(back);
            right = row;
        }
        s.Children.Add(ui.CardHead(head, right));

        if (agenda.HolidayOf(selected) is { } hol)
        {
            var tag = new Border
            {
                Child = ui.T(hol.Name, 10.5, look.Hi), Background = look.Soft, CornerRadius = new CornerRadius(10),
                Padding = new Thickness(11, 2, 11, 3), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8),
            };
            s.Children.Add(tag);
        }

        var todos = items.Where(i => i.IsTodo).ToList();
        if (todos.Count > 0) s.Children.Add(ui.Progress(todos.Count(i => i.Done), todos.Count));

        if (items.Count == 0)
        {
            var e = ui.T(isToday ? "오늘은 비어 있어요" : "이 날은 비어 있어요", 11, look.Muted);
            e.Margin = new Thickness(2, 4, 0, 6);
            s.Children.Add(e);
        }
        for (int i = 0; i < items.Count; i++) s.Children.Add(Row(items[i], first: i == 0, withDate: false, card: "day"));
        if (CanAdd) s.Children.Add(adding ? AddRow(first: items.Count == 0) : AddLine(first: items.Count == 0));
        return ui.Card(s, new Thickness(18, 15, 18, 8));
    }

    UIElement UpcomingCard()
    {
        var s = new StackPanel();
        var items = agenda.Upcoming(today, 30, 8);
        s.Children.Add(ui.CardHead(ui.Label("Upcoming"), ui.T("30일", 10, look.Muted)));
        if (items.Count == 0)
        {
            var e = ui.T("30일 안에 예정된 일정이 없어요", 11, look.Muted);
            e.Margin = new Thickness(2, 4, 0, 6);
            s.Children.Add(e);
        }
        for (int i = 0; i < items.Count; i++) s.Children.Add(Row(items[i], first: i == 0, withDate: true, card: "up"));
        return ui.Card(s, new Thickness(18, 15, 18, 8));
    }

    // 할 일 한 줄 (.item): 체크(또는 색 점) · 제목 · 작은 설명 · (마우스를 올리면) 고치기 · 지우기 · 오른쪽 D-day 알약
    UIElement Row(AgendaItem it, bool first, bool withDate, string card)
    {
        bool writable = it.DeskOcc != null && CanWrite;
        if (writable && Is(editing, it.DeskOcc!.Value, card)) return EditRow(it.DeskOcc.Value, first);
        if (writable && Is(deleting, it.DeskOcc!.Value, card)) return DeleteRow(it.DeskOcc.Value, first);

        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (!it.IsTodo) g.Children.Add(ui.EventMark(it.Color));
        else
        {
            var check = ui.Check(it.Done);
            if (CanCheck(it))
            {
                check.ToolTip = it.Done ? "완료 취소" : "완료";
                Ui.Clickable(check, () => _ = ToggleAsync(it), hoverBorder: look.AccentBrush);
            }
            g.Children.Add(check);
        }

        var txt = new StackPanel();
        var title = ui.T(it.Title, look.Fs, it.Done ? look.Muted : look.Text);
        if (it.Done)
            title.TextDecorations = new TextDecorationCollection { new TextDecoration(TextDecorationLocation.Strikethrough, new Pen(look.AccentBrush, 1), 0, TextDecorationUnit.FontRecommended, TextDecorationUnit.FontRecommended) };
        txt.Children.Add(title);
        if (writable)
        {
            var occ = it.DeskOcc!.Value;
            title.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) { e.Handled = true; StartEdit(occ, card); } };
        }
        var parts = new List<string>();
        if (withDate) parts.Add(Ko.DateWd(it.Start));
        if (it.Time.Length > 0) parts.Add(it.Time);
        if (!withDate && it.Start != it.End) parts.Add(Ko.Range(it.Start, it.End));
        if (it.Label.Length > 0) parts.Add(it.Label);
        if (parts.Count > 0) txt.Children.Add(ui.T(string.Join(" · ", parts), look.Fs * 0.78, look.Hi));
        Grid.SetColumn(txt, 1);
        g.Children.Add(txt);

        if (withDate)
        {
            int n = it.Start.DayNumber - today.DayNumber;
            var pill = ui.Pill(Ko.Dday(n), n <= 2, null, 9.5);
            pill.Padding = new Thickness(10, 2, 10, 3);
            pill.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(pill, 3);
            g.Children.Add(pill);
        }
        var row = RowBorder(g, first, new Thickness(0, 8, 0, 8));
        if (writable)
        {
            var acts = RowActions(it.DeskOcc!.Value, card, row);
            Grid.SetColumn(acts, 2);
            g.Children.Add(acts);
        }
        return row;
    }

    UIElement Footer()
    {
        var s = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        int overdue = agenda.Overdue(today);
        if (overdue > 0)
        {
            var t = ui.T($"지난 미완료 {overdue}개 · Desk에서 정리하기", 10.5, look.Hi);
            t.HorizontalAlignment = HorizontalAlignment.Center;
            s.Children.Add(Ui.Clickable(new Border { Child = t, Background = Brushes.Transparent, Margin = new Thickness(0, 0, 0, 6) }, OpenDesk));
        }
        foreach (var err in errors)
        {
            var t = ui.Wrap(err, 10.5, look.Muted);
            t.TextAlignment = TextAlignment.Center;
            s.Children.Add(t);
        }
        var foot = ui.T(Ui.Spaced(syncedAt is { } at ? $"sync {at:MM.dd HH:mm}" : "not synced"), 9, look.Muted);
        foot.HorizontalAlignment = HorizontalAlignment.Center;
        foot.Margin = new Thickness(0, 6, 0, 0);
        s.Children.Add(foot);
        return s;
    }
}
