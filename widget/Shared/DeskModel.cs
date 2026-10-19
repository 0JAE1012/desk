using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeskWidget;

/* Desk(index.html)의 저장 형식(desk_v1)을 읽는다.
   일정 발생·정렬·D-day 규칙은 index.html의 occurrences / occSort / nextOccOf와 같게 유지할 것. */

public sealed record DeskSub(string Id, string Label, string? Color);
public sealed record DeskCategory(string Id, string Label, string Color, IReadOnlyList<DeskSub> Subs);

public sealed class DeskTask
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Cat { get; init; } = "";
    public string Sub { get; init; } = "";
    public string Kind { get; init; } = "todo";
    public DateOnly Start { get; init; }
    public DateOnly End { get; init; }
    public bool AllDay { get; init; }
    public string StartTime { get; init; } = "";
    public string EndTime { get; init; } = "";
    public string Repeat { get; init; } = "none";
    public DateOnly? RepeatUntil { get; init; }
    public bool Pin { get; init; }
    public bool Done { get; init; }
    public HashSet<DateOnly> DoneDates { get; init; } = new();
    public double? Order { get; init; }

    public bool Repeats => Repeat.Length > 0 && Repeat != "none";
    public bool IsEvent => Kind == "event";
    public string TimeLabel => AllDay || StartTime.Length == 0 ? "" : StartTime + (EndTime.Length > 0 ? "–" + EndTime : "");
}

/// <summary>위젯에서 새로 추가하는 Desk 일정 (하루짜리 · 반복 없음). 저장 모양은 DeskSync.Insert.</summary>
public sealed record NewTask(string Id, string Title, string Cat, string Kind, DateOnly Date, string StartTime, string EndTime)
{
    // "14:00 랩미팅", "랩미팅 14:00", "9:30-11:00 수업"처럼 앞이나 뒤에 시간을 쓰면 시간 일정으로 만든다
    static readonly Regex Lead = new(@"^(\d{1,2}):(\d{2})(?:\s*[-~–]\s*(\d{1,2}):(\d{2}))?\s+(.+)$");
    static readonly Regex Trail = new(@"^(.+?)\s+(\d{1,2}):(\d{2})(?:\s*[-~–]\s*(\d{1,2}):(\d{2}))?$");

    public static NewTask FromInput(string text, string cat, string kind, DateOnly date)
    {
        var (title, start, end) = SplitTime(text);
        return new NewTask(NewId(), title, cat, kind == "event" ? "event" : "todo", date, start, end);
    }

    /// <summary>입력에서 앞이나 뒤의 시간을 떼어 낸다. 시간이 없으면 Start · End가 빈 문자열.</summary>
    public static (string Title, string Start, string End) SplitTime(string text)
    {
        text = text.Trim();
        string title = text, start = "", end = "";
        if (Lead.Match(text) is { Success: true } m && Hm(m.Groups[1], m.Groups[2]) is { } s1)
            (title, start, end) = (m.Groups[5].Value, s1, Hm(m.Groups[3], m.Groups[4]) ?? "");
        else if (Trail.Match(text) is { Success: true } n && Hm(n.Groups[2], n.Groups[3]) is { } s2)
            (title, start, end) = (n.Groups[1].Value, s2, Hm(n.Groups[4], n.Groups[5]) ?? "");
        title = title.Trim();
        if (title.Length > 120) title = title[..120]; // Desk 제목 칸의 maxlength
        return (title, start, end);
    }

    /// <summary>고칠 때 입력칸에 넣을 글자: 시간 일정이면 "14:00-15:00 회의"처럼 시간을 앞에 붙인다</summary>
    public static string ToInput(DeskTask t) =>
        t.AllDay || t.StartTime.Length == 0 ? t.Title : t.StartTime + (t.EndTime.Length > 0 ? "-" + t.EndTime : "") + " " + t.Title;

    static string? Hm(Group h, Group m) =>
        h.Success && m.Success && int.TryParse(h.Value, out var hh) && int.TryParse(m.Value, out var mm) && hh < 24 && mm < 60
            ? $"{hh:00}:{mm:00}" : null;

    /// <summary>Desk의 uid()와 같은 모양: "t" + 지금(ms, 36진) + 무작위 5자리</summary>
    public static string NewId()
    {
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        var time = "";
        for (long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); ms > 0; ms /= 36) time = digits[(int)(ms % 36)] + time;
        var rand = new string(Enumerable.Range(0, 5).Select(_ => digits[Random.Shared.Next(36)]).ToArray());
        return "t" + time + rand;
    }
}

