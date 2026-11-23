using Grand.Domain.Common;
using Grand.Domain.Orders;
using Grand.Domain.Tasks;
using GrandSattleme.Sattleme.Checkout;
using Microsoft.Extensions.Logging;
using Payments.Sattleme.Domain;
using Payments.Sattleme.Services;
using Payments.Sattleme.Tests.Support;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GrandPaymentStatus = Grand.Domain.Payments.PaymentStatus;

namespace Payments.Sattleme.Tests;

/// <summary>Making an order's invoice: the reference, the lock, one payable invoice per order, the deadlines, the SDK's answers.</summary>
[TestClass]
public sealed partial class InvoiceMakerTests : ShopTests
{
    [GeneratedRegex("^gn-[0-9a-f]{32}$")]
    private static partial Regex ReferenceFormat();

    public static IEnumerable<object[]> SdkErrors =>
    [
        [new NetworkException("down"), "network", "Error.TryAgain", LogLevel.Warning],
        [new RateException("no rate"), "rate", "Error.TryAgain", LogLevel.Warning],
        [new OnchainUnavailableException(), "onchain_unavailable", "Error.TryAgain", LogLevel.Warning],
        [new ChannelNotFoundException(false), "channel_not_found", "Error.TryAgain", LogLevel.Warning],
        [new OperationCanceledException(), "timeout", "Error.TryAgain", LogLevel.Warning],
        [new InvalidOrderException("fiat", "above the merchant's maximum"), "invalid_order", "Error.NotPayable", LogLevel.Warning],
        [new UnsupportedCurrencyException("CHF", "coingecko"), "unsupported_currency", "Error.NotPayable", LogLevel.Warning],
        [new RevokedException(), "revoked", "Error.Unavailable", LogLevel.Error],
        [new ChannelNotFoundException(true), "channel_not_found", "Error.Unavailable", LogLevel.Error],
        [new InvalidOptionException("relayTimeoutMs", "out of range"), "invalid_option", "Error.Unavailable", LogLevel.Error],
        [new CheckoutUnavailableException(), "checkout_unavailable", "Error.Unavailable", LogLevel.Error],
        [new InvalidOperationException("a bug"), "error", "Error.Unavailable", LogLevel.Error]
    ];

    [TestMethod]
    public async Task Makes_the_invoice_of_the_order_being_placed()
    {
        var guid = Guid.NewGuid();
        var made = await Place(guid);

        Assert.IsNotNull(made.Invoice);
        Assert.IsFalse(made.Paid);
        Assert.AreEqual(1, Shop.Gateway.Creates);
        var asked = Shop.Gateway.Orders.Single();
        Assert.MatchesRegex(ReferenceFormat(), asked.Ref);
        Assert.AreEqual(new Price("24.50", "CHF"), asked.Fiat);
        Assert.AreEqual(15 * 60, asked.DurationSeconds);
        Assert.AreEqual("Sunrise Bakery · ORD123456", asked.Note, "the store's name and GrandNode's order code");
        Assert.IsNull(asked.Sats);
        Assert.IsFalse(asked.Checkout, "never the merchant's checkout link: the shop's own page");

        var stored = (await Shop.Invoices(guid)).Single();
        Assert.AreEqual(asked.Ref, stored.Reference);
        Assert.AreEqual("24.50", stored.PriceAmount);
        Assert.AreEqual("CHF", stored.PriceCurrency);
        Assert.AreEqual(asked.Ref, Invoice.FromJson(stored.InvoiceJson!).Ref, "the SDK's own JSON");
        Assert.AreEqual(Shop.Time.UnixNow + 900, stored.ExpiresAt);
        Assert.IsNotNull(stored.NextCheckOnUtc);
        Assert.AreEqual("", stored.Error);
        var record = (await Shop.With<SattlemeStore, SattlemeOrder?>(store => store.GetOrder(guid)))!;
        Assert.MatchesRegex("^[0-9a-f]{64}$", record.PageToken);
        Assert.AreEqual(Shop.Store.Id, record.StoreId);
        Assert.AreEqual(Shop.Customer.Id, record.CustomerId);
        Assert.AreEqual(0, Shop.Database.GetCollection<SattlemeLock>(nameof(SattlemeLock)).Count(), "the lock is released");
    }

