using Grand.Business.Checkout.Commands.Handlers.Orders;
using Grand.Business.Checkout.Queries.Handlers.Orders;
using Grand.Business.Checkout.Services.Orders;
using Grand.Business.Checkout.Services.Payments;
using Grand.Business.Core.Commands.Checkout.Orders;
using Grand.Business.Core.Enums.Checkout;
using Grand.Business.Core.Interfaces.Checkout.Orders;
using Grand.Business.Core.Interfaces.Checkout.Payments;
using Grand.Business.Core.Interfaces.Cms;
using Grand.Business.Core.Interfaces.Common.Configuration;
using Grand.Business.Core.Queries.Checkout.Orders;
using Grand.Business.Core.Utilities.Checkout;
using Grand.Domain.Cms;
using Grand.Domain.Customers;
using Grand.Domain.Directory;
using Grand.Domain.Localization;
using Grand.Domain.Orders;
using Grand.Domain.Payments;
using Grand.Mediator;
using Grand.SharedKernel;
using Grand.Web.Features.Models.Orders;
using Grand.Web.Models.Orders;
using LiteDB;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Payments.Sattleme.Domain;
using Payments.Sattleme.Infrastructure;
using Payments.Sattleme.Services;
using Payments.Sattleme.Tests.Support;
using GrandPaymentStatus = Grand.Domain.Payments.PaymentStatus;
using Order = Grand.Domain.Orders.Order;

namespace Payments.Sattleme.Tests;

/// <summary>The payment method as GrandNode uses it: offered or not, its fee, the order's placement and redirection, its installation, and the cancellations it holds back.</summary>
[TestClass]
public sealed class PaymentMethodTests : ShopTests
{
    private Task<T> Method<T>(Func<IPaymentProvider, Task<T>> work)
    {
        return Shop.With<IPaymentProvider, T>(work);
    }

    private Task<bool> Send(IRequest<bool> request)
    {
        return Shop.With<IMediator, bool>(mediator => mediator.Send(request));
    }

    [TestMethod]
    public async Task Is_the_plugin_s_one_payment_method()
    {
        var methods = await Shop.Ask(provider => Task.FromResult(provider.GetServices<IPaymentProvider>().ToList()));

        Assert.HasCount(1, methods);
        Assert.AreEqual(SattlemeDefaults.ProviderSystemName, methods[0].SystemName);
        Assert.AreEqual(PaymentMethodType.Redirection, methods[0].PaymentMethodType);
        Assert.AreEqual("/Plugins/Payments.Sattleme/logo.png", methods[0].LogoURL);
        Assert.AreEqual("/Admin/Sattleme/Configure", methods[0].ConfigurationUrl);
        Assert.IsFalse(await methods[0].SkipPaymentInfo());
        Assert.AreEqual(SattlemeDefaults.Route.PaymentInfo, await methods[0].GetControllerRouteName());
    }

    [TestMethod]
    public async Task GrandNode_s_payment_service_loads_the_method_alongside_its_order_calculation()
    {
        // GrandNode's PaymentService takes every IPaymentProvider, and its OrderCalculationService
        // takes the PaymentService: a method whose constructor took the calculation would be a
        // circular dependency, and the checkout would fail (CheckoutController needs both).
        var services = new ServiceCollection();
        foreach (var service in Shop.Services.Where(service => service.ServiceType != typeof(IPaymentService)
                                                               && service.ServiceType != typeof(IOrderCalculationService)))
            ((ICollection<ServiceDescriptor>)services).Add(service);
        services.AddScoped<IPaymentService, PaymentService>();
        services.AddScoped<IOrderCalculationService, OrderCalculationService>();
        var calculation = typeof(OrderCalculationService).GetConstructors().Single();
        foreach (var parameter in calculation.GetParameters().Select(parameter => parameter.ParameterType))
        {
            if (services.Any(service => service.ServiceType == parameter))
                continue;
            if (parameter.IsInterface)
                services.AddSingleton(parameter, ((Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(parameter))!).Object);
            else
                services.AddSingleton(parameter, Activator.CreateInstance(parameter)!);
        }

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var payments = scope.ServiceProvider.GetRequiredService<IPaymentService>();
        Assert.IsNotNull(payments.LoadPaymentMethodBySystemName(SattlemeDefaults.ProviderSystemName));
        Assert.IsNotNull(scope.ServiceProvider.GetRequiredService<IOrderCalculationService>());
    }

