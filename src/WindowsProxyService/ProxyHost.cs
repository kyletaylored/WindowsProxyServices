using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yarp.ReverseProxy.Configuration;

namespace WindowsProxyService;

internal static class ProxyHost
{
    internal static async Task RunAsync(InstanceConfig config, string[] args, bool isSingleService)
    {
        // ContentRootPath passed at construction — setting it via builder.Host.UseContentRoot()
        // after CreateBuilder throws NotSupportedException in ASP.NET Core 8.
        //
        // Under IIS (in-process) ANCM owns the content root and the listening
        // address (the site binding), so neither is overridden there.
        var underIis = IsUnderIis();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args            = args,
            ContentRootPath = underIis ? null : AppContext.BaseDirectory,
        });

        if (isSingleService)
            builder.Host.UseWindowsService(o => o.ServiceName = $"WindowsProxyService.{config.InstanceName}");

        if (!underIis)
            builder.WebHost.UseUrls($"http://{config.Host}:{config.Port}");

        // Do NOT call ClearProviders() here — UseWindowsService adds the Windows
        // Event Log sink when running under SCM, and clearing removes it.
        // JSON console is added on top for structured output in dev/interactive mode.
        builder.Logging.AddJsonConsole(options =>
        {
            options.IncludeScopes     = true;
            options.TimestampFormat   = "yyyy-MM-dd HH:mm:ss ";
            options.JsonWriterOptions = new System.Text.Json.JsonWriterOptions { Indented = false };
        });

        var routes = new[]
        {
            new RouteConfig
            {
                RouteId   = "catch-all",
                ClusterId = "upstream",
                Match     = new RouteMatch { Path = "{**catch-all}" }
            }
        };

        var clusters = new[]
        {
            new ClusterConfig
            {
                ClusterId    = "upstream",
                Destinations = new Dictionary<string, DestinationConfig>
                {
                    ["primary"] = new DestinationConfig { Address = config.ProxyUrl }
                }
            }
        };

        builder.Services.AddReverseProxy().LoadFromMemory(routes, clusters);
        builder.Services.AddSingleton(config);

        var app    = builder.Build();
        var logger = app.Services.GetRequiredService<ILoggerFactory>()
                       .CreateLogger($"WindowsProxyService.{config.InstanceName}");

        app.Use(async (context, next) =>
        {
            using var _ = logger.BeginScope(
                new Dictionary<string, object?> { ["Instance"] = config.InstanceName });
            await next(context);
        });

        app.MapGet("/api/status", (InstanceConfig cfg) => Results.Ok(new
        {
            ok            = true,
            serverTimeUtc = DateTime.UtcNow,
            instance      = cfg.InstanceName,
            host          = cfg.Host,
            hosting       = underIis ? "iis" : "service",
            port          = underIis && cfg.IisPort is > 0 ? cfg.IisPort.Value : cfg.Port,
            proxyUrl      = cfg.ProxyUrl
        }));

        app.MapReverseProxy();

        var sanitizedProxyUrl = config.ProxyUrl;
        if (Uri.TryCreate(config.ProxyUrl, UriKind.Absolute, out var uri))
        {
            sanitizedProxyUrl = uri.GetComponents(UriComponents.AbsoluteUri & ~UriComponents.UserInfo, UriFormat.UriEscaped);
        }

        logger.LogInformation(
            "Proxy '{InstanceName}' starting on {Listen}, forwarding to {ProxyUrl}",
            config.InstanceName, underIis ? "IIS site binding" : $"{config.Host}:{config.Port}", sanitizedProxyUrl);

        await app.RunAsync();
    }

    /// <summary>
    /// True when hosted by the ASP.NET Core Module in IIS, which sets
    /// ASPNETCORE_IIS_PHYSICAL_PATH for the app it launches.
    /// </summary>
    internal static bool IsUnderIis() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_IIS_PHYSICAL_PATH"));
}
