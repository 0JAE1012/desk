using System.Text.Json.Nodes;

namespace DeskWidget.Board;

public enum CardSize { Small, Medium, Large }

/* 위젯 보드 카드 (Adaptive Cards 1.5 + 템플릿).
   틀(template)은 크기마다 고정이고, 내용은 data JSON으로만 넘긴다.
   사용자가 쓴 제목은 data에만 들어가므로 ${...} 같은 글자가 있어도 템플릿으로 해석되지 않는다. */
public static class Cards
{
    public const string Schedule = "Desk_Schedule";
    public const string Calendar = "Desk_Calendar";

    /// <param name="CanCheck">Desk 토큰이 있어서 할 일을 체크해 Gist에 올릴 수 있는지</param>
    public sealed record State(Agenda Agenda, DateOnly Today, DateTimeOffset? SyncedAt, IReadOnlyList<string> Errors, bool NeedsSetup, bool CanCheck);

    public static string Template(string definition, CardSize size) => definition == Calendar
        ? (size == CardSize.Large ? CalendarLarge : CalendarMedium)
        : size switch { CardSize.Small => ScheduleSmall, CardSize.Medium => ScheduleMedium, _ => ScheduleLarge };

    /* ===== 데이터 ===== */

    public static JsonObject ScheduleData(State s, CardSize size)
    {
        var a = s.Agenda;
        var today = s.Today;
        var d = a.Dday(today);
        var items = a.Day(today);
        var todos = items.Where(i => i.IsTodo).ToList();
        int max = size == CardSize.Large ? 4 : 3;
        var data = Common(s);
        data["hasDday"] = d != null;
        data["dday"] = d == null ? new JsonObject() : new JsonObject
        {
            ["label"] = d.Label,
            ["value"] = Ko.Dday(d.Days),
            ["color"] = DdayColor(d.Days),
            ["title"] = d.Title,
            ["date"] = Ko.Range(d.Start, d.End) + (d.Time.Length > 0 ? " · " + d.Time : ""),
        };
        data["todaySummary"] = todos.Count > 0 ? $"할 일 {todos.Count(t => t.Done)}/{todos.Count}" : items.Count > 0 ? $"{items.Count}개" : "";
        data["today"] = Rows(items.Take(max), today, withDate: false, s.CanCheck);
        data["todayEmpty"] = items.Count == 0;
        data["todayMore"] = items.Count > max ? $"외 {items.Count - max}개" : "";
        var up = size == CardSize.Large ? a.Upcoming(today, 30, 3) : new List<AgendaItem>();
        data["upcoming"] = Rows(up, today, withDate: true, s.CanCheck);
        data["hasUpcoming"] = up.Count > 0;
        int overdue = a.Overdue(today);
        data["overdue"] = overdue > 0 ? $"지난 미완료 {overdue}개" : "";
        data["hasOverdue"] = overdue > 0;
        return data;
    }

    public static JsonObject CalendarData(State s, CardSize size, int monthOffset)
    {
        var a = s.Agenda;
        var today = s.Today;
        var first = new DateOnly(today.Year, today.Month, 1).AddMonths(monthOffset);
        int ws = a.WeekStart;
        int lead = ((int)first.DayOfWeek - ws + 7) % 7;
        var start = first.AddDays(-lead);
        int weeks = (lead + DateTime.DaysInMonth(first.Year, first.Month) + 6) / 7;
        var end = start.AddDays(weeks * 7 - 1);

        var busy = new HashSet<DateOnly>();
        foreach (var it in a.Items(start, end))
            if (!it.Done && !it.Daily)
                for (var d = it.Start < start ? start : it.Start; d <= it.End && d <= end; d = d.AddDays(1)) busy.Add(d);

        string[] wd = { "일", "월", "화", "수", "목", "금", "토" };
        var head = new JsonArray();
        for (int i = 0; i < 7; i++)
        {
            int w = (ws + i) % 7;
            head.Add(new JsonObject { ["t"] = wd[w], ["color"] = w == 0 ? "attention" : "default" });
        }

        var rows = new JsonArray();
        for (int r = 0; r < weeks; r++)
        {
            var days = new JsonArray();
            for (int c = 0; c < 7; c++)
            {
                var d = start.AddDays(r * 7 + c);
                bool other = d.Month != first.Month, isToday = d == today;
                var hol = a.HolidayOf(d);
                bool red = d.DayOfWeek == DayOfWeek.Sunday || hol?.IsOff == true;
                // 앞뒤 달 날짜는 비워 둔다 (템플릿에서 참/거짓 값을 속성에 묶지 않으려고)
                days.Add(new JsonObject
                {
                    ["n"] = other ? " " : d.Day.ToString(),
                    ["color"] = isToday ? "light" : red ? "attention" : "default",
                    ["style"] = isToday ? "accent" : "default",
                    ["dot"] = !other && busy.Contains(d) ? "•" : " ",
                    ["dotColor"] = isToday ? "light" : "accent",
                });
            }
            rows.Add(new JsonObject { ["days"] = days });
        }

        var data = Common(s);
        data["month"] = $"{first.Year}. {first.Month:00}";
        data["isThisMonth"] = monthOffset == 0;
        data["wd"] = head;
        data["weeks"] = rows;
        var items = a.Day(today);
        data["today"] = Rows(items.Take(3), today, withDate: false, s.CanCheck);
        data["todayEmpty"] = items.Count == 0;
        data["todayMore"] = items.Count > 3 ? $"외 {items.Count - 3}개" : "";
        return data;
    }

