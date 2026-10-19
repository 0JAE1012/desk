using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DeskWidget;

/// <summary>MoodTodo 스타일 조각들(card · label · pill · seg · toggle · ck)을 코드로 만든다.</summary>
sealed class Ui(Look L)
{
    public const string IconFont = "Segoe Fluent Icons, Segoe MDL2 Assets";
    static readonly Geometry CheckGeo = Geometry.Parse("M2.5,6.2 L5,8.6 L9.6,3.6");

    public Look Look => L;

    public TextBlock T(string text, double? size = null, Brush? fg = null) => new()
    {
        Text = text,
        FontFamily = L.Font,
        FontSize = size ?? L.Fs,
        FontWeight = FontWeights.Normal,
        Foreground = fg ?? L.Text,
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public TextBlock Wrap(string text, double? size = null, Brush? fg = null)
    {
        var t = T(text, size, fg);
        t.TextWrapping = TextWrapping.Wrap;
        t.TextTrimming = TextTrimming.None;
        t.LineHeight = (size ?? L.Fs) * 1.65;
        return t;
    }

    // WPF에는 자간 속성이 없어서 좁은 공백(U+2009)으로 letter-spacing을 흉내 낸다
    public static string Spaced(string s, bool upper = true) => string.Join(" ", (upper ? s.ToUpperInvariant() : s).ToCharArray());

    public TextBlock Label(string en, bool gray = false) => T(Spaced(en), 10, gray ? L.Muted : L.Hi);

    public TextBlock Icon(string glyph, double size = 13, Brush? fg = null) => new()
    {
        Text = glyph,
        FontFamily = new FontFamily(IconFont),
        FontSize = size,
        Foreground = fg ?? L.Muted,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public Border Card(UIElement child, Thickness? padding = null) => new()
    {
        Child = child,
        Background = L.Card,
        BorderBrush = L.Line,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(24),
        Padding = padding ?? new Thickness(18, 15, 18, 15),
        Margin = new Thickness(0, 0, 0, 16),
    };

    /// <summary>카드 머리: 왼쪽 라벨, 오른쪽 아무거나</summary>
    public Grid CardHead(UIElement left, UIElement? right = null)
    {
        var g = new Grid { Margin = new Thickness(0, 0, 0, 10), MinHeight = 22 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(left);
        if (right != null) { Grid.SetColumn(right, 1); g.Children.Add(right); }
        return g;
    }

    /// <summary>알약 버튼 (.pill-btn / .seg button). on이면 포인트 색으로 채운다.</summary>
    public Border Pill(string text, bool on, Action? click, double size = 10.5, bool spaced = false)
    {
        var b = new Border
        {
            Child = T(spaced ? Spaced(text) : text, size, on ? L.OnAcc : L.Text),
            Background = on ? L.AccentBrush : L.CardSolid,
            BorderBrush = on ? L.AccentBrush : L.Line,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 3.5, 12, 4),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Round(b);
        if (click != null && !on) Clickable(b, click, hoverBorder: L.AccentBrush);
        else if (click != null) Clickable(b, click);
        return b;
    }

    public WrapPanel Seg<T>(IEnumerable<(T Value, string Text)> options, T current, Action<T> pick)
    {
        var p = new WrapPanel();
        foreach (var (v, text) in options)
        {
            var pill = Pill(text, EqualityComparer<T>.Default.Equals(v, current), () => pick(v));
            pill.Margin = new Thickness(0, 2, 5, 2);
            p.Children.Add(pill);
        }
        return p;
    }

    /// <summary>켜고 끄는 스위치 (.toggle)</summary>
    public Border Toggle(bool on, Action<bool> change)
    {
        var knob = new Ellipse
        {
            Width = 11, Height = 11, Fill = Brushes.White,
            HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Margin = new Thickness(2),
        };
        var track = new Border
        {
            Width = 26, Height = 15, CornerRadius = new CornerRadius(7.5),
            Background = on ? L.AccentBrush : L.Line,
            Child = knob,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        Clickable(track, () => change(!on));
        return track;
    }

    /// <summary>동그란 체크 (.ck). Desk 할 일은 읽기 전용이라 누를 수 없다.</summary>
    public Border Check(bool done)
    {
        return new Border
        {
            Width = 17, Height = 17,
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1.5),
            BorderBrush = done ? L.AccentBrush : L.Line,
            Background = done ? L.AccentBrush : L.CardSolid,
            Margin = new Thickness(0, 1, 10, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Child = done
                ? new Path { Data = CheckGeo, Stroke = L.OnAcc, StrokeThickness = 1.7, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round, Width = 12, Height = 12, Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                : null,
        };
    }

    /// <summary>일정(할 일이 아닌 것) 앞에 붙는 색 점. 체크와 같은 폭을 차지한다.</summary>
    public FrameworkElement EventMark(string colorHex) => new Border
    {
        Width = 17, Height = 17, Margin = new Thickness(0, 1, 10, 0), VerticalAlignment = VerticalAlignment.Top,
        Child = new Ellipse { Width = 7, Height = 7, Fill = L.Brush(colorHex), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
    };

    public Border IconButton(string glyph, string tip, Action click, bool on = false)
    {
        var b = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(14),
            Background = on ? L.AccentBrush : Brushes.Transparent,
            Child = Icon(glyph, 13, on ? L.OnAcc : L.Muted),
            ToolTip = tip,
        };
        Clickable(b, click, hoverBg: on ? null : L.Line2);
        return b;
    }

    /// <summary>CSS의 border-radius: 999px처럼 양 끝을 반원으로. WPF는 큰 반경을 타원으로 그려서 높이에 맞춘다.</summary>
    public static T Round<T>(T b) where T : Border
    {
        b.SizeChanged += (_, e) => b.CornerRadius = new CornerRadius(e.NewSize.Height / 2);
        return b;
    }

    public Border Divider() => new() { Height = 1, Background = L.Line2 };

    /// <summary>진행 막대 (.prog)</summary>
    public Grid Progress(int done, int total)
    {
        var g = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var track = new Grid { Height = 4, VerticalAlignment = VerticalAlignment.Center };
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(done, 0.0001), GridUnitType.Star) });
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(total - done, 0.0001), GridUnitType.Star) });
        var bg = new Border { CornerRadius = new CornerRadius(2), Background = L.Line2 };
        Grid.SetColumnSpan(bg, 2);
        track.Children.Add(bg);
        if (done > 0) track.Children.Add(new Border { CornerRadius = new CornerRadius(2), Background = L.AccentBrush });
        g.Children.Add(track);
        var n = T($"{done}/{total}", 10, L.Muted);
        n.Margin = new Thickness(10, 0, 0, 0);
        Grid.SetColumn(n, 1);
        g.Children.Add(n);
        return g;
    }

    /// <summary>마우스로 누를 수 있게 만든다. 누른 채 밖으로 나가서 떼면 취소.</summary>
    public static T Clickable<T>(T el, Action click, Brush? hoverBg = null, Brush? hoverBorder = null) where T : FrameworkElement
    {
        el.Cursor = Cursors.Hand;
        Brush? bg0 = null, bd0 = null;
        bool pressed = false;
        el.MouseEnter += (_, _) =>
        {
            if (el is Border b)
            {
                if (hoverBg != null) { bg0 = b.Background; b.Background = hoverBg; }
                if (hoverBorder != null) { bd0 = b.BorderBrush; b.BorderBrush = hoverBorder; }
            }
        };
        el.MouseLeave += (_, _) =>
        {
            if (el is Border b)
            {
                if (hoverBg != null) b.Background = bg0;
                if (hoverBorder != null) b.BorderBrush = bd0;
            }
        };
        el.MouseLeftButtonDown += (_, e) => { pressed = true; el.CaptureMouse(); e.Handled = true; };
        el.MouseLeftButtonUp += (_, e) =>
        {
            if (!pressed) return;
            pressed = false;
            el.ReleaseMouseCapture();
            e.Handled = true;
            // 캡처 중에는 IsMouseOver가 늘 참이라 위치로 판단한다
            var p = e.GetPosition(el);
            if (p.X >= 0 && p.Y >= 0 && p.X <= el.ActualWidth && p.Y <= el.ActualHeight) click();
        };
        return el;
    }
}
