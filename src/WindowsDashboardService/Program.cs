using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Win32;

// ---------------------------------------------------------------------------
// Host setup
// ---------------------------------------------------------------------------
var builder = WebApplication.CreateBuilder(args);

// UseWindowsService (not AddWindowsService) also sets ContentRoot to
// AppContext.BaseDirectory so UseStaticFiles finds wwwroot next to the exe.
builder.Host.UseWindowsService(o => o.ServiceName = "WindowsDashboardService");
builder.Services.AddHttpClient();

// Under IIS (in-process) the site binding decides the port; ANCM sets
// ASPNETCORE_IIS_PHYSICAL_PATH.  As a Windows service / console app, use 5051.
var underIis = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_IIS_PHYSICAL_PATH"));
if (!underIis)
    // Local test harness: plain HTTP by design.
    // no-dd-sa:csharp-security/avoid-unencrypted-protocols
    builder.WebHost.UseUrls("http://+:5051");

// "service" (default) manages the Windows services; "iis" manages the IIS sites.
var host = IHostControl.Create(builder.Configuration["WPS_HOSTING"]);

// ---------------------------------------------------------------------------
// RUM config — if the MSI installer wrote values to the registry, regenerate
// wwwroot/rum-config.json from them so the dashboard picks them up immediately.
// Silently skipped if the registry key is absent (dev mode / build-injected config).
// ---------------------------------------------------------------------------
try
{
    using var rumKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WindowsProxyServices\RUM");
    if (rumKey?.GetValue("ApplicationId") is string appId && !string.IsNullOrEmpty(appId))
    {
        var rumCfg = new
        {
            applicationId           = appId,
            clientToken             = rumKey.GetValue("ClientToken") as string ?? "",
            site                    = rumKey.GetValue("Site")        as string ?? "datadoghq.com",
            service                 = "windows-proxy-services",
            env                     = rumKey.GetValue("Env")         as string ?? "",
            version                 = rumKey.GetValue("Version")     as string ?? "",
            sessionSampleRate       = 100,
            sessionReplaySampleRate = 20,
            allowedTracingUrls      = new[] { "http://localhost" },
        };
        var rumConfigPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "rum-config.json");
        File.WriteAllText(rumConfigPath,
            JsonSerializer.Serialize(rumCfg, JsonDefaults.Indented));
    }
}
catch { /* non-fatal — RUM is optional */ }

// Load services.json from the same directory as this exe
var configPath = Path.Combine(AppContext.BaseDirectory, "services.json");
var instances  = JsonSerializer.Deserialize<InstanceConfig[]>(
    File.ReadAllText(configPath),
    JsonDefaults.Insensitive) ?? [];

// Default test path per service — matches the first preset in the dashboard UI
var testPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    ["OpenMeteo"]       = "/v1/forecast?latitude=40.71&longitude=-74.01&current_weather=true",
    ["JsonPlaceholder"] = "/todos/1",
    ["DatadogDemo"]     = "/api/lab/health",
    ["SqlService"]      = "/api/products",
};

// Register health poller — polls /api/status on each service every 60 s
// so there is always a recent trace visible in Datadog.
builder.Services.AddHostedService(sp =>
    new HealthPoller(
        instances,
        host,
        sp.GetRequiredService<IHttpClientFactory>(),
        sp.GetRequiredService<ILogger<HealthPoller>>()));

// ---------------------------------------------------------------------------
// Pipeline
// ---------------------------------------------------------------------------
var app = builder.Build();

// Serve wwwroot/index.html at "/".  wwwroot is resolved from the exe's
// directory rather than the content root: under IIS the content root is the
// site folder (iis\Dashboard), which holds only web.config.
var webRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot");
var webRoot     = Directory.Exists(webRootPath)
    ? new PhysicalFileProvider(webRootPath)
    : app.Environment.WebRootFileProvider;
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = webRoot });
app.UseStaticFiles(new StaticFileOptions  { FileProvider = webRoot });

