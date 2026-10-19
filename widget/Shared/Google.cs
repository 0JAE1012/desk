using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DeskWidget;

/* 구글 로그인(OAuth 2.0, 설치형 앱 + PKCE)과 Calendar API 읽기.
   구글은 앱마다 OAuth 클라이언트를 요구하므로, 사용자가 Google Cloud에서 만든
   "데스크톱 앱" 클라이언트 ID/보안 비밀번호를 설정에 넣어 쓴다. */
public static class Google
{
    const string AuthUrl = "https://accounts.google.com/o/oauth2/v2/auth";
    const string TokenUrl = "https://oauth2.googleapis.com/token";
    const string Api = "https://www.googleapis.com/calendar/v3";
    const string Scope = "openid email https://www.googleapis.com/auth/calendar.readonly";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };

    // 같은 프로세스 안에서는 액세스 토큰을 재사용한다 (한 시간짜리)
    static string? accessToken;
    static DateTime accessExpires;
    static string? accessFor;

    public sealed record SignInResult(string RefreshToken, string? Email);

    /// <summary>Google Cloud에서 받은 client_secret JSON 파일에서 ID와 비밀번호를 꺼낸다</summary>
    public static (string Id, string Secret)? ReadClientJson(string text)
    {
        var root = JsonNode.Parse(text) as JsonObject;
        var c = (root?["installed"] ?? root?["web"]) as JsonObject;
        var id = c?["client_id"]?.GetValue<string>();
        var secret = c?["client_secret"]?.GetValue<string>();
        return id != null && secret != null ? (id, secret) : null;
    }

    /// <summary>
    /// 브라우저를 열어 로그인시키고, 127.0.0.1의 임시 포트로 돌아오는 인증 코드를 받아 토큰으로 바꾼다.
    /// </summary>
    public static async Task<SignInResult> SignInAsync(string clientId, string clientSecret, CancellationToken ct, Action<string>? openBrowser = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var redirect = $"http://127.0.0.1:{port}";
            var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var state = Base64Url(RandomNumberGenerator.GetBytes(16));
            var url = AuthUrl + "?" + Form(new()
            {
                ["client_id"] = clientId,
                ["redirect_uri"] = redirect,
                ["response_type"] = "code",
                ["scope"] = Scope,
                ["code_challenge"] = challenge,
                ["code_challenge_method"] = "S256",
                ["access_type"] = "offline",
                ["prompt"] = "consent",
                ["state"] = state,
            });
            if (openBrowser != null) openBrowser(url); // 시험용
            else Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

            // 브라우저가 http://127.0.0.1:port/?code=...&state=... 로 돌아온다.
            // 토큰까지 받은 뒤에 결과를 브라우저에 보여 준다.
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                using var stream = client.GetStream();
                var query = ParseQuery(await ReadRequestLineAsync(stream, ct));
                if (!query.ContainsKey("code") && !query.ContainsKey("error"))
                {
                    await RespondAsync(stream, 404, "", ct); // favicon 등
                    continue;
                }
                try
                {
                    if (query.GetValueOrDefault("state") != state) throw new SyncException("로그인 요청이 맞지 않아요 (다시 시도하세요)");
                    if (query.TryGetValue("error", out var e)) throw new SyncException(e == "access_denied" ? "로그인을 취소했어요" : "구글 오류: " + e);
                    var token = await PostTokenAsync(new()
                    {
                        ["code"] = query["code"],
                        ["client_id"] = clientId,
                        ["client_secret"] = clientSecret,
                        ["redirect_uri"] = redirect,
                        ["grant_type"] = "authorization_code",
                        ["code_verifier"] = verifier,
                    }, ct);
                    var refresh = token["refresh_token"]?.GetValue<string>() ?? throw new SyncException("구글이 갱신 토큰을 주지 않았어요. 다시 로그인하세요");
                    Remember(token, refresh);
                    await RespondAsync(stream, 200, "Desk 위젯에 구글 캘린더를 연결했어요. 이 창은 닫아도 돼요.", ct);
                    return new SignInResult(refresh, EmailFromIdToken(token["id_token"]?.GetValue<string>()));
                }
                catch (Exception e) when (e is SyncException or HttpRequestException)
                {
                    await RespondAsync(stream, 200, "연결하지 못했어요: " + (e is SyncException ? e.Message : "인터넷 연결을 확인하세요"), ct);
                    throw;
                }
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    static async Task<string> AccessTokenAsync(WidgetConfig cfg, CancellationToken ct)
    {
        var refresh = cfg.GoogleRefreshToken ?? throw new SyncException("구글 로그인이 필요해요");
        if (accessToken != null && accessFor == refresh && DateTime.UtcNow < accessExpires) return accessToken;
        var token = await PostTokenAsync(new()
        {
            ["client_id"] = cfg.GoogleClientId ?? "",
            ["client_secret"] = cfg.GoogleClientSecret ?? "",
            ["refresh_token"] = refresh,
            ["grant_type"] = "refresh_token",
        }, ct);
        Remember(token, refresh);
        return accessToken!;
    }

    static void Remember(JsonObject token, string refresh)
    {
        accessToken = token["access_token"]?.GetValue<string>() ?? throw new SyncException("구글 토큰을 받지 못했어요");
        accessExpires = DateTime.UtcNow.AddSeconds((token["expires_in"]?.GetValue<int>() ?? 3600) - 120);
        accessFor = refresh;
    }

    static async Task<JsonObject> PostTokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var res = await Http.PostAsync(TokenUrl, new FormUrlEncodedContent(form), ct);
        var body = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)) as JsonObject ?? new JsonObject();
        if (res.IsSuccessStatusCode) return body;
        var err = body["error"]?.GetValue<string>();
        throw new SyncException(err switch
        {
            "invalid_grant" => "구글 로그인이 만료됐어요. 설정에서 다시 로그인하세요",
            "invalid_client" or "unauthorized_client" => "OAuth 클라이언트 ID나 보안 비밀번호가 맞지 않아요",
            _ => "구글 로그인 오류: " + (err ?? ((int)res.StatusCode).ToString()),
        });
    }

    /// <summary>로그아웃할 때 구글 쪽 권한도 거둔다 (실패해도 괜찮다)</summary>
    public static async Task RevokeAsync(string refreshToken)
    {
        try { using var _ = await Http.PostAsync("https://oauth2.googleapis.com/revoke", new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refreshToken })); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
        accessToken = null;
    }

    /* ===== Calendar API ===== */

    public sealed record CalendarInfo(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("color")] string Color,
        [property: JsonPropertyName("defaultOn")] bool DefaultOn);

    public static async Task<List<CalendarInfo>> ListCalendarsAsync(WidgetConfig cfg, CancellationToken ct = default)
    {
        var list = new List<CalendarInfo>();
        string? page = null;
        do
        {
            var json = await GetAsync(cfg, "/users/me/calendarList?minAccessRole=reader&maxResults=250" + (page != null ? "&pageToken=" + Uri.EscapeDataString(page) : ""), ct);
            foreach (var c in (json["items"] as JsonArray ?? new()).OfType<JsonObject>())
            {
                var id = c["id"]?.GetValue<string>() ?? "";
                // 공휴일 캘린더는 위젯의 '공휴일' 기능이 따로 보여 준다
                if (id.Length == 0 || id.Contains("#holiday@group.v.calendar.google.com", StringComparison.Ordinal)) continue;
                var name = c["summaryOverride"]?.GetValue<string>() ?? c["summary"]?.GetValue<string>() ?? id;
                bool on = c["selected"]?.GetValue<bool>() == true || c["primary"]?.GetValue<bool>() == true;
                list.Add(new CalendarInfo(id, name, c["backgroundColor"]?.GetValue<string>() ?? "#039be5", on));
            }
            page = json["nextPageToken"]?.GetValue<string>();
        } while (page != null);
        return list;
    }

    /// <summary>고른 캘린더들의 일정을 반복까지 펼쳐서(singleEvents) 받아 AgendaItem으로 바꾼다</summary>
    public static async Task<List<AgendaItem>> EventsAsync(WidgetConfig cfg, IEnumerable<CalendarInfo> calendars, DateOnly around, CancellationToken ct)
    {
        var min = around.AddDays(-100).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        var max = around.AddDays(370).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        var items = new List<AgendaItem>();
        foreach (var cal in calendars)
        {
            var raw = new List<(string Series, string Title, DateOnly S, DateOnly E, string Time, string Sort, bool Recurring)>();
            string? page = null;
            int pages = 0;
            do
            {
                var path = $"/calendars/{Uri.EscapeDataString(cal.Id)}/events?singleEvents=true&orderBy=startTime&maxResults=2500"
                    + $"&timeMin={min}&timeMax={max}&fields=nextPageToken,items(id,recurringEventId,status,summary,start,end)"
                    + (page != null ? "&pageToken=" + Uri.EscapeDataString(page) : "");
                var json = await GetAsync(cfg, path, ct);
                foreach (var ev in (json["items"] as JsonArray ?? new()).OfType<JsonObject>())
                {
                    if (ev["status"]?.GetValue<string>() == "cancelled") continue;
                    if (Span(ev) is not { } span) continue;
                    var series = ev["recurringEventId"]?.GetValue<string>();
                    var title = ev["summary"]?.GetValue<string>() is { Length: > 0 } t ? t.Trim() : "(제목 없음)";
                    raw.Add((series ?? ev["id"]?.GetValue<string>() ?? "", title, span.S, span.E, span.Time, span.Sort, series != null));
                }
                page = json["nextPageToken"]?.GetValue<string>();
            } while (page != null && ++pages < 10);

            // 매일 반복인지는 같은 묶음의 회차가 하루 간격으로 이어지는지로 판단한다
            var daily = raw.Where(r => r.Recurring).GroupBy(r => r.Series)
                .Where(g => g.Count() >= 5 && g.Select(r => r.S).Distinct().Order().Zip(g.Select(r => r.S).Distinct().Order().Skip(1)).All(p => p.Second.DayNumber - p.First.DayNumber == 1))
                .Select(g => g.Key).ToHashSet();
            foreach (var r in raw)
                items.Add(new AgendaItem($"gcal:{cal.Id}:{r.Series}", r.Title, r.S, r.E, r.Time, r.Sort, cal.Color, cal.Name,
                    IsTodo: false, Done: false, r.Recurring, daily.Contains(r.Series), null));
        }
        return items;
    }

    // start.date(종일, end는 다음 날) 또는 start.dateTime(시간 일정)을 이 PC 시간대로
    static (DateOnly S, DateOnly E, string Time, string Sort)? Span(JsonObject ev)
    {
        if (ev["start"] is not JsonObject start || ev["end"] is not JsonObject end) return null;
        if (start["date"]?.GetValue<string>() is { } sd && DeskState.ParseKey(sd) is { } s)
        {
            var e = end["date"]?.GetValue<string>() is { } ed && DeskState.ParseKey(ed) is { } ee ? ee.AddDays(-1) : s;
            return (s, e < s ? s : e, "", "");
        }
        if (start["dateTime"]?.GetValue<string>() is { } sdt && DateTimeOffset.TryParse(sdt, out var so))
        {
            var ls = so.ToLocalTime().DateTime;
            var le = end["dateTime"]?.GetValue<string>() is { } edt && DateTimeOffset.TryParse(edt, out var eo) ? eo.ToLocalTime().DateTime : ls;
            var sday = DateOnly.FromDateTime(ls);
            var eday = DateOnly.FromDateTime(le);
            if (le > ls && le.TimeOfDay == TimeSpan.Zero) eday = eday.AddDays(-1);
            if (eday < sday) eday = sday;
            var time = sday == eday && le > ls ? $"{ls:HH:mm}–{le:HH:mm}" : $"{ls:HH:mm}";
            return (sday, eday, time, $"{ls:HH:mm}");
        }
        return null;
    }

    static async Task<JsonObject> GetAsync(WidgetConfig cfg, string path, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, Api + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessTokenAsync(cfg, ct));
        using var res = await Http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (res.StatusCode == HttpStatusCode.Unauthorized) { accessToken = null; throw new SyncException("구글 로그인을 다시 해 주세요"); }
        if (res.StatusCode == HttpStatusCode.Forbidden)
            throw new SyncException(text.Contains("accessNotConfigured") || text.Contains("SERVICE_DISABLED")
                ? "Google Cloud 프로젝트에서 Google Calendar API를 사용 설정하세요" : "구글 캘린더 접근 권한이 없어요");
        if (!res.IsSuccessStatusCode) throw new SyncException("구글 캘린더 오류 " + (int)res.StatusCode);
        return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
    }

    /* ===== 작은 도우미 ===== */

    static string? EmailFromIdToken(string? jwt)
    {
        // 화면 표시용이라 서명은 확인하지 않는다 (토큰은 방금 구글에서 직접 받았다)
        var parts = jwt?.Split('.');
        if (parts is not { Length: 3 }) return null;
        try
        {
            var p = parts[1].Replace('-', '+').Replace('_', '/');
            p = p.PadRight(p.Length + (4 - p.Length % 4) % 4, '=');
            return JsonNode.Parse(Convert.FromBase64String(p))?["email"]?.GetValue<string>();
        }
        catch (Exception e) when (e is FormatException or JsonException) { return null; }
    }

    static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    static string Form(Dictionary<string, string> f) => string.Join("&", f.Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value)));

    static async Task<string> ReadRequestLineAsync(NetworkStream s, CancellationToken ct)
    {
        var buf = new byte[8192];
        int n = 0;
        while (n < buf.Length)
        {
            int r = await s.ReadAsync(buf.AsMemory(n), ct);
            if (r == 0) break;
            n += r;
            if (Encoding.ASCII.GetString(buf, 0, n).Contains("\r\n\r\n")) break;
        }
        var text = Encoding.ASCII.GetString(buf, 0, n);
        int eol = text.IndexOf("\r\n", StringComparison.Ordinal);
        return eol >= 0 ? text[..eol] : text;
    }

    // "GET /?code=...&state=... HTTP/1.1"
    static Dictionary<string, string> ParseQuery(string requestLine)
    {
        var map = new Dictionary<string, string>();
        var parts = requestLine.Split(' ');
        if (parts.Length < 2) return map;
        int q = parts[1].IndexOf('?');
        if (q < 0) return map;
        foreach (var pair in parts[1][(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            var k = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
            var v = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            map[k] = v;
        }
        return map;
    }

    static async Task RespondAsync(NetworkStream s, int status, string message, CancellationToken ct)
    {
        var html = $"<!doctype html><meta charset=utf-8><title>Desk 위젯</title><body style=\"font-family:sans-serif;display:grid;place-items:center;height:90vh;color:#575456\"><p>{WebUtility.HtmlEncode(message)}</p></body>";
        var body = Encoding.UTF8.GetBytes(status == 200 ? html : "");
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await s.WriteAsync(head, ct);
        await s.WriteAsync(body, ct);
    }
}
