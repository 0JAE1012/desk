using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DeskWidget;

/// <summary>바탕화면 위젯의 모양·창 설정 (desktop.json). 연결 정보는 공유 설정(WidgetConfig)에 있다.</summary>
public sealed class DesktopSettings
{
    // MoodTodo와 같은 포인트 색 팔레트
    public static readonly (string Hex, string Name)[] Palette =
    {
        ("#f2a7b8", "로즈"), ("#e8828f", "베리"), ("#f4b393", "피치"), ("#efc75e", "버터"), ("#a9c7a0", "세이지"),
        ("#9cbfe0", "스카이"), ("#b9a9e2", "라일락"), ("#b08968", "모카"), ("#8b2b3a", "와인"),
    };

    [JsonPropertyName("mode")] public string Mode { get; set; } = "desktop";      // top | desktop
    [JsonPropertyName("theme")] public string Theme { get; set; } = "light";       // light | dark | system
    [JsonPropertyName("accent")] public string Accent { get; set; } = "#b9a9e2";
    [JsonPropertyName("bg")] public string Bg { get; set; } = "dots";              // dots | grid | check | none
    [JsonPropertyName("font")] public string Font { get; set; } = "modern";        // modern | malgun | gulim
    [JsonPropertyName("fontPx")] public double FontPx { get; set; } = 13;
    [JsonPropertyName("opacity")] public int Opacity { get; set; } = 97;
    [JsonPropertyName("zoom")] public double Zoom { get; set; } = 1.0;          // 위젯 전체 배율
    [JsonPropertyName("showDday")] public bool ShowDday { get; set; } = true;
    [JsonPropertyName("showCalendar")] public bool ShowCalendar { get; set; } = true;
    [JsonPropertyName("showUpcoming")] public bool ShowUpcoming { get; set; } = true;
    [JsonPropertyName("addKind")] public string AddKind { get; set; } = "todo";   // 마지막으로 추가한 종류 (todo | event)
    [JsonPropertyName("addCat")] public string? AddCat { get; set; }              // 마지막으로 고른 Desk 카테고리
    [JsonPropertyName("x")] public double? X { get; set; }
    [JsonPropertyName("y")] public double? Y { get; set; }
    [JsonPropertyName("width")] public double Width { get; set; } = 620;
    [JsonPropertyName("height")] public double Height { get; set; } = 700;

    static string FilePath => Path.Combine(Paths.Root, "desktop.json");

    public static DesktopSettings Load()
    {
        try
        {
            if (Paths.ReadOrNull(FilePath) is { } text && JsonSerializer.Deserialize<DesktopSettings>(text) is { } loaded)
            {
                if (loaded.Zoom is < 0.5 or > 2) loaded.Zoom = 1;
                return loaded;
            }
        }
        catch (JsonException) { }
        // 처음 실행: MoodTodo를 쓰고 있으면 그 모양으로 시작한다
        var s = new DesktopSettings();
        s.ImportMoodTodo();
        return s;
    }

    public void Save() => Paths.WriteAtomic(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));

    void ImportMoodTodo()
    {
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MoodTodo", "todo-data.json");
            if (!File.Exists(file) || JsonNode.Parse(File.ReadAllText(file))?["settings"] is not JsonObject st) return;
            if (st["theme"]?.GetValue<string>() is "light" or "dark") Theme = st["theme"]!.GetValue<string>();
            if (st["accent"]?.GetValue<string>() is { Length: 7 } acc && acc[0] == '#') Accent = acc.ToLowerInvariant();
            if (st["bg"]?.GetValue<string>() is "dots" or "grid" or "check" or "none") Bg = st["bg"]!.GetValue<string>();
            Font = st["font"]?.GetValue<string>() == "gulim" ? "gulim" : "modern";
            if (st["fontPx"] is JsonValue px && px.TryGetValue<double>(out var p) && p is >= 11 and <= 17) FontPx = p;
            if (st["opacity"] is JsonValue op && op.TryGetValue<int>(out var o) && o is >= 60 and <= 100) Opacity = o;
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException) { }
    }
}
