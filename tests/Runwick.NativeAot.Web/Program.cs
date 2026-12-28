using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using Runwick;
using Runwick.Management;

var directory = Directory.CreateTempSubdirectory();
try
{
    var store = $"Data Source={directory.FullName}/jobs.db;Pooling=False";
    await RunwickSqliteMigrations.MigrateAsync(store);
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Services.AddRunwick(r => r.Application("native-web").UseSqlite(store));
    const string scheme = CookieAuthenticationDefaults.AuthenticationScheme;
    builder.Services.AddAuthentication(scheme).AddCookie();
    builder.Services.AddRunwickManagement(m => m.AuthenticationSchemes(scheme).MapGrants(_ => ManagementRoles.Administrator));
    builder.Services.AddRunwickDashboard("default", _ => { });

    await using var app = builder.Build();
    app.UseAuthentication();
    app.MapRunwickManagement("/api");
    app.MapRunwickDashboard("/dashboard");
    await app.StartAsync();
    try
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        using var denied = await client.GetAsync("/api/v1/jobs");
        if (denied.StatusCode != HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException("The management API did not require a sign-in.");
        }

        var cookie = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(scheme);
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "native-smoke")], scheme);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), scheme);
        client.DefaultRequestHeaders.Add("Cookie", $"{cookie.Cookie.Name}={cookie.TicketDataFormat.Protect(ticket)}");
        using var jobs = JsonDocument.Parse(await client.GetStringAsync("/api/v1/jobs"));
        if (jobs.RootElement.GetProperty("items").GetArrayLength() != 0)
        {
            throw new InvalidOperationException("Expected an empty job list.");
        }

        var html = await client.GetStringAsync("/dashboard/");
        if (!html.Contains("<html", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Dashboard did not render.");
        }
    }
    finally
    {
        await app.StopAsync();
    }
}
finally
{
    directory.Delete(recursive: true);
}
