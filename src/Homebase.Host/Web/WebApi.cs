using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Homebase.Core;
using Homebase.Host.Assistant;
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
/// turns and a realtime stream of changes. Binds to loopback only; other devices reach
/// it through <c>tailscale serve</c>. People sign in with Google or Apple (or the dev sign-in); every API call
/// carries a 15-minute access token, and state-changing requests must come from this origin.
/// </summary>
public sealed partial class WebApi
{
    private static readonly string[] ImportExtensions = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".heic", ".pdf", ".ics", ".txt", ".csv", ".eml"];

    private readonly AppOptions _options;
    private readonly IHttpContextAccessor _http;
    private readonly LocalRealtimeHub _hub;

    // The current request's household (CalendarContext is scoped); opened on first use.
    private CalendarContext Calendar => _http.HttpContext!.RequestServices.GetRequiredService<CalendarContext>();
    private CalendarStore _store => Calendar.Store;
    private ProposalService _proposals => Calendar.Proposals;
    private ToolRunner _tools => Calendar.Runner;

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
    }

    /// <summary>Adds the middleware and endpoints to an app built by <see cref="HomebaseServices.AddHomebaseServices"/>.</summary>
    public void Configure(WebApplication app)
    {
        var webRoot = app.Environment.WebRootPath;
        // In the cloud, only requests that came through CloudFront (see Cloud/CloudSettings.cs).
        if (app.Services.GetService<Cloud.CloudSettings>() is { } cloud) app.Use(cloud.ThroughCloudFrontOnly);
        app.Use(SecurityHeaders);
        // Outermost after the headers, so a failure anywhere below (the membership check included) gets the same answer.
        app.Use(MapErrors);
        // Who's asking: the access token (JwtBearer; the realtime stream passes it in its URL), then the membership.
        app.UseAuthentication();
        app.UseMiddleware<CurrentUserMiddleware>();
        app.Use(GuardOrigin);
        app.UseRateLimiter();
        app.UseDefaultFiles();
        app.UseStaticFiles();
        MapApi(app.MapGroup("").AddEndpointFilter<CommitFilter>());
        // The local stand-in for AppSync Events; in the cloud browsers subscribe to AppSync directly.
        if (!_options.Cloud) app.MapGet("/api/realtime", ServeRealtime);
        Auth.AuthEndpoints.Map(app);
        Notifications.PushEndpoints.Map(app);
        Homebase.Host.Calendar.CalendarFeed.Map(app);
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
        // No inline styles: the build puts every stylesheet in a file, and React's style props are set through the DOM,
        // which this doesn't restrict.
        headers.ContentSecurityPolicy =
            $"default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; font-src 'self' data:; connect-src {connect}; " +
            "manifest-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'; object-src 'none'";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        // On https (tailscale serve), browsers then refuse plain http to this name for a year. Not for subdomains.
        if (Auth.RefreshTokens.IsHttps(ctx)) headers.StrictTransportSecurity = "max-age=31536000";
        return next(ctx);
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
            // Those messages are written for the person; anything else is a fault whose details stay in the server's
            // log (found by the trace ID the answer carries).
            if (ctx.Response.StatusCode < 500)
            {
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message }, Json.Web);
                return;
            }
            ctx.RequestServices.GetRequiredService<ILogger<WebApi>>().LogError(ex, "Request failed: {Method} {Path} TraceId={TraceId}",
                ctx.Request.Method, ctx.Request.Path.Value, ctx.TraceIdentifier);
            await ctx.Response.WriteAsJsonAsync(new { error = "Something went wrong on the server. Try again.", traceId = ctx.TraceIdentifier }, Json.Web);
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
            followUp = e.FollowUp,
            remindMinutes = e.RemindMinutes,
            checklist = o.Checklist().Select(c => new { id = c.Item.Id, text = c.Item.Text, leg = c.Item.Leg, done = c.Done }).ToList(),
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
            offPartDay = planner.OffIsPartDay(o),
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
            // The body as sent, not re-serialized: Json.Web leaves out nulls, and a null here clears the field
            // (notes, a driver, "Mark answered" on a follow-up). Deserializing it first checks its shape.
            var patch = await ReadJson<JsonObject>(ctx);
            _ = patch.Deserialize<CalendarEvent>(Json.Web) ?? throw new ApiException(400, "Empty body.");
            var (eventId, occStart) = Occurrence.ParseId(id);
            var current = _store.GetEvent(eventId) ?? throw new ApiException(404, "Unknown event.");
            scope ??= "occurrence";
            if (current.Recurrence is not null && occStart is not null && scope == "occurrence") patch.Remove("recurrence");
            return Ok(_store.UpdateEvent(id, scope, patch, Actor.User));
        });
        // Ticking a checklist item for this occurrence only (body { done }).
        app.MapPost("/api/occurrences/{id}/checklist/{itemId}", async (HttpContext ctx, string id, string itemId) =>
        {
            var body = await ReadJson<JsonObject>(ctx);
            var done = body["done"] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : throw new ApiException(400, "done must be true or false.");
            _store.TickChecklist(id, itemId, done, Actor.User);
            return Results.NoContent();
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
            Planner.CheckFreeTimeRange(req.From, req.To);
            var members = req.Members is { Count: > 0 } ? req.Members : _store.Members.Where(m => m.Role is Role.Adult or Role.Child).Select(m => m.Id).ToList();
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

        // Auto mode: undo an applied proposal from its card. The notice is passed on to the chat, like a review result.
        app.MapPost("/api/proposals/{id}/revert", (string id) =>
        {
            var p = _proposals.Revert(id, Actor.User);
            return Ok(new { proposal = p, notice = $"[Homebase] The user reverted '{p.Summary}': it's undone and the calendar is back as it was." });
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
        // A short-lived signed link to the file, for an <img> or a new tab (neither can send the access token).
        app.MapGet("/api/imports/{id:long}", async (HttpContext ctx, long id, CancellationToken ct) =>
            await ctx.RequestServices.GetRequiredService<ImportService>().DownloadUrlAsync(id, ct) is { } url
                ? Ok(new { url })
                : Results.Json(new { error = "The source file is no longer kept." }, Json.Web, statusCode: StatusCodes.Status410Gone));


        // ---------- assistant
        // The assistant runs on the server: a message is queued as a turn and its reply streams on the user's
        // own realtime channel (/users/{id}/turns). The browser never sees the Claude key.
        app.MapPost("/api/assistant/turns", async (HttpContext ctx, AssistantService assistant, CancellationToken ct) =>
            await assistant.StartAsync(await ReadJson<TurnRequest>(ctx), ct) is { } started ? Ok(started) : Results.NoContent());
        app.MapPost("/api/assistant/turns/{id:long}/cancel", async (long id, AssistantService assistant, CancellationToken ct) =>
        {
            await assistant.CancelAsync(id, ct);
            return Results.NoContent();
        });
        app.MapGet("/api/assistant/conversations/current", async (AssistantService assistant, CancellationToken ct) => Ok(await assistant.CurrentAsync(ct)));
        app.MapPost("/api/assistant/conversations/current/end", async (AssistantService assistant, CancellationToken ct) =>
        {
            await assistant.EndAsync(ct);
            return Results.NoContent();
        });
        app.MapPost("/api/assistant/conversations/current/continue", async (HttpContext ctx, AssistantService assistant, CancellationToken ct) =>
        {
            var request = ctx.Request.ContentLength is > 0 ? await ReadJson<ContinueRequest>(ctx) : new ContinueRequest();
            await assistant.ContinueAsync(request.Discard, ct);
            return Results.NoContent();
        });
        app.MapPost("/api/assistant/conversations/new", async (AssistantService assistant, CancellationToken ct) =>
        {
            await assistant.NewChatAsync(ct);
            return Results.NoContent();
        });

        app.MapGet("/api/export.ics", () => Results.Text(IcsWriter.Write(_store), "text/calendar", Encoding.UTF8));
    }

    // ------------------------------------------------------------------ realtime (the local stand-in for AppSync Events)

    /// <summary>Same rules as the cloud's realtime authorizer: a user may only subscribe to their own household's
    /// channel and their own assistant-turn channel.</summary>
    internal static bool MaySubscribe(ICurrentUserService user, string channel) =>
        (user.HouseholdId is { } h && channel == RealtimeChangeNotifier.HouseholdChannel(h))
        || (user.UserId is { } u && channel == $"/users/{u}/turns");

    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(25);

    /// <summary>
    /// A stream lasts only as long as the token that opened it: when the token runs out it sends <c>reauth</c> and
    /// ends, and the page reconnects with a fresh one. On every heartbeat it also checks the membership, so someone
    /// removed from the household (or who left it, or was disabled) stops hearing it within one heartbeat.
    /// </summary>
    private async Task ServeRealtime(HttpContext ctx)
    {
        var name = ctx.Request.Query["channel"].ToString();
        var user = ctx.RequestServices.GetRequiredService<ICurrentUserService>();
        if (!MaySubscribe(user, name)) { ctx.Response.StatusCode = 403; return; }
        var accounts = ctx.RequestServices.GetRequiredService<Auth.Accounts>();
        var expires = long.TryParse(user.Principal?.FindFirst("exp")?.Value, out var exp)
            ? DateTimeOffset.FromUnixTimeSeconds(exp)
            : DateTimeOffset.UtcNow.AddMinutes(15);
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
                var left = expires - DateTimeOffset.UtcNow;
                if (left <= TimeSpan.Zero)
                {
                    await ctx.Response.WriteAsync("event: reauth\ndata: {}\n\n", ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                    return;
                }
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                heartbeat.CancelAfter(left < Heartbeat ? left : Heartbeat);
                string text;
                try
                {
                    var e = await channel.Reader.ReadAsync(heartbeat.Token);
                    text = $"event: {e.Type}\ndata: {e.Data.ToJsonString()}\n\n";
                }
                catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
                {
                    if (await accounts.MembershipAsync(user.UserId!.Value, user.HouseholdId!.Value, ctx.RequestAborted) is not { Active: true }) return;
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
