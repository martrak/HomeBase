using Homebase.Core;
using Homebase.Data.Entities;
using Homebase.Host.Files;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Homebase.Data.Tests.PostgresFixture;

namespace Homebase.Data.Tests;

[Collection(PostgresCollection.Name)]
public sealed class ImportTests(PostgresFixture pg)
{
    private LocalFileStore Files => pg.Services.GetRequiredService<LocalFileStore>();

    private static ImportService Imports(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<ImportService>();

    /// <summary>Sends a PUT to a signed upload URL, as the browser would.</summary>
    private async Task<int> PutAsync(UploadTarget target, byte[] body, string? contentType = null, string? tamper = null)
    {
        var uri = new Uri("http://local" + (tamper ?? target.Url));
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "PUT";
        ctx.Request.Path = uri.AbsolutePath;
        ctx.Request.QueryString = new QueryString(uri.Query);
        ctx.Request.ContentType = contentType ?? target.Headers["Content-Type"];
        ctx.Request.Body = new MemoryStream(body);
        ctx.RequestServices = pg.Services;
        var key = uri.AbsolutePath[LocalFileStore.RoutePrefix.Length..];
        var result = await Files.HandlePutAsync(ctx, key);
        await result.ExecuteAsync(ctx);
        return ctx.Response.StatusCode;
    }

    private async Task<(long ImportId, ImportService.Info Info)> UploadAsync(long user, long household, string name, byte[] body)
    {
        await using var scope = pg.As(user, household);
        var started = await Imports(scope).StartAsync(household, name, body.Length, default);
        Assert.Equal(200, await PutAsync(started.Upload, body));
        return (started.ImportId, await Imports(scope).CompleteAsync(started.ImportId, default));
    }

    [Fact]
    public async Task A_file_goes_up_through_a_signed_url_and_completes()
    {
        var (user, home) = await pg.NewHouseholdAsync();
        var (id, info) = await UploadAsync(user, home, "Swim schedule.pdf", "%PDF-1.4 test"u8.ToArray());
        Assert.Equal("uploaded", info.Status);
        Assert.Equal("application/pdf", info.ContentType);
        Assert.Equal($"import:{id}", info.SourceRef);
        Assert.Equal(13, info.SizeBytes);

        await using var scope = pg.As(user, home);
        var row = await Db(scope).Imports.SingleAsync(i => i.ImportId == id);
        Assert.Equal($"households/{home}/imports/{id}.pdf", row.StorageKey); // the ID, never the person's file name
        Assert.NotNull(await Imports(scope).DownloadUrlAsync(id, default));
    }

    [Fact]
    public async Task Signed_urls_refuse_tampering_wrong_types_and_oversized_bodies()
    {
        var (user, home) = await pg.NewHouseholdAsync();
        await using var scope = pg.As(user, home);
        var started = await Imports(scope).StartAsync(home, "a.png", 10, default);
        Assert.Equal(403, await PutAsync(started.Upload, new byte[10], tamper: started.Upload.Url.Replace("max=", "max=9")));
        Assert.Equal(403, await PutAsync(started.Upload, new byte[10], contentType: "text/html"));
        Assert.Equal(403, await PutAsync(started.Upload, new byte[10], tamper: started.Upload.Url.Replace($"/imports/{started.ImportId}.", $"/imports/{started.ImportId + 1}.")));
        Assert.Equal(413, await PutAsync(started.Upload, new byte[ImportService.MaxFileBytes + 1]));
        Assert.Equal(200, await PutAsync(started.Upload, new byte[10]));
    }

    [Fact]
    public async Task Uploads_are_refused_over_the_limits()
    {
        var (user, home) = await pg.NewHouseholdAsync();
        await using var scope = pg.As(user, home);
        var imports = Imports(scope);
        Assert.Equal(415, (await Assert.ThrowsAsync<ImportRefusedException>(() => imports.StartAsync(home, "old.doc", 100, default))).Status);
        Assert.Equal(415, (await Assert.ThrowsAsync<ImportRefusedException>(() => imports.StartAsync(home, "run.exe", 100, default))).Status);
        Assert.Equal(413, (await Assert.ThrowsAsync<ImportRefusedException>(() => imports.StartAsync(home, "big.pdf", ImportService.MaxFileBytes + 1, default))).Status);

        // Fill the household's 1 GB with one (pretend) stored file.
        Db(scope).Imports.Add(new Import { StorageKey = "x", OriginalName = "x.pdf", ContentType = "application/pdf", SizeBytes = ImportService.HouseholdQuotaBytes - 100, Status = ImportStatus.Settled });
        await Db(scope).SaveChangesAsync();
        var full = await Assert.ThrowsAsync<ImportRefusedException>(() => imports.StartAsync(home, "one-more.pdf", 1000, default));
        Assert.Contains("full", full.Message);
        Assert.Equal(".docx", Path.GetExtension((await imports.StartAsync(home, "fits.docx", 50, default)).Upload.Url.Split('?')[0]));
    }

    [Fact]
    public async Task Completing_without_an_upload_is_refused()
    {
        var (user, home) = await pg.NewHouseholdAsync();
        await using var scope = pg.As(user, home);
        var started = await Imports(scope).StartAsync(home, "a.png", 10, default);
        Assert.Equal(409, (await Assert.ThrowsAsync<ImportRefusedException>(() => Imports(scope).CompleteAsync(started.ImportId, default))).Status);
    }

    [Fact]
    public async Task One_household_cannot_reach_another_households_file()
    {
        var (userA, a) = await pg.NewHouseholdAsync("A");
        var (userB, b) = await pg.NewHouseholdAsync("B");
        var (id, _) = await UploadAsync(userA, a, "letter.png", new byte[20]);

        await using var scope = pg.As(userB, b);
        Assert.Null(await Imports(scope).GetAsync(id, default));
        Assert.Null(await Imports(scope).DownloadUrlAsync(id, default));
        Assert.Equal(404, (await Assert.ThrowsAsync<ImportRefusedException>(() => Imports(scope).CompleteAsync(id, default))).Status);
    }

    [Fact]
    public async Task Retention_settles_then_deletes_and_keeps_files_pending_review()
    {
        var (user, home) = await pg.NewHouseholdAsync();
        var (inReview, _) = await UploadAsync(user, home, "in-review.png", new byte[5]);
        var (reviewed, _) = await UploadAsync(user, home, "reviewed.png", new byte[5]);
        var (unused, _) = await UploadAsync(user, home, "unused.png", new byte[5]);
        var (oldSettled, _) = await UploadAsync(user, home, "old.png", new byte[5]);
        long abandoned;
        await using (var scope = pg.As(user, home))
            abandoned = (await Imports(scope).StartAsync(home, "never-sent.png", 5, default)).ImportId;

        var now = DateTime.UtcNow;
        await using (var scope = pg.As(user, home))
        {
            var db = Db(scope);
            await db.Imports.Where(i => i.ImportId == unused || i.ImportId == abandoned).ExecuteUpdateAsync(s => s.SetProperty(i => i.CreatedAtUtc, now.AddDays(-2)));
            await db.Imports.Where(i => i.ImportId == oldSettled).ExecuteUpdateAsync(s => s
                .SetProperty(i => i.Status, ImportStatus.Settled).SetProperty(i => i.SettledAtUtc, now.AddDays(-31)));

            var proposals = new[]
            {
                new Proposal { Status = ProposalStatus.Pending, Draft = new CalendarEvent { SourceRef = $"import:{inReview}" } },
                new Proposal { Status = "accepted", Draft = new CalendarEvent { SourceRef = $"import:{reviewed}" } },
            };
            var (pending, any) = ImportService.ReferencedBy(proposals);
            Assert.Equal(4, await Imports(scope).ApplyRetentionAsync(pending, any, now, default));
        }

        await using var check = pg.As(user, home);
        var rows = await Db(check).Imports.AsNoTracking().ToDictionaryAsync(i => i.ImportId);
        Assert.Equal(ImportStatus.Uploaded, rows[inReview].Status); // still awaiting review
        Assert.Equal(ImportStatus.Settled, rows[reviewed].Status);  // its proposal was reviewed
        Assert.Equal(ImportStatus.Settled, rows[unused].Status);    // no proposals after a day
        Assert.Equal(ImportStatus.Deleted, rows[oldSettled].Status);
        Assert.Equal(ImportStatus.Deleted, rows[abandoned].Status);
        Assert.Null(await Files.SizeAsync(rows[oldSettled].StorageKey));
        Assert.NotNull(await Files.SizeAsync(rows[inReview].StorageKey));
        Assert.Null(await Imports(check).DownloadUrlAsync(oldSettled, default)); // shown as "no longer kept"
    }
}