    [TestMethod]
    public async Task Stores_the_reference_before_the_SDK_is_asked()
    {
        IList<SattlemeInvoice>? before = null;
        var guid = Guid.NewGuid();
        Shop.Gateway.Create = async (order, _) =>
        {
            before = await Shop.Invoices(guid);
            return SdkData.InvoiceFor(order, Shop.Time.UnixNow);
        };
        await Place(guid);

        Assert.IsNotNull(before);
        Assert.HasCount(1, before);
        Assert.AreEqual(Shop.Gateway.Orders.Single().Ref, before[0].Reference);
        Assert.IsNull(before[0].InvoiceJson);
    }

    [TestMethod]
    public async Task Holds_the_order_locked_in_the_database_while_the_SDK_makes_the_invoice()
    {
        SattlemeLock? during = null;
        var guid = Guid.NewGuid();
        Shop.Gateway.Create = (order, _) =>
        {
            during = Shop.Database.GetCollection<SattlemeLock>(nameof(SattlemeLock)).FindAll().SingleOrDefault();
            return Task.FromResult(SdkData.InvoiceFor(order, Shop.Time.UnixNow));
        };
        await Place(guid);

        Assert.IsNotNull(during);
        Assert.AreEqual(SattlemeStore.OrderLock(guid), during.Id);
        Assert.MatchesRegex("^[0-9a-f]{32}$", during.Owner);
        Assert.IsTrue(during.HeldUntilUtc > Shop.Time.UtcNow);
        Assert.AreEqual(0, Shop.Database.GetCollection<SattlemeLock>(nameof(SattlemeLock)).Count());
    }

    [TestMethod]
    public async Task Makes_a_new_random_reference_for_each_order()
    {
        var guids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();
        foreach (var guid in guids)
            await Place(guid);

        var references = Shop.Gateway.Orders.Select(order => order.Ref).ToList();
        Assert.AreEqual(5, references.Distinct().Count());
        foreach (var reference in references)
            Assert.MatchesRegex(ReferenceFormat(), reference);
    }

    [TestMethod]
    public async Task Two_requests_at_once_get_one_invoice()
    {
        var release = new TaskCompletionSource();
        Shop.Gateway.Create = async (order, _) =>
        {
            await release.Task;
            return SdkData.InvoiceFor(order, Shop.Time.UnixNow);
        };
        var guid = Guid.NewGuid();
        var first = Place(guid);
        var second = Place(guid);
        // Both are under way: one holds the lock and waits for the SDK, the other waits for the lock.
        await WaitUntil(() => Shop.Gateway.Creates == 1);
        await Task.Delay(TimeSpan.FromMilliseconds(600));
        release.SetResult();
        var results = await Task.WhenAll(first, second);

        Assert.AreEqual(1, Shop.Gateway.Creates);
        Assert.IsNotNull(results[0].Invoice);
        Assert.IsNotNull(results[1].Invoice);
        Assert.AreEqual(results[0].Invoice!.Id, results[1].Invoice!.Id);
        Assert.HasCount(1, await Shop.Invoices(guid));
    }

    [TestMethod]
    public async Task Hands_out_the_order_s_payable_invoice_again()
    {
        var guid = Guid.NewGuid();
        var first = await Place(guid);
        var again = await Place(guid);

        Assert.AreEqual(first.Invoice!.Id, again.Invoice!.Id);
        Assert.AreEqual(1, Shop.Gateway.Creates);
    }

    [TestMethod]
    public async Task Makes_no_second_invoice_while_one_may_be_paid()
    {
        var guid = Guid.NewGuid();
        var first = await Place(guid);
        var other = await Place(guid, 30);

        Assert.IsNull(other.Invoice);
        Assert.AreEqual("Error.Pending", other.Refusal);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(first.Invoice!.ExpiresAt + SattlemeDefaults.GraceSeconds).UtcDateTime,
            other.RefusalArguments.Single());
        Assert.AreEqual(1, Shop.Gateway.Creates);

