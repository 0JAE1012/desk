using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DeskWidget;

// Desk 일정 쓰기: 추가(오늘 카드 아래 add 줄) · 고치기 · 지우기 · 완료 체크. 모두 Desk(Gist)에 저장된다.
// MoodTodo처럼 줄에 마우스를 올리면 고치기 · 지우기 단추가 나오고, 제목을 두 번 눌러도 고칠 수 있다.
public partial class MainWindow
{
    const string WriteFailed = "Desk에 저장하지 못했어요";

    // 추가 줄
    bool adding;
    TextBox? addBox;  // 다시 그려도 쓰던 글자가 남도록 들고 있는다

    // 고치는 중인 줄 (같은 일정이 두 카드 · 여러 회차에 보일 수 있어서 카드와 회차 날짜까지 본다)
    (string Id, string Card, DateOnly Key)? editing;
    TextBox? editBox;
    string editKind = "todo", editCat = "";
    int editShift;

    // 지울지 묻는 중인 줄
    (string Id, string Card, DateOnly Key)? deleting;

    bool CanWrite => test != null ? testDeskJson != null : !string.IsNullOrEmpty(config.TokenSealed);
    bool CanCheck(AgendaItem it) => it.DeskOcc != null && CanWrite;
    bool CanAdd => agenda.Desk != null && CanWrite;

    static bool Is((string Id, string Card, DateOnly Key)? row, Occurrence o, string card) =>
        row is { } r && r.Id == o.Task.Id && r.Card == card && r.Key == o.Start;

    /* ===== 추가 ===== */

