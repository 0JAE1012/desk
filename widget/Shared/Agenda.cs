using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using IcalCalendar = Ical.Net.Calendar;

namespace DeskWidget;

/// <summary>위젯에 그리는 일정 한 줄. Desk 일정과 구글 캘린더 일정을 같은 모양으로 맞춘다.</summary>
public sealed record AgendaItem(
    string Key,          // 반복 묶음 구분용: desk:{taskId} / ics:{피드}:{UID}
    string Title,
    DateOnly Start,
    DateOnly End,
    string Time,         // 표시용 시간. 종일이면 ""
    string SortTime,     // 정렬용. 종일 "" · "HH:mm" · 시간 미정 "99"
    string Color,
    string Label,        // 카테고리 › 과제 또는 캘린더 이름
    bool IsTodo,
    bool Done,
    bool Recurring,
    bool Daily,          // 매일 반복 (달력 점 · 다가오는 일정에서는 뺀다)
    Occurrence? DeskOcc);

public sealed record Holiday(string Name, bool IsOff);

public sealed record DdayInfo(string Label, string Title, DateOnly Start, DateOnly End, string Time, int Days, bool Pinned);

/// <summary>구글 캘린더 iCal 주소 하나를 읽은 결과. 일정은 기준일 앞뒤 기간만 펼쳐 둔다.</summary>
public sealed class CalendarFeed
{
    public static readonly string[] Palette = { "#039be5", "#33b679", "#f4511e", "#8e24aa", "#e67c73", "#f6bf26", "#3f51b5" };

    public string Name { get; private init; } = "";
    public List<AgendaItem> Items { get; } = new();

    public static CalendarFeed Parse(string ics, int index, DateOnly around)
    {
        var cal = IcalCalendar.Load(ics) ?? new IcalCalendar();
        var name = cal.Properties.FirstOrDefault(p => p.Name == "X-WR-CALNAME")?.Value?.ToString();
        var feed = new CalendarFeed { Name = string.IsNullOrWhiteSpace(name) ? "구글 캘린더" : name.Trim() };
        var color = Palette[index % Palette.Length];
        foreach (var (ev, start, end) in Expand(cal, around.AddDays(-200), around.AddDays(400)))
        {
            var (sd, ed, time, sort) = Span(ev, start, end);
            var title = string.IsNullOrWhiteSpace(ev.Summary) ? "(제목 없음)" : ev.Summary.Trim();
            bool recurring = ev.RecurrenceRule != null || ev.RecurrenceIdentifier != null;
            bool daily = ev.RecurrenceRule?.Frequency == FrequencyType.Daily;
            feed.Items.Add(new AgendaItem($"ics:{index}:{ev.Uid}", title, sd, ed, time, sort, color, feed.Name,
                IsTodo: false, Done: false, recurring, daily, null));
        }
        return feed;
    }

    public static CalendarFeed FromItems(string name, List<AgendaItem> items)
    {
        var f = new CalendarFeed { Name = name };
        f.Items.AddRange(items);
        return f;
    }

    /// <summary>대한민국의 휴일 캘린더. 설명이 "공휴일"인 날만 쉬는 날로 본다(나머지는 기념일).</summary>
    public static Dictionary<DateOnly, Holiday> ParseHolidays(string ics, DateOnly around)
    {
        var map = new Dictionary<DateOnly, Holiday>();
        var cal = IcalCalendar.Load(ics);
        if (cal == null) return map;
        foreach (var (ev, start, end) in Expand(cal, around.AddDays(-400), around.AddDays(800)))
        {
            var (sd, ed, _, _) = Span(ev, start, end);
            bool off = (ev.Description ?? "").TrimStart().StartsWith("공휴일", StringComparison.Ordinal);
            for (var d = sd; d <= ed; d = d.AddDays(1))
            {
                // 같은 날 공휴일과 기념일이 겹치면 공휴일을 남긴다
                if (map.TryGetValue(d, out var prev) && (prev.IsOff || !off)) continue;
                map[d] = new Holiday(ev.Summary?.Trim() ?? "", off);
            }
        }
        return map;
    }

    static IEnumerable<(CalendarEvent Ev, CalDateTime Start, CalDateTime End)> Expand(IcalCalendar cal, DateOnly from, DateOnly to)
    {
        var f = new CalDateTime(from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), "UTC");
        var t = new CalDateTime(to.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), "UTC");
        foreach (var o in cal.GetOccurrences(f, null).TakeWhileBefore(t))
        {
            if (o.Source is not CalendarEvent ev) continue;
            if (string.Equals(ev.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase)) continue;
            yield return (ev, o.Period.StartTime, o.Period.EffectiveEndTime ?? o.Period.StartTime);
        }
    }

    // 종일 일정은 DTEND가 다음 날(배타적)이라 하루 빼고, 시간 일정은 이 PC의 시간대로 바꾼다.
    static (DateOnly Start, DateOnly End, string Time, string Sort) Span(CalendarEvent ev, CalDateTime start, CalDateTime end)
    {
        if (!start.HasTime)
        {
            var sd = start.Date;
            var ed = end.HasTime ? end.Date : end.Date.AddDays(-1);
            return (sd, ed < sd ? sd : ed, "", "");
        }
        var ls = TimeZoneInfo.ConvertTimeFromUtc(start.AsUtc, TimeZoneInfo.Local);
        var le = end.HasTime ? TimeZoneInfo.ConvertTimeFromUtc(end.AsUtc, TimeZoneInfo.Local) : ls;
        var s = DateOnly.FromDateTime(ls);
        var e = DateOnly.FromDateTime(le);
        if (le > ls && le.TimeOfDay == TimeSpan.Zero) e = e.AddDays(-1); // 자정에 끝나면 전날까지
        if (e < s) e = s;
        var time = s == e && le > ls ? $"{ls:HH:mm}–{le:HH:mm}" : $"{ls:HH:mm}";
        return (s, e, time, $"{ls:HH:mm}");
    }
}