    static JsonObject Common(State s) => new()
    {
        ["setup"] = s.NeedsSetup && !s.Agenda.HasData,
        ["header"] = Ko.Header(s.Today) + (s.Agenda.HolidayOf(s.Today) is { } h ? " · " + h.Name : ""),
        ["status"] = (s.Errors.Count > 0 ? "확인 필요 · " : "") + (s.SyncedAt is { } at ? $"{at:HH:mm} 동기화" : "동기화 전"),
    };

    static JsonArray Rows(IEnumerable<AgendaItem> items, DateOnly today, bool withDate, bool canCheck)
    {
        var arr = new JsonArray();
        foreach (var it in items)
        {
            var sub = new List<string>();
            if (withDate) sub.Add(Ko.DateWd(it.Start));
            if (it.Time.Length > 0) sub.Add(it.Time);
            if (it.Label.Length > 0) sub.Add(it.Label);
            int n = it.Start.DayNumber - today.DayNumber;
            arr.Add(new JsonObject
            {
                ["title"] = it.Title,
                ["sub"] = string.Join(" · ", sub),
                ["time"] = it.Time.Length > 0 ? it.Time.Split('–')[0] : "",
                ["done"] = it.Done,
                ["mark"] = it.IsTodo ? (it.Done ? "✓" : "○") : "●",
                ["markColor"] = it.Done ? "good" : it.IsTodo ? "default" : "accent",
                ["dday"] = Ko.Dday(n),
                ["ddayColor"] = DdayColor(n),
                // Desk 할 일만 눌러서 체크할 수 있다
                ["canCheck"] = canCheck && it.IsTodo && it.DeskOcc != null,
                ["task"] = it.DeskOcc?.Task.Id ?? "",
                ["key"] = it.DeskOcc?.Start.ToString("yyyy-MM-dd") ?? "",
            });
        }
        return arr;
    }

    // Desk의 ddayClass(urgent · soon · safe)를 카드 색 이름으로
    static string DdayColor(int n) => Ko.DdayClass(n) switch
    {
        "urgent" => "attention",
        "soon" => "warning",
        "safe" => "good",
        _ => "default",
    };

    /* ===== 틀 ===== */

    const string SetupBlock = """
      {
        "type": "Container", "$when": "${setup}",
        "selectAction": { "type": "Action.Execute", "verb": "settings" },
        "items": [
          { "type": "TextBlock", "text": "Desk 연결이 필요해요", "weight": "bolder", "wrap": true },
          { "type": "TextBlock", "text": "바탕화면 위젯의 Settings에서 Desk 토큰이나 구글 캘린더 주소를 넣어 주세요.", "size": "small", "isSubtle": true, "wrap": true },
          { "type": "ActionSet", "actions": [ { "type": "Action.Execute", "title": "바탕화면 위젯 열기", "verb": "settings" } ] }
        ]
      }
    """;

