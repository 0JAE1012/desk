using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Windows.Widgets;
using Microsoft.Windows.Widgets.Providers;

namespace DeskWidget.Board;

/// <summary>
/// 위젯 호스트가 COM으로 만드는 제공자. 위젯마다 크기·달 이동 상태를 들고,
/// 데이터는 바탕화면 위젯과 같은 설정·캐시(%USERPROFILE%\.desk-widget)에서 읽는다.
/// </summary>
[ComVisible(true)]
[Guid(Clsid)]
public sealed partial class WidgetProvider : IWidgetProvider
{
    public const string Clsid = "86A52DB1-A52D-498B-BE48-C6B6AE73A7C6";

    sealed class Running
    {
        public required string Id;
        public required string Definition;
        public CardSize Size = CardSize.Medium;
        public int MonthOffset;
        public bool Active;
    }

    static readonly object Gate = new();
    static readonly Dictionary<string, Running> Widgets = new();
    static readonly ManualResetEvent Empty = new(false);
    static Cards.State? state;
    static DateTime lastAttempt = DateTime.MinValue;
    static int refreshing;
    static int saving; // 체크를 올리는 중에는 새로고침이 화면을 되돌리지 않게 미룬다
    static Timer? timer;

    public static ManualResetEvent EmptyEvent => Empty;

