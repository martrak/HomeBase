using System.Diagnostics;
using Homebase.Core;
using Homebase.Host;
using Homebase.Host.Assistant;
using Homebase.Host.Mcp;
using Homebase.Host.Web;

var options = AppOptions.Parse(args);
if (options.ShowHelp)
{
    Console.WriteLine("""
        Homebase - family calendar with a Claude assistant

          --data <dir>     Data folder (default %LOCALAPPDATA%\Homebase)
          --port <n>       Web port on 127.0.0.1 (default 5280)
          --no-tray        Run in the console without a tray icon
          --no-assistant   Don't start Claude automatically
          --no-browser     Don't open the browser on start
          --dev            Development: no sign-in, allow the Vite dev server origin
        """);
    return;
}

using var store = new CalendarStore(options.DataDirectory);
var proposals = new ProposalService(store);
var tools = new AssistantTools(store, proposals);
var hub = new EventHub();

store.Changed += entity => hub.Publish("changed", new { entity });
tools.UiCommand += (type, payload) => hub.Publish("ui", new System.Text.Json.Nodes.JsonObject { ["type"] = type, ["payload"] = payload });

using var mcp = new McpServer(tools.All);
mcp.ToolCalled += (name, failed) => hub.Publish("tool", new { name, failed });
mcp.Start();

using var session = new AssistantSession(store, mcp);
session.StateChanged += () => hub.Publish("assistant", new { active = session.IsActive, error = session.LastError });

await using var web = new WebHost(options, store, proposals, session, mcp, hub);
await web.StartAsync();

// Proposals expire when their event starts or after N days; sweep regularly so open calendars update.
using var expiry = new System.Threading.Timer(_ => { try { proposals.ExpireStale(); } catch { } }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));

if (!options.NoAssistant && store.Settings.AssistantAutoStart) session.Start();

var openUrl = options.Dev ? "http://localhost:5173/" : web.LocalUrl;
Console.WriteLine($"Homebase is running. Data: {options.DataDirectory}");
Console.WriteLine($"Open: {openUrl}");
if (!options.NoBrowser) OpenBrowser(openUrl);

if (options.NoTray)
{
    var done = new TaskCompletionSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
    await done.Task;
}
else
{
    var thread = new Thread(() =>
    {
        System.Windows.Forms.Application.EnableVisualStyles();
        System.Windows.Forms.Application.Run(new TrayContext(openUrl, session));
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
}

static void OpenBrowser(string url)
{
    try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
    catch { }
}

namespace Homebase.Host
{
    public sealed class AppOptions
    {
        public string DataDirectory { get; private set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Homebase");
        public int Port { get; private set; } = 5280;
        public bool NoTray { get; private set; }
        public bool NoAssistant { get; private set; }
        public bool NoBrowser { get; private set; }
        public bool Dev { get; private set; }
        public bool ShowHelp { get; private set; }

        public static AppOptions Parse(string[] args)
        {
            var o = new AppOptions();
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--data": o.DataDirectory = Path.GetFullPath(args[++i]); break;
                    case "--port": o.Port = int.Parse(args[++i]); break;
                    case "--no-tray": o.NoTray = true; break;
                    case "--no-assistant": o.NoAssistant = true; break;
                    case "--no-browser": o.NoBrowser = true; break;
                    case "--dev": o.Dev = true; break;
                    case "-h" or "--help": o.ShowHelp = true; break;
                }
            }
            return o;
        }
    }
}
