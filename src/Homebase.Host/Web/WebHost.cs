using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Homebase.Core;
using Homebase.Host.Assistant;
using Homebase.Host.Mcp;
using Microsoft.AspNetCore.Http.Features;

namespace Homebase.Host.Web;

/// <summary>
/// The web host (CodeShift pattern): the React frontend, a JSON API over the store, the assistant's
/// terminal over a WebSocket and an SSE stream of changes. Binds to loopback only; other devices reach
/// it through <c>tailscale serve</c>. Access needs a long-lived token, exchanged once (<c>/?token=…</c>)
/// for an HttpOnly cookie; WebSockets and state-changing requests must come from this origin.
/// </summary>
public sealed partial class WebHost : IAsyncDisposable
{
    private const string CookieName = "homebase_auth";
    private static readonly string[] ImportExtensions = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".heic", ".pdf", ".ics", ".txt", ".csv", ".eml"];

    private readonly WebApplication _app;
    private readonly AppOptions _options;
    private readonly CalendarStore _store;
    private readonly ProposalService _proposals;
    private readonly AssistantSession _session;
    private readonly McpServer _mcp;
    private readonly EventHub _hub;

    public string Token { get; }
    public string LocalUrl => $"http://127.0.0.1:{_options.Port}/?token={Token}";

    private sealed record InboundMessage(string? Type, string? Text, int Cols, int Rows);
    private sealed record ReviewRequest(List<string>? Accept, List<string>? Reject, Dictionary<string, CalendarEvent>? Edits);
    private sealed record PromptRequest(string? Text, List<string>? Attachments);
    private sealed record NotesRequest(string? Text);
    private sealed record FreeTimeRequest(List<string>? Members, DateTime From, DateTime To, int MinMinutes = 30, string? WithinStart = null, string? WithinEnd = null);

    public WebHost(AppOptions options, CalendarStore store, ProposalService proposals, AssistantSession session, McpServer mcp, EventHub hub)
    {
        _mcp = mcp;
        _options = options;
        _store = store;
        _proposals = proposals;
        _session = session;
        _hub = hub;
        Token = LoadOrCreateToken(store.DataDirectory);

        var webRoot = FindWebRoot();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = webRoot,
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, options.Port);
            k.Limits.MaxRequestBodySize = 30 * 1024 * 1024;
        });

        _app = builder.Build();
        _app.Use(SecurityHeaders);
        _app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        _app.Use(Authenticate);
        _app.Use(GuardOrigin);
        _app.Use(MapErrors);
        _app.UseDefaultFiles();
        _app.UseStaticFiles();
        MapApi(_app);
        _app.MapFallback(async ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Path.StartsWithSegments("/ws")) { ctx.Response.StatusCode = 404; return; }
            var index = Path.Combine(webRoot, "index.html");
            if (!File.Exists(index))
            {
                ctx.Response.ContentType = "text/plain";
                await ctx.Response.WriteAsync("The web UI isn't built yet. Run 'npm install' and 'npm run build' in web/, or use the Vite dev server (npm run dev) with --dev.");
                return;
            }
            ctx.Response.ContentType = "text/html; charset=utf-8";
            await ctx.Response.SendFileAsync(index);
        });
    }

    private static string FindWebRoot()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (File.Exists(Path.Combine(local, "index.html"))) return local;
        // Running from bin/ during development: use the project's wwwroot.
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Homebase.Host", "wwwroot");
            if (Directory.Exists(candidate)) return candidate;
        }
        Directory.CreateDirectory(local);
        return local;
    }

    public Task StartAsync() => _app.StartAsync();

    // ------------------------------------------------------------------ auth & guards

    [GeneratedRegex(@"^[A-Za-z0-9.\-]+(:\d{1,5})?$")]
    private static partial Regex SafeHost();

    private static Task SecurityHeaders(HttpContext ctx, RequestDelegate next)
    {
        var hosts = new[] { ctx.Request.Host.Value, ctx.Request.Headers["X-Forwarded-Host"].ToString() }
            .Where(h => !string.IsNullOrEmpty(h) && SafeHost().IsMatch(h!)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var connect = "'self' " + string.Join(' ', hosts.SelectMany(h => new[] { $"wss://{h}", $"ws://{h}" }));
        var headers = ctx.Response.Headers;
        headers.ContentSecurityPolicy =
            $"default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; connect-src {connect} https://api.anthropic.com; " +
            "manifest-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'; object-src 'none'";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        return next(ctx);
    }

    /// <summary>Kept across restarts so a phone's cookie keeps working.</summary>
    private static string LoadOrCreateToken(string dataDir)
    {
        var path = Path.Combine(dataDir, "web-token.txt");
        try
        {
            var existing = File.ReadAllText(path).Trim();
            if (existing.Length >= 32) return existing;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        File.WriteAllText(path, token);
        return token;
    }

    private bool TokenMatches(string? candidate) =>
        candidate is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), Encoding.UTF8.GetBytes(Token));

    private async Task Authenticate(HttpContext ctx, RequestDelegate next)
    {
        if (_options.Dev) { await next(ctx); return; }
        var queryToken = ctx.Request.Query["token"].ToString();
        if (queryToken.Length > 0)
        {
            if (!TokenMatches(queryToken)) { ctx.Response.StatusCode = 401; return; }
            var https = ctx.Request.IsHttps || string.Equals(ctx.Request.Headers["X-Forwarded-Proto"], "https", StringComparison.OrdinalIgnoreCase);
            ctx.Response.Cookies.Append(CookieName, Token, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = https,
                MaxAge = TimeSpan.FromDays(180),
                Path = "/",
            });
            var rest = string.Join('&', ctx.Request.Query.Where(q => q.Key != "token").Select(q => $"{q.Key}={Uri.EscapeDataString(q.Value.ToString())}"));
            ctx.Response.Redirect(ctx.Request.Path + (rest.Length > 0 ? "?" + rest : ""));
            return;
        }
        if (!TokenMatches(ctx.Request.Cookies[CookieName]))
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.ContentType = "text/plain";
            await ctx.Response.WriteAsync("Not signed in. Open Homebase from the tray icon on the family PC, or scan the 'Connect phone' code.");
            return;
        }
        await next(ctx);
    }

    private async Task GuardOrigin(HttpContext ctx, RequestDelegate next)
    {
        var needsOrigin = ctx.WebSockets.IsWebSocketRequest || !HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method);
        if (needsOrigin && !OriginAllowed(ctx)) { ctx.Response.StatusCode = 403; return; }
        await next(ctx);
    }

    private bool OriginAllowed(HttpContext ctx)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var o)) return false;
        if (_options.Dev && o.IsLoopback) return true;
        var originHost = o.IsDefaultPort ? o.Host : $"{o.Host}:{o.Port}";
        var hosts = new[] { ctx.Request.Host.Value, ctx.Request.Headers["X-Forwarded-Host"].ToString() };
        return hosts.Any(h => !string.IsNullOrEmpty(h) && string.Equals(h, originHost, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class ApiException(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }

    private static async Task MapErrors(HttpContext ctx, RequestDelegate next)
    {
        try
        {
            await next(ctx);
        }
        catch (Exception ex) when (!ctx.Response.HasStarted && ex is not OperationCanceledException)
        {
            ctx.Response.StatusCode = ex switch
            {
                ApiException a => a.Status,
                StoreException => 400,
                JsonException or BadHttpRequestException => 400,
                _ => 500,
            };
            await ctx.Response.WriteAsJsonAsync(new { error = ex.Message }, Json.Web);
        }
    }

    private static async Task<T> ReadJson<T>(HttpContext ctx)
    {
        if (!ctx.Request.HasJsonContentType()) throw new ApiException(415, "Expected application/json.");
        return await ctx.Request.ReadFromJsonAsync<T>(Json.Web) ?? throw new ApiException(400, "Empty body.");
    }

    private static IResult Ok(object value) => Results.Json(value, Json.Web);

    // ------------------------------------------------------------------ DTOs

    private object Occ(Occurrence o, Planner planner)
    {
        var e = o.Event;
        var travel = planner.TravelFor(o);
        return new
        {
            id = o.OccurrenceId,
            eventId = e.Id,
            title = e.Title,
            start = o.Start,
            end = o.End,
            allDay = e.AllDay,
            members = e.Members,
            placeId = e.PlaceId,
            address = e.Address,
            locationName = e.PlaceId is not null ? _store.GetPlace(e.PlaceId)?.Name : e.Address,
            kind = e.Kind,
            supervised = e.Supervised,
            kidsAlong = e.KidsAlong,
            important = e.Important,
            category = e.Category,
            notes = e.Notes,
            recurring = e.Recurrence is not null || e.ParentId is not null,
            transport = e.Transport,
            driverOut = e.DriverOut,
            driverBack = e.DriverBack,
            source = e.Source,
            leaveBy = travel is { TravelIn: > 0 } ? travel.BusyStart : (DateTime?)null,
            travelIn = travel?.TravelIn ?? 0,
            travelOut = travel?.TravelOut ?? 0,
            travelUnknown = travel?.TravelUnknown ?? false,
            holidayOff = planner.OffFor(o),
        };
    }

    private static (DateTime From, DateTime To) Range(string? from, string? to, int defaultDays = 28)
    {
        var f = DateTime.TryParse(from, out var ff) ? ff.Date : DateTime.Today;
        var t = DateTime.TryParse(to, out var tt) ? tt.Date : f.AddDays(defaultDays);
        if (t <= f) throw new ApiException(400, "'to' must be after 'from'.");
        if ((t - f).TotalDays > 400) throw new ApiException(400, "At most 400 days at a time.");
        return (f, t);
    }

    // ------------------------------------------------------------------ API

    private void MapApi(WebApplication app)
    {
        app.MapGet("/api/bootstrap", () => Ok(new
        {
            settings = _store.Settings,
            members = _store.Members,
            places = _store.Places,
            now = _store.Clock.Now,
            assistant = AssistantState(),
            pending = _proposals.List(ProposalStatus.Pending).Count,
            trustable = HouseholdSettings.TrustableActions,
            palette = DraftReader.Palette,
        }));

        app.MapGet("/api/agenda", (string? from, string? to) =>
        {
            var (f, t) = Range(from, to);
            var planner = Planner.For(_store, f, t);
            var occurrences = planner.Occurrences.Where(o => o.Start < t && o.End > f).Select(o => Occ(o, planner)).ToList();
            var ghosts = _proposals.Ghosts(f, t).Select(g => new { proposalId = g.ProposalId, change = g.Change, occurrence = Occ(g.Occurrence, planner) }).ToList();
            return Ok(new
            {
                from = f,
                to = t,
                occurrences,
                ghosts,
                problems = planner.Problems(),
                important = planner.ImportantDates(_store.Clock.Now),
                holidays = planner.Holidays.Where(h => h.End >= DateOnly.FromDateTime(f) && h.Start < DateOnly.FromDateTime(t)).ToList(),
            });
        });

        app.MapGet("/api/today", () =>
        {
            var now = _store.Clock.Now;
            var settings = _store.Settings;
            var planner = Planner.For(_store, now.Date, now.Date.AddDays(Math.Max(settings.ImportantLeadDays, 14)));
            var problemPlanner = Planner.For(_store, now, now.Date.AddDays(14));
            return Ok(new
            {
                now,
                today = planner.Occurrences.Where(o => o.Start < now.Date.AddDays(1) && o.End > now).Select(o => Occ(o, planner)).ToList(),
                important = planner.ImportantDates(now).Where(d => d.DaysAway <= settings.ImportantLeadDays).Take(8).ToList(),
                problems = problemPlanner.Problems().Where(p => !p.Resolved).Take(8).ToList(),
            });
        });

        // ---------- members & places
        app.MapGet("/api/members", () => Ok(_store.Members));
        app.MapPost("/api/members", async (HttpContext ctx, CancellationToken _) => Ok(_store.SaveMember(await ReadJson<Member>(ctx), Actor.User)));
        app.MapDelete("/api/members/{id}", (string id) => { _store.DeleteMember(id, Actor.User); return Results.NoContent(); });
        app.MapGet("/api/holidays", () => Ok(_store.Holidays));
        app.MapPost("/api/holidays", async (HttpContext ctx, CancellationToken _) => Ok(_store.SaveHoliday(await ReadJson<Holiday>(ctx), Actor.User)));
        app.MapDelete("/api/holidays/{id}", (string id) => { _store.DeleteHoliday(id, Actor.User); return Results.NoContent(); });
        app.MapGet("/api/places", () => Ok(_store.Places));
        app.MapPost("/api/places", async (HttpContext ctx, CancellationToken _) => Ok(_store.SavePlace(await ReadJson<Place>(ctx), Actor.User)));
        app.MapDelete("/api/places/{id}", (string id) => { _store.DeletePlace(id, Actor.User); return Results.NoContent(); });

        // ---------- events
        app.MapGet("/api/events/{id}", (string id) => Ok(_store.GetEvent(id) ?? throw new ApiException(404, "Unknown event.")));
        app.MapPost("/api/events", async (HttpContext ctx, CancellationToken _) => Ok(_store.CreateEvent(await ReadJson<CalendarEvent>(ctx), Actor.User)));
        app.MapPut("/api/occurrences/{id}", async (HttpContext ctx, string id, string? scope) =>
        {
            var body = await ReadJson<CalendarEvent>(ctx);
            var patch = JsonSerializer.SerializeToNode(body, Json.Web)!.AsObject();
            var (eventId, occStart) = Occurrence.ParseId(id);
            var current = _store.GetEvent(eventId) ?? throw new ApiException(404, "Unknown event.");
            scope ??= "occurrence";
            if (current.Recurrence is not null && occStart is not null && scope == "occurrence") patch.Remove("recurrence");
            return Ok(_store.UpdateEvent(id, scope, patch, Actor.User));
        });
        app.MapDelete("/api/occurrences/{id}", (string id, string? scope) => { _store.DeleteEvent(id, scope ?? "occurrence", Actor.User); return Results.NoContent(); });

        // ---------- care gaps
        app.MapPost("/api/accepted-problems", async (HttpContext ctx, CancellationToken _) => Ok(_store.AcceptProblem(await ReadJson<AcceptedProblem>(ctx), Actor.User)));
        app.MapDelete("/api/accepted-problems/{id}", (string id) => { _store.DeleteAcceptedProblem(id, Actor.User); return Results.NoContent(); });
        app.MapPost("/api/gaps", async (HttpContext ctx, CancellationToken _) => Ok(_store.AcceptGap(await ReadJson<AcceptedGap>(ctx), Actor.User)));
        app.MapDelete("/api/gaps/{id}", (string id) => { _store.DeleteGap(id, Actor.User); return Results.NoContent(); });

        app.MapPost("/api/free-time", async (HttpContext ctx, CancellationToken _) =>
        {
            var req = await ReadJson<FreeTimeRequest>(ctx);
            var members = req.Members is { Count: > 0 } ? req.Members : _store.Members.Where(m => m.Role != Role.Caregiver).Select(m => m.Id).ToList();
            TimeOnly? ws = TimeOnly.TryParse(req.WithinStart, out var a) ? a : null;
            TimeOnly? we = TimeOnly.TryParse(req.WithinEnd, out var b) ? b : null;
            var slots = Planner.For(_store, req.From, req.To).FreeTime(members, TimeSpan.FromMinutes(Math.Max(5, req.MinMinutes)), ws, we);
            return Ok(new { members, slots });
        });

        // ---------- proposals
        app.MapGet("/api/proposals", (string? status) => Ok(_proposals.List(status).OrderByDescending(p => p.CreatedAt).Take(200)));
        app.MapPost("/api/proposals/review", async (HttpContext ctx, CancellationToken _) =>
        {
            var req = await ReadJson<ReviewRequest>(ctx);
            var outcome = _proposals.Review(req.Accept ?? [], req.Reject ?? [], req.Edits);
            var notice = outcome.Accepted.Count + outcome.Rejected.Count + outcome.Failed.Count > 0 ? outcome.Notice() : null;
            if (notice is not null) _session.SendPrompt(notice);
            return Ok(new { accepted = outcome.Accepted.Count, rejected = outcome.Rejected.Count, failed = outcome.Failed.Select(f => new { f.Summary, f.Reason }), notice });
        });

        // ---------- change log
        app.MapGet("/api/changes", (int? limit) => Ok(_store.Changes(limit: Math.Clamp(limit ?? 100, 1, 1000))));
        app.MapPost("/api/changes/{seq:long}/undo", (long seq) => { _store.Undo(seq, Actor.User); return Results.NoContent(); });

        // ---------- settings & notes
        app.MapGet("/api/settings", () => Ok(_store.Settings));
        app.MapPut("/api/settings", async (HttpContext ctx, CancellationToken _) => Ok(_store.SaveSettings(await ReadJson<HouseholdSettings>(ctx), Actor.User)));
        app.MapGet("/api/time-zones", () => Ok(TimeZoneInfo.GetSystemTimeZones().Select(z => new { id = z.Id, name = z.DisplayName })));
        app.MapGet("/api/notes", () => Ok(new { text = _store.Notes }));
        app.MapPut("/api/notes", async (HttpContext ctx, CancellationToken _) =>
        {
            _store.SaveNotes((await ReadJson<NotesRequest>(ctx)).Text ?? "", Actor.User);
            return Results.NoContent();
        });

        // ---------- imports
        app.MapPost("/api/imports", async (HttpContext ctx, CancellationToken _) =>
        {
            if (!ctx.Request.HasFormContentType) throw new ApiException(415, "Expected a file upload.");
            var form = await ctx.Request.ReadFormAsync();
            var saved = new List<object>();
            var dir = Path.Combine(_store.DataDirectory, "imports");
            Directory.CreateDirectory(dir);
            foreach (var file in form.Files)
            {
                var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
                if (ext.Length == 0 && file.ContentType.StartsWith("image/")) ext = "." + file.ContentType[6..].Split(';')[0];
                if (!ImportExtensions.Contains(ext)) throw new ApiException(415, $"Can't import {ext} files.");
                var baseName = Regex.Replace(Path.GetFileNameWithoutExtension(file.FileName), @"[^A-Za-z0-9_\-]+", "-").Trim('-');
                if (baseName.Length is 0 or > 40) baseName = baseName.Length == 0 ? "import" : baseName[..40];
                var name = $"{_store.Clock.Now:yyyyMMdd-HHmmss}-{baseName}-{RandomNumberGenerator.GetHexString(4).ToLowerInvariant()}{ext}";
                await using (var fs = File.Create(Path.Combine(dir, name)))
                    await file.CopyToAsync(fs);
                saved.Add(new { name, path = $"imports/{name}", original = file.FileName, size = file.Length });
            }
            return Ok(saved);
        });
        app.MapGet("/api/imports/{name}", (HttpContext ctx, string name) =>
        {
            if (name.Contains('/') || name.Contains('\\') || name.Contains("..")) throw new ApiException(400, "Bad name.");
            var full = Path.Combine(_store.DataDirectory, "imports", name);
            if (!File.Exists(full)) throw new ApiException(404, "Not found.");
            var ext = Path.GetExtension(name).ToLowerInvariant();
            var type = ext switch { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", ".pdf" => "application/pdf", _ => "text/plain" };
            ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
            return Results.File(full, type);
        });

        // ---------- assistant
        app.MapGet("/api/assistant", () => Ok(AssistantState()));
        app.MapPost("/api/assistant/start", () => { _session.Start(); return Ok(AssistantState()); });
        app.MapPost("/api/assistant/restart", () => { _session.Restart(); return Ok(AssistantState()); });
        app.MapPost("/api/assistant/stop", () => { _session.Stop(); return Ok(AssistantState()); });
        app.MapPost("/api/assistant/prompt", async (HttpContext ctx, CancellationToken _) =>
        {
            var req = await ReadJson<PromptRequest>(ctx);
            var text = (req.Text ?? "").Trim();
            if (req.Attachments is { Count: > 0 })
            {
                foreach (var a in req.Attachments)
                    if (!Regex.IsMatch(a, @"^imports/[A-Za-z0-9_.\-]+$")) throw new ApiException(400, "Attachments must be uploaded imports.");
                var list = string.Join("\n", req.Attachments.Select(a => "- " + a));
                text = (text.Length > 0 ? text : "Import the events from these files.") + "\n\nAttached files (in the imports folder):\n" + list;
            }
            if (text.Length == 0) throw new ApiException(400, "Nothing to send.");
            if (!_session.IsActive) throw new ApiException(409, "The assistant isn't running. Start it first.");
            _session.SendPrompt(text);
            return Results.NoContent();
        });

        // The API-based assistant (testing): the browser talks to Claude and runs the calendar tools here.
        app.MapGet("/api/assistant/tools", () => Ok(_mcp.Tools.Select(t => new { name = t.Name, description = t.Description, input_schema = t.InputSchema })));
        app.MapPost("/api/assistant/tools/{name}", async (HttpContext ctx, string name, CancellationToken _) =>
        {
            if (!_mcp.Tools.Any(t => t.Name == name)) throw new ApiException(404, $"Unknown tool '{name}'.");
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            var args = string.IsNullOrWhiteSpace(body) ? new JsonObject() : JsonNode.Parse(body) as JsonObject ?? throw new ApiException(400, "Tool input must be a JSON object.");
            var (text, isError) = _mcp.Call(name, args);
            return Ok(new { text, isError });
        });

        app.MapGet("/api/pairing", () =>
        {
            var publicUrl = _store.Settings.PublicUrl?.TrimEnd('/');
            return Ok(new
            {
                local = LocalUrl,
                phone = string.IsNullOrWhiteSpace(publicUrl) ? null : $"{publicUrl}/?token={Token}",
                hint = $"Run 'tailscale serve --bg {_options.Port}' on this PC, then put its https://… address in Settings.",
            });
        });

        app.MapGet("/api/export.ics", () => Results.Text(IcsWriter.Write(_store), "text/calendar", Encoding.UTF8));

        app.MapGet("/api/stream", ServeEvents);
        app.Map("/ws/assistant", ServeTerminal);
    }

    private object AssistantState() => new { active = _session.IsActive, error = _session.LastError };

    // ------------------------------------------------------------------ SSE

    private async Task ServeEvents(HttpContext ctx)
    {
        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        var channel = _hub.Subscribe();
        try
        {
            await ctx.Response.WriteAsync(": connected\n\n", ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            while (!ctx.RequestAborted.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(25));
                string text;
                try
                {
                    var e = await channel.Reader.ReadAsync(heartbeat.Token);
                    text = $"event: {e.Type}\ndata: {e.Data.ToJsonString()}\n\n";
                }
                catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
                {
                    text = ": ping\n\n";
                }
                await ctx.Response.WriteAsync(text, ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException or IOException) { }
        finally
        {
            _hub.Unsubscribe(channel);
        }
    }

    // ------------------------------------------------------------------ terminal

    private async Task ServeTerminal(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        using var sub = _session.Subscribe();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);

        var sender = Task.Run(async () =>
        {
            if (sub.Replay.Length > 0) await ws.SendAsync(sub.Replay.AsMemory(), WebSocketMessageType.Binary, true, cts.Token);
            await foreach (var chunk in sub.Output.ReadAllAsync(cts.Token))
                await ws.SendAsync(chunk.AsMemory(), WebSocketMessageType.Binary, true, cts.Token);
        });

        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer.AsMemory(), cts.Token);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                if (message.Length > 1024 * 1024) break;
                var msg = JsonSerializer.Deserialize<InboundMessage>(message.GetBuffer().AsSpan(0, (int)message.Length), Json.Web);
                message.SetLength(0);
                switch (msg?.Type)
                {
                    case "input" when msg.Text is not null:
                        _session.WriteInput(msg.Text);
                        break;
                    case "resize" when msg.Cols is > 0 and < 1000 && msg.Rows is > 0 and < 1000:
                        _session.Resize((short)msg.Cols, (short)msg.Rows);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or JsonException) { }
        finally
        {
            cts.Cancel();
            try { await sender; } catch { }
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); } catch { }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _hub.CloseAll();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await _app.StopAsync(timeout.Token); } catch { }
        await _app.DisposeAsync();
    }
}
