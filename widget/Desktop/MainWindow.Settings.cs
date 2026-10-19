using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskWidget;

// 설정 탭 (MoodTodo의 settings-grid · srow · seg 구성)
public partial class MainWindow
{
    // 입력 중인 값은 다시 그려도 남도록 컨트롤을 들고 있는다
    PasswordBox? fToken, fGoogleSecret;
    TextBox? fCalendars, fDeskUrl, fGoogleId;
    bool fHolidays;
    string fStatus = "";
    bool fBusy;
    // 구글 로그인
    string gStatus = "";
    bool gBusy, gEditClient;
    List<Google.CalendarInfo> gCalendars = new();

    void ResetForm()
    {
        config = WidgetConfig.Load();
        fToken = fGoogleSecret = null;
        fCalendars = fDeskUrl = fGoogleId = null;
        fHolidays = config.Holidays;
        fStatus = gStatus = "";
        fBusy = gBusy = gEditClient = false;
        gCalendars = DeskSync.ReadGoogleCache()?.Calendars ?? new();
        if (config.GoogleSignedIn && test == null) _ = LoadGoogleCalendarsAsync();
    }

    UIElement BuildSettings()
    {
        if (fCalendars == null) ResetForm();
        var connect = ConnectCard();
        var lookCard = LookCard();
        var widget = WidgetCard();

        var page = new StackPanel { Margin = new Thickness(0, 18, 0, 0) };
        if (WantTwoColumns() && ContentWidth() >= 640)
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var r = new StackPanel();
            r.Children.Add(lookCard);
            r.Children.Add(widget);
            Grid.SetColumn(r, 2);
            g.Children.Add(connect);
            g.Children.Add(r);
            page.Children.Add(g);
        }
        else
        {
            page.Children.Add(connect);
            page.Children.Add(lookCard);
            page.Children.Add(widget);
        }
        return page;
    }

    /* ===== 연결 ===== */

    UIElement ConnectCard()
    {
        var s = new StackPanel();
        s.Children.Add(ui.CardHead(ui.Label("Connect")));

        // Desk (GitHub Gist)
        fToken = Detach(fToken) ?? new PasswordBox();
        var desk = new StackPanel();
        bool hasToken = !string.IsNullOrEmpty(config.TokenSealed);
        desk.Children.Add(WithPlaceholder(fToken, hasToken ? "저장된 토큰 있음 · 바꿀 때만 입력" : "ghp_… 또는 github_pat_…"));
        if (hasToken)
        {
            var st = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 6, 0, 0) };
            st.Children.Add(ui.T(config.GistId is { Length: > 0 } id ? $"연결됨 · gist {id[..Math.Min(8, id.Length)]}…" : "연결됨", 10.5, look.Hi));
            var off = ui.Pill("연결 해제", false, DisconnectDesk, 10);
            off.Margin = new Thickness(8, 0, 0, 0);
            off.Padding = new Thickness(10, 1.5, 10, 2.5);
            st.Children.Add(off);
            desk.Children.Add(st);
        }
        desk.Children.Add(Note("Desk 설정(구름 버튼)의 Gist 동기화에 쓰는 토큰이에요. 같은 토큰을 넣거나 gist 권한만 있는 토큰을 새로 만들어도 돼요."));
        desk.Children.Add(Link("토큰 만들기 ↗", "https://github.com/settings/tokens/new?scopes=gist&description=Desk%20widget"));
        s.Children.Add(SRow("Desk", desk, first: true));

        s.Children.Add(SRow("구글 계정", GoogleBlock()));

        // 로그인 없이 쓰는 다른 방법: iCal 비공개 주소
        fCalendars = Detach(fCalendars) ?? new TextBox
        {
            Style = (Style)Application.Current.FindResource("TextArea"),
            Text = string.Join(Environment.NewLine, config.Calendars),
            Height = 76,
        };
        var cal = new StackPanel();
        cal.Children.Add(WithPlaceholder(fCalendars, "https://calendar.google.com/calendar/ical/…/basic.ics"));
        cal.Children.Add(Note("로그인 대신 쓸 수도 있어요. 구글 캘린더 설정 → 캘린더 통합 → 'iCal 형식의 비공개 주소'(공개 주소 말고)를 한 줄에 하나씩."));
        s.Children.Add(SRow("iCal 주소", cal));

        var hol = new StackPanel { Orientation = Orientation.Horizontal };
        hol.Children.Add(ui.Toggle(fHolidays, v => { fHolidays = v; RenderBody(); }));
        var ht = ui.T("대한민국 공휴일을 빨간 날로", 11, look.Muted);
        ht.Margin = new Thickness(8, 0, 0, 0);
        hol.Children.Add(ht);
        s.Children.Add(SRow("공휴일", hol));

        fDeskUrl = Detach(fDeskUrl) ?? new TextBox { Text = config.DeskUrl };
        s.Children.Add(SRow("Desk 주소", fDeskUrl));

        var save = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 2) };
        save.Children.Add(ui.Pill(fBusy ? "확인 중…" : "저장하고 불러오기", true, fBusy ? null : () => _ = SaveConnectionAsync()));
        if (fStatus.Length > 0)
        {
            var t = ui.Wrap(fStatus, 10.5, look.Hi);
            t.Margin = new Thickness(10, 0, 0, 0);
            t.MaxWidth = 260;
            save.Children.Add(t);
        }
        s.Children.Add(save);
        return ui.Card(s);
    }

    async Task SaveConnectionAsync()
    {
        var cfg = WidgetConfig.Load();
        var token = fToken!.Password.Trim();
        var lines = fCalendars!.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var bad = lines.FirstOrDefault(l => !Uri.TryCreate(DeskSync.NormalizeIcsUrl(l), UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http"));
        if (bad != null) { fStatus = "캘린더 주소를 확인하세요: " + (bad.Length > 40 ? bad[..40] + "…" : bad); RenderBody(); return; }

        if (token.Length > 0)
        {
            fBusy = true;
            fStatus = "";
            RenderBody();
            try
            {
                var id = await Task.Run(() => DeskSync.FindGistAsync(token));
                cfg.Token = token;
                cfg.GistId = id;
                fToken.Clear();
                if (id == null) fStatus = "토큰은 저장했지만 desk-data.json Gist가 없어요. Desk에서 Gist 동기화를 먼저 켜세요.";
            }
            catch (Exception e) when (e is SyncException or HttpRequestException or TaskCanceledException)
            {
                fBusy = false;
                fStatus = "토큰 확인 실패: " + (e is SyncException ? e.Message : "인터넷 연결을 확인하세요");
                RenderBody();
                return;
            }
            fBusy = false;
        }
        cfg.Calendars = lines;
        cfg.Holidays = fHolidays;
        cfg.DeskUrl = string.IsNullOrWhiteSpace(fDeskUrl!.Text) ? WidgetConfig.DefaultDeskUrl : fDeskUrl.Text.Trim();
        cfg.Save();
        config = cfg;
        if (fStatus.Length == 0)
        {
            tab = "today";
            Render();
        }
        else RenderBody();
        await RefreshAsync();
    }

    void DisconnectDesk()
    {
        var cfg = WidgetConfig.Load();
        cfg.Token = null;
        cfg.GistId = null;
        cfg.Save();
        config = cfg;
        fStatus = "Desk 연결을 해제했어요";
        RenderBody();
        _ = RefreshAsync();
    }

    /* ===== 구글 로그인 ===== */

    UIElement GoogleBlock()
    {
        var s = new StackPanel();
        if (config.GoogleSignedIn && !gEditClient)
        {
            var st = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 3, 0, 4) };
            st.Children.Add(ui.T("연결됨 · " + (config.GoogleEmail ?? "구글 계정"), 10.5, look.Hi));
            var off = ui.Pill("로그아웃", false, SignOutGoogle, 10);
            off.Margin = new Thickness(8, 0, 0, 0);
            off.Padding = new Thickness(10, 1.5, 10, 2.5);
            st.Children.Add(off);
            s.Children.Add(st);
            if (gCalendars.Count == 0) s.Children.Add(ui.T(gBusy ? "캘린더 목록을 불러오는 중…" : "캘린더가 없어요", 11, look.Muted));
            foreach (var c in gCalendars)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) };
                var cal = c;
                line.Children.Add(ui.Toggle(config.GoogleShows(c), v => SetGoogleChoice(cal, v)));
                line.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = look.Brush(c.Color), Margin = new Thickness(9, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
                var name = ui.T(c.Name, 11.5);
                name.MaxWidth = 200;
                line.Children.Add(name);
                s.Children.Add(line);
            }
        }
        else
        {
            bool hasClient = !string.IsNullOrEmpty(config.GoogleClientId) && !string.IsNullOrEmpty(config.GoogleClientSecretSealed);
            if (!hasClient || gEditClient)
            {
                fGoogleId = Detach(fGoogleId) ?? new TextBox { Text = config.GoogleClientId ?? "" };
                fGoogleSecret = Detach(fGoogleSecret) ?? new PasswordBox();
                s.Children.Add(WithPlaceholder(fGoogleId, "클라이언트 ID (…apps.googleusercontent.com)"));
                var secret = WithPlaceholder(fGoogleSecret, hasClient ? "저장된 비밀번호 있음 · 바꿀 때만 입력" : "클라이언트 보안 비밀번호");
                ((FrameworkElement)secret).Margin = new Thickness(0, 6, 0, 0);
                s.Children.Add(secret);
                var json = ui.Pill("JSON 파일 불러오기", false, LoadClientJson, 10.5);
                json.HorizontalAlignment = HorizontalAlignment.Left;
                json.Margin = new Thickness(0, 6, 0, 0);
                s.Children.Add(json);
                s.Children.Add(Note("처음 한 번만: Google Cloud에서 프로젝트를 만들고 ① Google Calendar API 사용 ② OAuth 동의 화면(외부, 게시 상태 '프로덕션') ③ 사용자 인증 정보 → OAuth 클라이언트 ID → 유형 '데스크톱 앱'을 만든 뒤 JSON을 받아 불러오세요."));
                s.Children.Add(Link("Google Cloud 콘솔 열기 ↗", "https://console.cloud.google.com/apis/credentials"));
            }
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            row.Children.Add(ui.Pill(gBusy ? "브라우저에서 로그인하세요…" : "Google 로그인", true, gBusy ? null : () => _ = SignInGoogleAsync()));
            if (hasClient && !gEditClient)
            {
                var edit = ui.Pill("클라이언트 바꾸기", false, () => { gEditClient = true; RenderBody(); }, 10);
                edit.Margin = new Thickness(6, 0, 0, 0);
                row.Children.Add(edit);
            }
            s.Children.Add(row);
        }
        if (gStatus.Length > 0)
        {
            var t = ui.Wrap(gStatus, 10.5, look.Hi);
            t.Margin = new Thickness(2, 6, 0, 0);
            s.Children.Add(t);
        }
        return s;
    }

    void LoadClientJson()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "OAuth 클라이언트 JSON", Filter = "JSON (*.json)|*.json" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            if (Google.ReadClientJson(File.ReadAllText(dlg.FileName)) is not { } c)
            {
                gStatus = "OAuth 클라이언트 JSON이 아니에요 (데스크톱 앱 클라이언트에서 받은 파일인지 확인)";
                RenderBody();
                return;
            }
            var cfg = WidgetConfig.Load();
            cfg.GoogleClientId = c.Id;
            cfg.GoogleClientSecret = c.Secret;
            cfg.Save();
            config = cfg;
            fGoogleId = null;
            fGoogleSecret = null;
            gEditClient = false;
            gStatus = "클라이언트를 불러왔어요. 이제 Google 로그인을 누르세요.";
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidOperationException) { gStatus = "파일을 읽지 못했어요: " + e.Message; }
        RenderBody();
    }

    async Task SignInGoogleAsync()
    {
        var cfg = WidgetConfig.Load();
        if (fGoogleId is { Text.Length: > 0 } idBox) cfg.GoogleClientId = idBox.Text.Trim();
        if (fGoogleSecret is { Password.Length: > 0 } secretBox) cfg.GoogleClientSecret = secretBox.Password.Trim();
        if (string.IsNullOrEmpty(cfg.GoogleClientId) || string.IsNullOrEmpty(cfg.GoogleClientSecret))
        {
            gStatus = "클라이언트 ID와 보안 비밀번호를 먼저 넣으세요 (JSON 파일 불러오기도 돼요)";
            RenderBody();
            return;
        }
        cfg.Save();
        config = cfg;
        gBusy = true;
        gStatus = "";
        RenderBody();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            var (id, secret) = (cfg.GoogleClientId!, cfg.GoogleClientSecret!);
            var r = await Task.Run(() => Google.SignInAsync(id, secret, cts.Token));
            cfg = WidgetConfig.Load();
            cfg.GoogleRefreshToken = r.RefreshToken;
            cfg.GoogleEmail = r.Email;
            cfg.Save();
            config = cfg;
            gEditClient = false;
            fGoogleId = null;
            fGoogleSecret = null;
            gCalendars = await Task.Run(() => DeskSync.RefreshGoogleCalendarsAsync(cfg));
        }
        catch (OperationCanceledException) { gStatus = "3분이 지나 로그인을 멈췄어요. 다시 눌러 주세요."; }
        catch (Exception e) { gStatus = e is SyncException ? e.Message : "로그인하지 못했어요: " + e.Message; }
        finally { gBusy = false; }
        ShowFromTray(); // 브라우저에서 돌아오기
        RenderBody();
        _ = RefreshAsync();
    }

    async Task LoadGoogleCalendarsAsync()
    {
        gBusy = true;
        try
        {
            var cfg = config;
            gCalendars = await Task.Run(() => DeskSync.RefreshGoogleCalendarsAsync(cfg));
        }
        catch (Exception e) { gStatus = e is SyncException ? e.Message : "캘린더 목록을 받지 못했어요"; }
        finally { gBusy = false; }
        if (tab == "settings") RenderBody();
    }

    void SetGoogleChoice(Google.CalendarInfo c, bool on)
    {
        var cfg = WidgetConfig.Load();
        cfg.GoogleChoice[c.Id] = on;
        cfg.Save();
        config = cfg;
        RenderBody();
        _ = RefreshAsync();
    }

    void SignOutGoogle()
    {
        var cfg = WidgetConfig.Load();
        var refresh = cfg.GoogleRefreshToken;
        cfg.GoogleRefreshToken = null;
        cfg.GoogleEmail = null;
        cfg.Save();
        config = cfg;
        gCalendars = new();
        gStatus = "로그아웃했어요";
        DeskSync.ClearGoogleCache();
        if (refresh != null) _ = Task.Run(() => Google.RevokeAsync(refresh));
        RenderBody();
        _ = RefreshAsync();
    }

    /* ===== 모양 ===== */

    UIElement LookCard()
    {
        var s = new StackPanel();
        s.Children.Add(ui.CardHead(ui.Label("Look")));
        s.Children.Add(SRow("모드", ui.Seg(new[] { ("light", "라이트"), ("dark", "다크"), ("system", "시스템") }, Settings.Theme, v => SetLook(() => Settings.Theme = v)), first: true));

        var pal = new WrapPanel();
        foreach (var (hex, name) in DesktopSettings.Palette)
        {
            bool on = string.Equals(Settings.Accent, hex, StringComparison.OrdinalIgnoreCase);
            var dot = new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(11),
                Background = look.Brush(hex), BorderBrush = look.CardSolid, BorderThickness = new Thickness(2),
            };
            var ring = new Border
            {
                Child = dot, CornerRadius = new CornerRadius(13), BorderThickness = new Thickness(on ? 1.5 : 1),
                BorderBrush = on ? look.Text : look.Line, Margin = new Thickness(0, 2, 6, 2), ToolTip = name,
            };
            pal.Children.Add(Ui.Clickable(ring, () => SetLook(() => Settings.Accent = hex)));
        }
        s.Children.Add(SRow("포인트 색", pal));
        s.Children.Add(SRow("배경", ui.Seg(new[] { ("dots", "도트"), ("grid", "모눈"), ("check", "체크"), ("none", "없음") }, Settings.Bg, v => SetLook(() => Settings.Bg = v))));
        s.Children.Add(SRow("글꼴", ui.Seg(new[] { ("modern", "프리텐다드"), ("malgun", "맑은 고딕"), ("gulim", "돋움") }, Settings.Font, v => SetLook(() => Settings.Font = v))));
        s.Children.Add(SRow("글자 크기", ui.Seg(new[] { (12.0, "12"), (13.0, "13"), (14.0, "14"), (15.0, "15") }, Settings.FontPx, v => SetLook(() => Settings.FontPx = v))));
        s.Children.Add(SRow("불투명도", ui.Seg(new[] { (85, "85%"), (90, "90%"), (97, "97%"), (100, "100%") }, Settings.Opacity, v => SetLook(() => Settings.Opacity = v))));
        s.Children.Add(SRow("배율", ui.Seg(new[] { (0.8, "80%"), (0.9, "90%"), (1.0, "100%"), (1.1, "110%"), (1.25, "125%") }, Settings.Zoom, SetZoom)));
        return ui.Card(s);
    }

    // 배율을 바꾸면 창도 같은 비율로 키우거나 줄여서 배치가 그대로 보이게 한다
    void SetZoom(double zoom)
    {
        double ratio = zoom / Settings.Zoom;
        Settings.Zoom = zoom;
        Width = Math.Max(MinWidth, Width * ratio);
        Height = Math.Max(MinHeight, Height * ratio);
        SetLook(() => { });
    }

    void SetLook(Action change)
    {
        change();
        SaveSettings();
        ApplyLook();
        Render();
    }

    /* ===== 창 ===== */

    UIElement WidgetCard()
    {
        var s = new StackPanel();
        s.Children.Add(ui.CardHead(ui.Label("Widget")));
        s.Children.Add(SRow("창", ui.Seg(new[] { ("top", "항상 위"), ("desktop", "바탕화면 고정") }, Settings.Mode, v => { SetMode(v); RenderBody(); }), first: true));

        var show = new StackPanel();
        show.Children.Add(ToggleLine("D-day", Settings.ShowDday, v => Settings.ShowDday = v));
        show.Children.Add(ToggleLine("달력", Settings.ShowCalendar, v => Settings.ShowCalendar = v));
        show.Children.Add(ToggleLine("다가오는 일정", Settings.ShowUpcoming, v => Settings.ShowUpcoming = v));
        s.Children.Add(SRow("보이기", show));

        if (test == null)
        {
            var auto = new StackPanel { Orientation = Orientation.Horizontal };
            auto.Children.Add(ui.Toggle(Autostart.IsOn, v => { Autostart.Set(v); RenderBody(); }));
            var at = ui.T("컴퓨터를 켜면 위젯도 켜져요", 11, look.Muted);
            at.Margin = new Thickness(8, 0, 0, 0);
            auto.Children.Add(at);
            s.Children.Add(SRow("자동 실행", auto));
        }

        var reset = ui.Pill("창 위치 초기화", false, ResetPosition);
        reset.HorizontalAlignment = HorizontalAlignment.Left;
        s.Children.Add(SRow("위치", reset));
        s.Children.Add(Note("Desk 위젯 1.3 · 오늘 카드의 + add로 추가, 줄에 마우스를 올려 수정 · 삭제, 동그라미로 완료 체크. 모두 Desk에 저장돼요. 메모 · 반복 설정은 Desk에서 고치세요."));
        return ui.Card(s);

        UIElement ToggleLine(string text, bool on, Action<bool> set)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            p.Children.Add(ui.Toggle(on, v => { set(v); SaveSettings(); RenderBody(); }));
            var t = ui.T(text, 11, look.Text);
            t.Margin = new Thickness(8, 0, 0, 0);
            p.Children.Add(t);
            return p;
        }
    }

    /* ===== 조각 ===== */

    // .srow: 왼쪽 84px 이름, 오른쪽 조절기
    Border SRow(string name, UIElement control, bool first = false)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var n = ui.T(name, 11, look.Muted);
        n.VerticalAlignment = VerticalAlignment.Top;
        n.Margin = new Thickness(0, 4, 8, 0);
        g.Children.Add(n);
        Grid.SetColumn(control, 1);
        g.Children.Add(control);
        return new Border { Child = g, Padding = new Thickness(0, 9, 0, 9), BorderBrush = look.Line2, BorderThickness = new Thickness(0, first ? 0 : 1, 0, 0) };
    }

    TextBlock Note(string text)
    {
        var t = ui.Wrap(text, 10.5, look.Muted);
        t.Margin = new Thickness(2, 6, 0, 2);
        return t;
    }

    UIElement Link(string text, string url)
    {
        var t = ui.T(text, 10.5, look.Hi);
        t.TextDecorations = TextDecorations.Underline;
        return Ui.Clickable(new Border { Child = t, Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(2, 2, 0, 0) }, () => App.OpenUrl(url));
    }

    // 입력칸 위에 회색 안내 글자를 겹친다 (WPF에는 placeholder가 없다)
    UIElement WithPlaceholder(Control input, string hint, Thickness? margin = null, double size = 11.5)
    {
        var g = new Grid();
        g.Children.Add(input);
        var h = ui.T(hint, size, look.Muted);
        h.IsHitTestVisible = false;
        h.Margin = margin ?? (input is TextBox { AcceptsReturn: true } ? new Thickness(12, 8, 12, 0) : new Thickness(13, 0, 13, 0));
        h.VerticalAlignment = input is TextBox { AcceptsReturn: true } ? VerticalAlignment.Top : VerticalAlignment.Center;
        g.Children.Add(h);
        void Update() => h.Visibility = input switch
        {
            PasswordBox p => p.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed,
            TextBox t => t.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed,
            _ => Visibility.Collapsed,
        };
        if (input is PasswordBox pb) pb.PasswordChanged += (_, _) => Update();
        if (input is TextBox tb) tb.TextChanged += (_, _) => Update();
        Update();
        return g;
    }

    // 이전에 그린 화면에서 컨트롤을 떼어 다시 쓸 수 있게 한다
    static T? Detach<T>(T? c) where T : FrameworkElement
    {
        if (c?.Parent is Panel p) p.Children.Remove(c);
        else if (c?.Parent is Decorator d) d.Child = null;
        return c;
    }
}
