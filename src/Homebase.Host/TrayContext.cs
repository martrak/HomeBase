using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Homebase.Host.Assistant;
using Microsoft.Win32;

namespace Homebase.Host;

/// <summary>Tray icon for the host: open in browser, connect a phone, restart Claude, start with Windows, quit.</summary>
public sealed class TrayContext : ApplicationContext
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "Homebase";

    private readonly NotifyIcon _icon;
    private readonly string _url;

    public TrayContext(string url, AssistantSession session)
    {
        _url = url;
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Homebase", null, (_, _) => Open(_url));
        menu.Items.Add("Connect phone…", null, (_, _) => Open(WithQuery(_url, "pair=1")));
        menu.Items.Add("Restart assistant", null, (_, _) => session.Restart());
        var autostart = new ToolStripMenuItem("Start with Windows") { Checked = IsAutoStart(), CheckOnClick = true };
        autostart.CheckedChanged += (_, _) => SetAutoStart(autostart.Checked);
        menu.Items.Add(autostart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => ExitThread());

        _icon = new NotifyIcon
        {
            Icon = MakeIcon(),
            Text = "Homebase",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => Open(_url);
    }

    private static string WithQuery(string url, string query) => url + (url.Contains('?') ? "&" : "?") + query;

    private static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    /// <summary>A small house drawn at runtime, so there's no binary asset to ship.</summary>
    private static Icon MakeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var roof = new SolidBrush(Color.FromArgb(209, 73, 91));
            using var body = new SolidBrush(Color.FromArgb(79, 124, 172));
            g.FillPolygon(roof, [new Point(16, 2), new Point(30, 15), new Point(2, 15)]);
            g.FillRectangle(body, 6, 15, 20, 15);
            g.FillRectangle(Brushes.White, 13, 20, 6, 10);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    private static bool IsAutoStart()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue) is string;
    }

    private static void SetAutoStart(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --no-browser");
        else key.DeleteValue(RunValue, false);
    }

    protected override void ExitThreadCore()
    {
        _icon.Visible = false;
        _icon.Dispose();
        base.ExitThreadCore();
    }
}
