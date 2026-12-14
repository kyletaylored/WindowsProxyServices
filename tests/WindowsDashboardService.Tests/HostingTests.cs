using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace WindowsDashboardService.Tests;

public class HostControlTests
{
    private static InstanceConfig Inst(int port, int? iisPort = null, string? serviceName = null) =>
        new("OpenMeteo", "desc", "+", port, "https://example.test", serviceName, iisPort);

    [Theory]
    [InlineData(null,      typeof(WindowsServiceControl))]
    [InlineData("",        typeof(WindowsServiceControl))]
    [InlineData("service", typeof(WindowsServiceControl))]
    [InlineData("iis",     typeof(IisControl))]
    [InlineData("IIS",     typeof(IisControl))]
    public void Create_PicksBackendFromMode(string? mode, Type expected) =>
        Assert.IsType(expected, IHostControl.Create(mode));

    [Fact]
    public void WindowsServiceControl_UsesServicePortAndName()
    {
        var host = new WindowsServiceControl();
        Assert.Equal(5052, host.PortOf(Inst(5052, 8081)));
        Assert.Equal("WindowsProxyService.OpenMeteo", host.UnitName(Inst(5052)));
        Assert.Equal("WindowsSqlService", host.UnitName(Inst(5055, serviceName: "WindowsSqlService")));
    }

    [Fact]
    public void IisControl_UsesIisPortAndSiteName()
    {
        var host = new IisControl();
        Assert.Equal(8081, host.PortOf(Inst(5052, 8081)));
        Assert.Equal(5052, host.PortOf(Inst(5052)));          // no IisPort → falls back
        Assert.Equal("WindowsProxyServices.OpenMeteo", host.UnitName(Inst(5052, serviceName: "Ignored")));
    }

    [Theory]
    [InlineData("Started",    "Running")]
    [InlineData("Started\r\n","Running")]
    [InlineData("Starting",   "StartPending")]
    [InlineData("Stopping",   "StopPending")]
    [InlineData("Stopped",    "Stopped")]
    [InlineData("",           "Unknown")]
    [InlineData("Weird",      "Weird")]
    public void IisControl_MapsAppCmdState(string appcmd, string expected) =>
        Assert.Equal(expected, IisControl.MapState(appcmd));
}

public class HostingEndpointTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task Info_DefaultsToServiceMode()
    {
        var body = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/info");
        Assert.Equal("service", body.GetProperty("hosting").GetString());
    }

    [Fact]
    public async Task IisMode_ReportsIisPortsAndSiteNames()
    {
        var client = factory
            .WithWebHostBuilder(b => b.UseSetting("WPS_HOSTING", "iis"))
            .CreateClient();

        var info = await client.GetFromJsonAsync<JsonElement>("/api/info");
        Assert.Equal("iis", info.GetProperty("hosting").GetString());

        var services = await client.GetFromJsonAsync<JsonElement[]>("/api/services");
        Assert.NotNull(services);
        var meteo = services.Single(s => s.GetProperty("instanceName").GetString() == "OpenMeteo");
        Assert.Equal(18081, meteo.GetProperty("port").GetInt32());
        Assert.Equal("WindowsProxyServices.OpenMeteo", meteo.GetProperty("serviceName").GetString());

        // Entry without IisPort falls back to its service port.
        var sql = services.Single(s => s.GetProperty("instanceName").GetString() == "SqlService");
        Assert.Equal(15055, sql.GetProperty("port").GetInt32());
    }

    [Theory]
    [InlineData("start")]
    [InlineData("stop")]
    public async Task Control_UnknownName_Returns404(string action)
    {
        var resp = await factory.CreateClient().PostAsync($"/api/services/NoSuchService/{action}", null);
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }
}
