using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DeskWidget;

/* 설정 · 캐시는 %USERPROFILE%\.desk-widget 에 둔다.
   바탕화면 위젯(일반 앱)과 위젯 보드 제공자(패키지 앱)가 같은 파일을 읽어야 하는데,
   패키지 앱은 AppData 쓰기가 가상화되므로 AppData 밖을 쓴다. */
public static class Paths
{
    public static string Root { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".desk-widget");
    public static string Config => Path.Combine(Root, "config.json");
    public static string Cache => Path.Combine(Root, "cache");

    public static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    public static string? ReadOrNull(string path)
    {
        for (int i = 0; i < 3; i++)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : null; }
            catch (IOException) { Thread.Sleep(60); }
        }
        return null;
    }
}

/// <summary>공유 설정. 토큰과 캘린더 주소는 비밀이라 DPAPI(현재 사용자)로 암호화해 저장한다.</summary>
public sealed class WidgetConfig
{
    public const string DefaultDeskUrl = "https://0jae1012.github.io/desk/";
    public const string HolidayIcs = "https://calendar.google.com/calendar/ical/ko.south_korea%23holiday%40group.v.calendar.google.com/public/basic.ics";
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DeskWidget");

    [JsonPropertyName("deskUrl")] public string DeskUrl { get; set; } = DefaultDeskUrl;
    [JsonPropertyName("gistId")] public string? GistId { get; set; }
    [JsonPropertyName("token")] public string? TokenSealed { get; set; }
    [JsonPropertyName("calendars")] public string? CalendarsSealed { get; set; }
    [JsonPropertyName("holidays")] public bool Holidays { get; set; } = true;
    [JsonPropertyName("googleClientId")] public string? GoogleClientId { get; set; }
    [JsonPropertyName("googleClientSecret")] public string? GoogleClientSecretSealed { get; set; }
    [JsonPropertyName("googleRefreshToken")] public string? GoogleRefreshSealed { get; set; }
    [JsonPropertyName("googleEmail")] public string? GoogleEmail { get; set; }
    /// <summary>캘린더별로 사용자가 켜고 끈 것. 없으면 구글에서 '표시'로 둔 캘린더를 보여 준다.</summary>
    [JsonPropertyName("googleChoice")] public Dictionary<string, bool> GoogleChoice { get; set; } = new();

    public static WidgetConfig Load()
    {
        try
        {
            var text = Paths.ReadOrNull(Paths.Config);
            if (text != null) return JsonSerializer.Deserialize<WidgetConfig>(text) ?? new WidgetConfig();
        }
        catch (JsonException) { }
        return new WidgetConfig();
    }

    public void Save() => Paths.WriteAtomic(Paths.Config, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));

    [JsonIgnore]
    public string? Token
    {
        get => Unseal(TokenSealed);
        set => TokenSealed = Seal(value);
    }

    [JsonIgnore]
    public List<string> Calendars
    {
        get => (Unseal(CalendarsSealed) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        set => CalendarsSealed = Seal(string.Join("\n", value));
    }

    [JsonIgnore]
    public string? GoogleClientSecret
    {
        get => Unseal(GoogleClientSecretSealed);
        set => GoogleClientSecretSealed = Seal(value);
    }

    [JsonIgnore]
    public string? GoogleRefreshToken
    {
        get => Unseal(GoogleRefreshSealed);
        set => GoogleRefreshSealed = Seal(value);
    }

    [JsonIgnore] public bool GoogleSignedIn => !string.IsNullOrEmpty(GoogleRefreshSealed) && !string.IsNullOrEmpty(GoogleClientId);

    public bool GoogleShows(Google.CalendarInfo c) => GoogleChoice.TryGetValue(c.Id, out var on) ? on : c.DefaultOn;

    [JsonIgnore] public bool HasSource => !string.IsNullOrEmpty(TokenSealed) || Calendars.Count > 0 || GoogleSignedIn;

    static string? Seal(string? plain) =>
        string.IsNullOrWhiteSpace(plain) ? null
        : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain.Trim()), Entropy, DataProtectionScope.CurrentUser));

    static string? Unseal(string? sealedText)
    {
        if (string.IsNullOrEmpty(sealedText)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(sealedText), Entropy, DataProtectionScope.CurrentUser)); }
        catch (Exception e) when (e is CryptographicException or FormatException) { return null; }
    }
}

