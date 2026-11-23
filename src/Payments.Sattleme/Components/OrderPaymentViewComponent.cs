using Grand.Business.Core.Interfaces.Checkout.Orders;
using Grand.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Payments.Sattleme.Services;

namespace Payments.Sattleme.Components;

/// <summary>
///     The block of the customer's order page (GrandNode's widget zone orderdetails_page_overview, whose
///     additional data is the order's identifier): where its Bitcoin payment is, and a link to its payment
///     page. Shown to the order's customer only.
/// </summary>
[ViewComponent(Name = "SattlemeOrderPayment")]
public class OrderPaymentViewComponent(
    IOrderService orderService,
    SattlemeStore store,
    PaymentPages pages,
    IContextAccessor contextAccessor) : ViewComponent
{
    /// <summary>The block, or nothing for an order of another payment method or of another customer.</summary>
    public async Task<IViewComponentResult> InvokeAsync(string widgetZone, object? additionalData = null)
    {
        if (widgetZone != SattlemeDefaults.OrderDetailsZone || additionalData is not string orderId)
            return Content("");
        var order = await orderService.GetOrderById(orderId);
        var customer = contextAccessor.WorkContext?.CurrentCustomer;
        if (order is null || order.Deleted || order.PaymentMethodSystemName != SattlemeDefaults.ProviderSystemName
            || customer is null || (customer.Id != order.CustomerId && customer.Id != order.OwnerId))
            return Content("");
        var record = await store.GetOrder(order.OrderGuid);
        if (record is null)
            return Content("");
        var model = pages.PrepareOrderPayment(record, order, await pages.LastInvoice(order.OrderGuid));
        return View("~/Views/Shared/Components/SattlemeOrderPayment/Default.cshtml", model);
    }
}