    // 오늘 목록 한 줄: 표시 · 제목(완료면 취소선) · 시간
    const string TodayRows = """
      {
        "type": "ColumnSet", "$data": "${today}", "spacing": "small",
        "columns": [
          { "type": "Column", "width": "22px", "$when": "${canCheck}",
            "selectAction": { "type": "Action.Execute", "verb": "toggle", "tooltip": "완료 체크", "data": { "task": "${task}", "key": "${key}" } },
            "items": [ { "type": "TextBlock", "text": "${mark}", "color": "${markColor}", "size": "small" } ] },
          { "type": "Column", "width": "22px", "$when": "${!canCheck}", "items": [ { "type": "TextBlock", "text": "${mark}", "color": "${markColor}", "size": "small" } ] },
          { "type": "Column", "width": "stretch", "items": [
            { "type": "RichTextBlock", "$when": "${done}", "inlines": [ { "type": "TextRun", "text": "${title}", "strikethrough": true, "isSubtle": true, "size": "small" } ] },
            { "type": "TextBlock", "$when": "${!done}", "text": "${title}", "size": "small", "wrap": false }
          ] },
          { "type": "Column", "width": "auto", "items": [ { "type": "TextBlock", "text": "${time}", "size": "small", "isSubtle": true } ] }
        ]
      },
      { "type": "TextBlock", "$when": "${todayEmpty}", "text": "오늘은 비어 있어요", "size": "small", "isSubtle": true },
      { "type": "TextBlock", "$when": "${todayMore != ''}", "text": "${todayMore}", "size": "small", "isSubtle": true, "spacing": "small" }
    """;

    const string ScheduleSmall = """
    {
      "type": "AdaptiveCard", "$schema": "http://adaptivecards.io/schemas/adaptive-card.json", "version": "1.5",
      "body": [
    """ + SetupBlock + """
        ,
        {
          "type": "Container", "$when": "${!setup}", "selectAction": { "type": "Action.Execute", "verb": "open" },
          "items": [
            { "type": "TextBlock", "$when": "${hasDday}", "text": "${dday.value}", "size": "extraLarge", "weight": "bolder", "color": "${dday.color}" },
            { "type": "TextBlock", "$when": "${hasDday}", "text": "${dday.title}", "weight": "bolder", "wrap": false, "spacing": "small" },
            { "type": "TextBlock", "$when": "${hasDday}", "text": "${dday.date}", "size": "small", "isSubtle": true, "spacing": "none" },
            { "type": "TextBlock", "$when": "${!hasDday}", "text": "예정된 일정이 없어요", "isSubtle": true, "wrap": true }
          ]
        }
      ]
    }
    """;

    const string DdayRow = """
      {
        "type": "ColumnSet", "$when": "${hasDday}", "selectAction": { "type": "Action.Execute", "verb": "open" },
        "columns": [
          { "type": "Column", "width": "auto", "verticalContentAlignment": "center",
            "items": [ { "type": "TextBlock", "text": "${dday.value}", "size": "extraLarge", "weight": "bolder", "color": "${dday.color}" } ] },
          { "type": "Column", "width": "stretch", "verticalContentAlignment": "center", "items": [
            { "type": "TextBlock", "text": "${dday.label}", "size": "small", "isSubtle": true, "wrap": false },
            { "type": "TextBlock", "text": "${dday.title}", "weight": "bolder", "wrap": false, "spacing": "none" },
            { "type": "TextBlock", "text": "${dday.date}", "size": "small", "isSubtle": true, "spacing": "none" }
          ] }
        ]
      },
      { "type": "TextBlock", "$when": "${!hasDday}", "text": "예정된 일정이 없어요", "isSubtle": true, "wrap": true },
      {
        "type": "ColumnSet", "spacing": "medium", "separator": true,
        "columns": [
          { "type": "Column", "width": "stretch", "items": [ { "type": "TextBlock", "text": "오늘", "weight": "bolder", "size": "small" } ] },
          { "type": "Column", "width": "auto", "items": [ { "type": "TextBlock", "text": "${todaySummary}", "size": "small", "isSubtle": true } ] }
        ]
      },
    """;

    const string ScheduleMedium = """
    {
      "type": "AdaptiveCard", "$schema": "http://adaptivecards.io/schemas/adaptive-card.json", "version": "1.5",
      "body": [
    """ + SetupBlock + """
        ,
        {
          "type": "Container", "$when": "${!setup}",
          "items": [
    """ + DdayRow + TodayRows + """
          ]
        }
      ]
    }
    """;

