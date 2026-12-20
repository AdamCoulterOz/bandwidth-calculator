using System.Net;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using WebBrowserHarness.Components;

// DIAGNOSTIC ONLY. Loopback-only interactive-server host for the real CalculatorForm. See README.md.

const int Port = 5387;
const string ExpectedAddress = "http://127.0.0.1:5387";

WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    // Development serves framework static web assets (including _framework/blazor.web.js) from the build
    // output and enables detailed errors. Fixed here so it does not depend on a launch profile.
    EnvironmentName = Environments.Development,
});

// Explicit loopback endpoint. Code-defined Kestrel endpoints take precedence over ASPNETCORE_URLS,
// --urls and launch-profile URLs; the post-start check below rejects anything else that binds.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, Port));

// Reject requests whose Host header is not loopback (DNS-rebinding guard).
builder.Services.Configure<HostFilteringOptions>(options => options.AllowedHosts = ["127.0.0.1", "localhost"]);

// Diagnostic lifetime only: do not create a persistent local key ring.
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents(options => options.DetailedErrors = true);

// Razor components also resolve key-management services; keep their repository in memory.
builder.Services.Configure<KeyManagementOptions>(options =>
    options.XmlRepository = new HarnessMemoryXmlRepository());

WebApplication app = builder.Build();

app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

await app.StartAsync();

string[] boundAddresses = [.. app.Urls];
if (boundAddresses is not [ExpectedAddress])
{
    Console.Error.WriteLine(
        $"Refusing to serve: expected only {ExpectedAddress}, but bound [{string.Join(", ", boundAddresses)}].");
    await app.StopAsync();
    return 1;
}

Console.WriteLine($"CalculatorForm browser harness listening on {ExpectedAddress} (loopback only). Ctrl+C to stop.");
await app.WaitForShutdownAsync();
return 0;

// Process-local diagnostic key storage. Never reads or writes the user's key ring.
sealed class HarnessMemoryXmlRepository : IXmlRepository
{
    private readonly List<System.Xml.Linq.XElement> _elements = [];
    public IReadOnlyCollection<System.Xml.Linq.XElement> GetAllElements()
    {
        lock (_elements) return _elements.Select(element => new System.Xml.Linq.XElement(element)).ToArray();
    }
    public void StoreElement(System.Xml.Linq.XElement element, string friendlyName)
    {
        lock (_elements) _elements.Add(new System.Xml.Linq.XElement(element));
    }
}
