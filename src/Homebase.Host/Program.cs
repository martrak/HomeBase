using Homebase.Host;
using Homebase.Host.Web;

// On Lambda: the same package serves every function, picked by HOMEBASE_ROLE (see Cloud/LambdaHost.cs).
if (Homebase.Host.Cloud.LambdaHost.OnLambda)
{
    await Homebase.Host.Cloud.LambdaHost.RunAsync();
    return;
}

var options = AppOptions.Parse(args);
if (options.ShowHelp)
{
    Console.WriteLine("""
        Homebase (Family Playbook, local mode) - family calendar with a Claude assistant

          --data <dir>     Data folder (default %LOCALAPPDATA%\FamilyPlaybook-dev)
          --port <n>       Web port (default 5290)
          --listen <ip>    Address to bind (default 127.0.0.1; the Docker image uses 0.0.0.0)
          --dev            Development: allow the Vite dev server origin
          --import-sqlite <dir>
                           Copy a family PC's Homebase folder (homebase.db, notes.md) into
                           the local household, then exit. The household must be empty.
          --into <email>   With --import-sqlite: into that account's household instead (sign in once first)
          --replace        With --import-sqlite: replace the household's calendar data instead of refusing

        Needs the local database: docker compose up -d, then .\build-and-migrate.ps1
        """);
    return;
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = [],
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = WebApi.FindWebRoot(),
});
builder.Services.AddHomebaseServices(builder.Configuration, builder.Logging, builder.WebHost, options, HostMode.Local);

var app = builder.Build();
app.Services.GetRequiredService<WebApi>().Configure(app);
await app.Services.PrepareLocalAsync();

if (options.ImportSqlite is { } source)
{
    var r = await app.Services.GetRequiredService<Homebase.Host.FamilyPc.SqliteImporter>().ImportAsync(source, options.ImportInto, options.ImportReplace);
    Console.WriteLine($"Imported {r.Documents} documents and {r.Changes} history entries from {source}.");
    return;
}

await app.StartAsync();

Console.WriteLine($"Homebase is running. Data: {options.DataDirectory}");
Console.WriteLine($"Open: {(options.Dev ? "http://localhost:5173/" : $"http://localhost:{options.Port}/")}");

await app.WaitForShutdownAsync();

namespace Homebase.Host
{
    public sealed record AppOptions
    {
        public string DataDirectory { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FamilyPlaybook-dev");
        public int Port { get; init; } = 5290;
        /// <summary>The address Kestrel binds. Loopback by default; a container passes 0.0.0.0 (its port is published to the host's loopback).</summary>
        public System.Net.IPAddress ListenAddress { get; init; } = System.Net.IPAddress.Loopback;
        public bool Dev { get; init; }
        public bool ShowHelp { get; init; }
        public string? ImportSqlite { get; init; }
        public string? ImportInto { get; init; }
        public bool ImportReplace { get; init; }
        /// <summary>Running on Lambda: AWS implementations, settings from SSM, nothing kept on local disk.</summary>
        public bool Cloud { get; init; }

        public static AppOptions Parse(string[] args)
        {
            var o = new AppOptions();
            for (var i = 0; i < args.Length; i++)
            {
                o = args[i] switch
                {
                    "--data" => o with { DataDirectory = Path.GetFullPath(args[++i]) },
                    "--port" => o with { Port = int.Parse(args[++i]) },
                    "--listen" => o with { ListenAddress = System.Net.IPAddress.Parse(args[++i]) },
                    "--dev" => o with { Dev = true },
                    "--import-sqlite" => o with { ImportSqlite = Path.GetFullPath(args[++i]) },
                    "--into" => o with { ImportInto = args[++i] },
                    "--replace" => o with { ImportReplace = true },
                    "-h" or "--help" => o with { ShowHelp = true },
                    _ => o,
                };
            }
            return o;
        }
    }
}