    const string ScheduleLarge = """
    {
      "type": "AdaptiveCard", "$schema": "http://adaptivecards.io/schemas/adaptive-card.json", "version": "1.5",
      "body": [
    """ + SetupBlock + """
        ,
        {
          "type": "Container", "$when": "${!setup}",
          "items": [
    """ + DdayRow + TodayRows + """
            ,
            { "type": "TextBlock", "$when": "${hasUpcoming}", "text": "다가오는 일정", "weight": "bolder", "size": "small", "spacing": "medium", "separator": true },
            {
              "type": "ColumnSet", "$data": "${upcoming}", "spacing": "small",
              "columns": [
                { "type": "Column", "width": "22px", "$when": "${canCheck}",
                  "selectAction": { "type": "Action.Execute", "verb": "toggle", "tooltip": "완료 체크", "data": { "task": "${task}", "key": "${key}" } },
                  "items": [ { "type": "TextBlock", "text": "${mark}", "color": "${markColor}", "size": "small" } ] },
                { "type": "Column", "width": "22px", "$when": "${!canCheck}", "items": [ { "type": "TextBlock", "text": "${mark}", "color": "${markColor}", "size": "small" } ] },
                { "type": "Column", "width": "stretch", "items": [
                  { "type": "TextBlock", "text": "${title}", "size": "small", "wrap": false },
                  { "type": "TextBlock", "text": "${sub}", "size": "small", "isSubtle": true, "spacing": "none", "wrap": false }
                ] },
                { "type": "Column", "width": "auto", "verticalContentAlignment": "center",
                  "items": [ { "type": "TextBlock", "text": "${dday}", "size": "small", "weight": "bolder", "color": "${ddayColor}" } ] }
              ]
            },
            { "type": "TextBlock", "$when": "${hasOverdue}", "text": "${overdue}", "size": "small", "color": "attention", "spacing": "medium" },
            { "type": "TextBlock", "text": "${status}", "size": "small", "isSubtle": true, "spacing": "small", "horizontalAlignment": "right" }
          ]
        }
      ]
    }
    """;

    const string CalendarGrid = """
      {
        "type": "ColumnSet",
        "columns": [
          { "type": "Column", "width": "auto", "selectAction": { "type": "Action.Execute", "verb": "prev" },
            "items": [ { "type": "TextBlock", "text": "‹", "weight": "bolder", "color": "accent" } ] },
          { "type": "Column", "width": "stretch", "selectAction": { "type": "Action.Execute", "verb": "thisMonth" },
            "items": [ { "type": "TextBlock", "text": "${month}", "weight": "bolder", "horizontalAlignment": "center" } ] },
          { "type": "Column", "width": "auto", "selectAction": { "type": "Action.Execute", "verb": "next" },
            "items": [ { "type": "TextBlock", "text": "›", "weight": "bolder", "color": "accent" } ] }
        ]
      },
      {
        "type": "ColumnSet", "spacing": "small",
        "columns": [
          { "type": "Column", "$data": "${wd}", "width": "stretch",
            "items": [ { "type": "TextBlock", "text": "${t}", "size": "small", "isSubtle": true, "color": "${color}", "horizontalAlignment": "center" } ] }
        ]
      },
      {
        "type": "Container", "$data": "${weeks}", "spacing": "none",
        "items": [
          {
            "type": "ColumnSet", "spacing": "none",
            "columns": [
              { "type": "Column", "$data": "${days}", "width": "stretch", "style": "${style}", "spacing": "none",
                "items": [
                  { "type": "TextBlock", "text": "${n}", "size": "small", "color": "${color}", "horizontalAlignment": "center" },
                  { "type": "TextBlock", "text": "${dot}", "size": "small", "color": "${dotColor}", "horizontalAlignment": "center", "spacing": "none" }
                ] }
            ]
          }
        ]
      }
    """;

    const string CalendarMedium = """
    {
      "type": "AdaptiveCard", "$schema": "http://adaptivecards.io/schemas/adaptive-card.json", "version": "1.5",
      "body": [
    """ + SetupBlock + """
        ,
        {
          "type": "Container", "$when": "${!setup}",
          "items": [
    """ + CalendarGrid + """
          ]
        }
      ]
    }
    """;

    const string CalendarLarge = """
    {
      "type": "AdaptiveCard", "$schema": "http://adaptivecards.io/schemas/adaptive-card.json", "version": "1.5",
      "body": [
    """ + SetupBlock + """
        ,
        {
          "type": "Container", "$when": "${!setup}",
          "items": [
    """ + CalendarGrid + """
            ,
            { "type": "TextBlock", "text": "${header}", "weight": "bolder", "size": "small", "spacing": "medium", "separator": true },
    """ + TodayRows + """
          ]
        }
      ]
    }
    """;
}
