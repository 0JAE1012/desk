using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace DeskWidget;

/// <summary>MoodTodo의 색 체계(style.css의 light/dark 변수 + applyLook)를 WPF 붓으로 옮긴 것.</summary>
public sealed class Look
{
    public bool Dark { get; private init; }
    public Color Accent { get; private init; }
    public Brush Bg { get; private init; } = null!;        // 창 바탕 (불투명도 반영)
    public Brush Card { get; private init; } = null!;      // 카드 (불투명도 반영)
    public Brush CardSolid { get; private init; } = null!;
    public Brush Nav { get; private init; } = null!;
    public Brush Line { get; private init; } = null!;
    public Brush Line2 { get; private init; } = null!;
    public Brush Text { get; private init; } = null!;
    public Brush Muted { get; private init; } = null!;
    public Brush AccentBrush { get; private init; } = null!;
    public Brush Soft { get; private init; } = null!;      // 포인트 색을 옅게
    public Brush Hi { get; private init; } = null!;        // 포인트 색을 글자로 읽히게 진하게/밝게
    public Brush OnAcc { get; private init; } = null!;     // 포인트 색 위 글자
    public Brush? Pattern { get; private init; }
    public FontFamily Font { get; private init; } = null!;
    public double Fs { get; private init; }

    public static bool SystemDark()
    {
        var v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
        return v is int i && i == 0;
    }

    public static Look From(DesktopSettings s)
    {
        bool dark = s.Theme == "dark" || (s.Theme == "system" && SystemDark());
        var accent = Parse(s.Accent, Parse("#b9a9e2", Colors.Plum));
        double op = Math.Clamp(s.Opacity, 50, 100) / 100.0;

        Color bg, card, line, line2, text, muted, dot, gridC, gridL;
        if (dark)
        {
            (bg, card, line, line2) = (Hex("#19181a"), Hex("#232224"), Hex("#343235"), Hex("#2b292c"));
            (text, muted) = (Hex("#e8e5e7"), Hex("#8d888c"));
            (dot, gridC, gridL) = (Rgba(255, 255, 255, .055), Rgba(255, 255, 255, .014), Rgba(255, 255, 255, .022));
        }
        else
        {
            (bg, card, line, line2) = (Hex("#faf9f9"), Hex("#ffffff"), Hex("#ebe9ea"), Hex("#f3f1f2"));
            (text, muted) = (Hex("#575456"), Hex("#aaa5a8"));
            (dot, gridC, gridL) = (Rgba(150, 140, 145, .18), Rgba(150, 140, 145, .028), Rgba(150, 140, 145, .045));
        }

        var ink = InkColor(accent, dark);
        var onAcc = Luminance(accent) > 0.62 ? InkColor(accent, false, 0.16) : Colors.White;
        var soft = dark ? Mix(accent, card, .22) : Mix(accent, Colors.White, .16);

        return new Look
        {
            Dark = dark,
            Accent = accent,
            Bg = Freeze(WithAlpha(bg, op)),
            Card = Freeze(WithAlpha(card, op)),
            CardSolid = Freeze(card),
            Nav = Freeze(WithAlpha(card, .75 * op)),
            Line = Freeze(line),
            Line2 = Freeze(line2),
            Text = Freeze(text),
            Muted = Freeze(muted),
            AccentBrush = Freeze(accent),
            Soft = Freeze(soft),
            Hi = Freeze(ink),
            OnAcc = Freeze(onAcc),
            Pattern = PatternBrush(s.Bg, dot, gridC, gridL),
            Font = new FontFamily(s.Font switch
            {
                "malgun" => "Malgun Gothic",
                "gulim" => "Dotum, 돋움, Gulim, Malgun Gothic",
                _ => "Pretendard, Pretendard Variable, Malgun Gothic",
            }),
            Fs = Math.Clamp(s.FontPx, 11, 17),
        };
    }

