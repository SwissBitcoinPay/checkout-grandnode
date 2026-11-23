using Grand.Infrastructure.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Payments.Sattleme;

/// <summary>The plugin's routes in the shop (registered for installed plugins only: UseGrandEndpoints).</summary>
public class EndpointProvider : IEndpointProvider
{
    /// <inheritdoc />
    public void RegisterEndpoint(IEndpointRouteBuilder endpointRouteBuilder)
    {
        endpointRouteBuilder.MapControllerRoute(SattlemeDefaults.Route.PaymentInfo,
            "Plugins/Sattleme/PaymentInfo",
            new { controller = "SattlemePayment", action = "PaymentInfo", area = "" });
        endpointRouteBuilder.MapControllerRoute(SattlemeDefaults.Route.Pay,
            "sattleme/pay/{orderGuid}",
            new { controller = "SattlemePayment", action = "Pay", area = "" });
        endpointRouteBuilder.MapControllerRoute(SattlemeDefaults.Route.Status,
            "sattleme/status/{orderGuid}",
            new { controller = "SattlemePayment", action = "Status", area = "" });
        endpointRouteBuilder.MapControllerRoute(SattlemeDefaults.Route.Check,
            "sattleme/check/{orderGuid}",
            new { controller = "SattlemePayment", action = "Check", area = "" });
        endpointRouteBuilder.MapControllerRoute(SattlemeDefaults.Route.NewInvoice,
            "sattleme/new-invoice/{orderGuid}",
            new { controller = "SattlemePayment", action = "NewInvoice", area = "" });
    }

    /// <inheritdoc />
    public int Priority => 0;
}