public sealed record SyncResult(Agenda Agenda, DateTimeOffset? SyncedAt, IReadOnlyList<string> Errors, bool NeedsSetup);

/// <summary>Gist(Desk 데이터)와 iCal 주소들을 읽어 Agenda를 만든다. 실패한 출처는 마지막 캐시로 대신한다.</summary>
public static class DeskSync
{
    const string GistFile = "desk-data.json";
    const string GhApi = "https://api.github.com";
    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var h = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(25) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("DeskWidget/1.0");
        return h;
    }

    /// <summary>네트워크 없이 캐시만으로 즉시 그릴 때</summary>
    public static SyncResult LoadCached(WidgetConfig cfg, DateOnly today)
    {
        var desk = ReadDeskCache(cfg.GistId)?.Content is { } json ? TryParseDesk(json) : null;
        var feeds = cfg.Calendars.Select((url, i) => (url, i))
            .Select(x => Paths.ReadOrNull(CalPath(x.url)) is { } ics ? TryParseFeed(ics, x.i, today) : null)
            .OfType<CalendarFeed>().ToList();
        if (cfg.GoogleSignedIn && ReadGoogleCache() is { } g) feeds.Insert(0, CalendarFeed.FromItems("구글 캘린더", g.Items));
        var hol = cfg.Holidays && Paths.ReadOrNull(HolidayPath) is { } h ? TryParseHolidays(h, today) : new();
        var at = File.Exists(Paths.Config) ? LastSync() : null;
        return new SyncResult(new Agenda(desk, feeds, hol), at, Array.Empty<string>(), !cfg.HasSource);
    }

    public static async Task<SyncResult> RefreshAsync(WidgetConfig cfg, DateOnly today, CancellationToken ct = default)
    {
        var errors = new List<string>();
        var deskTask = FetchDeskAsync(cfg, errors, ct);
        var calTasks = cfg.Calendars.Select((url, i) => FetchFeedAsync(url, i, today, errors, ct)).ToList();
        var googleTask = cfg.GoogleSignedIn ? FetchGoogleAsync(cfg, today, errors, ct) : Task.FromResult<CalendarFeed?>(null);
        var holTask = cfg.Holidays ? FetchHolidaysAsync(today, ct) : Task.FromResult(new Dictionary<DateOnly, Holiday>());
        await Task.WhenAll(calTasks.Cast<Task>().Append(deskTask).Append(holTask).Append(googleTask));

        var feeds = calTasks.Select(t => t.Result).OfType<CalendarFeed>().ToList();
        if (googleTask.Result is { } gf) feeds.Insert(0, gf);
        var now = DateTimeOffset.Now;
        if (errors.Count == 0) Paths.WriteAtomic(Path.Combine(Paths.Cache, "last-sync.txt"), now.ToUnixTimeMilliseconds().ToString());
        return new SyncResult(new Agenda(deskTask.Result, feeds, holTask.Result), errors.Count == 0 ? now : LastSync(), errors, !cfg.HasSource);
    }

    /* ===== Desk (GitHub Gist) ===== */

    sealed class DeskCache
    {
        [JsonPropertyName("gistId")] public string? GistId { get; set; }
        [JsonPropertyName("etag")] public string? ETag { get; set; }
        [JsonPropertyName("content")] public string? Content { get; set; }
    }

    static string DeskCachePath => Path.Combine(Paths.Cache, "desk.json");

    static DeskCache? ReadDeskCache(string? gistId)
    {
        try
        {
            var c = Paths.ReadOrNull(DeskCachePath) is { } t ? JsonSerializer.Deserialize<DeskCache>(t) : null;
            return c != null && c.GistId == gistId ? c : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>토큰으로 desk-data.json이 들어 있는 Gist를 찾는다 (Desk의 findGist와 같은 규칙).</summary>
    public static async Task<string?> FindGistAsync(string token, CancellationToken ct = default)
    {
        for (int page = 1; page <= 5; page++)
        {
            using var res = await Http.SendAsync(GhRequest($"/gists?per_page=100&page={page}", token), ct);
            ThrowForStatus(res);
            var list = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)) as JsonArray;
            if (list == null || list.Count == 0) return null;
            foreach (var g in list.OfType<JsonObject>())
                if (g["files"] is JsonObject files && files.ContainsKey(GistFile)) return g["id"]?.GetValue<string>();
            if (list.Count < 100) return null;
        }
        return null;
    }

    static async Task<DeskState?> FetchDeskAsync(WidgetConfig cfg, List<string> errors, CancellationToken ct)
    {
        var token = cfg.Token;
        if (string.IsNullOrEmpty(token)) return null;
        var cache = ReadDeskCache(cfg.GistId);
        try
        {
            if (string.IsNullOrEmpty(cfg.GistId))
            {
                cfg.GistId = await FindGistAsync(token, ct);
                if (cfg.GistId == null) { Add(errors, "Desk: Gist에 데이터가 없어요. Desk에서 동기화를 먼저 켜세요"); return null; }
                SaveGistId(cfg.GistId);
                cache = null;
            }
            var req = GhRequest("/gists/" + cfg.GistId, token);
            if (cache?.ETag is { } etag && cache.Content != null) req.Headers.TryAddWithoutValidation("If-None-Match", etag);
            using var res = await Http.SendAsync(req, ct);
            if (res.StatusCode == HttpStatusCode.NotModified && cache?.Content != null) return TryParseDesk(cache.Content);
            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                // Gist가 지워졌거나 바뀜 → 다음 번에 다시 찾는다
                SaveGistId(null);
                Add(errors, "Desk: Gist를 찾을 수 없어요");
                return null;
            }
            ThrowForStatus(res);
            var gist = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)) as JsonObject;
            if (gist?["files"]?[GistFile] is not JsonObject file) { Add(errors, "Desk: Gist에 데이터 파일이 없어요"); return null; }
            string content;
            if (file["truncated"]?.GetValue<bool>() == true && file["raw_url"]?.GetValue<string>() is { } raw)
                content = await Http.GetStringAsync(raw, ct);
            else
                content = file["content"]?.GetValue<string>() ?? "{}";
            content = NotStale(cfg.GistId, content);
            var state = TryParseDesk(content);
            if (state == null) { Add(errors, "Desk: 데이터를 읽지 못했어요"); return cache?.Content is { } old ? TryParseDesk(old) : null; }
            var newCache = new DeskCache { GistId = cfg.GistId, ETag = res.Headers.ETag?.ToString(), Content = content };
            Paths.WriteAtomic(DeskCachePath, JsonSerializer.Serialize(newCache));
            return state;
        }
        // 한 출처가 실패해도(네트워크 · 형식 오류) 다른 출처와 캐시로 계속 보여 준다
        catch (Exception e)
        {
            Add(errors, "Desk: " + Describe(e));
            return cache?.Content is { } json ? TryParseDesk(json) : null;
        }
    }

    // 다른 프로세스가 그 사이 설정을 바꿨을 수 있으니 다시 읽어서 gistId만 고친다
    static void SaveGistId(string? id)
    {
        var fresh = WidgetConfig.Load();
        fresh.GistId = id;
        fresh.Save();
    }

    static HttpRequestMessage GhRequest(string path, string token, HttpMethod? method = null)
    {
        var req = new HttpRequestMessage(method ?? HttpMethod.Get, GhApi + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        return req;
    }

    static void ThrowForStatus(HttpResponseMessage res)
    {
        if (res.IsSuccessStatusCode) return;
        throw new SyncException(res.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "토큰이 유효하지 않아요",
            HttpStatusCode.Forbidden => "권한이 없어요 (gist 권한 확인)",
            HttpStatusCode.NotFound => "찾을 수 없어요",
            _ => "GitHub 오류 " + (int)res.StatusCode,
        });
    }

    /* ===== 구글 캘린더 (iCal 주소) ===== */

    static string CalPath(string url) => Path.Combine(Paths.Cache, "cal-" + Hash(url) + ".ics");
    static string HolidayPath => Path.Combine(Paths.Cache, "holidays.ics");

    static async Task<CalendarFeed?> FetchFeedAsync(string url, int index, DateOnly today, List<string> errors, CancellationToken ct)
    {
        var path = CalPath(url);
        try
        {
            using var res = await Http.GetAsync(NormalizeIcsUrl(url), ct);
            if (res.StatusCode == HttpStatusCode.NotFound && url.Contains("/public/", StringComparison.Ordinal))
                throw new SyncException("공개 주소예요. 캘린더가 공개가 아니면 열리지 않아요 ('iCal 형식의 비공개 주소'나 구글 로그인을 쓰세요)");
            res.EnsureSuccessStatusCode();
            var ics = await res.Content.ReadAsStringAsync(ct);
            if (!ics.Contains("BEGIN:VCALENDAR", StringComparison.Ordinal)) throw new SyncException("iCal 형식이 아니에요 (주소 확인)");
            var feed = CalendarFeed.Parse(ics, index, today);
            Paths.WriteAtomic(path, ics);
            return feed;
        }
        catch (Exception e)
        {
            Add(errors, $"캘린더 {index + 1}: " + Describe(e));
            return Paths.ReadOrNull(path) is { } cached ? TryParseFeed(cached, index, today) : null;
        }
    }

    // 공휴일은 자주 안 바뀌니 하루에 한 번만 받는다
    static async Task<Dictionary<DateOnly, Holiday>> FetchHolidaysAsync(DateOnly today, CancellationToken ct)
    {
        var fresh = File.Exists(HolidayPath) && DateTime.Now - File.GetLastWriteTime(HolidayPath) < TimeSpan.FromDays(1);
        if (!fresh)
        {
            try
            {
                var ics = await Http.GetStringAsync(WidgetConfig.HolidayIcs, ct);
                if (ics.Contains("BEGIN:VCALENDAR", StringComparison.Ordinal)) Paths.WriteAtomic(HolidayPath, ics);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { }
        }
        return Paths.ReadOrNull(HolidayPath) is { } text ? TryParseHolidays(text, today) : new();
    }

    // webcal:// 로 복사한 주소도 받아 준다
    public static string NormalizeIcsUrl(string url)
    {
        url = url.Trim();
        return url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase) ? "https://" + url[9..] : url;
    }

    /* ===== 구글 캘린더 (로그인) ===== */

    public sealed class GoogleCache
    {
        [JsonPropertyName("calendars")] public List<Google.CalendarInfo> Calendars { get; set; } = new();
        [JsonPropertyName("items")] public List<AgendaItem> Items { get; set; } = new();
    }

    static string GooglePath => Path.Combine(Paths.Cache, "google.json");

    public static GoogleCache? ReadGoogleCache()
    {
        try { return Paths.ReadOrNull(GooglePath) is { } t ? JsonSerializer.Deserialize<GoogleCache>(t) : null; }
        catch (Exception e) when (e is JsonException or NotSupportedException) { return null; }
    }

    static void WriteGoogleCache(GoogleCache c) => Paths.WriteAtomic(GooglePath, JsonSerializer.Serialize(c));

    public static void ClearGoogleCache()
    {
        try { File.Delete(GooglePath); }
        catch (IOException) { }
    }

    /// <summary>설정 화면용: 캘린더 목록만 새로 받아 캐시에 넣는다</summary>
    public static async Task<List<Google.CalendarInfo>> RefreshGoogleCalendarsAsync(WidgetConfig cfg, CancellationToken ct = default)
    {
        var list = await Google.ListCalendarsAsync(cfg, ct);
        var cache = ReadGoogleCache() ?? new GoogleCache();
        cache.Calendars = list;
        WriteGoogleCache(cache);
        return list;
    }

    static async Task<CalendarFeed?> FetchGoogleAsync(WidgetConfig cfg, DateOnly today, List<string> errors, CancellationToken ct)
    {
        try
        {
            var calendars = await Google.ListCalendarsAsync(cfg, ct);
            var items = await Google.EventsAsync(cfg, calendars.Where(cfg.GoogleShows), today, ct);
            WriteGoogleCache(new GoogleCache { Calendars = calendars, Items = items });
            return CalendarFeed.FromItems("구글 캘린더", items);
        }
        catch (Exception e)
        {
            Add(errors, "구글: " + Describe(e));
            return ReadGoogleCache() is { } c ? CalendarFeed.FromItems("구글 캘린더", c.Items) : null;
        }
    }

    /* ===== Gist에 쓰기 (할 일 체크 · 일정 추가) ===== */

    // 한 프로세스 안에서 쓰기가 겹치면 뒤에 올린 쪽이 앞의 변경을 덮으니 하나씩 올린다
    static readonly SemaphoreSlim WriteLock = new(1, 1);

    // 방금 올린 내용. 곧바로 다시 받을 때 옛 내용이 오면 이걸 쓴다 (2분 동안만)
    static (string GistId, string Content, long UpdatedAt, DateTime At)? lastWrite;

    /// <summary>
    /// 최신 Gist를 받아 change를 적용해 올린다. Desk의 '최신 수정본 우선' 규칙에 맞춰 meta.updatedAt을 지금으로 바꾼다.
    /// </summary>
    static async Task<DeskState> WriteAsync(WidgetConfig cfg, Action<JsonObject> change, CancellationToken ct)
    {
        var token = cfg.Token ?? throw new SyncException("Desk 토큰이 없어요");
        var gistId = cfg.GistId ?? throw new SyncException("Desk Gist를 아직 찾지 못했어요");
        await WriteLock.WaitAsync(ct);
        try
        {
            using var res = await Http.SendAsync(GhRequest("/gists/" + gistId, token), ct);
            ThrowForStatus(res);
            var gist = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)) as JsonObject;
            if (gist?["files"]?[GistFile] is not JsonObject file) throw new SyncException("Gist에 데이터 파일이 없어요");
            var content = file["truncated"]?.GetValue<bool>() == true && file["raw_url"]?.GetValue<string>() is { } raw
                ? await Http.GetStringAsync(raw, ct)
                : file["content"]?.GetValue<string>() ?? "{}";

            var updated = Apply(NotStale(gistId, content), change);
            var patch = GhRequest("/gists/" + gistId, token, HttpMethod.Patch);
            var body = new JsonObject { ["files"] = new JsonObject { [GistFile] = new JsonObject { ["content"] = updated } } };
            patch.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var pres = await Http.SendAsync(patch, ct);
            ThrowForStatus(pres);
            lastWrite = (gistId, updated, UpdatedAt(updated), DateTime.UtcNow);
            Paths.WriteAtomic(DeskCachePath, JsonSerializer.Serialize(new DeskCache { GistId = gistId, ETag = null, Content = updated }));
            return DeskState.Parse(updated);
        }
        finally
        {
            WriteLock.Release();
        }
    }

    /// <summary>화면에 바로 보이도록 캐시만 먼저 고친다 (올리기는 WriteAsync)</summary>
    static DeskState? WriteLocally(WidgetConfig cfg, Action<JsonObject> change)
    {
        var cache = ReadDeskCache(cfg.GistId);
        if (cache?.Content == null) return null;
        try
        {
            cache.Content = Apply(cache.Content, change);
            cache.ETag = null; // 다음 새로고침 때 꼭 다시 받게
            Paths.WriteAtomic(DeskCachePath, JsonSerializer.Serialize(cache));
            return DeskState.Parse(cache.Content);
        }
        catch (SyncException) { return null; }
    }

    static string Apply(string json, Action<JsonObject> change)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new SyncException("Desk 데이터를 읽지 못했어요");
        change(root);
        if (root["meta"] is not JsonObject meta) { meta = new JsonObject(); root["meta"] = meta; }
        meta["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // Desk의 JSON.stringify처럼 한글을 그대로 둔다
        return root.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    // 방금 올린 것보다 오래된 내용을 받으면(GitHub 쪽 지연) 방금 올린 내용을 쓴다
    static string NotStale(string gistId, string content)
    {
        if (lastWrite is { } w && w.GistId == gistId && DateTime.UtcNow - w.At < TimeSpan.FromMinutes(2) && UpdatedAt(content) < w.UpdatedAt)
            return w.Content;
        return content;
    }

    static long UpdatedAt(string json)
    {
        try { return JsonNode.Parse(json)?["meta"]?["updatedAt"] is JsonValue v && v.TryGetValue<double>(out var d) ? (long)d : 0; }
        catch (JsonException) { return 0; }
    }

    /* 할 일 체크 */

    /// <summary>Desk 할 일 하나를 완료/미완료로 바꿔 Gist에 올린다.</summary>
    public static Task<DeskState> SetDoneAsync(WidgetConfig cfg, string taskId, DateOnly key, bool done, CancellationToken ct = default) =>
        WriteAsync(cfg, root => MarkDone(root, taskId, key, done), ct);

    public static DeskState? SetDoneLocally(WidgetConfig cfg, string taskId, DateOnly key, bool done) =>
        WriteLocally(cfg, root => MarkDone(root, taskId, key, done));

    public static string WithDone(string json, string taskId, DateOnly key, bool done) =>
        Apply(json, root => MarkDone(root, taskId, key, done));

    /// <summary>index.html의 toggleOcc와 같은 규칙: 반복 없는 일은 done, 반복은 doneDates[회차 날짜]</summary>
    static void MarkDone(JsonObject root, string taskId, DateOnly key, bool done)
    {
        var t = Find(root, taskId)?.Task ?? throw new SyncException("Desk에서 이 할 일을 찾지 못했어요 (지워졌을 수 있어요)");
        var repeat = t["repeat"] is JsonValue rv && rv.TryGetValue<string>(out var r) ? r : "";
        if (repeat.Length == 0 || repeat == "none") t["done"] = done;
        else
        {
            if (t["doneDates"] is not JsonObject dates) { dates = new JsonObject(); t["doneDates"] = dates; }
            var k = key.ToString("yyyy-MM-dd");
            if (done) dates[k] = true;
            else dates.Remove(k);
        }
    }

    /* 일정 추가 */

    public static Task<DeskState> AddTaskAsync(WidgetConfig cfg, NewTask task, CancellationToken ct = default) =>
        WriteAsync(cfg, root => Insert(root, task), ct);

    public static DeskState? AddTaskLocally(WidgetConfig cfg, NewTask task) => WriteLocally(cfg, root => Insert(root, task));

    public static string WithNewTask(string json, NewTask task) => Apply(json, root => Insert(root, task));

    // Desk의 새 일정 창(openTaskModal의 submit)이 만드는 것과 같은 모양 · 순서로 쓴다
    static void Insert(JsonObject root, NewTask t)
    {
        if (root["tasks"] is not JsonObject tasks) { tasks = new JsonObject(); root["tasks"] = tasks; }
        bool timed = t.StartTime.Length > 0;
        tasks[t.Id] = new JsonObject
        {
            ["id"] = t.Id, ["title"] = t.Title, ["cat"] = t.Cat, ["sub"] = "", ["kind"] = t.Kind,
            ["start"] = t.Date.ToString("yyyy-MM-dd"), ["end"] = "", ["allDay"] = !timed,
            ["startTime"] = t.StartTime, ["endTime"] = timed ? t.EndTime : "",
            ["repeat"] = "none", ["repeatUntil"] = "",
            ["note"] = "", ["pin"] = false, ["items"] = new JsonArray(),
            ["uid"] = "", ["done"] = false, ["doneDates"] = new JsonObject(),
        };
    }

    /* 일정 고치기 · 지우기 */

    public static Task<DeskState> EditTaskAsync(WidgetConfig cfg, string taskId, TaskEdit edit, CancellationToken ct = default) =>
        WriteAsync(cfg, root => Edit(root, taskId, edit), ct);

    public static DeskState? EditTaskLocally(WidgetConfig cfg, string taskId, TaskEdit edit) => WriteLocally(cfg, root => Edit(root, taskId, edit));

    public static string WithEdit(string json, string taskId, TaskEdit edit) => Apply(json, root => Edit(root, taskId, edit));

    public static Task<DeskState> DeleteTaskAsync(WidgetConfig cfg, string taskId, CancellationToken ct = default) =>
        WriteAsync(cfg, root => Remove(root, taskId), ct);

    public static DeskState? DeleteTaskLocally(WidgetConfig cfg, string taskId) => WriteLocally(cfg, root => Remove(root, taskId));

    public static string WithoutTask(string json, string taskId) => Apply(json, root => Remove(root, taskId));

    /// <summary>캐시에 들어 있는 일정 하나의 원래 모습 (올리기에 실패하면 되돌리려고)</summary>
    public static string? TaskJson(WidgetConfig cfg, string taskId)
    {
        try
        {
            return ReadDeskCache(cfg.GistId)?.Content is { } json && JsonNode.Parse(json) is JsonObject root
                ? Find(root, taskId)?.Task.ToJsonString() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>올리기에 실패했을 때 캐시의 일정 하나를 원래대로 돌린다 (json이 null이면 뺀다 = 추가 취소)</summary>
    public static DeskState? RestoreTaskLocally(WidgetConfig cfg, string taskId, string? json) => WriteLocally(cfg, root => Restore(root, taskId, json));

    public static string WithRestored(string data, string taskId, string? json) => Apply(data, root => Restore(root, taskId, json));

    static void Restore(JsonObject root, string taskId, string? json)
    {
        if (root["tasks"] is not JsonObject tasks) { tasks = new JsonObject(); root["tasks"] = tasks; }
        var key = Find(root, taskId)?.Key ?? taskId;
        tasks.Remove(key);
        if (json != null) tasks[key] = JsonNode.Parse(json);
    }

    // Desk의 일정 편집 창 · 날짜 옮기기(moveTask)와 같은 규칙. 메모 · 체크리스트 · 반복 · 고정은 그대로 둔다.
    static void Edit(JsonObject root, string taskId, TaskEdit e)
    {
        var t = Find(root, taskId)?.Task ?? throw new SyncException("Desk에서 이 일정을 찾지 못했어요 (지워졌을 수 있어요)");
        bool timed = e.StartTime.Length > 0;
        t["title"] = e.Title;
        t["kind"] = e.Kind;
        t["allDay"] = !timed;
        t["startTime"] = e.StartTime;
        t["endTime"] = timed ? e.EndTime : "";
        var cat = t["cat"] is JsonValue cv && cv.TryGetValue<string>(out var c) ? c : "";
        if (cat != e.Cat) { t["cat"] = e.Cat; t["sub"] = ""; } // 과제는 카테고리마다 달라서 비운다
        if (e.ShiftDays == 0) return;
        foreach (var field in new[] { "start", "end", "repeatUntil" })
            if (t[field] is JsonValue v && v.TryGetValue<string>(out var s) && DeskState.ParseKey(s) is { } d)
                t[field] = d.AddDays(e.ShiftDays).ToString("yyyy-MM-dd");
        // 반복 일정은 회차마다 체크가 붙어 있으니 같이 옮긴다
        if (t["doneDates"] is JsonObject dates && dates.Count > 0)
        {
            var moved = new JsonObject();
            foreach (var (k, v) in dates)
                if (DeskState.ParseKey(k) is { } d) moved[d.AddDays(e.ShiftDays).ToString("yyyy-MM-dd")] = v?.DeepClone();
            t["doneDates"] = moved;
        }
    }

    // 이미 지워졌으면 그대로 둔다
    static void Remove(JsonObject root, string taskId)
    {
        if (Find(root, taskId) is { } f) ((JsonObject)root["tasks"]!).Remove(f.Key);
    }

    // 보통은 키가 id지만, 오래된 데이터는 키와 id가 다를 수 있다
    static (string Key, JsonObject Task)? Find(JsonObject root, string taskId)
    {
        if (root["tasks"] is not JsonObject tasks) return null;
        if (tasks[taskId] is JsonObject direct) return (taskId, direct);
        foreach (var (k, v) in tasks)
            if (v is JsonObject o && o["id"] is JsonValue idv && idv.TryGetValue<string>(out var id) && id == taskId) return (k, o);
        return null;
    }

    /* ===== 공통 ===== */

    static DeskState? TryParseDesk(string json)
    {
        try { return DeskState.Parse(json); }
        catch (JsonException) { return null; }
    }

    static CalendarFeed? TryParseFeed(string ics, int index, DateOnly today)
    {
        try { return CalendarFeed.Parse(ics, index, today); }
        catch (Exception) { return null; }
    }

    static Dictionary<DateOnly, Holiday> TryParseHolidays(string ics, DateOnly today)
    {
        try { return CalendarFeed.ParseHolidays(ics, today); }
        catch (Exception) { return new(); }
    }

    static DateTimeOffset? LastSync() =>
        Paths.ReadOrNull(Path.Combine(Paths.Cache, "last-sync.txt")) is { } s && long.TryParse(s, out var ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime() : null;

    static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s.Trim())))[..12].ToLowerInvariant();

    static string Describe(Exception e) => e switch
    {
        SyncException s => s.Message,
        TaskCanceledException => "응답이 없어요",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "주소를 찾을 수 없어요",
        HttpRequestException { StatusCode: { } code } => "오류 " + (int)code,
        HttpRequestException => "오프라인",
        _ => e.Message,
    };

    static void Add(List<string> errors, string msg)
    {
        lock (errors) errors.Add(msg);
    }
}

public sealed class SyncException(string message) : Exception(message);