    UIElement AddLine(bool first)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var plus = ui.Icon("", 10, look.Muted);
        plus.Margin = new Thickness(0, 1, 7, 0);
        var text = ui.T(Ui.Spaced("add", upper: false), 10.5, look.Muted);
        row.Children.Add(plus);
        row.Children.Add(text);
        var b = new Border
        {
            Child = row, Background = Brushes.Transparent, Padding = new Thickness(0, 9, 0, 7),
            BorderBrush = look.Line2, BorderThickness = new Thickness(0, first ? 0 : 1, 0, 0),
            ToolTip = Ko.Date(selected) + "에 일정 추가",
        };
        b.MouseEnter += (_, _) => plus.Foreground = text.Foreground = look.Hi;
        b.MouseLeave += (_, _) => plus.Foreground = text.Foreground = look.Muted;
        return Ui.Clickable(b, OpenAdd);
    }

    void OpenAdd()
    {
        adding = true;
        RenderBody();
        FocusBox(addBox);
    }

    void CloseAdd()
    {
        adding = false;
        if (addBox != null) addBox.Text = "";
        RenderBody();
    }

    // 입력 줄: 빈 동그라미(또는 일정 점) · 밑줄 입력칸 · 닫기, 그 아래 종류와 카테고리
    UIElement AddRow(bool first)
    {
        var desk = agenda.Desk!;
        var cat = AddCategory(desk);
        addBox ??= LineBox(OnAddKey);
        var close = ui.IconButton("", "닫기 (Esc)", CloseAdd);
        close.Width = close.Height = 24;
        var s = new StackPanel();
        s.Children.Add(InputLine(Settings.AddKind, cat.Color, addBox, "쓰고 Enter · \"14:00 회의\"도 돼요", close));
        s.Children.Add(KindAndCats(desk, Settings.AddKind, k => { Settings.AddKind = k; SaveSettings(); }, cat.Id, c => { Settings.AddCat = c; SaveSettings(); }));
        return RowBorder(s, first, new Thickness(0, 9, 0, 9));
    }

    // 마지막으로 고른 카테고리, 없으면 Desk의 새 일정 창처럼 첫 카테고리
    DeskCategory AddCategory(DeskState desk) => desk.Cats.FirstOrDefault(c => c.Id == Settings.AddCat) ?? desk.Cats[0];

    void OnAddKey(object sender, KeyEventArgs e) => OnBoxKey(e, () => _ = AddAsync(), CloseAdd);

    async Task AddAsync()
    {
        if (addBox == null || agenda.Desk is not { } desk) return;
        var text = addBox.Text.Trim();
        if (text.Length == 0) return;
        var task = NewTask.FromInput(text, AddCategory(desk).Id, Settings.AddKind, selected);
        if (task.Title.Length == 0) return; // 시간만 쓴 경우
        addBox.Text = "";
        bool ok = await WriteAsync(
            json => DeskSync.WithNewTask(json, task),
            cfg => DeskSync.AddTaskLocally(cfg, task),
            cfg => DeskSync.AddTaskAsync(cfg, task),
            cfg => DeskSync.RestoreTaskLocally(cfg, task.Id, null),
            $"\"{task.Title}\" 추가");
        // 실패하면 쓴 글자를 돌려준다 (그사이 다른 걸 쓰고 있지 않으면)
        if (!ok && addBox.Text.Length == 0)
        {
            adding = true;
            addBox.Text = text;
            RenderBody();
            FocusBox(addBox);
        }
    }

    /* ===== 고치기 ===== */

    // 줄 오른쪽의 고치기 · 지우기 단추 (MoodTodo .acts). 줄에 마우스를 올렸을 때만 나타나서, 평소에는 제목 자리를 줄이지 않는다.
    FrameworkElement RowActions(Occurrence o, string card, Border row)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6, -2, 0, 0) };
        var edit = ui.IconButton("", "고치기 (제목을 두 번 눌러도 돼요)", () => StartEdit(o, card));
        var del = ui.IconButton("", "지우기", () => AskDelete(o, card));
        foreach (var b in new[] { edit, del })
        {
            b.Width = b.Height = 24;
            ((TextBlock)b.Child).FontSize = 11;
            p.Children.Add(b);
        }
        row.MouseEnter += (_, _) => p.Visibility = Visibility.Visible;
        row.MouseLeave += (_, _) => p.Visibility = Visibility.Collapsed;
        return p;
    }

    void StartEdit(Occurrence o, string card)
    {
        var t = o.Task;
        editing = (t.Id, card, o.Start);
        deleting = null;
        editKind = t.IsEvent ? "event" : "todo";
        editCat = t.Cat;
        editShift = 0;
        editBox ??= LineBox((_, e) => OnBoxKey(e, () => _ = SaveEditAsync(), CancelEdit));
        editBox.Text = NewTask.ToInput(t);
        RenderBody();
        FocusBox(editBox);
    }

    void CancelEdit()
    {
        editing = null;
        RenderBody();
    }

    // 고치는 줄: 입력칸(시간 포함) · 저장 · 취소, 종류와 카테고리, 날짜 옮기기
    UIElement EditRow(Occurrence o, bool first)
    {
        var desk = agenda.Desk!;
        var t = o.Task;
        var color = desk.Cats.FirstOrDefault(c => c.Id == editCat)?.Color ?? desk.ColorOf(t);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(ui.IconButton("", "저장 (Enter)", () => _ = SaveEditAsync()));
        buttons.Children.Add(ui.IconButton("", "취소 (Esc)", CancelEdit));
        foreach (Border b in buttons.Children) b.Width = b.Height = 24;

        var s = new StackPanel();
        s.Children.Add(InputLine(editKind, color, editBox!, "제목 · \"14:00 회의\"처럼 시간도", buttons));
        s.Children.Add(KindAndCats(desk, editKind, k => editKind = k, editCat, c => editCat = c));

        // 날짜: ‹ 10월 21일 (수) › — 여러 날이면 기간째, 반복이면 모든 회차가 같이 옮겨진다
        var date = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(23, 0, 0, 0) };
        var prev = ui.IconButton("", "하루 앞으로", () => { editShift--; RenderBody(); });
        var next = ui.IconButton("", "하루 뒤로", () => { editShift++; RenderBody(); });
        prev.Width = prev.Height = next.Width = next.Height = 22;
        var (from, to) = (o.Start.AddDays(editShift), o.End.AddDays(editShift));
        var label = ui.T(from == to ? Ko.DateLong(from) : Ko.Range(from, to), 10.5, editShift == 0 ? look.Text : look.Hi);
        label.Margin = new Thickness(2, 0, 2, 0);
        date.Children.Add(prev);
        date.Children.Add(label);
        date.Children.Add(next);
        if (t.Repeats)
        {
            var note = ui.T("반복 일정이라 모든 회차가 같이 바뀌어요", 10, look.Muted);
            note.Margin = new Thickness(8, 0, 0, 0);
            date.Children.Add(note);
        }
        s.Children.Add(date);
        return RowBorder(s, first, new Thickness(0, 9, 0, 6));
    }

    async Task SaveEditAsync()
    {
        if (editing is not { } ed || editBox == null || agenda.Desk is not { } desk) return;
        if (desk.Tasks.FirstOrDefault(x => x.Id == ed.Id) is not { } t) { CancelEdit(); return; }
        var (title, start, end) = NewTask.SplitTime(editBox.Text);
        if (title.Length == 0) return; // 제목을 다 지웠으면 저장하지 않는다 (지우기는 휴지통 단추로)
        editing = null;
        bool same = editBox.Text.Trim() == NewTask.ToInput(t) && editKind == (t.IsEvent ? "event" : "todo") && editCat == t.Cat && editShift == 0;
        if (same) { RenderBody(); return; }
        var edit = new TaskEdit(title, start, end, editKind, editCat, editShift);
        var before = test == null ? DeskSync.TaskJson(config, t.Id) : null;
        await WriteAsync(
            json => DeskSync.WithEdit(json, t.Id, edit),
            cfg => DeskSync.EditTaskLocally(cfg, t.Id, edit),
            cfg => DeskSync.EditTaskAsync(cfg, t.Id, edit),
            cfg => before == null ? null : DeskSync.RestoreTaskLocally(cfg, t.Id, before),
            $"\"{title}\" 수정");
    }

    /* ===== 지우기 ===== */

    void AskDelete(Occurrence o, string card)
    {
        deleting = (o.Task.Id, card, o.Start);
        editing = null;
        RenderBody();
    }

    // 지울지 묻는 줄: 제목 · (반복이면 안내) · [지우기] [취소]
    UIElement DeleteRow(Occurrence o, bool first)
    {
        var t = o.Task;
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(27, 0, 8, 0) };
        txt.Children.Add(ui.T($"'{t.Title}' 지울까요?", look.Fs));
        txt.Children.Add(ui.T(t.Repeats ? "반복되는 모든 회차가 함께 지워져요" : "Desk에서도 지워져요", look.Fs * 0.78, look.Hi));
        g.Children.Add(txt);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var yes = ui.Pill("지우기", true, () => _ = DeleteAsync(t), 10);
        var no = ui.Pill("취소", false, () => { deleting = null; RenderBody(); }, 10);
        no.Margin = new Thickness(4, 0, 0, 0);
        btns.Children.Add(yes);
        btns.Children.Add(no);
        Grid.SetColumn(btns, 1);
        g.Children.Add(btns);
        return RowBorder(g, first, new Thickness(0, 8, 0, 8));
    }

    async Task DeleteAsync(DeskTask t)
    {
        deleting = null;
        var before = test == null ? DeskSync.TaskJson(config, t.Id) : null;
        await WriteAsync(
            json => DeskSync.WithoutTask(json, t.Id),
            cfg => DeskSync.DeleteTaskLocally(cfg, t.Id),
            cfg => DeskSync.DeleteTaskAsync(cfg, t.Id),
            cfg => before == null ? null : DeskSync.RestoreTaskLocally(cfg, t.Id, before),
            $"\"{t.Title}\" 삭제");
    }

    /* ===== 체크 ===== */

    /// <summary>Desk 할 일 완료 체크</summary>
    async Task ToggleAsync(AgendaItem it)
    {
        if (it.DeskOcc is not { } occ) return;
        var (id, key, done) = (occ.Task.Id, occ.Start, !it.Done);
        await WriteAsync(
            json => DeskSync.WithDone(json, id, key, done),
            cfg => DeskSync.SetDoneLocally(cfg, id, key, done),
            cfg => DeskSync.SetDoneAsync(cfg, id, key, done),
            cfg => DeskSync.SetDoneLocally(cfg, id, key, !done),
            "체크");
    }

    /* ===== 조각 ===== */

    TextBox LineBox(KeyEventHandler onKey)
    {
        var b = new TextBox
        {
            Style = (Style)FindResource("LineInput"), MaxLength = 200,
            ToolTip = "앞이나 뒤에 시간을 쓰면 시간 일정이 돼요\n예: 14:00 회의 · 9:30-11:00 수업",
        };
        b.PreviewKeyDown += onKey;
        return b;
    }

    // [동그라미 또는 일정 점] [밑줄 입력칸] [오른쪽 단추]
    Grid InputLine(string kind, string color, TextBox box, string hint, FrameworkElement right)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        FrameworkElement mark = kind == "event"
            ? ui.EventMark(color)
            : new Ellipse { Width = 17, Height = 17, Stroke = look.Line, StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 2, 1.6 }, Margin = new Thickness(0, 0, 10, 0) };
        mark.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(mark);
        box.FontSize = look.Fs;
        var input = WithPlaceholder(Detach(box)!, hint, new Thickness(0, 0, 0, 1), look.Fs * 0.92);
        Grid.SetColumn(input, 1);
        g.Children.Add(input);
        right.Margin = new Thickness(6, 0, 0, 0);
        right.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(right, 2);
        g.Children.Add(right);
        return g;
    }

    // [할 일] [일정] | [● 카테고리] … — 고르면 바로 다시 그린다
    WrapPanel KindAndCats(DeskState desk, string kind, Action<string> setKind, string catId, Action<string> setCat)
    {
        var opts = new WrapPanel { Margin = new Thickness(27, 7, 0, 0) };
        foreach (var (k, label) in new[] { ("todo", "할 일"), ("event", "일정") })
        {
            var p = ui.Pill(label, kind == k, () => { setKind(k); RenderBody(); }, 10);
            p.Padding = new Thickness(10, 2, 10, 3);
            p.Margin = new Thickness(0, 0, 4, 4);
            opts.Children.Add(p);
        }
        opts.Children.Add(new Border { Width = 1, Height = 12, Background = look.Line, Margin = new Thickness(4, 0, 8, 4), VerticalAlignment = VerticalAlignment.Center });
        foreach (var c in desk.Cats) opts.Children.Add(CatChip(c, c.Id == catId, () => { setCat(c.Id); RenderBody(); }));
        return opts;
    }

    // 카테고리 고르기: 색 점 + 이름. 고른 것은 포인트 색 테두리
    Border CatChip(DeskCategory c, bool on, Action pick)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = look.Brush(c.Color), Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(ui.T(c.Label, 10, on ? look.Text : look.Muted));
        var b = new Border
        {
            Child = row, Padding = new Thickness(9, 2, 10, 3), Margin = new Thickness(0, 0, 4, 4),
            Background = on ? look.Soft : look.CardSolid, BorderBrush = on ? look.AccentBrush : look.Line, BorderThickness = new Thickness(1),
        };
        Ui.Round(b);
        return Ui.Clickable(b, pick, hoverBorder: on ? null : look.AccentBrush);
    }

    Border RowBorder(UIElement child, bool first, Thickness padding) => new()
    {
        Child = child, Padding = padding, Background = Brushes.Transparent,
        BorderBrush = look.Line2, BorderThickness = new Thickness(0, first ? 0 : 1, 0, 0),
    };

    // Enter = 확인, Esc = 닫기
    void OnBoxKey(KeyEventArgs e, Action submit, Action close)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            close();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            submit();
        }
        // 한글을 조합하던 중에 누른 Enter는 ImeProcessed로 온다. 조합한 글자가 들어간 다음에 처리한다.
        // (Enter가 한 번 더 오면 그때 처리되고, 이건 이미 끝난 뒤라 그냥 지나간다)
        else if (e.Key == Key.ImeProcessed && e.ImeProcessedKey == Key.Enter)
            Dispatcher.BeginInvoke(DispatcherPriority.Background, submit);
    }

    // 위젯이 활성일 때만 (다른 앱을 쓰는 중에 저장 실패로 돌아와도 포커스를 뺏지 않게)
    void FocusBox(TextBox? box) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
    {
        if (box == null || box.Parent == null || !IsActive) return;
        box.Focus();
        Keyboard.Focus(box);
        box.CaretIndex = box.Text.Length;
    });

    /// <summary>
    /// Gist에 쓰기. 캐시를 먼저 고쳐 화면에 바로 보이고(local), 뒤에서 최신 Gist에 반영해 올린다(remote).
    /// 실패하면 캐시를 되돌리고(undo) Gist를 다시 받는다. 시험 모드에서는 testDeskJson만 고친다.
    /// </summary>
    async Task<bool> WriteAsync(Func<string, string> inTest, Func<WidgetConfig, DeskState?> local,
        Func<WidgetConfig, Task<DeskState>> remote, Func<WidgetConfig, DeskState?> undo, string what)
    {
        if (test != null)
        {
            testDeskJson = inTest(testDeskJson!);
            agenda = agenda.WithDesk(DeskState.Parse(testDeskJson));
            RenderBody();
            return true;
        }
        var cfg = config;
        saving++;
        if (local(cfg) is { } now)
        {
            agenda = agenda.WithDesk(now);
            RenderBody();
        }
        DeskState? state = null;
        string? failure = null;
        try
        {
            state = await Task.Run(() => remote(cfg));
        }
        catch (Exception e)
        {
            failure = $"{WriteFailed} ({what}): " + (e is SyncException ? e.Message : "인터넷 연결을 확인하세요");
        }
        finally
        {
            saving--;
        }
        if (failure != null)
        {
            if (undo(cfg) is { } back) agenda = agenda.WithDesk(back);
            await RefreshAsync();
            errors = errors.Append(failure).ToArray();
            Render();
            return false;
        }
        // 연달아 올리는 중이면 화면은 캐시 그대로 두고, 마지막 결과로 한 번에 바꾼다
        if (saving == 0) agenda = agenda.WithDesk(state!);
        errors = errors.Where(e => !e.StartsWith(WriteFailed, StringComparison.Ordinal)).ToArray();
        Render();
        return true;
    }
}
