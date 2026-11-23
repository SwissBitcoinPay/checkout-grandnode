using Grand.Domain.Payments;
using Payments.Sattleme.Domain;
using Payments.Sattleme.Services;
using Order = Grand.Domain.Orders.Order;

namespace Payments.Sattleme.Tests.Support;

/// <summary>The tests of a shop: a new one for each test, and the plugin's main calls.</summary>
public abstract class ShopTests
{
    /// <summary>The test's shop.</summary>
    protected Shop Shop { get; private set; } = null!;

    /// <summary>The English texts of the plugin, by their name without the plugin's prefix.</summary>
    protected static IReadOnlyDictionary<string, string> English { get; } =
        PluginTexts.Pack("en").ToDictionary(text => text.Key[SattlemeDefaults.ResourcePrefix.Length..], text => text.Value);

    [TestInitialize]
    public void OpenShop()
    {
        Shop = new Shop();
    }

    [TestCleanup]
    public void CloseShop()
    {
        Shop.Dispose();
    }

    /// <summary>The English text <paramref name="name" /> with <paramref name="arguments" />, as the plugin writes it.</summary>
    protected static string Text(string name, params object[] arguments)
    {
        return string.Format(CultureInfo.GetCultureInfo("en-US"), English[name], arguments);
    }

    /// <summary>The payment transaction of an order being placed (GrandNode's PreparePaymentTransaction).</summary>
    protected PaymentTransaction Placement(Guid orderGuid, double total = 24.50, string currency = "CHF", string code = "ORD123456")
    {
        return new PaymentTransaction {
            OrderGuid = orderGuid,
            OrderCode = code,
            StoreId = Shop.Store.Id,
            CustomerId = Shop.Customer.Id,
            TransactionAmount = total,
            CurrencyCode = currency,
            PaymentMethodSystemName = SattlemeDefaults.ProviderSystemName,
            TransactionStatus = TransactionStatus.Pending,
            Temp = true
        };
    }

    /// <summary>The invoice of an order being placed.</summary>
    protected Task<MakeResult> Place(Guid orderGuid, double total = 24.50, string currency = "CHF")
    {
        return Shop.With<InvoiceMaker, MakeResult>(maker => maker.MakeForPlacement(Placement(orderGuid, total, currency)));
    }

    /// <summary>A new invoice of a placed order (the payment page's).</summary>
    protected Task<MakeResult> Again(Order order)
    {
        return Shop.With<InvoiceMaker, MakeResult>(maker => maker.MakeAgain(order));
    }

    /// <summary>A check of an invoice, now, as the task makes it.</summary>
    protected Task<bool> Check(string invoiceId)
    {
        return Shop.With<PaymentChecker, bool>(checker => checker.Check(invoiceId, TimeSpan.Zero, TimeSpan.FromSeconds(5)));
    }

    /// <summary>An invoice as stored now.</summary>
    protected async Task<SattlemeInvoice> Stored(string invoiceId)
    {
        return (await Shop.With<SattlemeStore, SattlemeInvoice?>(store => store.GetInvoice(invoiceId)))!;
    }

    /// <summary>Changes an invoice as stored.</summary>
    protected async Task ChangeInvoice(string invoiceId, Action<SattlemeInvoice> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        await Shop.RunAsync(async provider =>
        {
            var store = (SattlemeStore)provider.GetService(typeof(SattlemeStore))!;
            var invoice = (await store.GetInvoice(invoiceId))!;
            change(invoice);
            await store.SaveInvoice(invoice);
        });
    }

    /// <summary>An order placed with its first invoice, as the customer sees it at the payment page.</summary>
    protected async Task<(Order Order, SattlemeInvoice Invoice)> Placed(double total = 24.50)
    {
        var (order, result) = await Shop.PlaceOrder(total);
        Assert.IsTrue(result.Success, string.Join("; ", result.Errors));
        var invoice = (await Shop.Invoices(order!.OrderGuid)).Single();
        return (order, invoice);
    }

    /// <summary>Waits until <paramref name="condition" /> holds (30 seconds at most).</summary>
    protected static async Task WaitUntil(Func<bool> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The condition never held");
            await Task.Delay(20);
        }
    }
}