    [TestMethod]
    public async Task Is_offered_with_a_key_and_a_currency_the_SDK_converts()
    {
        Assert.IsFalse(await Method(method => method.HidePaymentMethod([])));
        Shop.Work.WorkingCurrency = Shop.Eur;
        Assert.IsFalse(await Method(method => method.HidePaymentMethod([])));
    }

    [TestMethod]
    public async Task Is_hidden_without_a_key_that_can_be_read()
    {
        await Shop.ChangeSettings(settings => settings.ProtectedIntegrationKey = "");
        Assert.IsTrue(await Method(method => method.HidePaymentMethod([])));
        await Shop.ChangeSettings(settings => settings.ProtectedIntegrationKey = "CfDJ8damaged");
        Assert.IsTrue(await Method(method => method.HidePaymentMethod([])));
    }

    [TestMethod]
    [DataRow("XAU")]
    [DataRow("ABC")]
    public async Task Is_hidden_in_a_currency_the_SDK_does_not_convert(string currency)
    {
        Shop.Work.WorkingCurrency = new Currency { CurrencyCode = currency };
        Assert.IsTrue(await Method(method => method.HidePaymentMethod([])));
    }

    [TestMethod]
    public async Task Uses_a_store_s_own_key()
    {
        var protectedKey = await Shop.With<IntegrationKeys, string>(keys => Task.FromResult(keys.Protect(SdkData.OtherKey)));
        await Shop.ChangeSettings(settings => settings.ProtectedIntegrationKey = protectedKey, Shop.Store.Id);

        await Place(Guid.NewGuid());

        Assert.AreEqual(SdkData.OtherKey, Shop.Gateway.Keys.Single());
    }

    [TestMethod]
    public async Task Charges_a_fixed_fee_in_the_customer_s_currency()
    {
        await Shop.ChangeSettings(settings => settings.AdditionalFee = 2);
        Assert.AreEqual(2, await Method(method => method.GetAdditionalHandlingFee([])));
        Shop.Work.WorkingCurrency = Shop.Eur;
        Assert.AreEqual(2.1, await Method(method => method.GetAdditionalHandlingFee([])), 1e-9, "converted from the primary currency, as GrandNode's own methods");
    }

    [TestMethod]
    public async Task Charges_a_percentage_of_the_cart_s_subtotal()
    {
        // GrandNode computes the cart's subtotal in the customer's currency (OrderCalculationService).
        Shop.Calculation.Setup(calculation => calculation.GetShoppingCartSubTotal(It.IsAny<IList<ShoppingCartItem>>(), true))
            .ReturnsAsync((0, [], 50, 40, new SortedDictionary<double, double>()));
        await Shop.ChangeSettings(settings =>
        {
            settings.AdditionalFee = 2.5;
            settings.AdditionalFeePercentage = true;
        });
        Shop.Work.WorkingCurrency = Shop.Eur;

        Assert.AreEqual(1, await Method(method => method.GetAdditionalHandlingFee([])), 1e-9);
    }

    [TestMethod]
    public async Task Charges_no_fee_by_default()
    {
        Assert.AreEqual(0, await Method(method => method.GetAdditionalHandlingFee([])));
    }

    [TestMethod]
    public async Task Makes_the_invoice_when_the_order_is_placed()
    {
        var (order, result) = await Shop.PlaceOrder();

        Assert.IsTrue(result.Success);
        Assert.AreEqual(TransactionStatus.Pending, result.NewPaymentTransactionStatus);
        Assert.AreEqual(1, Shop.Gateway.Creates);
        var invoice = (await Shop.Invoices(order!.OrderGuid)).Single();
        Assert.AreEqual(order.Id, (await Shop.With<SattlemeStore, SattlemeOrder?>(store => store.GetOrder(order.OrderGuid)))!.OrderId,
            "its record learns the order's identifier once GrandNode placed it");
        Assert.Contains(Text("Note.Created", invoice.Reference, "24,500"), await Shop.Notes(order));
    }

