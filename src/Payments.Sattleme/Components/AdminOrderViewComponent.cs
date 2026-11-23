using Grand.Business.Core.Interfaces.Checkout.Orders;
using Microsoft.AspNetCore.Mvc;
using Payments.Sattleme.Services;

namespace Payments.Sattleme.Components;

/// <summary>
///     The tab of the order's page in the admin and store areas (GrandNode's widget zone
///     order_details_tabs, in the page's tab strip, whose additional data is the page's OrderModel): its
///     Bitcoin invoices, their payments and their checks. Rendered in pages GrandNode authorizes
///     (orders, for who may manage them).
/// </summary>
[ViewComponent(Name = "SattlemeAdminOrder")]
public class AdminOrderViewComponent(
    IOrderService orderService,
    SattlemeStore store,
    PaymentPages pages) : ViewComponent
{
    /// <summary>The tab, or nothing for an order of another payment method.</summary>
    public async Task<IViewComponentResult> InvokeAsync(string widgetZone, object? additionalData = null)
    {
        if (widgetZone != SattlemeDefaults.AdminOrderTabsZone || OrderIdOf(additionalData) is not { } orderId)
            return Content("");
        var order = await orderService.GetOrderById(orderId);
        if (order is null || (order.PaymentMethodSystemName != SattlemeDefaults.ProviderSystemName && await store.GetOrder(order.OrderGuid) is null))
            return Content("");
        var model = await pages.PrepareAdminOrderPayment(order, await store.GetInvoices(order.OrderGuid));
        return View("~/Views/Shared/Components/SattlemeAdminOrder/Default.cshtml", model);
    }

    /// <summary>
    ///     The order's identifier in the page's model (GrandNode's admin OrderModel, of Grand.Web.AdminShared,
    ///     which plugins do not reference: read by its property Id).
    /// </summary>
    public static string? OrderIdOf(object? model)
    {
        return model?.GetType().GetProperty("Id")?.GetValue(model) as string is { Length: > 0 } id ? id : null;
    }
}
