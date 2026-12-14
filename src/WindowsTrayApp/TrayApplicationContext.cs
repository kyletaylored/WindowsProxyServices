using System.Diagnostics;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;

namespace WindowsTrayApp;

public sealed class TrayApplicationContext : ApplicationContext
{
    // Loopback-only dashboards on this machine; they listen on plain HTTP.
    // no-dd-sa:csharp-security/avoid-unencrypted-protocols
    private const string DashboardUrl    = "http://localhost:5051";
    // no-dd-sa:csharp-security/avoid-unencrypted-protocols
    private const string IisDashboardUrl = "http://localhost:8080";

    // Install-IisSites.ps1 writes this web.config when it creates the IIS sites.
    private static readonly bool IisSitesInstalled =
        File.Exists(Path.Combine(AppContext.BaseDirectory, "iis", "Dashboard", "web.config"));

    private int _statusOffset; // menu index where per-service items begin

    private readonly NotifyIcon      _tray;
    private readonly HttpClient      _http    = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly List<(string Name, string ScmName)> _services = LoadServices();
    private readonly ContextMenuStrip _menu;
    private readonly RegisteredWaitHandle? _activateWait;

    public TrayApplicationContext(WaitHandle? activateSignal = null)
    {
        _menu = BuildMenu();
        _menu.Opening += (_, _) => RefreshStatus();

        _tray = new NotifyIcon
        {
            Icon             = Icon.ExtractAssociatedIcon(Application.ExecutablePath)
                               ?? SystemIcons.Application,
            Text             = "Windows Proxy Services",
            ContextMenuStrip = _menu,
            Visible          = true,
        };

        _tray.DoubleClick += (_, _) => OpenDashboard();

        // Program.cs sets this signal when the app is launched again while already running.
        if (activateSignal is not null)
        {
            var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            _activateWait = ThreadPool.RegisterWaitForSingleObject(
                activateSignal,
                (_, _) => ui.Post(_ => ShowAlreadyRunning(), null),
                null, Timeout.Infinite, executeOnlyOnce: false);
        }
    }

    private void ShowAlreadyRunning() =>
        _tray.ShowBalloonTip(5000, "Windows Proxy Services",
            "Already running. Right-click this icon for services and dashboards.", ToolTipIcon.Info);

    // ── Menu construction ─────────────────────────────────────────────────────

    private ContextMenuStrip BuildMenu()
    {
        var isAdmin = IsAdministrator();
        var menu    = new ContextMenuStrip { ShowImageMargin = false };

        // Open Dashboard (bold — primary action)
        var openItem = new ToolStripMenuItem("Open Dashboard")
        {
            Font = new Font(SystemFonts.MenuFont!, FontStyle.Bold),
        };
        openItem.Click += (_, _) => OpenDashboard();
        menu.Items.Add(openItem);
        if (IisSitesInstalled)
            AddItem(menu, "Open IIS Dashboard", () => OpenUrl(IisDashboardUrl));

        menu.Items.Add(new ToolStripSeparator());
        AddItem(menu, "Start All", () => ControlAll("start"), isAdmin);
        AddItem(menu, "Stop All",  () => ControlAll("stop"),  isAdmin);
        menu.Items.Add(new ToolStripSeparator());

        // One sub-menu per service
        _statusOffset = menu.Items.Count;
        foreach (var svc in _services)
        {
            var sub = new ToolStripMenuItem(svc.Name);
            var n   = svc.Name; // capture for lambda

            var startItem = new ToolStripMenuItem("Start");
            startItem.Click   += (_, _) => ControlService(n, "start");
            startItem.Enabled  = isAdmin;

            var stopItem = new ToolStripMenuItem("Stop");
            stopItem.Click    += (_, _) => ControlService(n, "stop");
            stopItem.Enabled   = isAdmin;

            sub.DropDownItems.Add(startItem);
            sub.DropDownItems.Add(stopItem);
            menu.Items.Add(sub);
        }

        menu.Items.Add(new ToolStripSeparator());
        AddItem(menu, "Exit", () => { _tray.Visible = false; Application.Exit(); });
        return menu;
    }

    private static void AddItem(ToolStrip menu, string text, Action onClick, bool enabled = true)
    {
        var item = new ToolStripMenuItem(text) { Enabled = enabled };
        item.Click += (_, _) => onClick();
        menu.Items.Add(item);
    }

    private static bool IsAdministrator() =>
        new WindowsPrincipal(WindowsIdentity.GetCurrent())
            .IsInRole(WindowsBuiltInRole.Administrator);

    // ── Status refresh ────────────────────────────────────────────────────────

    private void RefreshStatus()
    {
        for (var i = 0; i < _services.Count; i++)
        {
            var (name, scmName) = _services[i];
            string dot;
            try
            {
                using var sc = new ServiceController(scmName);
                dot = sc.Status == ServiceControllerStatus.Running ? "● " : "○ ";
            }
            catch { dot = "○ "; }

            if (_statusOffset + i < _menu.Items.Count)
                ((ToolStripMenuItem)_menu.Items[_statusOffset + i]).Text = dot + name;
        }
    }

    // ── Actions ───────────────────────────────────────────────────────────────

    private void OpenDashboard() => OpenUrl(DashboardUrl);

    private static void OpenUrl(string url) =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private async void ControlAll(string action)
    {
        foreach (var svc in _services)
            await PostAsync($"/api/services/{svc.Name}/{action}");
    }

    private async void ControlService(string name, string action) =>
        await PostAsync($"/api/services/{name}/{action}");

    private async Task PostAsync(string path)
    {
        try
        {
            var r = await _http.PostAsync(DashboardUrl + path, null);
            if (!r.IsSuccessStatusCode)
            {
                var body = await r.Content.ReadAsStringAsync();
                MessageBox.Show($"Request failed ({(int)r.StatusCode}):\n{body}",
                    "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (HttpRequestException)
        {
            MessageBox.Show(
                "Cannot reach the Dashboard Service.\n" +
                "Make sure WindowsDashboardService is running\n" +
                $"({DashboardUrl})",
                "Connection Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static List<(string Name, string ScmName)> LoadServices()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "services.json");
            var docs = JsonSerializer.Deserialize<JsonElement[]>(File.ReadAllText(path))!;
            return [.. docs.Select(d =>
            {
                var name    = d.GetProperty("InstanceName").GetString()!;
                var scmName = d.TryGetProperty("ServiceName", out var sn) && sn.ValueKind == JsonValueKind.String
                    ? sn.GetString()!
                    : $"WindowsProxyService.{name}";
                return (name, scmName);
            })];
        }
        catch
        {
            // Fall back to the known static list so the tray works even when run standalone
            return [("OpenMeteo", "WindowsProxyService.OpenMeteo"),
                    ("JsonPlaceholder", "WindowsProxyService.JsonPlaceholder"),
                    ("DatadogDemo", "WindowsProxyService.DatadogDemo")];
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _activateWait?.Unregister(null); _tray.Dispose(); _http.Dispose(); _menu.Dispose(); }
        base.Dispose(disposing);
    }
}
