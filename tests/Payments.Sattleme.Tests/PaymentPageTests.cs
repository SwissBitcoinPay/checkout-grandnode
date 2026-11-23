using Grand.Domain.Orders;
using Grand.Web.Common.Filters;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Payments.Sattleme.Controllers;
using Payments.Sattleme.Domain;
using Payments.Sattleme.Models;
using Payments.Sattleme.Services;
using Payments.Sattleme.Tests.Support;
using System.Reflection;
using System.Text.Json;
using Order = Grand.Domain.Orders.Order;

namespace Payments.Sattleme.Tests;

/// <summary>The payment page's requests: who may open it, what it does, and what it answers.</summary>
[TestClass]
public sealed class PaymentPageTests : ShopTests
{
    private SattlemeInvoice _invoice = null!;
    private Order _order = null!;
    private SattlemeOrder _record = null!;

    [TestInitialize]
    public async Task PlaceAnOrder()
    {
        (_order, _invoice) = await Placed();
        _record = (await Shop.With<SattlemeStore, SattlemeOrder?>(store => store.GetOrder(_order.OrderGuid)))!;
    }

    private string Guid => _order.OrderGuid.ToString("N");

    /// <summary>A request to the page's controller, in a request of its own; with the response's headers.</summary>
    private async Task<(IActionResult Result, IHeaderDictionary Headers)> Request(Func<SattlemePaymentController, Task<IActionResult>> action)
    {
        return await Shop.Ask(async provider =>
        {
            var context = new DefaultHttpContext { RequestServices = provider };
            var controller = ActivatorUtilities.CreateInstance<SattlemePaymentController>(provider);
            controller.ControllerContext = new ControllerContext { HttpContext = context };
            controller.TempData = new TempDataDictionary(context, Mock.Of<ITempDataProvider>());
            controller.Url = Mock.Of<IUrlHelper>();
            var result = await action(controller);
            return (result, context.Response.Headers);
        });
    }

    private static PaymentPageModel PageOf(IActionResult result)
    {
        var view = result as ViewResult;
        Assert.IsNotNull(view, result.GetType().Name);
        Assert.AreEqual("~/Views/SattlemePayment/Pay.cshtml", view.ViewName);
        return (PaymentPageModel)view.Model!;
    }

    [TestMethod]
    public async Task Shows_the_invoice_with_the_page_s_secret()
    {
        var (result, headers) = await Request(controller => controller.Pay(Guid, _record.PageToken));

        var page = PageOf(result);
        Assert.AreEqual("open", page.Phase);
        Assert.StartsWith("bitcoin:", page.Uri!);
        Assert.AreEqual("no-store, no-cache, max-age=0", headers.CacheControl.ToString());
        Assert.AreEqual("noindex, nofollow", headers["X-Robots-Tag"].ToString());
        Assert.AreEqual("no-referrer", headers["Referrer-Policy"].ToString());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("0000000000000000000000000000000000000000000000000000000000000000")]
    [DataRow("short")]
    public async Task Refuses_any_other_secret(string token)
    {
        Assert.IsInstanceOfType<NotFoundResult>((await Request(controller => controller.Pay(Guid, token))).Result);
        Assert.IsInstanceOfType<NotFoundResult>((await Request(controller => controller.Status(Guid, token))).Result);
        Assert.IsInstanceOfType<NotFoundResult>((await Request(controller => controller.Check(Guid, token))).Result);
        Assert.IsInstanceOfType<NotFoundResult>((await Request(controller => controller.NewInvoice(Guid, token))).Result);
        Assert.IsInstanceOfType<NotFoundResult>((await Request(controller => controller.Pay(Guid, _record.PageToken.ToUpperInvariant()))).Result);
        Assert.AreEqual(0, Shop.Gateway.Statuses);
    }

    [TestMethod]
    public async Task Refuses_the_secret_of_another_order()
    {
        var (other, _) = await Placed();

        Assert.IsInstanceOfType<NotFoundResult>((await Request(controller => controller.Pay(other.OrderGuid.ToString("N"), _record.PageToken))).Result);
        Assert.IsInstanceOfType<NotFoundResult>((await Request(controller => controller.Pay(_order.Id, _record.PageToken))).Result, "never by the order's identifier");
        Assert.IsInstanceOfType<NotFoundResult>((await Request(controller => controller.Pay(_order.OrderNumber.ToString(CultureInfo.InvariantCulture), _record.PageToken))).Result);
    }

    [TestMethod]
    public async Task Refuses_an_order_of_another_payment_method_or_deleted()
    {
        await Shop.ChangeOrder(_order.OrderGuid, order => order.PaymentMethodSystemName = "Payments.CashOnDelivery");
        Assert.IsInstanceOfType<NotFoundResult>((await Request(controller => controller.Pay(Guid, _record.PageToken))).Result);
        await Shop.ChangeOrder(_order.OrderGuid, order =>
        {
            order.PaymentMethodSystemName = SattlemeDefaults.ProviderSystemName;
            order.Deleted = true;
        });
        Assert.IsInstanceOfType<NotFoundResult>((await Request(controller => controller.Pay(Guid, _record.PageToken))).Result);
    }