/// <summary>위젯에서 고친 내용. ShiftDays만큼 날짜를 옮긴다 (반복이면 모든 회차).</summary>
public sealed record TaskEdit(string Title, string StartTime, string EndTime, string Kind, string Cat, int ShiftDays);

public readonly record struct Occurrence(DeskTask Task, DateOnly Start, DateOnly End)
{
    public bool Done => Task.Repeats ? Task.DoneDates.Contains(Start) : Task.Done;
}

public sealed class DeskState
{
    static readonly DeskCategory[] DefaultCats =
    {
        new("lab", "연구실", "#0891b2", Array.Empty<DeskSub>()),
        new("school", "학교", "#4f46e5", Array.Empty<DeskSub>()),
        new("etc", "기타", "#79828f", Array.Empty<DeskSub>()),
    };

    public List<DeskTask> Tasks { get; } = new();
    public List<DeskCategory> Cats { get; } = new();
    public int WeekStart { get; private set; }

    public static DeskState Parse(string json)
    {
        var st = new DeskState();
        var root = JsonNode.Parse(json) as JsonObject ?? new JsonObject();

        if (root["cats"] is JsonArray cats)
            foreach (var c in cats.OfType<JsonObject>())
            {
                var subs = (c["subs"] as JsonArray)?.OfType<JsonObject>()
                    .Select(s => new DeskSub(Str(s, "id"), Str(s, "label"), NullIfEmpty(Str(s, "color"))))
                    .ToList() ?? new List<DeskSub>();
                st.Cats.Add(new DeskCategory(Str(c, "id"), Str(c, "label"), Str(c, "color", "#79828f"), subs));
            }
        if (st.Cats.Count == 0) st.Cats.AddRange(DefaultCats);

        if (root["settings"] is JsonObject settings && Num(settings, "weekStart") is { } ws) st.WeekStart = (int)ws;

        if (root["tasks"] is JsonObject tasks)
            foreach (var (key, node) in tasks)
            {
                if (node is not JsonObject t || ParseKey(Str(t, "start")) is not { } start) continue;
                var end = ParseKey(Str(t, "end")) is { } e && e >= start ? e : start;
                var done = new HashSet<DateOnly>();
                if (t["doneDates"] is JsonObject dd)
                    foreach (var (k, v) in dd)
                        if (Truthy(v) && ParseKey(k) is { } d) done.Add(d);
                var id = Str(t, "id");
                st.Tasks.Add(new DeskTask
                {
                    Id = id.Length > 0 ? id : key,
                    Title = Str(t, "title"),
                    Cat = Str(t, "cat"),
                    Sub = Str(t, "sub"),
                    Kind = Str(t, "kind", "todo"),
                    Start = start,
                    End = end,
                    AllDay = Truthy(t["allDay"]),
                    StartTime = Str(t, "startTime"),
                    EndTime = Str(t, "endTime"),
                    Repeat = Str(t, "repeat", "none"),
                    RepeatUntil = ParseKey(Str(t, "repeatUntil")),
                    Pin = Truthy(t["pin"]),
                    Done = Truthy(t["done"]),
                    DoneDates = done,
                    Order = Num(t, "order"),
                });
            }
        return st;
    }

    public DeskCategory CatOf(string id) => Cats.FirstOrDefault(c => c.Id == id) ?? Cats[^1];
    public DeskSub? SubOf(DeskTask t) => t.Sub.Length == 0 ? null : CatOf(t.Cat).Subs.FirstOrDefault(s => s.Id == t.Sub);
    public string ColorOf(DeskTask t) => SubOf(t)?.Color ?? CatOf(t.Cat).Color;
    public string LabelOf(DeskTask t) => CatOf(t.Cat).Label + (SubOf(t) is { } s ? " › " + s.Label : "");

    // from~to 범위와 겹치는 발생들. 반복은 최대 2000회까지만 센다(index.html과 동일).
    public static IEnumerable<Occurrence> Occurrences(DeskTask t, DateOnly from, DateOnly to)
    {
        if (!t.Repeats)
        {
            if (t.Start <= to && t.End >= from) yield return new Occurrence(t, t.Start, t.End);
            yield break;
        }
        int len = t.End.DayNumber - t.Start.DayNumber;
        var s = t.Start;
        for (int guard = 0; guard < 2000; guard++)
        {
            var e = s.AddDays(len);
            if (s > to) break;
            if (t.RepeatUntil is { } until && s > until) break;
            if (e >= from) yield return new Occurrence(t, s, e);
            s = t.Repeat == "daily" ? s.AddDays(1) : t.Repeat == "weekly" ? s.AddDays(7) : s.AddMonths(1);
        }
    }

