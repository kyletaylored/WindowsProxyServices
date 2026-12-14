using System.Diagnostics;
using System.ServiceProcess;

// ---------------------------------------------------------------------------
// Hosting backends.  The same dashboard binary runs in two places:
//
//   service  WindowsDashboardService (port 5051) — manages the Windows
//            services WindowsProxyService.<Name> on each entry's Port.
//   iis      IIS site WindowsProxyServices.Dashboard (port 8080) — manages the
//            IIS sites / app pools WindowsProxyServices.<Name> on each
//            entry's IisPort.
//
// The mode comes from the WPS_HOSTING setting (environment variable or
// configuration key); the IIS site's web.config sets WPS_HOSTING=iis.
// ---------------------------------------------------------------------------

/// <summary>Start/stop/status for one hosting model.</summary>
interface IHostControl
{
    /// <summary>"service" or "iis" — reported by /api/info.</summary>
    string Mode { get; }

    /// <summary>Port the instance listens on under this hosting model.</summary>
    int PortOf(InstanceConfig inst);

    /// <summary>Name of the Windows service or IIS site that runs the instance.</summary>
    string UnitName(InstanceConfig inst);

    /// <summary>
    /// ServiceControllerStatus-style status ("Running", "Stopped", "StartPending", …),
    /// or null when the unit is not registered (dev mode — caller probes the port).
    /// </summary>
    Task<string?> GetStatusAsync(InstanceConfig inst);

    /// <summary>Returns "Starting"/"Stopping", or "NotRegistered" when the unit does not exist.</summary>
    Task<string> StartAsync(InstanceConfig inst);
    Task<string> StopAsync(InstanceConfig inst);

    static IHostControl Create(string? mode) =>
        string.Equals(mode, "iis", StringComparison.OrdinalIgnoreCase)
            ? new IisControl()
            : new WindowsServiceControl();
}

sealed class WindowsServiceControl : IHostControl
{
    public string Mode => "service";

    public int PortOf(InstanceConfig inst) => inst.Port;

    public string UnitName(InstanceConfig inst) =>
        inst.ServiceName ?? $"WindowsProxyService.{inst.InstanceName}";

    public Task<string?> GetStatusAsync(InstanceConfig inst)
    {
        try
        {
            using var sc = new ServiceController(UnitName(inst));
            return Task.FromResult<string?>(sc.Status.ToString());
        }
        catch
        {
            // Not registered in SCM (dev mode) or not on Windows.
            return Task.FromResult<string?>(null);
        }
    }

    public Task<string> StartAsync(InstanceConfig inst)
    {
        try
        {
            using var sc = new ServiceController(UnitName(inst));
            if (sc.Status != ServiceControllerStatus.Running)
                sc.Start();
            return Task.FromResult("Starting");
        }
        catch (InvalidOperationException)
        {
            return Task.FromResult("NotRegistered");
        }
    }

    public Task<string> StopAsync(InstanceConfig inst)
    {
        try
        {
            using var sc = new ServiceController(UnitName(inst));
            if (sc.Status == ServiceControllerStatus.Running)
                sc.Stop();
            return Task.FromResult("Stopping");
        }
        catch (InvalidOperationException)
        {
            return Task.FromResult("NotRegistered");
        }
    }
}

/// <summary>
/// Controls IIS sites and their app pools through appcmd.exe.  Each instance
/// has a site and an app pool both named WindowsProxyServices.&lt;InstanceName&gt;
/// (created by Install-IisSites.ps1).  The dashboard's own app pool runs as
/// LocalSystem, which is what lets it start and stop the others.
/// </summary>
sealed class IisControl : IHostControl
{
    internal const string NamePrefix = "WindowsProxyServices.";

    static readonly string AppCmd = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "inetsrv", "appcmd.exe");

    public string Mode => "iis";

    public int PortOf(InstanceConfig inst) => inst.IisPort is > 0 ? inst.IisPort.Value : inst.Port;

    public string UnitName(InstanceConfig inst) => NamePrefix + inst.InstanceName;

    public async Task<string?> GetStatusAsync(InstanceConfig inst)
    {
        var name = UnitName(inst);
        var site = await RunAsync("list", "site", name, "/text:state");
        if (site is null) return null;                 // appcmd missing or site not found
        if (MapState(site) == "Stopped") return "Stopped";

        var pool = await RunAsync("list", "apppool", name, "/text:state");
        return pool is null ? null : MapState(pool);
    }

    public async Task<string> StartAsync(InstanceConfig inst)
    {
        var name = UnitName(inst);
        if (await RunAsync("list", "site", name, "/text:state") is null) return "NotRegistered";
        // "already started" is reported as an error by appcmd — ignore the result.
        await RunAsync("start", "apppool", $"/apppool.name:{name}");
        await RunAsync("start", "site",    $"/site.name:{name}");
        return "Starting";
    }

    public async Task<string> StopAsync(InstanceConfig inst)
    {
        var name = UnitName(inst);
        if (await RunAsync("list", "site", name, "/text:state") is null) return "NotRegistered";
        await RunAsync("stop", "site",    $"/site.name:{name}");
        await RunAsync("stop", "apppool", $"/apppool.name:{name}");
        return "Stopping";
    }

    /// <summary>Maps appcmd's site/app pool state to ServiceControllerStatus names used by the UI.</summary>
    internal static string MapState(string appcmdState) => appcmdState.Trim() switch
    {
        "Started"  => "Running",
        "Starting" => "StartPending",
        "Stopping" => "StopPending",
        "Stopped"  => "Stopped",
        var other  => other.Length == 0 ? "Unknown" : other,
    };

    /// <summary>Runs appcmd; returns trimmed stdout on exit code 0, otherwise null.</summary>
    static async Task<string?> RunAsync(params string[] args)
    {
        if (!File.Exists(AppCmd)) return null;

        var psi = new ProcessStartInfo(AppCmd)
        {
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var stdout = proc.StandardOutput.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            var output = (await stdout).Trim();
            return proc.ExitCode == 0 && output.Length > 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }
}