        // Its grace period over, its status unknown yet: still one that may be paid if something came.
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        Assert.AreEqual("Error.Checking", (await Place(guid, 30)).Refusal);
        await ChangeInvoice(first.Invoice.Id, invoice =>
        {
            invoice.State = "unconfirmed";
            invoice.Received = 24_500;
        });
        Assert.AreEqual("Error.Confirming", (await Place(guid, 30)).Refusal);
        Assert.AreEqual(1, Shop.Gateway.Creates);
    }

    [TestMethod]
    public async Task Makes_a_new_invoice_once_the_last_one_ended_unpaid()
    {
        var order = await Shop.AddOrder();
        var first = await Again(order);
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Expired());
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        Assert.IsTrue(await Check(first.Invoice!.Id));

        var second = await Again(await Shop.Order(order.OrderGuid));

        Assert.IsNotNull(second.Invoice);
        Assert.AreNotEqual(first.Invoice.Id, second.Invoice.Id);
        Assert.AreNotEqual(first.Invoice.Reference, second.Invoice.Reference);
        Assert.AreEqual(2, second.Invoice.Attempt);
        Assert.AreEqual(2, Shop.Gateway.Creates);
        var notes = await Shop.Notes(order);
        Assert.Contains(Text("Note.Created", first.Invoice.Reference, "24,500"), notes);
        Assert.Contains(Text("Note.Expired", first.Invoice.Reference), notes);
        Assert.Contains(Text("Note.Created", second.Invoice.Reference, "24,500"), notes);
    }

    [TestMethod]
    public async Task Makes_no_new_invoice_when_the_time_is_over_until_a_check_finds_it_expired()
    {
        var order = await Shop.AddOrder();
        var first = await Again(order);
        Shop.Time.Advance(TimeSpan.FromMinutes(20));

        var same = await Again(await Shop.Order(order.OrderGuid));
        Assert.AreEqual(first.Invoice!.Id, same.Invoice!.Id, "the same price: that invoice, still being checked");
        var changed = await Shop.ChangeOrder(order.OrderGuid, stored => stored.OrderTotal = 30);
        Assert.AreEqual("Error.Checking", (await Again(changed)).Refusal);
        Assert.AreEqual(1, Shop.Gateway.Creates);

        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Expired());
        await Check(first.Invoice.Id);
        var again = await Again(await Shop.Order(order.OrderGuid));
        Assert.IsNotNull(again.Invoice);
        Assert.AreEqual("30.00", Shop.Gateway.Orders.Last().Fiat!.Amount);
    }

    [TestMethod]
    public async Task Makes_no_new_invoice_after_an_underpayment()
    {
        var order = await Shop.AddOrder();
        var first = await Again(order);
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Expired(5_000));
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        await Check(first.Invoice!.Id);

        var second = await Again(await Shop.Order(order.OrderGuid));

        Assert.AreEqual("Error.Underpaid", second.Refusal);
        Assert.AreEqual(1, Shop.Gateway.Creates);
    }

    [TestMethod]
    public async Task Asks_for_the_same_reference_again_after_a_failed_try()
    {
        var calls = 0;
        Shop.Gateway.Create = (order, _) => ++calls == 1
            ? throw new NetworkException("relays unreachable")
            : Task.FromResult(SdkData.InvoiceFor(order, Shop.Time.UnixNow));
        var order = await Shop.AddOrder();
        var failed = await Again(order);
        Assert.AreEqual("Error.TryAgain", failed.Refusal);
        Assert.AreEqual("network", failed.ErrorCode);
        Assert.AreEqual("network", (await Shop.Invoices(order.OrderGuid)).Single().Error);

        var made = await Again(order);

        Assert.IsNotNull(made.Invoice);
        Assert.AreEqual(1, Shop.Gateway.Orders.Select(asked => asked.Ref).Distinct().Count());
        var invoices = await Shop.Invoices(order.OrderGuid);
        Assert.HasCount(1, invoices);
        Assert.AreEqual("", invoices.Single().Error);
        Assert.Contains(Text("Note.Failed", invoices.Single().Reference, English["ErrorCode.network"]), await Shop.Notes(order));
    }

    [TestMethod]
    public async Task Takes_the_invoice_the_SDK_made_for_an_earlier_try_InvoicePending()
    {
        Invoice? earlier = null;
        Shop.Gateway.Create = (order, _) =>
        {
            earlier = SdkData.InvoiceFor(order, Shop.Time.UnixNow - 60);
            throw new InvoicePendingException(SdkData.Declared(earlier), null);
        };
        var made = await Place(Guid.NewGuid());

        Assert.IsNotNull(made.Invoice);
        Assert.IsFalse(made.Paid);
        var json = JsonNode.Parse(made.Invoice.InvoiceJson!)!;
        Assert.AreEqual(earlier!.Ref, (string?)json["ref"]);
        Assert.IsNotNull(json["declaredAt"], "the declared invoice, as the SDK gave it");
        Assert.AreEqual(earlier.ExpiresAt, made.Invoice.ExpiresAt);
    }

    [TestMethod]
    public async Task Stores_an_invoice_paid_already_and_completes_it_with_the_next_check_OrderPaid()
    {
        var order = await Shop.AddOrder();
        Shop.Gateway.Create = (asked, _) =>
            throw new OrderPaidException(SdkData.Declared(SdkData.InvoiceFor(asked, Shop.Time.UnixNow)), (PaymentStatus.Paid)SdkData.PaidLightning());
        var made = await Again(order);
        Assert.IsNotNull(made.Invoice);
        Assert.IsTrue(made.Paid);

        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.PaidLightning());
        await Check(made.Invoice.Id);

        Assert.AreEqual(GrandPaymentStatus.Paid, (await Shop.Order(order.OrderGuid)).PaymentStatusId);
        Assert.AreEqual(made.Invoice.Reference, (await Shop.Payment(order.OrderGuid)).CaptureTransactionId);
    }

    [TestMethod]
    [DynamicData(nameof(SdkErrors))]
    public async Task Refuses_the_order_with_a_message_safe_to_show_when_the_SDK_fails(Exception error, string code, string refusal, LogLevel level)
    {
        ArgumentNullException.ThrowIfNull(error);
        Shop.Gateway.Create = (_, _) => throw error;
        var guid = Guid.NewGuid();
        var made = await Place(guid);

        Assert.IsNull(made.Invoice);
        Assert.AreEqual(code, made.ErrorCode);
        Assert.AreEqual(refusal, made.Refusal);
        Assert.DoesNotContain(error.Message, English[refusal]);
        Assert.IsTrue(Shop.Log.Messages(level).Any(message => message.Contains(code, StringComparison.Ordinal)), Shop.Log.All());
        Assert.DoesNotContain(SdkData.Key, Shop.Log.All(), "never the key");
        Assert.AreEqual(code, (await Shop.Invoices(guid)).Single().Error);
    }

    [TestMethod]
    public async Task Never_shows_an_invoice_of_another_price()
    {
        Shop.Gateway.Create = (order, _) => Task.FromResult(Invoice.FromJson(
            SdkData.InvoiceJson(order.Ref, "2.45", "CHF", Shop.Time.UnixNow, Shop.Time.UnixNow + 900, order.Ref).ToJsonString()));
        var guid = Guid.NewGuid();
        var made = await Place(guid);

        Assert.IsNull(made.Invoice);
        Assert.AreEqual("mismatch", made.ErrorCode);
        Assert.IsNull((await Shop.Invoices(guid)).Single().InvoiceJson);
    }

    [TestMethod]
    public async Task Refuses_without_a_key_that_can_be_read()
    {
        await Shop.ChangeSettings(settings => settings.ProtectedIntegrationKey = "CfDJ8damaged");
        var made = await Place(Guid.NewGuid());

        Assert.AreEqual("Error.Unavailable", made.Refusal);
        Assert.AreEqual("no_key", made.ErrorCode);
        Assert.AreEqual(0, Shop.Gateway.Creates);
        Assert.DoesNotContain("CfDJ8damaged", Shop.Log.All());
    }

    [TestMethod]
    [DataRow(24.50, "CHF", "24.50")]
    [DataRow(24.501, "CHF", "24.51")]
    [DataRow(24.499999999, "CHF", "24.50")]
    [DataRow(0.001, "EUR", "0.01")]
    [DataRow(1500.2, "JPY", "1501")]
    [DataRow(10.0005, "BHD", "10.001")]
    public void Asks_for_the_total_in_the_order_s_currency_rounded_up(double total, string currency, string amount)
    {
        Assert.AreEqual(new PriceToPay(amount, currency), InvoiceMaker.PriceOf(total, currency));
    }

    [TestMethod]
    [DataRow("XAU")]
    [DataRow("ABC")]
    [DataRow("")]
    public async Task Offers_no_price_in_a_currency_the_SDK_does_not_convert(string currency)
    {
        Assert.IsNull(InvoiceMaker.PriceOf(10, currency));
        var made = await Place(Guid.NewGuid(), 10, currency);
        Assert.AreEqual("Error.NotPayable", made.Refusal);
        Assert.AreEqual(0, Shop.Gateway.Creates);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    [DataRow(double.NaN)]
    public void Offers_no_price_for_a_total_not_above_zero(double total)
    {
        Assert.IsNull(InvoiceMaker.PriceOf(total, "CHF"));
    }

    [TestMethod]
    public async Task Asks_for_what_the_order_still_owes()
    {
        var order = await Shop.ChangeOrder((await Shop.AddOrder(100)).OrderGuid, stored =>
        {
            stored.PaidAmount = 30;
            stored.RefundedAmount = 0;
        });
        await Again(order);

        Assert.AreEqual(new Price("70.00", "CHF"), Shop.Gateway.Orders.Single().Fiat);
    }

    [TestMethod]
    public async Task Refuses_a_new_invoice_for_an_order_not_pending_payment()
    {
        var cancelled = await Shop.ChangeOrder((await Shop.AddOrder()).OrderGuid, stored => stored.OrderStatusId = (int)OrderStatusSystem.Cancelled);
        var paid = await Shop.ChangeOrder((await Shop.AddOrder()).OrderGuid, stored => stored.PaymentStatusId = GrandPaymentStatus.Paid);
        var other = await Shop.ChangeOrder((await Shop.AddOrder()).OrderGuid, stored => stored.PaymentMethodSystemName = "Payments.CashOnDelivery");

        foreach (var order in new[] { cancelled, paid, other })
            Assert.AreEqual("Error.NotPending", (await Again(order)).Refusal);
        Assert.AreEqual(0, Shop.Gateway.Creates);
    }

    [TestMethod]
    public async Task Writes_the_time_to_pay_the_admin_set()
    {
        await Shop.ChangeSettings(settings => settings.MinutesToPay = 42);
        await Place(Guid.NewGuid());

        Assert.AreEqual(42 * 60, Shop.Gateway.Orders.Single().DurationSeconds);
    }

    [TestMethod]
    public async Task Uses_a_store_s_own_settings()
    {
        await Shop.ChangeSettings(settings => settings.MinutesToPay = 5, Shop.Store.Id);
        await Place(Guid.NewGuid());

        Assert.AreEqual(5 * 60, Shop.Gateway.Orders.Single().DurationSeconds);
    }

    [TestMethod]
    public async Task Keeps_the_note_within_the_SDK_s_100_characters()
    {
        await Shop.RunAsync(async provider =>
        {
            var stores = (Grand.Business.Core.Interfaces.Common.Stores.IStoreService)provider.GetService(
                typeof(Grand.Business.Core.Interfaces.Common.Stores.IStoreService))!;
            Shop.Store.Name = new string('é', 150) + "\u0007\n";
            await stores.UpdateStore(Shop.Store);
        });
        await Place(Guid.NewGuid());

        var note = Shop.Gateway.Orders.Single().Note!;
        Assert.IsTrue(note.EnumerateRunes().Count() <= 100, note);
        Assert.IsFalse(note.EnumerateRunes().Any(Rune.IsControl));
        Assert.EndsWith(" · ORD123456", note);
    }

    [TestMethod]
    public async Task Ends_the_invoice_before_GrandNode_may_cancel_the_order()
    {
        // GrandNode's task cancels the unpaid orders made before the day of 0 days ago: from midnight.
        await Shop.ChangeSetting<SystemSettings>(settings => settings.DaysToCancelUnpaidOrder = 0);
        Shop.Tasks.All.Add(new ScheduleTask { ScheduleTaskName = Deadlines.CancelTaskName, Enabled = true, TimeInterval = 1440 });
        await Shop.ChangeSettings(settings => settings.MinutesToPay = 60);
        Shop.Time.Advance(new TimeSpan(11, 30, 0)); // 23:30 UTC

        await Place(Guid.NewGuid());

        var midnight = new DateTimeOffset(2026, 10, 25, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var seconds = Shop.Gateway.Orders.Single().DurationSeconds!.Value;
        Assert.AreEqual(midnight - 5 * 60 - SattlemeDefaults.GraceSeconds - Shop.Time.UnixNow, seconds);
        Assert.IsTrue(Shop.Time.UnixNow + seconds + SattlemeDefaults.GraceSeconds < midnight);
    }

    [TestMethod]
    public async Task Makes_no_invoice_too_short_to_pay_before_GrandNode_may_cancel_the_order()
    {
        await Shop.ChangeSetting<SystemSettings>(settings => settings.DaysToCancelUnpaidOrder = 0);
        Shop.Tasks.All.Add(new ScheduleTask { ScheduleTaskName = Deadlines.CancelTaskName, Enabled = true, TimeInterval = 1440 });
        Shop.Time.Advance(new TimeSpan(11, 53, 0)); // 23:53 UTC: 7 minutes before midnight, its margin and grace period

        var made = await Place(Guid.NewGuid());

        Assert.AreEqual("Error.Deadline", made.Refusal);
        Assert.AreEqual("deadline", made.ErrorCode);
        Assert.AreEqual(0, Shop.Gateway.Creates);
    }

    [TestMethod]
    public async Task Takes_its_full_time_when_GrandNode_cancels_no_unpaid_order()
    {
        await Shop.ChangeSetting<SystemSettings>(settings => settings.DaysToCancelUnpaidOrder = 0);
        Shop.Tasks.All.Add(new ScheduleTask { ScheduleTaskName = Deadlines.CancelTaskName, Enabled = false, TimeInterval = 1440 });
        Shop.Time.Advance(new TimeSpan(11, 52, 0));

        await Place(Guid.NewGuid());

        Assert.AreEqual(15 * 60, Shop.Gateway.Orders.Single().DurationSeconds);
    }

    [TestMethod]
    [DataRow("2026-10-24T12:00:00Z", 0, "2026-10-25T00:00:00Z")]
    [DataRow("2026-10-24T00:00:00Z", 0, "2026-10-25T00:00:00Z")]
    [DataRow("2026-10-24T23:59:59Z", 1, "2026-10-26T00:00:00Z")]
    [DataRow("2026-10-24T12:00:00Z", 7, "2026-11-01T00:00:00Z")]
    public void Knows_when_GrandNode_s_task_may_cancel_an_unpaid_order(string made, int days, string cancellation)
    {
        // CancelOrderScheduledTask: CreatedOnUtc < now.Date - days, every day of the interval.
        var madeOn = DateTime.Parse(made, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
        var earliest = Deadlines.EarliestCancellation(madeOn, days);
        Assert.AreEqual(DateTime.Parse(cancellation, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal), earliest);
        Assert.IsFalse(madeOn < earliest.AddTicks(-1).Date.AddDays(-days), "not cancelled a moment before");
        Assert.IsTrue(madeOn < earliest.Date.AddDays(-days), "cancelled from then");
    }
}
