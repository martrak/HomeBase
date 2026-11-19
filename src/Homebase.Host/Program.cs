using Homebase.Host;
using Homebase.Host.Web;

var options = AppOptions.Parse(args);
if (options.ShowHelp)
{
    Console.WriteLine("""
        Homebase (Family Playbook, local mode) - family calendar with a Claude assistant

          --data <dir>     Data folder (default %LOCALAPPDATA%\FamilyPlaybook-dev)
          --port <n>       Web port on 127.0.0.1 (default 5290)
          --dev            Development: no sign-in, allow the Vite dev server origin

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
await app.StartAsync();

var web = app.Services.GetRequiredService<WebApi>();
Console.WriteLine($"Homebase is running. Data: {options.DataDirectory}");
Console.WriteLine($"Open: {(options.Dev ? "http://localhost:5173/" : web.LocalUrl)}");

await app.WaitForShutdownAsync();

namespace Homebase.Host
{
    public sealed class AppOptions
    {
        public string DataDirectory { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FamilyPlaybook-dev");
        public int Port { get; init; } = 5290;
        public bool Dev { get; init; }
        public bool ShowHelp { get; init; }

        public static AppOptions Parse(string[] args)
        {
            var o = new AppOptions();
            for (var i = 0; i < args.Length; i++)
            {
                o = args[i] switch
                {
                    "--data" => new AppOptions { DataDirectory = Path.GetFullPath(args[++i]), Port = o.Port, Dev = o.Dev, ShowHelp = o.ShowHelp },
                    "--port" => new AppOptions { DataDirectory = o.DataDirectory, Port = int.Parse(args[++i]), Dev = o.Dev, ShowHelp = o.ShowHelp },
                    "--dev" => new AppOptions { DataDirectory = o.DataDirectory, Port = o.Port, Dev = true, ShowHelp = o.ShowHelp },
                    "-h" or "--help" => new AppOptions { DataDirectory = o.DataDirectory, Port = o.Port, Dev = o.Dev, ShowHelp = true },
                    _ => o,
                };
            }
            return o;
        }
    }
}