    public IEnumerable<Occurrence> InRange(DateOnly from, DateOnly to) => Tasks.SelectMany(t => Occurrences(t, from, to));

    public static int OccSort(Occurrence a, Occurrence b)
    {
        if (a.Done != b.Done) return a.Done ? 1 : -1;
        // 손으로 정한 우선순위(order)가 있으면 먼저, 없는 항목은 뒤로
        double? ao = a.Task.Order, bo = b.Task.Order;
        if (ao != null || bo != null)
        {
            if (ao == null) return 1;
            if (bo == null) return -1;
            if (ao != bo) return ao.Value.CompareTo(bo.Value);
        }
        if (a.Start != b.Start) return a.Start.CompareTo(b.Start);
        int c = string.CompareOrdinal(SortTime(a.Task), SortTime(b.Task));
        if (c != 0) return c < 0 ? -1 : 1;
        return string.Compare(a.Task.Title, b.Task.Title, StringComparison.CurrentCulture);
    }

    public static string SortTime(DeskTask t) => t.AllDay ? "" : (t.StartTime.Length > 0 ? t.StartTime : "99");

    // D-day 후보: 미완료 발생 중 종료일이 오늘 이후인 것. 고정(pin)한 일정이 우선.
    public (Occurrence Occ, int Days)? NextDday(DateOnly today)
    {
        (Occurrence Occ, int Days, int Score)? best = null;
        foreach (var t in Tasks)
        {
            foreach (var o in Occurrences(t, today, today.AddDays(400)))
            {
                if (o.End < today || o.Done) continue;
                int n = o.End.DayNumber - today.DayNumber;
                int score = (t.Pin ? 0 : 1) * 100000 + n;
                if (best == null || score < best.Value.Score) best = (o, n, score);
                break;
            }
        }
        return best is { } b ? (b.Occ, b.Days) : null;
    }

    public int OverdueCount(DateOnly today) =>
        InRange(today.AddDays(-365), today.AddDays(-1)).Count(o => !o.Task.IsEvent && o.End < today && !o.Done);

    static string Str(JsonObject o, string key, string fallback = "")
    {
        var n = o[key];
        if (n is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s.Length > 0 ? s : fallback;
            if (v.TryGetValue<double>(out var d)) return d.ToString(CultureInfo.InvariantCulture);
        }
        return fallback;
    }

    static double? Num(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    // 자바스크립트의 참/거짓 판정과 맞춘다
    static bool Truthy(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<double>(out var d)) return d != 0 && !double.IsNaN(d);
            if (v.TryGetValue<string>(out var s)) return s.Length > 0;
            return false;
        }
        return n != null;
    }

    static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;

    public static DateOnly? ParseKey(string s) =>
        DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}

/* 날짜 표기 (index.html의 fmtDate · ddayLabel 등과 같은 모양) */
public static class Ko
{
    static readonly string[] Wd = { "일", "월", "화", "수", "목", "금", "토" };

    public static string WeekdayShort(DayOfWeek d) => Wd[(int)d];
    public static string Date(DateOnly d) => $"{d.Month}월 {d.Day}일";
    public static string DateWd(DateOnly d) => $"{d.Month}/{d.Day} ({Wd[(int)d.DayOfWeek]})";
    public static string DateLong(DateOnly d) => $"{d.Month}월 {d.Day}일 ({Wd[(int)d.DayOfWeek]})";
    public static string Header(DateOnly d) => $"{d.Month}월 {d.Day}일 {Wd[(int)d.DayOfWeek]}요일";
    public static string Month(int y, int m) => $"{y}년 {m}월";
    public static string Range(DateOnly a, DateOnly b) => a == b ? Date(a) : Date(a) + " ~ " + Date(b);

    public static string Dday(int n) => n == 0 ? "D-DAY" : n > 0 ? "D-" + n : "D+" + Math.Abs(n);
    public static string Rel(int n) => n switch
    {
        0 => "오늘", 1 => "내일", 2 => "모레", -1 => "어제",
        > 0 => n + "일 후",
        _ => Math.Abs(n) + "일 전",
    };

    /// <summary>past · urgent · soon · safe — Desk의 ddayClass와 같은 기준</summary>
    public static string DdayClass(int n) => n < 0 ? "past" : n <= 2 ? "urgent" : n <= 6 ? "soon" : "safe";
}
