using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Homebase.Core;
using Homebase.Data;
using Homebase.Data.Shared;
using Homebase.Host.Calendar;
using Homebase.Host.Files;
using Homebase.Host.Identity;
using Homebase.Host.Realtime;
using Microsoft.AspNetCore.Http.Features;

namespace Homebase.Host.Web;

/// <summary>
/// The web API (CodeShift pattern): the React frontend, a JSON API over the store, the assistant's
/// calendar tools and an SSE stream of changes. Binds to loopback only; other devices reach
/// it through <c>tailscale serve</c>. Access needs a long-lived token, exchanged once (<c>/?token=…</c>)
/// for an HttpOnly cookie; state-changing requests must come from this origin. (The token goes with sign-in, M5.)
/// </summary>
public sealed partial class WebApi
{
    private const string CookieName = "homebase_auth";
    private static readonly string[] ImportExtensions = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".heic", ".pdf", ".ics", ".txt", ".csv", ".eml"];

    private readonly AppOptions _options;
    private readonly IHttpContextAccessor _http;
    private readonly LocalRealtimeHub _hub;

    // The current request's household (CalendarContext is scoped); opened on first use.
    private CalendarContext Calendar => _http.HttpContext!.RequestServices.GetRequiredService<CalendarContext>();
    private CalendarStore _store => Calendar.Store;
    private ProposalService _proposals => Calendar.Proposals;
    private ToolRunner _tools => Calendar.Runner;

    public string Token { get; }
    public string LocalUrl => $"http://127.0.0.1:{_options.Port}/?token={Token}";

    private sealed record ReviewRequest(List<string>? Accept, List<string>? Reject, Dictionary<string, CalendarEvent>? Edits);
    private sealed record NotesRequest(string? Text);
    private sealed record UploadRequest(string? Name, long Size);
    private sealed record FreeTimeRequest(List<string>? Members, DateTime From, DateTime To, int MinMinutes = 30, string? WithinStart = null, string? WithinEnd = null);

    public WebApi(AppOptions options, IHttpContextAccessor http, LocalRealtimeHub hub)
    {
        _options = options;
        _http = http;
        _hub = hub;
        Directory.CreateDirectory(options.DataDirectory);
        Token = LoadOrCreateToken(options.DataDirectory);
    }

    /// <summary>Adds the middleware and endpoints to an app built by <see cref="HomebaseServices.AddHomebaseServices"/>.</summary>
    public void Configure(WebApplication app)
    {
        var webRoot = app.Environment.WebRootPath;
        app.Use(SecurityHeaders);
        app.Use(Authenticate);
        app.UseMiddleware<CurrentUserMiddleware>();
        app.Use(GuardOrigin);
        app.Use(MapErrors);
        app.UseDefaultFiles();
        app.UseStaticFiles();
        MapApi(app.MapGroup("").AddEndpointFilter<CommitFilter>());
        app.MapGet("/api/realtime", ServeRealtime);
        if (app.Services.GetRequiredService<IFileStore>() is LocalFileStore files)
        {
            app.MapPut(LocalFileStore.RoutePrefix + "{**key}", (HttpContext ctx, string key) => files.HandlePutAsync(ctx, key));
            app.MapGet(LocalFileStore.RoutePrefix + "{**key}", (HttpContext ctx, string key) => files.HandleGet(ctx, key));
        }
        app.MapFallback(async ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api")) { ctx.Response.StatusCode = 404; return; }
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

    public static string FindWebRoot()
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
        // Signed file URLs carry their own authority, like presigned S3 URLs.
        if (ctx.Request.Path.StartsWithSegments("/api/local/files")) { await next(ctx); return; }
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
        var needsOrigin = !HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method);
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
                ImportRefusedException r => r.Status,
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
            busy = e.Busy,
            busyEffective = !e.AllDay || planner.CountsAsBusy(o),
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

    private void MapApi(RouteGroupBuilder app)
    {
        app.MapGet("/api/bootstrap", async (HttpContext ctx) =>
        {
            var user = ctx.RequestServices.GetRequiredService<ICurrentUserService>();
            var householdId = user.HouseholdId ?? throw new ApiException(401, "No household.");
            // Read the version before the documents, so a write landing in between is caught by the next sync.
            var sync = await HouseholdSync.SinceAsync(ctx.RequestServices.GetRequiredService<HomebaseDbContext>(), householdId, long.MaxValue, ctx.RequestAborted);
            return Ok(new
            {
                householdId,
                userId = user.UserId,
                version = sync.Version,
                settings = _store.Settings,
                members = _store.Members,
                places = _store.Places,
                now = _store.Clock.Now,
                pending = _proposals.List(ProposalStatus.Pending).Count,
                trustable = HouseholdSettings.TrustableActions,
                palette = DraftReader.Palette,
            });
        });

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
            return Ok(new { accepted = outcome.Accepted.Count, rejected = outcome.Rejected.Count, failed = outcome.Failed.Select(f => new { f.Summary, f.Reason }), notice });
        });

        // ---------- change log
        app.MapGet("/api/changes", (int? limit) => Ok(_store.Changes(limit: Math.Clamp(limit ?? 100, 1, 1000))));

        // ---------- sync: what changed since the version a device last saw (the polling fallback, and catch-up after reconnecting)
        app.MapGet("/api/sync", async (HttpContext ctx, long? since) =>
        {
            var householdId = ctx.RequestServices.GetRequiredService<ICurrentUserService>().HouseholdId ?? throw new ApiException(401, "No household.");
            var r = await HouseholdSync.SinceAsync(ctx.RequestServices.GetRequiredService<HomebaseDbContext>(), householdId, since ?? 0, ctx.RequestAborted);
            return Ok(new { version = r.Version, entities = r.Entities, all = r.All });
        });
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
        // Attachments: ask for an upload URL, PUT the file there (straight to the file store), then complete.
        app.MapPost("/api/imports/upload-url", async (HttpContext ctx, CancellationToken ct) =>
        {
            var req = await ReadJson<UploadRequest>(ctx);
            var householdId = ctx.RequestServices.GetRequiredService<ICurrentUserService>().HouseholdId ?? throw new ApiException(401, "No household.");
            var started = await ctx.RequestServices.GetRequiredService<ImportService>().StartAsync(householdId, req.Name ?? "", req.Size, ct);
            return Ok(new { importId = started.ImportId, url = started.Upload.Url, method = started.Upload.Method, headers = started.Upload.Headers });
        });
        app.MapPost("/api/imports/{id:long}/complete", async (HttpContext ctx, long id, CancellationToken ct) =>
            Ok(await ctx.RequestServices.GetRequiredService<ImportService>().CompleteAsync(id, ct)));
        app.MapGet("/api/imports/{id:long}/info", async (HttpContext ctx, long id, CancellationToken ct) =>
            Ok(await ctx.RequestServices.GetRequiredService<ImportService>().GetAsync(id, ct) ?? throw new ApiException(404, "Unknown attachment.")));
        app.MapGet("/api/imports/{id:long}", async (HttpContext ctx, long id, CancellationToken ct) =>
            await ctx.RequestServices.GetRequiredService<ImportService>().DownloadUrlAsync(id, ct) is { } url
                ? Results.Redirect(url)
                : Results.Json(new { error = "The source file is no longer kept." }, Json.Web, statusCode: StatusCodes.Status410Gone));

        // Files attached before the move to the cloud design, copied in by --import-sqlite (source_ref "imports/<name>").
        app.MapGet("/api/imports/{name}", (HttpContext ctx, string name) =>
        {
            if (name.Contains('/') || name.Contains('\\') || name.Contains("..")) throw new ApiException(400, "Bad name.");
            var full = Path.Combine(_options.DataDirectory, "imports", name);
            if (!File.Exists(full)) throw new ApiException(404, "Not found.");
            var ext = Path.GetExtension(name).ToLowerInvariant();
            var type = ext switch { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", ".pdf" => "application/pdf", _ => "text/plain" };
            ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
            return Results.File(full, type);
        });

        // ---------- assistant
        // The assistant: the browser talks to Claude and runs the calendar tools here.
        app.MapGet("/api/assistant/tools", () => Ok(_tools.Tools.Select(t => new { name = t.Name, description = t.Description, input_schema = t.InputSchema })));
        app.MapPost("/api/assistant/tools/{name}", async (HttpContext ctx, string name, CancellationToken _) =>
        {
            if (!_tools.Has(name)) throw new ApiException(404, $"Unknown tool '{name}'.");
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            var args = string.IsNullOrWhiteSpace(body) ? new JsonObject() : JsonNode.Parse(body) as JsonObject ?? throw new ApiException(400, "Tool input must be a JSON object.");
            // Display tools (show_date, set_filter, highlight) go back to the caller only, never to other open calendars.
            JsonObject? ui = null;
            void Capture(string type, JsonObject payload) => ui = new JsonObject { ["type"] = type, ["payload"] = payload };
            Calendar.Tools.UiCommand += Capture;
            try
            {
                var (text, isError) = _tools.Call(name, args);
                return Ok(new { text, isError, ui });
            }
            finally
            {
                Calendar.Tools.UiCommand -= Capture;
            }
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
    }

    // ------------------------------------------------------------------ realtime (the local stand-in for AppSync Events)

    /// <summary>Same rules as the cloud's realtime authorizer: a user may only subscribe to their own household's
    /// channel and their own assistant-turn channel.</summary>
    private static bool MaySubscribe(ICurrentUserService user, string channel) =>
        (user.HouseholdId is { } h && channel == RealtimeChangeNotifier.HouseholdChannel(h))
        || (user.UserId is { } u && channel == $"/users/{u}/turns");

    private async Task ServeRealtime(HttpContext ctx)
    {
        var name = ctx.Request.Query["channel"].ToString();
        if (!MaySubscribe(ctx.RequestServices.GetRequiredService<ICurrentUserService>(), name)) { ctx.Response.StatusCode = 403; return; }
        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        var channel = _hub.Subscribe(name);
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
            _hub.Unsubscribe(name, channel);
        }
    }
}