    [TestMethod]
    public async Task Refuses_the_order_with_a_message_when_no_invoice_can_be_made()
    {
        Shop.Gateway.Create = (_, _) => throw new GrandSattleme.Sattleme.Checkout.NetworkException("relays unreachable");
        var (order, result) = await Shop.PlaceOrder();

        Assert.IsNull(order);
        Assert.IsFalse(result.Success);
        Assert.AreEqual(English["Error.TryAgain"], result.Errors.Single());
        Assert.DoesNotContain("relays unreachable", result.Errors.Single());
    }

    [TestMethod]
    public async Task Sends_the_customer_to_the_payment_page_once_the_order_is_stored()
    {
        var (order, _) = await Placed();
        var record = (await Shop.With<SattlemeStore, SattlemeOrder?>(store => store.GetOrder(order.OrderGuid)))!;
        var payment = await Shop.Payment(order.OrderGuid);

        var url = await Method(method => method.PostRedirectPayment(payment));

        Assert.AreEqual($"/sattleme/pay/{order.OrderGuid:N}?k={record.PageToken}", url);
    }

    [TestMethod]
    public async Task Gives_the_payment_page_to_the_order_s_customer_only()
    {
        var (order, _) = await Placed();
        var payment = await Shop.Payment(order.OrderGuid);
        // GrandNode's "complete payment" link holds the payment's identifier alone: anyone may follow it.
        Shop.Work.CurrentCustomer = new Customer { Email = "someone@example.org" };

        Assert.AreEqual("", await Method(method => method.PostRedirectPayment(payment)));
    }

    [TestMethod]
    public async Task Never_refunds_captures_or_voids_by_itself()
    {
        var (order, _) = await Placed();
        var payment = await Shop.Payment(order.OrderGuid);

        Assert.IsFalse(await Method(method => method.SupportRefund()));
        Assert.IsFalse(await Method(method => method.SupportPartiallyRefund()));
        Assert.IsFalse(await Method(method => method.SupportCapture()));
        Assert.IsFalse(await Method(method => method.SupportVoid()));
        Assert.IsFalse((await Method(method => method.Refund(new RefundPaymentRequest { PaymentTransaction = payment }))).Success);
        Assert.IsFalse((await Method(method => method.Capture(payment))).Success);
        Assert.IsFalse((await Method(method => method.Void(payment))).Success);
        Assert.AreEqual(1, Shop.Gateway.Creates, "nothing asked of the SDK but the invoice");
        Assert.AreEqual(0, Shop.Gateway.Statuses);
    }

    [TestMethod]
    public async Task Describes_itself_with_the_admin_s_text_or_its_own()
    {
        Assert.AreEqual("Bitcoin", await Method(method => Task.FromResult(method.FriendlyName)));
        Assert.AreEqual(English["Checkout.Description"], await Method(method => method.Description()));

        await Shop.ChangeSettings(settings => settings.Texts =
        [
            new SattlemeCheckoutText { LanguageId = Shop.English.Id, Title = "Bitcoin (Lightning)", Description = "Pay with your wallet." },
            new SattlemeCheckoutText { LanguageId = "another", Title = "Bitcoin (autre)", Description = "Autre." }
        ]);
        Assert.AreEqual("Bitcoin (Lightning)", await Method(method => Task.FromResult(method.FriendlyName)));
        Assert.AreEqual("Pay with your wallet.", await Method(method => method.Description()));
    }

    [TestMethod]
    public async Task Shows_its_blocks_on_the_order_s_pages()
    {
        var widget = await Shop.Ask(provider => Task.FromResult(provider.GetServices<IWidgetProvider>().Single()));

        Assert.AreEqual(SattlemeDefaults.ProviderSystemName, widget.SystemName);
        CollectionAssert.AreEquivalent(new[] { "orderdetails_page_overview", "order_details_tabs" }, (await widget.GetWidgetZones()).ToList());
        Assert.AreEqual("SattlemeOrderPayment", await widget.GetPublicViewComponentName("orderdetails_page_overview"));
        Assert.AreEqual("SattlemeAdminOrder", await widget.GetPublicViewComponentName("order_details_tabs"));
        Assert.AreEqual(English["Widget.Name"], widget.FriendlyName);
    }