// ---------------------------------------------------------------------------
// GET /api/info  — which hosting model this dashboard manages.
// ---------------------------------------------------------------------------
app.MapGet("/api/info", () => Results.Ok(new { Hosting = host.Mode }));

// ---------------------------------------------------------------------------
// GET /api/services  — list all proxy services with Windows service status.
// When the service is not registered in SCM (e.g. running directly in dev),
// falls back to an HTTP probe on the port so the dashboard still works.
// ---------------------------------------------------------------------------
app.MapGet("/api/services", async (IHttpClientFactory cf) =>
{
    var probe  = cf.CreateClient();
    probe.Timeout = TimeSpan.FromSeconds(2);

    var tasks = instances.Select(async inst =>
    {
        var port   = host.PortOf(inst);
        var status = await host.GetStatusAsync(inst);
        if (status is null)
        {
            // Not registered as a Windows service / IIS site (dev mode) — probe the port instead.
            try
            {
                await probe.GetAsync($"http://localhost:{port}/");
                status = "Running";
            }
            catch
            {
                status = "Stopped";
            }
        }

        return new
        {
            inst.InstanceName,
            inst.ServiceDescription,
            inst.ProxyUrl,
            Port        = port,
            ServiceName = host.UnitName(inst),
            Status      = status,
            TestPath    = testPaths.GetValueOrDefault(inst.InstanceName, "/"),
        };
    });

    return await Task.WhenAll(tasks);
});

// ---------------------------------------------------------------------------
// POST /api/services/{name}/test  — call the local proxy, return the response.
// Optional JSON body: { "path": "/custom/path?foo=bar" }
// Omit body (or leave path blank) to use the default test path.
// ---------------------------------------------------------------------------
app.MapPost("/api/services/{name}/test", async (string name, TestRequest? req, IHttpClientFactory cf) =>
{
    var inst = instances.FirstOrDefault(i =>
        string.Equals(i.InstanceName, name, StringComparison.OrdinalIgnoreCase));
    if (inst is null) return Results.NotFound();

    var rawPath = req?.Path?.Trim();
    var path    = string.IsNullOrEmpty(rawPath) ? testPaths.GetValueOrDefault(name, "/") : rawPath;
    if (!path.StartsWith('/')) path = '/' + path;
    var url    = $"http://localhost:{host.PortOf(inst)}{path}";
    var method = req?.Method?.ToUpperInvariant() ?? "GET";
    var client = cf.CreateClient();
    // 30s to accommodate slow-query endpoints that can delay up to 8s
    client.Timeout = TimeSpan.FromSeconds(30);

    try
    {
        HttpResponseMessage resp;
        if (method == "POST")
        {
            var content = new StringContent(
                req?.Body ?? string.Empty,
                System.Text.Encoding.UTF8,
                "application/json");
            resp = await client.PostAsync(url, content);
        }
        else
        {
            resp = await client.GetAsync(url);
        }

        var body = await resp.Content.ReadAsStringAsync();
        object? parsed = null;
        try { parsed = JsonSerializer.Deserialize<JsonElement>(body); } catch { }

        return Results.Ok(new
        {
            Url        = url,
            Method     = method,
            StatusCode = (int)resp.StatusCode,
            Body       = parsed ?? body,
            Error      = (string?)null,
        });
    }
    catch (Exception ex)
    {
        return Results.Ok(new { Url = url, Method = method, StatusCode = 0, Body = (object?)null, Error = ex.Message });
    }
});

// ---------------------------------------------------------------------------
// POST /api/services/{name}/start|stop  — start/stop the Windows service, or
// the IIS site + app pool in IIS mode.  Both dashboards run as LocalSystem,
// which has the rights to control services and IIS.
// ---------------------------------------------------------------------------
app.MapPost("/api/services/{name}/start", async (string name) =>
{
    var inst = FindInstance(name);
    if (inst is null) return Results.NotFound();
    try   { return Results.Ok(new { Status = await host.StartAsync(inst) }); }
    catch (Exception ex) { return Results.Problem(ex.Message); }
});

