using Grand.Business.Core.Interfaces.Checkout.Orders;
using Grand.Infrastructure;
using Grand.Web.Common.Controllers;
using Grand.Web.Common.Filters;
using Microsoft.AspNetCore.Mvc;
using Payments.Sattleme.Models;
using Payments.Sattleme.Services;

namespace Payments.Sattleme.Controllers;

/// <summary>
///     The payment page of an order, in the shop's design and language, and what its script asks
///     (README.md, "How it works"). Each request is authorized by the order's GUID and the secret of its
///     payment page (32 random bytes, compared in constant time): never by the order's number alone.
///     Nothing the browser sends decides an amount, a currency, a reference or a status: the page shows
///     what the server's own checks found. The pages are never cached nor indexed, and send no referrer
///     (their address holds the secret). The shop's own checks of its public pages apply (a closed store,
///     access to the public store), as GrandNode's BasePublicController applies them, and every form
///     posts GrandNode's antiforgery token.
/// </summary>
[PublicStore]
[ClosedStore]
[AutoValidateAntiforgeryToken]
public class SattlemePaymentController(
    PaymentPages pages,
    InvoiceMaker maker,
    PaymentChecker checker,
    IOrderService orderService,
    CustomerMessages messages,
    CheckoutTexts texts,
    SattlemePaymentSettings settings,
    IContextAccessor contextAccessor) : BasePaymentController
{
    /// <summary>What the checkout says of the method (GrandNode's "payment info" step, a part of its page).</summary>
    [HttpGet]
    public IActionResult PaymentInfo()
    {
        var model = new PaymentInfoModel(texts.Description(settings, contextAccessor.WorkContext?.WorkingLanguage?.Id),
            string.Format(CultureInfo.CurrentCulture, messages.Text(NextResource(settings.MinutesToPay)), settings.MinutesToPay));
        return PartialView("~/Views/SattlemePayment/PaymentInfo.cshtml", model);
    }

    /// <summary>
    ///     The text of what comes next for <paramref name="minutes" /> minutes to pay: one minute in the
    ///     singular, more in the plural (GrandNode's resources have no plural forms: two resources).
    /// </summary>
    public static string NextResource(int minutes)
    {
        return minutes == 1 ? "PaymentInfo.NextOneMinute" : "PaymentInfo.Next";
    }

    /// <summary>The page: the invoice's QR code while it can be paid, then what became of the payment. It runs no check itself.</summary>
    [HttpGet]
    public async Task<IActionResult> Pay(string orderGuid, string k)
    {
        Private();
        if (await pages.Authorize(orderGuid, k) is not var (record, order))
            return NotFound();
        var model = await pages.PreparePage(record, order, await pages.LastInvoice(record.OrderGuid));
        return View("~/Views/SattlemePayment/Pay.cshtml", model);
    }

    /// <summary>
    ///     The page's button for a browser without JavaScript: has the invoice checked (the server's own
    ///     check, at most every few seconds per invoice, whoever asks), then shows the page again.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Check(string orderGuid, string k)
    {
        Private();
        if (await pages.Authorize(orderGuid, k) is not var (record, _))
            return NotFound();
        if (await pages.LastInvoice(record.OrderGuid) is { Final: false, InvoiceJson: not null } invoice)
            await checker.Check(invoice.Id, SattlemeDefaults.PageInterval, SattlemeDefaults.CheckTimeout);
        return RedirectToRoute(SattlemeDefaults.Route.Pay, new { orderGuid, k });
    }

    /// <summary>
    ///     A new invoice, once the last one ended unpaid (a form, with its antiforgery token): the page
    ///     again, or, when none could be made, the page with why.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> NewInvoice(string orderGuid, string k)
    {
        Private();
        if (await pages.Authorize(orderGuid, k) is not var (record, order))
            return NotFound();
        var made = await maker.MakeAgain(order);
        if (made.Invoice is not null)
            return RedirectToRoute(SattlemeDefaults.Route.Pay, new { orderGuid, k });
        var model = await pages.PreparePage(record, await orderService.GetOrderById(order.Id) ?? order,
            await pages.LastInvoice(record.OrderGuid));
        model.Refusal = messages.Refusal(made);
        return View("~/Views/SattlemePayment/Pay.cshtml", model);
    }

    /// <summary>
    ///     Asked by the page's script every few seconds: has the invoice checked (the server's own check,
    ///     at most every few seconds per invoice, whoever asks), and says where its payment is and the
    ///     page's version (the page reloads when it changed).
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Status(string orderGuid, string k)
    {
        Private();
        if (await pages.Authorize(orderGuid, k) is not var (record, order))
            return NotFound();
        var invoice = await pages.LastInvoice(record.OrderGuid);
        if (invoice is { Final: false, InvoiceJson: not null })
        {
            await checker.Check(invoice.Id, SattlemeDefaults.PageInterval, SattlemeDefaults.CheckTimeout);
            invoice = await pages.LastInvoice(record.OrderGuid);
            order = await orderService.GetOrderById(order.Id) ?? order;
        }

        var (phase, version) = pages.PrepareStatus(order, invoice);
        return Json(new { phase, version });
    }

    /// <summary>Never cached, never indexed, no referrer sent.</summary>
    private void Private()
    {
        Response.Headers.CacheControl = "no-store, no-cache, max-age=0";
        Response.Headers.Pragma = "no-cache";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        Response.Headers["Referrer-Policy"] = "no-referrer";
    }
}