    [TestMethod]
    public async Task Installs_its_settings_texts_background_checks_and_blocks()
    {
        // The shop's plugin was installed as GrandNode's admin installs it.
        var texts = Shop.Database.GetCollection<TranslationResource>(nameof(TranslationResource))
            .Find(resource => resource.LanguageId == Shop.English.Id).Where(resource => resource.Name.StartsWith("plugins.payments.sattleme.", StringComparison.Ordinal))
            .ToList();
        Assert.HasCount(English.Count, texts);
        Assert.IsTrue(texts.All(resource => resource.Area == TranslationResourceArea.Plugin));
        Assert.AreEqual(English["Pay.Title"], texts.Single(resource => resource.Name == "plugins.payments.sattleme.pay.title").Value);

        var task = Shop.Tasks.All.Single(task => task.ScheduleTaskName == SattlemeDefaults.CheckTaskName);
        Assert.IsTrue(task.Enabled);
        Assert.AreEqual(1, task.TimeInterval, "every minute");
        Assert.IsFalse(task.StopOnError);

        var widgets = await Shop.With<ISettingService, WidgetSettings>(settings => settings.LoadSetting<WidgetSettings>());
        Assert.Contains(SattlemeDefaults.ProviderSystemName, widgets.ActiveWidgetSystemNames);
        var settings = await Shop.With<ISettingService, SattlemePaymentSettings>(service => service.LoadSetting<SattlemePaymentSettings>());
        Assert.AreEqual(15, settings.MinutesToPay);

        var indexes = Shop.Database.GetCollection("$indexes").FindAll()
            .Select(index => index["collection"].AsString + ":" + index["expression"].AsString).ToList();
        Assert.Contains("SattlemeInvoice:$.OrderGuid", indexes);
        Assert.Contains("SattlemeInvoice:$.NextCheckOnUtc", indexes);
        Assert.Contains("SattlemeOrder:$.CustomerId", indexes);
    }

    [TestMethod]
    public async Task Installs_its_texts_in_each_language_of_the_shop_and_in_a_language_added_later()
    {
        var french = new Language { Name = "Français", LanguageCulture = "fr-CH", UniqueSeoCode = "fr", Published = true };
        await Shop.RunAsync(provider => provider.GetRequiredService<Grand.Business.Core.Interfaces.Common.Localization.ILanguageService>().InsertLanguage(french));

        var title = await Shop.With<Grand.Business.Core.Interfaces.Common.Localization.ITranslationService, string>(translations =>
            Task.FromResult(translations.GetResource("Plugins.Payments.Sattleme.Pay.Title", french.Id)));
        Assert.AreEqual(PluginTexts.Pack("fr")["Plugins.Payments.Sattleme.Pay.Title"], title);
    }

    [TestMethod]
    public async Task Stays_installed_while_a_payment_may_still_come()
    {
        await Placed();

        var refused = await Assert.ThrowsExactlyAsync<GrandException>(() => Shop.RunAsync(provider => Shop.Plugin(provider).Uninstall()));

        Assert.AreEqual(Text("Uninstall.PendingOne", 1), refused.Message, "one invoice, in the singular");
        Assert.IsTrue(Shop.Database.CollectionExists(nameof(SattlemeInvoice)));
        await Placed();
        refused = await Assert.ThrowsExactlyAsync<GrandException>(() => Shop.RunAsync(provider => Shop.Plugin(provider).Uninstall()));
        Assert.AreEqual(Text("Uninstall.Pending", 2), refused.Message);
        Assert.IsTrue(Shop.Tasks.All.Any(task => task.ScheduleTaskName == SattlemeDefaults.CheckTaskName));
    }

    [TestMethod]
    public async Task Uninstalls_everything_it_installed()
    {
        var (order, invoice) = await Placed();
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Expired());
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        await Check(invoice.Id);

