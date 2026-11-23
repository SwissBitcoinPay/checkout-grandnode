using Grand.Business.Core.Interfaces.Checkout.Payments;
using Grand.Business.Core.Interfaces.Cms;
using Grand.Business.Core.Interfaces.System.ScheduleTasks;
using Grand.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Payments.Sattleme.Infrastructure;
using Payments.Sattleme.Services;

namespace Payments.Sattleme;

/// <summary>
///     The plugin's services, registered once it is installed (GrandNode runs the StartupApplication of
///     installed plugins only: StartupBase.ConfigureServices), after GrandNode's own (Priority 10, as
///     GrandNode's plugins).
/// </summary>
public class StartupApplication : IStartupApplication
{
    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<IPaymentProvider, SattlemePaymentProvider>();
        services.AddScoped<IWidgetProvider, SattlemeWidgetProvider>();
        services.AddKeyedScoped<IScheduleTask, SattlemeCheckTask>(SattlemeDefaults.CheckTaskName);

        // The SDK's clients live as long as the application: one per integration key.
        services.AddSingleton<ISattlemeGateway, SattlemeGateway>();
        services.TryAddSingleton(TimeProvider.System);

        services.AddScoped<SattlemeStore>();
        services.AddScoped<IntegrationKeys>();
        services.AddScoped<Deadlines>();
        services.AddScoped<OrderNotes>();
        services.AddScoped<InvoiceMaker>();
        services.AddScoped<PaymentChecker>();
        services.AddScoped<PersonalDataShredder>();
        services.AddScoped<PluginTexts>();
        services.AddScoped<CheckoutTexts>();
        services.AddScoped<CustomerMessages>();
        services.AddScoped<PaymentPages>();
        services.AddScoped<SettingsPage>();
        services.AddScoped<CancelOrderGuard>();
        CancelOrderGuard.Register(services);
    }

    /// <inheritdoc />
    public void Configure(WebApplication application, IWebHostEnvironment webHostEnvironment)
    {
    }

    /// <inheritdoc />
    public int Priority => 10;

    /// <inheritdoc />
    public bool BeforeConfigure => false;
}