    [TestMethod]
    public async Task Compares_the_secret_in_constant_time()
    {
        Assert.IsTrue(PaymentPages.SameSecret("abc", "abc"));
        Assert.IsFalse(PaymentPages.SameSecret("abc", "abd"));
        Assert.IsFalse(PaymentPages.SameSecret("abc", "abcd"));
        Assert.IsFalse(PaymentPages.SameSecret("", ""));
        Assert.IsFalse(PaymentPages.SameSecret(null, null));
        var source = await File.ReadAllTextAsync(Repository.File("src", "Payments.Sattleme", "Services", "PaymentPages.cs"));
        Assert.Contains("CryptographicOperations.FixedTimeEquals", source);
    }

    [TestMethod]
    public async Task Shows_the_page_without_checking_the_payment()
    {
        await Request(controller => controller.Pay(Guid, _record.PageToken));

        Assert.AreEqual(0, Shop.Gateway.Statuses, "only the script's status and the button check");
    }

    [TestMethod]
    public async Task Without_JavaScript_a_button_checks_again_then_shows_the_page()
    {
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.PaidLightning());
        var (result, headers) = await Request(controller => controller.Check(Guid, _record.PageToken));

        var redirect = result as RedirectToRouteResult;
        Assert.IsNotNull(redirect);
        Assert.AreEqual(SattlemeDefaults.Route.Pay, redirect.RouteName);
        Assert.AreEqual(Guid, redirect.RouteValues!["orderGuid"]);
        Assert.AreEqual(_record.PageToken, redirect.RouteValues["k"]);
        Assert.AreEqual(1, Shop.Gateway.Statuses);
        Assert.AreEqual(Grand.Domain.Payments.PaymentStatus.Paid, (await Shop.Order(_order.OrderGuid)).PaymentStatusId);
        Assert.AreEqual("no-referrer", headers["Referrer-Policy"].ToString());
        Assert.AreEqual("paid", PageOf((await Request(controller => controller.Pay(Guid, _record.PageToken))).Result).Phase);
    }

    [TestMethod]
    public async Task The_status_says_where_the_payment_is_and_the_page_s_version()
    {
        var (result, headers) = await Request(controller => controller.Status(Guid, _record.PageToken));

        var json = JsonSerializer.Serialize(((JsonResult)result).Value);
        using var document = JsonDocument.Parse(json);
        Assert.AreEqual("open", document.RootElement.GetProperty("phase").GetString());
        var version = document.RootElement.GetProperty("version").GetString();
        Assert.IsFalse(string.IsNullOrEmpty(version));
        Assert.AreEqual(2, document.RootElement.EnumerateObject().Count(), "nothing else: no amount, no address, no reference");
        Assert.AreEqual("no-store, no-cache, max-age=0", headers.CacheControl.ToString());

        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.PaidLightning());
        Shop.Time.Advance(SattlemeDefaults.PageInterval);
        var paid = JsonSerializer.Serialize(((JsonResult)(await Request(controller => controller.Status(Guid, _record.PageToken))).Result).Value);
        using var after = JsonDocument.Parse(paid);
        Assert.AreEqual("paid", after.RootElement.GetProperty("phase").GetString());
        Assert.AreNotEqual(version, after.RootElement.GetProperty("version").GetString());
    }

    [TestMethod]
    public async Task The_status_checks_at_most_every_few_seconds_whoever_asks()
    {
        for (var i = 0; i < 5; i++)
            await Request(controller => controller.Status(Guid, _record.PageToken));
        Assert.AreEqual(1, Shop.Gateway.Statuses);

        Shop.Time.Advance(SattlemeDefaults.PageInterval);
        await Request(controller => controller.Status(Guid, _record.PageToken));
        await Request(controller => controller.Check(Guid, _record.PageToken));
        Assert.AreEqual(2, Shop.Gateway.Statuses);
    }

    [TestMethod]
    public async Task Gives_a_new_invoice_once_the_last_one_ended_unpaid()
    {
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Expired());
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        await Check(_invoice.Id);
        Assert.IsTrue(PageOf((await Request(controller => controller.Pay(Guid, _record.PageToken))).Result).CanMakeNew);

        var (result, _) = await Request(controller => controller.NewInvoice(Guid, _record.PageToken));

        Assert.IsInstanceOfType<RedirectToRouteResult>(result);
        Assert.AreEqual(2, Shop.Gateway.Creates);
        var page = PageOf((await Request(controller => controller.Pay(Guid, _record.PageToken))).Result);
        Assert.AreEqual("open", page.Phase);
        Assert.IsFalse(page.CanMakeNew);
    }

    [TestMethod]
    public async Task Asked_for_a_new_invoice_while_one_may_be_paid_shows_that_one()
    {
        var (result, _) = await Request(controller => controller.NewInvoice(Guid, _record.PageToken));

        Assert.IsInstanceOfType<RedirectToRouteResult>(result);
        Assert.AreEqual(1, Shop.Gateway.Creates);
    }

    [TestMethod]
    public async Task Refuses_a_new_invoice_while_one_of_another_amount_may_be_paid_and_says_until_when()
    {
        await Shop.ChangeOrder(_order.OrderGuid, order => order.OrderTotal = 30);
        var (result, _) = await Request(controller => controller.NewInvoice(Guid, _record.PageToken));

        var page = PageOf(result);
        var until = DateTimeOffset.FromUnixTimeSeconds(_invoice.ExpiresAt + SattlemeDefaults.GraceSeconds).UtcDateTime.ToString("t", CultureInfo.CurrentCulture);
        Assert.AreEqual(string.Format(CultureInfo.CurrentCulture, English["Error.Pending"], until), page.Refusal);
        Assert.AreEqual(1, Shop.Gateway.Creates);
    }

    [TestMethod]
    public void Changes_state_only_through_a_form_with_its_antiforgery_token()
    {
        var type = typeof(SattlemePaymentController);
        Assert.IsNotNull(type.GetCustomAttribute<AutoValidateAntiforgeryTokenAttribute>());
        Assert.IsNotNull(type.GetCustomAttribute<PublicStoreAttribute>(), "GrandNode's access to the public store");
        Assert.IsNotNull(type.GetCustomAttribute<ClosedStoreAttribute>(), "a closed store stays closed");
        Assert.IsNotNull(type.GetMethod(nameof(SattlemePaymentController.Check))!.GetCustomAttribute<HttpPostAttribute>());
        Assert.IsNotNull(type.GetMethod(nameof(SattlemePaymentController.NewInvoice))!.GetCustomAttribute<HttpPostAttribute>());
        Assert.IsNotNull(type.GetMethod(nameof(SattlemePaymentController.Pay))!.GetCustomAttribute<HttpGetAttribute>());
        Assert.IsNotNull(type.GetMethod(nameof(SattlemePaymentController.Status))!.GetCustomAttribute<HttpGetAttribute>());
    }

    [TestMethod]
    public async Task The_order_s_page_links_to_the_payment_page_with_its_secret()
    {
        var model = await Shop.With<PaymentPages, OrderPaymentModel>(async pages =>
            pages.PrepareOrderPayment(_record, await Shop.Order(_order.OrderGuid), _invoice));

        Assert.AreEqual($"/sattleme/pay/{Guid}?k={_record.PageToken}", model.PayUrl);
        Assert.AreEqual("open", model.Phase);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(_invoice.ExpiresAt).UtcDateTime.ToString("t", CultureInfo.CurrentCulture), model.Until);
    }

    [TestMethod]
    public async Task The_order_s_page_shows_its_block_to_its_customer_only()
    {
        async Task<IViewComponentResult> Invoke(string zone, object? data)
        {
            return await Shop.Ask(provider => ActivatorUtilities.CreateInstance<Payments.Sattleme.Components.OrderPaymentViewComponent>(provider)
                .InvokeAsync(zone, data));
        }

        Assert.IsInstanceOfType<Microsoft.AspNetCore.Mvc.ViewComponents.ViewViewComponentResult>(await Invoke(SattlemeDefaults.OrderDetailsZone, _order.Id));
        Assert.IsInstanceOfType<Microsoft.AspNetCore.Mvc.ViewComponents.ContentViewComponentResult>(await Invoke("home_page_top", _order.Id));
        Shop.Work.CurrentCustomer = new Grand.Domain.Customers.Customer { Email = "someone@example.org" };
        Assert.IsInstanceOfType<Microsoft.AspNetCore.Mvc.ViewComponents.ContentViewComponentResult>(await Invoke(SattlemeDefaults.OrderDetailsZone, _order.Id));
    }

    [TestMethod]
    public async Task The_admin_s_order_page_shows_the_tab_of_the_order_s_invoices()
    {
        async Task<IViewComponentResult> Invoke(object? data)
        {
            return await Shop.Ask(provider => ActivatorUtilities.CreateInstance<Payments.Sattleme.Components.AdminOrderViewComponent>(provider)
                .InvokeAsync(SattlemeDefaults.AdminOrderTabsZone, data));
        }

        var shown = await Invoke(new { Id = _order.Id, OrderStatusId = (int)OrderStatusSystem.Pending });
        var view = shown as Microsoft.AspNetCore.Mvc.ViewComponents.ViewViewComponentResult;
        Assert.IsNotNull(view);
        Assert.HasCount(1, ((AdminOrderPaymentModel)view.ViewData!.Model!).Invoices);
        var other = await Shop.ChangeOrder((await Shop.AddOrder()).OrderGuid, order => order.PaymentMethodSystemName = "Payments.CashOnDelivery");
        Assert.IsInstanceOfType<Microsoft.AspNetCore.Mvc.ViewComponents.ContentViewComponentResult>(await Invoke(new { other.Id }));
        Assert.IsNull(Payments.Sattleme.Components.AdminOrderViewComponent.OrderIdOf(null));
    }
}