/// <summary>Desk 데이터 + 구글 캘린더 + 공휴일을 합쳐 날짜별로 묻는 창구.</summary>
public sealed class Agenda
{
    public static readonly Agenda Empty = new(null, Array.Empty<CalendarFeed>(), new Dictionary<DateOnly, Holiday>());

    public DeskState? Desk { get; }
    public IReadOnlyList<CalendarFeed> Feeds { get; }
    readonly Dictionary<DateOnly, Holiday> holidays;

    public Agenda(DeskState? desk, IReadOnlyList<CalendarFeed> feeds, Dictionary<DateOnly, Holiday> holidays)
    {
        Desk = desk;
        Feeds = feeds;
        this.holidays = holidays;
    }

    public bool HasData => Desk != null || Feeds.Count > 0;

    /// <summary>할 일을 체크한 뒤 Desk 데이터만 바꾼 새 Agenda</summary>
    public Agenda WithDesk(DeskState desk) => new(desk, Feeds, holidays);
    public int WeekStart => Desk?.WeekStart ?? 0;

    public Holiday? HolidayOf(DateOnly d) => holidays.TryGetValue(d, out var h) ? h : null;

    public IEnumerable<AgendaItem> Items(DateOnly from, DateOnly to)
    {
        if (Desk != null)
            foreach (var o in Desk.InRange(from, to))
                yield return FromDesk(Desk, o);
        foreach (var f in Feeds)
            foreach (var it in f.Items)
                if (it.Start <= to && it.End >= from) yield return it;
    }

    /// <summary>그날 일정. Desk 일정끼리는 Desk의 우선순위 순서를 지키고, 구글 일정은 시간 순으로 끼워 넣는다.</summary>
    public List<AgendaItem> Day(DateOnly d)
    {
        var all = Items(d, d).ToList();
        var desk = all.Where(i => i.DeskOcc != null).ToList();
        desk.Sort((a, b) => DeskState.OccSort(a.DeskOcc!.Value, b.DeskOcc!.Value));
        var ext = all.Where(i => i.DeskOcc == null)
            .OrderBy(i => i.SortTime, StringComparer.Ordinal)
            .ThenBy(i => i.Title, StringComparer.CurrentCulture).ToList();

        var result = new List<AgendaItem>(all.Count);
        int di = 0, ei = 0;
        while (di < desk.Count || ei < ext.Count)
        {
            bool takeExt = di >= desk.Count ||
                (ei < ext.Count && (desk[di].Done || string.CompareOrdinal(ext[ei].SortTime, desk[di].SortTime) < 0));
            result.Add(takeExt ? ext[ei++] : desk[di++]);
        }
        return result;
    }

    /// <summary>내일부터 days일 안의 미완료 일정. 반복 일정은 가장 가까운 1회만, 매일 반복은 뺀다.</summary>
    public List<AgendaItem> Upcoming(DateOnly today, int days, int max)
    {
        var seen = new HashSet<string>();
        return Items(today.AddDays(1), today.AddDays(days))
            .Where(i => !i.Done && !i.Daily && i.Start > today)
            .OrderBy(i => i.Start).ThenBy(i => i.SortTime, StringComparer.Ordinal).ThenBy(i => i.DeskOcc == null)
            .ThenBy(i => i.Title, StringComparer.CurrentCulture)
            .Where(i => seen.Add(i.Key))
            .Take(max).ToList();
    }

    /// <summary>D-day 카드: Desk의 고정/가장 가까운 일정. Desk가 없으면 구글의 반복 아닌 일정 중 가장 가까운 것.</summary>
    public DdayInfo? Dday(DateOnly today)
    {
        if (Desk is { } desk && desk.NextDday(today) is { } best)
        {
            var t = best.Occ.Task;
            var label = (t.Pin ? "📌 고정 D-day" : "가장 가까운 일정") + " · " + desk.LabelOf(t);
            return new DdayInfo(label, t.Title, best.Occ.Start, best.Occ.End, t.TimeLabel, best.Days, t.Pin);
        }
        var next = Feeds.SelectMany(f => f.Items)
            .Where(i => !i.Recurring && i.End >= today)
            .OrderBy(i => i.End).ThenBy(i => i.SortTime, StringComparer.Ordinal).FirstOrDefault();
        return next == null ? null
            : new DdayInfo("가장 가까운 일정 · " + next.Label, next.Title, next.Start, next.End, next.Time, next.End.DayNumber - today.DayNumber, false);
    }

    public int Overdue(DateOnly today) => Desk?.OverdueCount(today) ?? 0;

    static AgendaItem FromDesk(DeskState desk, Occurrence o)
    {
        var t = o.Task;
        return new AgendaItem("desk:" + t.Id, t.Title.Length > 0 ? t.Title : "(제목 없음)", o.Start, o.End, t.TimeLabel,
            DeskState.SortTime(t), desk.ColorOf(t), desk.LabelOf(t), IsTodo: !t.IsEvent, o.Done, t.Repeats, t.Repeat == "daily", o);
    }
}