        await Shop.RunAsync(provider => Shop.Plugin(provider).Uninstall());

        Assert.AreEqual(0, Shop.Database.GetCollection<TranslationResource>(nameof(TranslationResource))
            .Count(resource => resource.Name.StartsWith("plugins.payments.sattleme.")));
        Assert.IsFalse(Shop.Tasks.All.Any(task => task.ScheduleTaskName == SattlemeDefaults.CheckTaskName));
        var widgets = await Shop.With<ISettingService, WidgetSettings>(settings => settings.LoadSetting<WidgetSettings>());
        Assert.DoesNotContain(SattlemeDefaults.ProviderSystemName, widgets.ActiveWidgetSystemNames);
        Assert.AreEqual(0, Shop.Database.GetCollection("Setting").Count(Query.EQ("Name", "sattlemepaymentsettings")));
        Assert.IsFalse(Shop.Database.CollectionExists(nameof(SattlemeInvoice)));
        Assert.IsFalse(Shop.Database.CollectionExists(nameof(SattlemeOrder)));
        Assert.IsNotNull(await Shop.Order(order.OrderGuid), "GrandNode's orders stay");
    }

    [TestMethod]
    public async Task Keeps_an_order_from_being_cancelled_while_its_invoice_can_be_paid()
    {
        var (order, _) = await Placed();

        Assert.IsFalse(await Send(new CanCancelOrderQuery { Order = order }), "the admin's Cancel button is refused");
        Assert.IsFalse(await Send(new CancelOrderCommand { Order = order, NotifyCustomer = true }));

        var stored = await Shop.Order(order.OrderGuid);
        Assert.AreEqual((int)OrderStatusSystem.Pending, stored.OrderStatusId);
        Assert.Contains(English["Note.KeptFromCancellation"], await Shop.Notes(order));
        Shop.Payments.Verify(payments => payments.CancelPayment(It.IsAny<PaymentTransaction>()), Times.Never);
    }

    [TestMethod]
    public async Task Keeps_an_order_from_being_cancelled_while_its_payment_is_being_confirmed()
    {
        var (order, invoice) = await Placed();
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Unconfirmed(24_500, 1));
        Shop.Time.Advance(TimeSpan.FromMinutes(30));
        await Check(invoice.Id);

        Assert.IsFalse(await Send(new CancelOrderCommand { Order = await Shop.Order(order.OrderGuid) }));
        Assert.AreEqual((int)OrderStatusSystem.Pending, (await Shop.Order(order.OrderGuid)).OrderStatusId);
    }

    [TestMethod]
    public async Task GrandNode_s_task_does_not_cancel_an_order_whose_invoice_can_be_paid()
    {
        // OrderService.CancelExpiredOrders, which the task "Cancel unpaid and pending orders" runs.
        var (order, _) = await Placed();
        var other = await Shop.ChangeOrder((await Shop.AddOrder()).OrderGuid, stored => stored.PaymentMethodSystemName = "Payments.CashOnDelivery");

        await Shop.RunAsync(provider => provider.GetRequiredService<IOrderService>().CancelExpiredOrders(Shop.Time.UtcNow.AddDays(1)));

        Assert.AreEqual((int)OrderStatusSystem.Pending, (await Shop.Order(order.OrderGuid)).OrderStatusId);
        Assert.AreEqual((int)OrderStatusSystem.Cancelled, (await Shop.Order(other.OrderGuid)).OrderStatusId);
    }

    [TestMethod]
    public async Task Lets_an_order_be_cancelled_once_its_invoice_ended_unpaid()
    {
        var (order, invoice) = await Placed();
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Expired());
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        await Check(invoice.Id);

        Assert.IsTrue(await Send(new CanCancelOrderQuery { Order = await Shop.Order(order.OrderGuid) }));
        Assert.IsTrue(await Send(new CancelOrderCommand { Order = await Shop.Order(order.OrderGuid) }));

        Assert.AreEqual((int)OrderStatusSystem.Cancelled, (await Shop.Order(order.OrderGuid)).OrderStatusId);
        Shop.Payments.Verify(payments => payments.CancelPayment(It.Is<PaymentTransaction>(payment => payment.OrderGuid == order.OrderGuid)), Times.Once);
    }

    /// <summary>An order whose invoice ended underpaid: 5 000 of 24 500 sats came, in the merchant's wallet.</summary>
    private async Task<Order> EndedUnderpaid()
    {
        var (order, invoice) = await Placed();
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.OpenWithRest(invoice.ExpiresAt, 5_000, 19_500));
        await Check(invoice.Id);
        Assert.AreEqual("Note.KeptFromCancellation", await Shop.With<CancelOrderGuard, string?>(guard => guard.Refusal(order, false)));
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Expired(5_000));
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        await Check(invoice.Id);
        var stored = await Stored(invoice.Id);
        Assert.IsTrue(stored.Final);
        Assert.IsFalse(PaymentRules.MayBePaid(stored));
        return await Shop.Order(order.OrderGuid);
    }

    /// <summary>The request being served is a page of <paramref name="area" /> (null: of the shop; none: no request).</summary>
    private void Asked(string? area, bool request = true)
    {
        var context = request ? new DefaultHttpContext() : null;
        if (context is not null && area is not null)
            context.Request.RouteValues["area"] = area;
        Shop.Provider.GetRequiredService<IHttpContextAccessor>().HttpContext = context;
    }

    [TestMethod]
    public async Task Keeps_the_customer_and_GrandNode_s_task_from_cancelling_an_order_once_an_underpayment_reached_the_wallet()
    {
        var order = await EndedUnderpaid();

        Asked(null);
        Assert.IsFalse(await Send(new CancelOrderCommand { Order = order, NotifyCustomer = true, NotifyStoreOwner = true }), "the customer's Cancel order");
        Assert.Contains(English["Note.KeptFromCancellationReceived"], await Shop.Notes(order));
        Asked(null, request: false);
        await Shop.RunAsync(provider => provider.GetRequiredService<IOrderService>().CancelExpiredOrders(Shop.Time.UtcNow.AddDays(1)));
        Assert.AreEqual((int)OrderStatusSystem.Pending, (await Shop.Order(order.OrderGuid)).OrderStatusId, "the task");
        Shop.Payments.Verify(payments => payments.CancelPayment(It.IsAny<PaymentTransaction>()), Times.Never);

        // The merchant settles it: the admin's (or the store manager's) Cancel goes through.
        Asked("Admin");
        Assert.IsTrue(await Send(new CanCancelOrderQuery { Order = await Shop.Order(order.OrderGuid) }), "the admin's Cancel button");
        Assert.IsTrue(await Send(new CancelOrderCommand { Order = await Shop.Order(order.OrderGuid), NotifyCustomer = true }));
        Assert.AreEqual((int)OrderStatusSystem.Cancelled, (await Shop.Order(order.OrderGuid)).OrderStatusId);
    }

    [TestMethod]
    public async Task Lets_the_store_manager_cancel_an_order_something_came_for()
    {
        var order = await EndedUnderpaid();
        Asked("Store");
        Assert.IsTrue(await Send(new CancelOrderCommand { Order = order, NotifyCustomer = true }));
        Assert.AreEqual((int)OrderStatusSystem.Cancelled, (await Shop.Order(order.OrderGuid)).OrderStatusId);
    }

    [TestMethod]
    public async Task Keeps_GrandNode_s_task_from_cancelling_an_order_paid_at_another_total()
    {
        // Paid in full in Lightning (no received), then left pending: the order owed another amount.
        var (order, invoice) = await Placed();
        await Shop.ChangeOrder(order.OrderGuid, stored => stored.OrderTotal = 30);
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.PaidLightning());
        await Check(invoice.Id);
        Assert.IsTrue((await Stored(invoice.Id)).Final);
        Assert.AreEqual(GrandPaymentStatus.Pending, (await Shop.Order(order.OrderGuid)).PaymentStatusId);

        Asked(null, request: false);
        await Shop.RunAsync(provider => provider.GetRequiredService<IOrderService>().CancelExpiredOrders(Shop.Time.UtcNow.AddDays(1)));
        Assert.AreEqual((int)OrderStatusSystem.Pending, (await Shop.Order(order.OrderGuid)).OrderStatusId);
        Assert.Contains(English["Note.KeptFromCancellationReceived"], await Shop.Notes(order));
    }

    private Task<OrderDetailsModel> OrderPage(Order order)
    {
        return Shop.With<IMediator, OrderDetailsModel>(mediator => mediator.Send(new GetOrderDetails { Order = order }));
    }

    [TestMethod]
    public async Task Offers_no_cancel_order_on_the_customer_s_order_page_whenever_the_guard_refuses_it()
    {
        var (order, invoice) = await Placed();
        Assert.IsFalse((await OrderPage(order)).UserCanCancelUnpaidOrder, "its invoice can be paid");

        var underpaid = await EndedUnderpaid();
        Assert.IsFalse((await OrderPage(underpaid)).UserCanCancelUnpaidOrder, "an underpayment reached the wallet");

        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Expired());
        await Check(invoice.Id);
        Assert.IsTrue((await OrderPage(await Shop.Order(order.OrderGuid))).UserCanCancelUnpaidOrder, "ended with nothing received");
        var other = await Shop.ChangeOrder((await Shop.AddOrder()).OrderGuid, stored => stored.PaymentMethodSystemName = "Payments.CashOnDelivery");
        Assert.IsTrue((await OrderPage(other)).UserCanCancelUnpaidOrder, "another method's order");
    }

    [TestMethod]
    public void Wraps_the_order_page_s_handler_only_when_GrandNode_registered_the_one_it_knows()
    {
        var services = new ServiceCollection();
        Assert.IsFalse(CancelOrderGuard.RegisterOrderDetails(services), "none registered");
        services.AddTransient<IRequestHandler<GetOrderDetails, OrderDetailsModel>, GetOrderDetailsHandler>();
        Assert.IsTrue(CancelOrderGuard.RegisterOrderDetails(services));
        Assert.IsTrue(CancelOrderGuard.RegisterOrderDetails(services), "registered twice: wrapped once");
        Assert.AreEqual(typeof(GuardedOrderDetailsHandler<GetOrderDetails, OrderDetailsModel, GetOrderDetailsHandler>),
            services.Last(service => service.ServiceType == typeof(IRequestHandler<GetOrderDetails, OrderDetailsModel>)).ImplementationType);
        Assert.AreEqual(1, services.Count(service => service.ImplementationType == typeof(GuardedOrderDetailsHandler<GetOrderDetails, OrderDetailsModel, GetOrderDetailsHandler>)));
        Assert.AreEqual("Grand.Web.Features.Models.Orders.GetOrderDetails", typeof(GetOrderDetails).FullName, "the stand-in has Grand.Web's name");
        Assert.AreEqual("Grand.Web.Models.Orders.OrderDetailsModel", typeof(OrderDetailsModel).FullName, "the stand-in has Grand.Web's name");
    }

    [TestMethod]
    public async Task Cancels_its_payment_with_the_order()
    {
        var (order, _) = await Placed();
        var payment = await Shop.Payment(order.OrderGuid);

        await Shop.RunAsync(provider => provider.GetRequiredService<IPaymentProvider>().CancelPayment(payment));

        Assert.AreEqual(TransactionStatus.Canceled, (await Shop.Payment(order.OrderGuid)).TransactionStatus);
    }

    [TestMethod]
    public async Task Offers_to_complete_the_payment_while_the_order_waits_for_it()
    {
        var (order, _) = await Placed();
        var payment = await Shop.Payment(order.OrderGuid);
        Assert.IsTrue(await Method(method => method.CanRePostRedirectPayment(payment)));
        Shop.Time.Advance(TimeSpan.FromMinutes(16));
        Assert.IsTrue(await Method(method => method.CanRePostRedirectPayment(payment)), "its time over, its final status being checked");

        await Shop.ChangeOrder(order.OrderGuid, stored => stored.PaymentStatusId = GrandPaymentStatus.Paid);
        Assert.IsFalse(await Method(method => method.CanRePostRedirectPayment(payment)));
        await Shop.ChangeOrder(order.OrderGuid, stored =>
        {
            stored.PaymentStatusId = GrandPaymentStatus.Pending;
            stored.OrderStatusId = (int)OrderStatusSystem.Cancelled;
        });
        Assert.IsFalse(await Method(method => method.CanRePostRedirectPayment(payment)));
    }

    [TestMethod]
    public async Task Offers_to_complete_the_payment_only_where_the_payment_page_lets_the_customer_pay()
    {
        var (order, invoice) = await Placed();
        var payment = await Shop.Payment(order.OrderGuid);
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Unconfirmed(24_500, 1));
        await Check(invoice.Id);
        Assert.IsFalse(await Method(method => method.CanRePostRedirectPayment(payment)), "being confirmed");

        var underpaid = await EndedUnderpaid();
        Assert.IsFalse(await Method(async method => await method.CanRePostRedirectPayment(await Shop.Payment(underpaid.OrderGuid))),
            "an underpayment ended: no new invoice");

        var (unpaid, last) = await Placed();
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Expired());
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        await Check(last.Id);
        Assert.IsTrue(await Method(async method => await method.CanRePostRedirectPayment(await Shop.Payment(unpaid.OrderGuid))),
            "ended with nothing received: a new invoice to get");
    }

    [TestMethod]
    public async Task Leaves_the_orders_of_other_payment_methods_alone()
    {
        var other = await Shop.ChangeOrder((await Shop.AddOrder()).OrderGuid, stored => stored.PaymentMethodSystemName = "Payments.CashOnDelivery");

        Assert.IsTrue(await Send(new CanCancelOrderQuery { Order = other }));
        Assert.IsTrue(await Send(new CancelOrderCommand { Order = other }));
        Assert.AreEqual((int)OrderStatusSystem.Cancelled, (await Shop.Order(other.OrderGuid)).OrderStatusId);
    }

    [TestMethod]
    public async Task Wraps_GrandNode_s_cancellation_handlers_whatever_order_its_assembly_is_scanned_in()
    {
        // GrandNode's mediator scans every assembly it loads, the plugin's included: no guard comes from that scan.
        var scanned = new ServiceCollection().AddGrandMediator(typeof(StartupApplication).Assembly);
        Assert.IsFalse(scanned.Any(service => service.ServiceType == typeof(IRequestHandler<CancelOrderCommand, bool>)));
        Assert.IsFalse(scanned.Any(service => service.ServiceType == typeof(IRequestHandler<CanCancelOrderQuery, bool>)));
        Assert.IsTrue(scanned.Any(service => service.ImplementationType == typeof(PluginEvents)));

        // Scanned first or last, GrandNode's handlers are those the plugin's registration wraps.
        foreach (var assemblies in new[] {
                     new[] { typeof(StartupApplication).Assembly, typeof(CancelOrderCommandHandler).Assembly },
                     new[] { typeof(CancelOrderCommandHandler).Assembly, typeof(StartupApplication).Assembly }
                 })
        {
            var services = new ServiceCollection().AddGrandMediator(assemblies);
            Assert.IsTrue(CancelOrderGuard.Register(services));
            Assert.AreEqual(typeof(GuardedCancelOrderCommandHandler<CancelOrderCommandHandler>),
                services.Last(service => service.ServiceType == typeof(IRequestHandler<CancelOrderCommand, bool>)).ImplementationType);
            Assert.AreEqual(typeof(GuardedCanCancelOrderQueryHandler<CanCancelOrderQueryHandler>),
                services.Last(service => service.ServiceType == typeof(IRequestHandler<CanCancelOrderQuery, bool>)).ImplementationType);
            Assert.IsTrue(CancelOrderGuard.Register(services), "registered twice: wrapped once");
            Assert.AreEqual(1, services.Count(service => service.ImplementationType == typeof(GuardedCancelOrderCommandHandler<CancelOrderCommandHandler>)));
        }

        var handler = await Shop.Ask(provider => Task.FromResult(provider.GetRequiredService<IRequestHandler<CancelOrderCommand, bool>>()));
        Assert.IsInstanceOfType<GuardedCancelOrderCommandHandler<CancelOrderCommandHandler>>(handler);
    }
}
