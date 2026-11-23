using Grand.Business.Core.Enums.Checkout;
using Grand.Business.Core.Interfaces.Checkout.Orders;
using Grand.Business.Core.Interfaces.Checkout.Payments;
using Grand.Business.Core.Interfaces.Common.Directory;
using Grand.Business.Core.Utilities.Checkout;
using Grand.Domain.Orders;
using Grand.Domain.Payments;
using Grand.Infrastructure;
using GrandSattleme.Sattleme.Checkout;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Payments.Sattleme.Services;

namespace Payments.Sattleme;

/// <summary>
///     The payment method (GrandNode's IPaymentProvider): a redirection method (PaymentMethodType.Redirection,
///     as GrandNode's Stripe Checkout). The invoice is made when the order is placed (ProcessPayment,
///     before GrandNode stores the order: a refusal lets the customer choose another method), then
///     GrandNode sends the customer to the plugin's payment page (CheckoutController.CompleteRedirectionPayment,
///     which asks PostRedirectPayment where). Only the plugin's checks mark the order paid
///     (PaymentChecker); refunds are never automatic.
/// </summary>
public class SattlemePaymentProvider(
    SattlemePaymentSettings settings,
    IContextAccessor contextAccessor,
    IHttpContextAccessor httpContextAccessor,
    LinkGenerator linkGenerator,
    IOrderService orderService,
    IPaymentTransactionService paymentTransactionService,
    IServiceProvider services,
    ICurrencyService currencyService,
    IntegrationKeys keys,
    InvoiceMaker maker,
    SattlemeStore store,
    CheckoutTexts texts,
    CustomerMessages messages,
    TimeProvider time) : IPaymentProvider
{
    /// <inheritdoc />
    public string ConfigurationUrl => SattlemeDefaults.ConfigurationUrl;

    /// <inheritdoc />
    public string SystemName => SattlemeDefaults.ProviderSystemName;

    /// <inheritdoc />
    public string FriendlyName => texts.Title(settings, contextAccessor.WorkContext?.WorkingLanguage?.Id);

    /// <inheritdoc />
    public int Priority => settings.DisplayOrder;

    /// <inheritdoc />
    public IList<string> LimitedToStores => [];

    /// <inheritdoc />
    public IList<string> LimitedToGroups => [];

    /// <inheritdoc />
    public PaymentMethodType PaymentMethodType => PaymentMethodType.Redirection;

    /// <inheritdoc />
    public string LogoURL => "/Plugins/" + SattlemeDefaults.ProviderSystemName + "/logo.png";

    /// <inheritdoc />
    public Task<PaymentTransaction> InitPaymentTransaction()
    {
        return Task.FromResult<PaymentTransaction>(null!);
    }

    /// <summary>
    ///     Makes the order's invoice, before GrandNode stores the order: when none can be made, the order
    ///     is not placed, and the customer is told why.
    /// </summary>
    public async Task<ProcessPaymentResult> ProcessPayment(PaymentTransaction paymentTransaction)
    {
        ArgumentNullException.ThrowIfNull(paymentTransaction);
        var result = new ProcessPaymentResult { NewPaymentTransactionStatus = TransactionStatus.Pending };
        var made = await maker.MakeForPlacement(paymentTransaction);
        if (made.Invoice is null)
            result.AddError(messages.Refusal(made));
        return result;
    }

    /// <inheritdoc />
    public Task PostProcessPayment(PaymentTransaction paymentTransaction)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Where GrandNode sends the customer once the order is placed (or from the order's "Complete
    ///     payment"): the payment page, with the secret of its link. Only to the order's customer: GrandNode
    ///     asks it from a link that holds the payment's identifier alone
    ///     (CheckoutController.CompleteRedirectionPayment); anyone else gets GrandNode's own pages.
    /// </summary>
    public async Task<string> PostRedirectPayment(PaymentTransaction paymentTransaction)
    {
        ArgumentNullException.ThrowIfNull(paymentTransaction);
        var order = await orderService.GetOrderByGuid(paymentTransaction.OrderGuid);
        if (order is null || order.Deleted)
            return "";
        await store.SetOrderId(order.OrderGuid, order.Id);
        var record = await store.GetOrder(order.OrderGuid);
        var customer = contextAccessor.WorkContext?.CurrentCustomer;
        if (record is null || customer is null || (customer.Id != order.CustomerId && customer.Id != order.OwnerId))
            return "";
        return PayUrl(order.OrderGuid, record.PageToken);
    }

    /// <summary>
    ///     Hidden at checkout without a key the plugin can read for the store, or in a currency the SDK does
    ///     not convert (its table of currencies): GrandNode charges an order in the customer's currency.
    /// </summary>
    public async Task<bool> HidePaymentMethod(IList<ShoppingCartItem> cart)
    {
        var currency = contextAccessor.WorkContext?.WorkingCurrency?.CurrencyCode;
        if (string.IsNullOrEmpty(currency) || Currencies.DigitsOf(currency) is null)
            return true;
        var storeId = contextAccessor.StoreContext?.CurrentStore?.Id ?? "";
        return await keys.KeyOfStore(storeId) is null;
    }

    /// <summary>
    ///     The merchant's additional fee, in the customer's currency: an amount in the primary currency, or
    ///     a percentage of the cart's subtotal (which GrandNode computes in the customer's currency).
    /// </summary>
    public async Task<double> GetAdditionalHandlingFee(IList<ShoppingCartItem> cart)
    {
        if (settings.AdditionalFee <= 0)
            return 0;
        if (settings.AdditionalFeePercentage)
        {
            // Asked when needed: GrandNode's order calculation needs its payment service, which needs
            // every payment method (a constructor taking it would be a circular dependency).
            var subtotal = await services.GetRequiredService<IOrderCalculationService>().GetShoppingCartSubTotal(cart, true);
            return subtotal.subTotalWithDiscount * settings.AdditionalFee / 100;
        }

        var working = contextAccessor.WorkContext?.WorkingCurrency;
        return working is null ? settings.AdditionalFee : await currencyService.ConvertFromPrimaryStoreCurrency(settings.AdditionalFee, working);
    }

    /// <inheritdoc />
    public Task<CapturePaymentResult> Capture(PaymentTransaction paymentTransaction)
    {
        var result = new CapturePaymentResult();
        result.AddError("Capture method not supported");
        return Task.FromResult(result);
    }

    /// <summary>
    ///     Refunds are never automatic: a Lightning payment refunds only to an invoice of the customer's,
    ///     an on-chain one to an address of theirs (README.md, "Payments and orders").
    /// </summary>
    public Task<RefundPaymentResult> Refund(RefundPaymentRequest refundPaymentRequest)
    {
        var result = new RefundPaymentResult();
        result.AddError("Refund method not supported");
        return Task.FromResult(result);
    }

    /// <inheritdoc />
    public Task<VoidPaymentResult> Void(PaymentTransaction paymentTransaction)
    {
        var result = new VoidPaymentResult();
        result.AddError("Void method not supported");
        return Task.FromResult(result);
    }

    /// <summary>The order was cancelled (GrandNode's CancelOrderCommand): its payment is cancelled with it.</summary>
    public async Task CancelPayment(PaymentTransaction paymentTransaction)
    {
        ArgumentNullException.ThrowIfNull(paymentTransaction);
        paymentTransaction.TransactionStatus = TransactionStatus.Canceled;
        await paymentTransactionService.UpdatePaymentTransaction(paymentTransaction);
    }

    /// <summary>
    ///     Whether the order's page offers "Retry payment" (GrandNode's GetOrderDetailsHandler for the
    ///     button, OrderController.RePostPayment before redirecting, both through
    ///     PaymentService.CanRePostRedirectPayment, which checks first that the shop allows it,
    ///     PaymentSettings.AllowRePostingPayments, and that the payment transaction is pending). It leads
    ///     to the payment page: offered only while its payment is pending, the order not cancelled, and
    ///     that page lets the customer pay (an invoice to pay, or a new one to get); never once a payment
    ///     is being confirmed or came, nor once an invoice ended with something received, for which no new
    ///     invoice is made (PaymentRules.PageTakesPayment).
    /// </summary>
    public async Task<bool> CanRePostRedirectPayment(PaymentTransaction paymentTransaction)
    {
        ArgumentNullException.ThrowIfNull(paymentTransaction);
        var order = await orderService.GetOrderByGuid(paymentTransaction.OrderGuid);
        if (order is null || PaymentRules.IsCancelled(order) || order.PaymentStatusId != Grand.Domain.Payments.PaymentStatus.Pending
            || await store.GetOrder(order.OrderGuid) is null)
            return false;
        var invoices = await store.GetInvoices(order.OrderGuid);
        return PaymentRules.PageTakesPayment(order, invoices.Count == 0 ? null : invoices[^1], time.GetUtcNow().ToUnixTimeSeconds());
    }

    /// <inheritdoc />
    public Task<IList<string>> ValidatePaymentForm(IDictionary<string, string> model)
    {
        return Task.FromResult<IList<string>>([]);
    }

    /// <inheritdoc />
    public Task<PaymentTransaction> SavePaymentInfo(IDictionary<string, string> model)
    {
        return Task.FromResult<PaymentTransaction>(null!);
    }

    /// <inheritdoc />
    public Task<string> GetControllerRouteName()
    {
        return Task.FromResult(SattlemeDefaults.Route.PaymentInfo);
    }

    /// <inheritdoc />
    public Task<bool> SkipPaymentInfo()
    {
        return Task.FromResult(false);
    }

    /// <inheritdoc />
    public Task<string> Description()
    {
        return Task.FromResult(texts.Description(settings, contextAccessor.WorkContext?.WorkingLanguage?.Id));
    }

    /// <inheritdoc />
    public Task<bool> SupportCapture()
    {
        return Task.FromResult(false);
    }

    /// <inheritdoc />
    public Task<bool> SupportPartiallyRefund()
    {
        return Task.FromResult(false);
    }

    /// <inheritdoc />
    public Task<bool> SupportRefund()
    {
        return Task.FromResult(false);
    }

    /// <inheritdoc />
    public Task<bool> SupportVoid()
    {
        return Task.FromResult(false);
    }

    /// <summary>The payment page of the order <paramref name="orderGuid" />, with the secret of its link.</summary>
    private string PayUrl(Guid orderGuid, string pageToken)
    {
        var values = new { orderGuid = orderGuid.ToString("N"), k = pageToken };
        var context = httpContextAccessor.HttpContext;
        return (context is null
            ? linkGenerator.GetPathByRouteValues(SattlemeDefaults.Route.Pay, values)
            : linkGenerator.GetPathByRouteValues(context, SattlemeDefaults.Route.Pay, values)) ?? "";
    }
}
