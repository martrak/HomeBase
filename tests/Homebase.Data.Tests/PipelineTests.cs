using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Homebase.Data.Entities;
using Homebase.Host;
using Homebase.Host.Auth;
using Homebase.Host.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using static Homebase.Data.Tests.PostgresFixture;

namespace Homebase.Data.Tests;

/// <summary>
/// The real middleware and endpoints, in memory (TestServer), on the test database: who gets in, with what. No
/// background services run here, so the assistant tests keep the turn queue to themselves.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class PipelineTests : IAsyncLifetime
{
    private const string Origin = "http://localhost";
    private readonly PostgresFixture _pg;
    private WebApplication? _app;
    private HttpClient _http = null!;

    public PipelineTests(PostgresFixture pg) => _pg = pg;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Configuration["ConnectionStrings:Homebase"] = _pg.Services.GetRequiredService<IConfiguration>().GetConnectionString("Homebase");
        builder.Services.AddHomebaseServices(builder.Configuration, builder.Logging, webHost: null,
            new AppOptions { DataDirectory = _pg.DataDir, Port = 0 }, HostMode.Local);
        builder.Services.RemoveAll<IHostedService>();
        _app = builder.Build();
        _app.Services.GetRequiredService<WebApi>().Configure(_app);
        await _app.StartAsync();
        _http = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }

    private async Task<SignedIn> NewUserAsync(string? invite = null)
    {
        await using var scope = _pg.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<Accounts>().SignInAsync(
            new ExternalIdentity("google", Guid.NewGuid().ToString("N"), $"{Guid.NewGuid():N}@example.com", true, "Pat"), invite, "America/New_York", default);
    }

    private string TokenFor(SignedIn s) => _app!.Services.GetRequiredService<AccessTokens>().Create(s.UserId, s.HouseholdId, s.Role).Token;

    private HttpRequestMessage Get(string url, string? token = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    [Fact]
    public async Task Nothing_is_served_without_a_valid_token()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Get("/api/bootstrap"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Get("/api/members", "not-a-jwt"))).StatusCode);
        var wrongKey = new AccessTokens(new AuthOptions { PublicBaseUrl = "x", JwtKey = new byte[48] }, TimeProvider.System).Create(1, 1, HouseholdRole.Owner).Token;
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Get("/api/members", wrongKey))).StatusCode);
        // Public: sign-in configuration.
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/api/auth/config")).StatusCode);
    }

    [Fact]
    public async Task A_token_reads_its_own_household_and_follows_only_its_own_channels()
    {
        var me = await NewUserAsync();
        var other = await NewUserAsync();
        var token = TokenFor(me);

        var boot = await (await _http.SendAsync(Get("/api/bootstrap", token))).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(me.HouseholdId, boot!["householdId"]!.GetValue<long>());
        Assert.Equal("America/New_York", boot["settings"]!["timeZone"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Get($"/api/realtime?channel=%2Fhouseholds%2F{other.HouseholdId}&access_token={token}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Get($"/api/realtime?channel=%2Fusers%2F{other.UserId}%2Fturns&access_token={token}"))).StatusCode);
    }

    [Fact]
    public async Task Writes_need_this_origin()
    {
        var token = TokenFor(await NewUserAsync());
        var post = new HttpRequestMessage(HttpMethod.Put, "/api/notes") { Content = JsonContent.Create(new { text = "x" }) };
        post.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(post)).StatusCode);
    }

    [Fact]
    public async Task A_viewer_reads_the_household_but_cannot_change_it()
    {
        var owner = await NewUserAsync();
        string code;
        await using (var scope = _pg.As(owner.UserId, owner.HouseholdId))
            code = (await scope.ServiceProvider.GetRequiredService<Accounts>().CreateInviteAsync(owner.HouseholdId, owner.Role, default, HouseholdRole.Viewer)).Token;
        var viewer = await NewUserAsync(code);
        Assert.Equal(HouseholdRole.Viewer, viewer.Role);
        var token = TokenFor(viewer);

        var boot = await (await _http.SendAsync(Get("/api/bootstrap", token))).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(owner.HouseholdId, boot!["householdId"]!.GetValue<long>());
        var households = await (await _http.SendAsync(Get("/api/account/households", token))).Content.ReadFromJsonAsync<JsonArray>();
        Assert.Equal("viewer", households!.Single()!["role"]!.GetValue<string>());

        foreach (var (method, url) in new[] { (HttpMethod.Put, "/api/notes"), (HttpMethod.Post, "/api/assistant/turns"), (HttpMethod.Post, "/api/household/invites") })
        {
            var write = new HttpRequestMessage(method, url) { Content = JsonContent.Create(new { text = "x" }) };
            write.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            write.Headers.Add("Origin", Origin);
            Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(write)).StatusCode);
        }
    }

    [Fact]
    public async Task Refresh_swaps_the_cookie_once_and_a_replayed_cookie_is_refused()
    {
        var me = await NewUserAsync();
        string raw;
        await using (var scope = _pg.Services.CreateAsyncScope())
            raw = await scope.ServiceProvider.GetRequiredService<RefreshTokens>().IssueAsync(me.UserId, "test", default);

        async Task<HttpResponseMessage> RefreshAsync(string cookie)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
            req.Headers.Add("Origin", Origin);
            req.Headers.Add("Cookie", $"{RefreshTokens.CookieName}={cookie}");
            return await _http.SendAsync(req);
        }

        var ok = await RefreshAsync(raw);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var body = await ok.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(me.HouseholdId, body!["householdId"]!.GetValue<long>());
        Assert.Contains(ok.Headers.GetValues("Set-Cookie"), c => c.StartsWith($"{RefreshTokens.CookieName}=") && c.Contains("httponly") && c.Contains("path=/api/auth"));
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Get("/api/bootstrap", body["accessToken"]!.GetValue<string>()))).StatusCode);
        // The devices list knows which session is this one, from the access token.
        var devices = await (await _http.SendAsync(Get("/api/account/sessions", body["accessToken"]!.GetValue<string>()))).Content.ReadFromJsonAsync<JsonArray>();
        Assert.True(devices!.Single()!["current"]!.GetValue<bool>());

        // The same cookie again at once is another tab racing this one: no token, and nothing signed out.
        var raced = await RefreshAsync(raw);
        Assert.Equal(HttpStatusCode.Conflict, raced.StatusCode);
        Assert.False(raced.Headers.Contains("Set-Cookie"));
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Get("/api/bootstrap", body["accessToken"]!.GetValue<string>()))).StatusCode);
        // A cookie that was never issued is refused.
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync("not-a-token")).StatusCode);
    }

    [Fact]
    public async Task Pages_get_HSTS_on_https_and_no_inline_styles()
    {
        var plain = await _http.GetAsync("/api/auth/config");
        Assert.False(plain.Headers.Contains("Strict-Transport-Security"));
        var csp = plain.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("style-src 'self';", csp);
        Assert.DoesNotContain("unsafe-inline", csp);

        var req = Get("/api/auth/config");
        req.Headers.Add("X-Forwarded-Proto", "https");
        Assert.Equal("max-age=31536000", (await _http.SendAsync(req)).Headers.GetValues("Strict-Transport-Security").Single());
    }

    [Fact]
    public async Task Sign_in_endpoints_are_rate_limited_per_device()
    {
        var limit = _app!.Services.GetRequiredService<AuthOptions>().PublicRequestsPerMinute;
        HttpRequestMessage From(string device)
        {
            var req = Get("/api/invites/ZZZZZ-ZZZZZ");
            req.Headers.Add("X-Forwarded-For", $"203.0.113.9, {device}");
            return req;
        }
        for (var i = 0; i < limit; i++) Assert.Equal(HttpStatusCode.Gone, (await _http.SendAsync(From("100.64.0.1"))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _http.SendAsync(From("100.64.0.1"))).StatusCode);
        // Another device (the last address the proxy added) has its own allowance.
        Assert.Equal(HttpStatusCode.Gone, (await _http.SendAsync(From("100.64.0.2"))).StatusCode);
    }

    [Fact]
    public async Task Saving_an_event_with_a_field_emptied_clears_it()
    {
        var token = TokenFor(await NewUserAsync());
        async Task<JsonObject> SendAsync(HttpMethod method, string url, object body)
        {
            var req = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Add("Origin", Origin);
            var res = await _http.SendAsync(req);
            Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
            return (await res.Content.ReadFromJsonAsync<JsonObject>())!;
        }
        var mia = (await SendAsync(HttpMethod.Post, "/api/members", new { name = "Mia", role = "child" }))["id"]!.GetValue<string>();
        var created = await SendAsync(HttpMethod.Post, "/api/events", new
        {
            title = "Party", members = new[] { mia }, start = "2026-12-05T14:00:00", end = "2026-12-05T16:00:00",
            notes = "Bring a gift", followUp = "What time does it end?", travelIn = 15,
        });
        var id = created["id"]!.GetValue<string>();

        // What the event sheet sends after "Mark answered" and emptying the notes and travel: nulls.
        await SendAsync(HttpMethod.Put, $"/api/occurrences/{id}", new
        {
            title = "Party", members = new[] { mia }, start = "2026-12-05T14:00:00", end = "2026-12-05T16:00:00",
            notes = (string?)null, followUp = (string?)null, travelIn = (int?)null,
        });
        var saved = await (await _http.SendAsync(Get($"/api/events/{id}", token))).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("Party", saved!["title"]!.GetValue<string>());
        Assert.Null(saved["followUp"]);
        Assert.Null(saved["notes"]);
        Assert.Null(saved["travelIn"]);
    }

    [Fact]
    public async Task Free_time_searches_at_most_a_year_and_the_old_file_route_is_gone()
    {
        var token = TokenFor(await NewUserAsync());
        async Task<HttpStatusCode> FreeTimeAsync(DateTime from, DateTime to)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/free-time") { Content = JsonContent.Create(new { from, to }) };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Add("Origin", Origin);
            return (await _http.SendAsync(req)).StatusCode;
        }
        var start = new DateTime(2026, 1, 1);
        Assert.Equal(HttpStatusCode.OK, await FreeTimeAsync(start, start.AddDays(366)));
        Assert.Equal(HttpStatusCode.BadRequest, await FreeTimeAsync(start, start.AddDays(367)));
        Assert.Equal(HttpStatusCode.BadRequest, await FreeTimeAsync(new DateTime(1, 1, 1), new DateTime(9999, 1, 1)));
        Assert.Equal(HttpStatusCode.BadRequest, await FreeTimeAsync(start, start));

        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Get("/api/imports/letter.txt", token))).StatusCode);
    }

    [Fact]
    public async Task The_owner_removes_someone_and_their_token_stops_working()
    {
        var owner = await NewUserAsync();
        string invite;
        await using (var scope = _pg.As(owner.UserId, owner.HouseholdId))
            invite = (await scope.ServiceProvider.GetRequiredService<Accounts>().CreateInviteAsync(owner.HouseholdId, owner.Role, default)).Token;
        var adult = await NewUserAsync(invite);
        HttpRequestMessage Send(HttpMethod method, string url, SignedIn who, object? body = null)
        {
            var req = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TokenFor(who));
            req.Headers.Add("Origin", Origin);
            return req;
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Send(HttpMethod.Delete, $"/api/household/people/{owner.UserId}", adult))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(Send(HttpMethod.Put, $"/api/household/people/{adult.UserId}/role", owner, new { role = "viewer" }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Send(HttpMethod.Put, "/api/notes", adult, new { text = "x" }))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(Send(HttpMethod.Delete, $"/api/household/people/{adult.UserId}", owner))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Get("/api/members", TokenFor(adult)))).StatusCode);
    }

    [Fact]
    public async Task Dev_sign_in_is_refused_unless_the_request_is_from_this_PC()
    {
        // TestServer requests have no remote address, like anything not from loopback.
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/dev");
        req.Headers.Add("Origin", Origin);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task A_token_stops_working_once_its_membership_is_removed()
    {
        var owner = await NewUserAsync();
        string invite;
        await using (var scope = _pg.As(owner.UserId, owner.HouseholdId))
            invite = (await scope.ServiceProvider.GetRequiredService<Accounts>().CreateInviteAsync(owner.HouseholdId, owner.Role, default)).Token;
        var adult = await NewUserAsync(invite);
        var token = TokenFor(adult);
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Get("/api/members", token))).StatusCode);

        await using (var scope = _pg.Services.CreateAsyncScope())
            await Db(scope).HouseholdMemberships.Where(m => m.UserId == adult.UserId).ExecuteDeleteAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Get("/api/members", token))).StatusCode);
    }
}