app.MapPost("/api/services/{name}/stop", async (string name) =>
{
    var inst = FindInstance(name);
    if (inst is null) return Results.NotFound();
    try   { return Results.Ok(new { Status = await host.StopAsync(inst) }); }
    catch (Exception ex) { return Results.Problem(ex.Message); }
});

InstanceConfig? FindInstance(string name) =>
    instances.FirstOrDefault(i => string.Equals(i.InstanceName, name, StringComparison.OrdinalIgnoreCase));

// ---------------------------------------------------------------------------
// POST /api/custom-request  — fire a GET or POST to any URL and return the response.
// Body: { "url": "https://...", "method": "GET"|"POST", "body": "..." }
// ---------------------------------------------------------------------------
app.MapPost("/api/custom-request", async (CustomRequest req, IHttpClientFactory cf) =>
{
    if (string.IsNullOrWhiteSpace(req.Url))
        return Results.BadRequest(new { error = "url is required" });

    var client = cf.CreateClient();
    client.Timeout = TimeSpan.FromSeconds(10);

    try
    {
        HttpResponseMessage resp;
        var method = req.Method?.ToUpperInvariant() ?? "GET";

        if (method == "POST")
        {
            var content = new StringContent(
                req.Body ?? string.Empty,
                System.Text.Encoding.UTF8,
                "application/json");
            resp = await client.PostAsync(req.Url, content);
        }
        else
        {
            resp = await client.GetAsync(req.Url);
        }

        var body = await resp.Content.ReadAsStringAsync();
        object? parsed = null;
        try { parsed = JsonSerializer.Deserialize<JsonElement>(body); } catch { }

        return Results.Ok(new
        {
            req.Url,
            Method     = method,
            StatusCode = (int)resp.StatusCode,
            Body       = parsed ?? body,
            Error      = (string?)null,
        });
    }
    catch (Exception ex)
    {
        return Results.Ok(new
        {
            req.Url,
            Method     = req.Method ?? "GET",
            StatusCode = 0,
            Body       = (object?)null,
            Error      = ex.Message,
        });
    }
});

await app.RunAsync();

// ---------------------------------------------------------------------------
// Types
// ---------------------------------------------------------------------------
record InstanceConfig(
    string  InstanceName,
    string  ServiceDescription,
    string  Host,
    int     Port,
    string  ProxyUrl,
    string? ServiceName = null,
    int?    IisPort     = null);

record TestRequest(string? Path, string? Method, string? Body);

record CustomRequest(string? Url, string? Method, string? Body);

// Required for WebApplicationFactory<Program> in test projects.
public partial class Program { }

file static class JsonDefaults
{
    internal static readonly JsonSerializerOptions Indented    = new() { WriteIndented             = true };
    internal static readonly JsonSerializerOptions Insensitive = new() { PropertyNameCaseInsensitive = true };
}

// ---------------------------------------------------------------------------
// Background health poller — hits /api/status on every service once per minute
// ---------------------------------------------------------------------------
class HealthPoller(
    InstanceConfig[] instances,
    IHostControl host,
    IHttpClientFactory httpClientFactory,
    ILogger<HealthPoller> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Give all services time to finish starting before the first poll.
        await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do { await PollAllAsync(stoppingToken); }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task PollAllAsync(CancellationToken ct)
    {
        foreach (var inst in instances)
        {
            if (ct.IsCancellationRequested) return;
            var url = $"http://localhost:{host.PortOf(inst)}/api/status";
            try
            {
                var client = httpClientFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(5);
                var resp = await client.GetAsync(url, ct);
                logger.LogInformation(
                    "Health {Service}: HTTP {Status}",
                    inst.InstanceName, (int)resp.StatusCode);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                logger.LogWarning(
                    "Health {Service}: unreachable — {Error}",
                    inst.InstanceName, ex.Message);
            }
        }
    }
}