    public WidgetProvider()
    {
        // 다시 시작했을 때(재부팅·충돌) 이미 고정된 위젯을 되살린다
        foreach (var info in WidgetManager.GetDefault().GetWidgetInfos() ?? Array.Empty<WidgetInfo>())
        {
            var ctx = info.WidgetContext;
            lock (Gate)
            {
                if (Widgets.ContainsKey(ctx.Id)) continue;
                Widgets[ctx.Id] = new Running { Id = ctx.Id, Definition = ctx.DefinitionId, Size = Map(ctx.Size), MonthOffset = ParseOffset(info.CustomState) };
            }
        }
        timer ??= new Timer(_ => Refresh(force: true), null, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15));
        Refresh(force: false);
    }

    /* ===== IWidgetProvider ===== */

    public void CreateWidget(WidgetContext ctx)
    {
        var w = new Running { Id = ctx.Id, Definition = ctx.DefinitionId, Size = Map(ctx.Size) };
        lock (Gate) Widgets[ctx.Id] = w;
        Push(w);
        Refresh(force: false);
    }

    public void DeleteWidget(string widgetId, string customState)
    {
        lock (Gate)
        {
            Widgets.Remove(widgetId);
            if (Widgets.Count == 0) Empty.Set();
        }
    }

    public void OnActionInvoked(WidgetActionInvokedArgs args)
    {
        var id = args.WidgetContext.Id;
        Running? w;
        lock (Gate) Widgets.TryGetValue(id, out w);
        switch (args.Verb)
        {
            case "open":
                Launch(WidgetConfig.Load().DeskUrl);
                break;
            case "settings":
                // 바탕화면 위젯을 탐색기를 통해 띄워 패키지 밖 프로세스로 실행되게 한다
                var exe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "desktop", "DeskWidget.exe"));
                if (File.Exists(exe)) Launch("explorer.exe", $"\"{exe}\"");
                break;
            case "refresh":
                Refresh(force: true);
                break;
            case "toggle":
                var data = JsonNode.Parse(string.IsNullOrEmpty(args.Data) ? "{}" : args.Data) as JsonObject;
                if (data?["task"]?.GetValue<string>() is { Length: > 0 } task && DeskState.ParseKey(data["key"]?.GetValue<string>() ?? "") is { } key)
                    _ = Task.Run(() => ToggleAsync(task, key));
                break;
            case "prev" or "next" or "thisMonth" when w != null:
                w.MonthOffset = args.Verb switch { "prev" => w.MonthOffset - 1, "next" => w.MonthOffset + 1, _ => 0 };
                Push(w);
                break;
        }
    }

    public void OnWidgetContextChanged(WidgetContextChangedArgs args)
    {
        var ctx = args.WidgetContext;
        Running? w;
        lock (Gate)
        {
            if (!Widgets.TryGetValue(ctx.Id, out w)) return;
            w.Size = Map(ctx.Size);
        }
        Push(w);
    }

    public void Activate(WidgetContext ctx)
    {
        Running? w;
        lock (Gate)
        {
            if (!Widgets.TryGetValue(ctx.Id, out w)) return;
            w.Active = true;
            w.Size = Map(ctx.Size);
        }
        Push(w);
        Refresh(force: false);
    }

    public void Deactivate(string widgetId)
    {
        lock (Gate)
            if (Widgets.TryGetValue(widgetId, out var w))
            {
                w.Active = false;
                w.MonthOffset = 0; // 다음에 열면 이번 달부터
            }
    }

    /* ===== 데이터 · 그리기 ===== */

    // force가 아니면 1분 안에 다시 받지 않는다. 받는 동안에는 캐시로 먼저 그린다.
    static void Refresh(bool force)
    {
        if (!force && DateTime.UtcNow - lastAttempt < TimeSpan.FromMinutes(1)) return;
        if (Volatile.Read(ref saving) > 0) return;
        if (Interlocked.Exchange(ref refreshing, 1) == 1) return;
        lastAttempt = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            try
            {
                var cfg = WidgetConfig.Load();
                var today = DateOnly.FromDateTime(DateTime.Now);
                if (state == null) Set(DeskSync.LoadCached(cfg, today), today);
                Set(await DeskSync.RefreshAsync(cfg, today), today);
            }
            catch (Exception e)
            {
                Trace.WriteLine("Desk widget refresh failed: " + e);
            }
            finally
            {
                Interlocked.Exchange(ref refreshing, 0);
            }
        });
    }

    static void Set(SyncResult r, DateOnly today)
    {
        state = ToState(r, today, WidgetConfig.Load());
        PushAll();
    }

    static Cards.State ToState(SyncResult r, DateOnly today, WidgetConfig cfg) =>
        new(r.Agenda, today, r.SyncedAt, r.Errors, r.NeedsSetup, CanCheck: !string.IsNullOrEmpty(cfg.TokenSealed));

    static void PushAll()
    {
        List<Running> all;
        lock (Gate) all = Widgets.Values.ToList();
        foreach (var w in all) Push(w);
    }

    /// <summary>할 일 체크: 화면(캐시)을 먼저 바꾸고 Gist에 올린다. 실패하면 다시 받아 원래대로.</summary>
    static async Task ToggleAsync(string taskId, DateOnly key)
    {
        var s = state;
        if (s == null) return;
        var item = s.Agenda.Items(key, key).FirstOrDefault(i => i.DeskOcc is { } o && o.Task.Id == taskId && o.Start == key);
        if (item == null) return;
        bool done = !item.Done;
        var cfg = WidgetConfig.Load();
        Interlocked.Increment(ref saving);
        try
        {
            if (DeskSync.SetDoneLocally(cfg, taskId, key, done) is { } local)
            {
                state = s with { Agenda = s.Agenda.WithDesk(local) };
                PushAll();
            }
            var remote = await DeskSync.SetDoneAsync(cfg, taskId, key, done);
            if (state is { } now) state = now with { Agenda = now.Agenda.WithDesk(remote) };
        }
        catch (Exception e)
        {
            Trace.WriteLine("Desk widget toggle failed: " + e);
            if (state is { } now) state = now with { Errors = now.Errors.Append("체크를 저장하지 못했어요").ToArray() };
            Interlocked.Decrement(ref saving);
            Refresh(force: true);
            return;
        }
        Interlocked.Decrement(ref saving);
        PushAll();
    }

    static void Push(Running w)
    {
        var s = state;
        if (s == null)
        {
            var cfg = WidgetConfig.Load();
            var today = DateOnly.FromDateTime(DateTime.Now);
            s = state = ToState(DeskSync.LoadCached(cfg, today), today, cfg);
        }
        // 날짜가 바뀌었으면 오늘 기준만 고쳐서 그린다
        var now = DateOnly.FromDateTime(DateTime.Now);
        if (s.Today != now) s = state = s with { Today = now };

        var data = w.Definition == Cards.Calendar ? Cards.CalendarData(s, w.Size, w.MonthOffset) : Cards.ScheduleData(s, w.Size);
        var options = new WidgetUpdateRequestOptions(w.Id)
        {
            Template = Cards.Template(w.Definition, w.Size),
            Data = data.ToJsonString(new JsonSerializerOptions { WriteIndented = false }),
            CustomState = w.MonthOffset.ToString(),
        };
        try { WidgetManager.GetDefault().UpdateWidget(options); }
        catch (COMException e) { Trace.WriteLine("UpdateWidget failed: " + e.Message); }
    }

    static CardSize Map(WidgetSize s) => s switch
    {
        WidgetSize.Small => CardSize.Small,
        WidgetSize.Large => CardSize.Large,
        _ => CardSize.Medium,
    };

    static int ParseOffset(string? s) => int.TryParse(s, out var n) ? n : 0;

    static void Launch(string file, string? args = null)
    {
        try { Process.Start(new ProcessStartInfo(file, args ?? "") { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }
}