    // 도트 · 모눈 · 깅엄 체크 배경 (style.css의 bg-dots / bg-grid / bg-check)
    static Brush? PatternBrush(string kind, Color dot, Color gridC, Color gridL)
    {
        DrawingBrush? b = kind switch
        {
            "dots" => Tile(18, new GeometryDrawing(new SolidColorBrush(dot), null, new EllipseGeometry(new Point(9, 9), 1.2, 1.2))),
            "grid" => Tile(18, new DrawingGroup
            {
                Children =
                {
                    new GeometryDrawing(new SolidColorBrush(gridL), null, new RectangleGeometry(new Rect(0, 0, 18, 1))),
                    new GeometryDrawing(new SolidColorBrush(gridL), null, new RectangleGeometry(new Rect(0, 0, 1, 18))),
                    new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 18, 18))),
                },
            }),
            "check" => Tile(22, new DrawingGroup
            {
                Children =
                {
                    new GeometryDrawing(new SolidColorBrush(gridC), null, new RectangleGeometry(new Rect(0, 0, 11, 22))),
                    new GeometryDrawing(new SolidColorBrush(gridC), null, new RectangleGeometry(new Rect(0, 0, 22, 11))),
                    new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 22, 22))),
                },
            }),
            _ => null,
        };
        b?.Freeze();
        return b;

        static DrawingBrush Tile(double size, Drawing d)
        {
            // 패턴 크기를 정확히 맞추려고 투명한 바탕 칸을 같이 그린다
            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, size, size))));
            group.Children.Add(d);
            return new DrawingBrush(group)
            {
                TileMode = TileMode.Tile,
                Viewport = new Rect(0, 0, size, size),
                ViewportUnits = BrushMappingMode.Absolute,
                Stretch = Stretch.None,
            };
        }
    }

    /* ===== 색 계산 (MoodTodo app.js의 hexRGB · luminance · inkColor) ===== */

    public static Color Hex(string hex) => Parse(hex, Colors.Gray);

    public static Color Parse(string? hex, Color fallback)
    {
        try { return hex is { Length: 7 } && hex[0] == '#' ? (Color)ColorConverter.ConvertFromString(hex) : fallback; }
        catch (FormatException) { return fallback; }
    }

    public static double Luminance(Color c)
    {
        static double F(double v) { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
        return 0.2126 * F(c.R) + 0.7152 * F(c.G) + 0.0722 * F(c.B);
    }

    // 같은 색을 진하게(라이트) 또는 밝게(다크) 만들어 글자색으로 쓴다
    public static Color InkColor(Color c, bool dark, double limit = 0.22)
    {
        double[] v = { c.R, c.G, c.B };
        double[] target = dark ? new double[] { 255, 255, 255 } : v.Select(x => Math.Round(x * 0.28)).ToArray();
        bool Ok() => dark ? Luminance(ToColor(v)) >= 0.42 : Luminance(ToColor(v)) <= limit;
        for (int i = 0; i < 24 && !Ok(); i++)
            for (int k = 0; k < 3; k++) v[k] = Math.Round(v[k] + (target[k] - v[k]) * 0.12);
        return ToColor(v);
    }

    public static Color Mix(Color a, Color b, double pa) =>
        Color.FromRgb((byte)Math.Round(a.R * pa + b.R * (1 - pa)), (byte)Math.Round(a.G * pa + b.G * (1 - pa)), (byte)Math.Round(a.B * pa + b.B * (1 - pa)));

    public static Color WithAlpha(Color c, double a) => Color.FromArgb((byte)Math.Round(Math.Clamp(a, 0, 1) * 255), c.R, c.G, c.B);

    static Color Rgba(byte r, byte g, byte b, double a) => Color.FromArgb((byte)Math.Round(a * 255), r, g, b);
    static Color ToColor(double[] v) => Color.FromRgb((byte)Math.Clamp(v[0], 0, 255), (byte)Math.Clamp(v[1], 0, 255), (byte)Math.Clamp(v[2], 0, 255));

    public static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public SolidColorBrush Brush(string hex) => Freeze(Parse(hex, Accent));
}
