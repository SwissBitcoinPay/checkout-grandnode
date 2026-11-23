using Grand.Infrastructure;
using Grand.Infrastructure.Endpoints;
using Grand.Infrastructure.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Payments.Sattleme.Services;

[assembly: PluginInfo(
    FriendlyName = "sattle.me end-to-end fake (tests only)",
    Group = "Misc",
    SystemName = "Misc.SattlemeE2e",
    Author = "sattle.me",
    SupportedVersion = "2.4",
    Version = "1.0.0"
)]

namespace Misc.SattlemeE2e;

/// <summary>The fake's plugin: nothing to install.</summary>
public class E2ePlugin : BasePlugin, IPlugin;

/// <summary>Registers the fake after the payment method's own services (its Priority 10), so that it is the one resolved.</summary>
public class StartupApplication : IStartupApplication
{
    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<E2eGateway>();
        services.AddSingleton<ISattlemeGateway>(provider => provider.GetRequiredService<E2eGateway>());
    }

    /// <inheritdoc />
    public void Configure(WebApplication application, IWebHostEnvironment webHostEnvironment)
    {
    }

    /// <inheritdoc />
    public int Priority => 20;

    /// <inheritdoc />
    public bool BeforeConfigure => false;
}

/// <summary>The fake's routes.</summary>
public class EndpointProvider : IEndpointProvider
{
    /// <inheritdoc />
    public void RegisterEndpoint(IEndpointRouteBuilder endpointRouteBuilder)
    {
        endpointRouteBuilder.MapControllerRoute("Plugin.Misc.SattlemeE2e.References", "e2e-sattleme/references",
            new { controller = "E2e", action = "References", area = "" });
        endpointRouteBuilder.MapControllerRoute("Plugin.Misc.SattlemeE2e.Pay", "e2e-sattleme/pay/{reference}",
            new { controller = "E2e", action = "Pay", area = "" });
        endpointRouteBuilder.MapControllerRoute("Plugin.Misc.SattlemeE2e.Underpay", "e2e-sattleme/underpay/{reference}/{sats}",
            new { controller = "E2e", action = "Underpay", area = "" });
    }

    /// <inheritdoc />
    public int Priority => 0;
}

/// <summary>What the end-to-end test asks of its fake: the invoices made, to pay one, or to underpay one.</summary>
public class E2eController(E2eGateway gateway) : Controller
{
    /// <summary>The references of the invoices made.</summary>
    [HttpGet]
    public IActionResult References()
    {
        return Json(gateway.References);
    }

    /// <summary>Pays the invoice of <paramref name="reference" />.</summary>
    [HttpPost]
    [IgnoreAntiforgeryToken]
    public IActionResult Pay(string reference)
    {
        return gateway.Pay(reference) ? Ok() : NotFound();
    }

    /// <summary><paramref name="sats" /> of the invoice of <paramref name="reference" /> came on-chain, less than its amount.</summary>
    [HttpPost]
    [IgnoreAntiforgeryToken]
    public IActionResult Underpay(string reference, long sats)
    {
        return gateway.Underpay(reference, sats) ? Ok() : NotFound();
    }
}
