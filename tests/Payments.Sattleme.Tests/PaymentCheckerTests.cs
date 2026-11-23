using Grand.Business.Core.Interfaces.System.ScheduleTasks;
using Grand.Domain.Orders;
using Grand.Domain.Payments;
using GrandSattleme.Sattleme.Checkout;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Payments.Sattleme.Domain;
using Payments.Sattleme.Services;
using Payments.Sattleme.Tests.Support;
using GrandPaymentStatus = Grand.Domain.Payments.PaymentStatus;
using Order = Grand.Domain.Orders.Order;
using SdkPaymentStatus = GrandSattleme.Sattleme.Checkout.PaymentStatus;

namespace Payments.Sattleme.Tests;

/// <summary>What the checks find, and what becomes of the order: every state the SDK reports, and its errors.</summary>
[TestClass]
public sealed class PaymentCheckerTests : ShopTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(5);
    private SattlemeInvoice _invoice = null!;
    private Order _order = null!;

    public static IEnumerable<object[]> Paid =>
    [
        // What its note says after the reference: in Lightning, its invoice's amount; on-chain, what came
        // for the invoice's sats and in how many transactions; mixed, and how many invoices of the rest.
        [SdkData.PaidLightning(), "Note.PaidLightning", "paid: lightning", new object[] { "24,500" }],
        [SdkData.PaidOnchain(24_500), "Note.PaidOnchain", "paid: on-chain", new object[] { "24,500", "24,500", 1 }],
        [SdkData.PaidMixed(24_500), "Note.PaidMixed", "paid: on-chain and lightning", new object[] { "24,500", "24,500", 1, 1 }]
    ];

    public static IEnumerable<object[]> CheckErrors =>
    [
        [new NetworkException("down"), "network", LogLevel.Warning],
        [new RateException("no rate"), "rate", LogLevel.Warning],
        [new InvalidInvoiceException("damaged"), "invalid_invoice", LogLevel.Warning],
        [new RevokedException(), "revoked", LogLevel.Warning],
        [new ChannelNotFoundException(false), "channel_not_found", LogLevel.Warning],
        [new OperationCanceledException(), "timeout", LogLevel.Warning],
        [new InvalidOperationException("a bug"), "error", LogLevel.Error]
    ];

    [TestInitialize]
    public async Task PlaceAnOrder()
    {
        (_order, _invoice) = await Placed();
    }

    private void Reports(SdkPaymentStatus status)
    {
        Shop.Gateway.Status = (_, _) => Task.FromResult(status);
    }

    private Task<bool> CheckNow()
    {
        return Check(_invoice.Id);
    }

    private Task<SattlemeInvoice> Invoice()
    {
        return Stored(_invoice.Id);
    }

    private Task<Order> TheOrder()
    {
        return Shop.Order(_order.OrderGuid);
    }

    private Task<IList<string>> Notes()
    {
        return Shop.Notes(_order);
    }

    private static string Sats(long sats)
    {
        return sats.ToString("N0", CultureInfo.GetCultureInfo("en-US"));
    }

    [TestMethod]
    public async Task Checks_the_invoice_the_order_stored()
    {
        IInvoiceToCheck? checkedInvoice = null;
        Shop.Gateway.Status = (invoice, _) =>
        {
            checkedInvoice = invoice;
            return Task.FromResult(SdkData.Open(_invoice.ExpiresAt));
        };
        Assert.IsTrue(await CheckNow());

        Assert.AreEqual(_invoice.Reference, checkedInvoice!.Ref);
        Assert.IsTrue(Shop.Gateway.Keys.All(key => key == SdkData.Key));
    }

    [TestMethod]
    public async Task Open_waits_for_the_payment()
    {
        Reports(SdkData.Open(_invoice.ExpiresAt));
        await CheckNow();

        var invoice = await Invoice();
        Assert.AreEqual("open", invoice.State);
        Assert.IsFalse(invoice.Final);
        Assert.AreEqual(Shop.Time.UtcNow, invoice.CheckedOnUtc);
        Assert.AreEqual(Shop.Time.UtcNow + SattlemeDefaults.OpenInterval, invoice.NextCheckOnUtc);
        Assert.AreEqual(GrandPaymentStatus.Pending, (await TheOrder()).PaymentStatusId);
        Assert.AreEqual(0, Shop.MarkedPaid);
    }

    [TestMethod]
    public async Task Open_with_a_rest_keeps_the_rest_to_show()
    {
        Reports(SdkData.OpenWithRest(_invoice.ExpiresAt, 20_000, 4_500));
        await CheckNow();

        var invoice = await Invoice();
        Assert.AreEqual("open", invoice.State);
        Assert.AreEqual(20_000, invoice.Received);
        var shown = StoredInvoice.Of(invoice)!;
        Assert.AreEqual(4_500, shown.RestSats);
        Assert.StartsWith("lightning:", shown.RestPaymentUri!);
        Assert.AreEqual(PaymentPhase.Underpaid, PaymentRules.PhaseOf(await TheOrder(), invoice, Shop.Time.UnixNow));
        Assert.AreEqual(0, Shop.MarkedPaid);
    }

    [TestMethod]
    public async Task Unconfirmed_waits_with_one_note()
    {
        Reports(SdkData.Unconfirmed(24_500, 1));
        await CheckNow();
        Reports(SdkData.Unconfirmed(24_500, 2));
        await CheckNow();

        var invoice = await Invoice();
        Assert.AreEqual("unconfirmed", invoice.State);
        Assert.IsFalse(invoice.Final);
        Assert.AreEqual(0, Shop.MarkedPaid);
        var notes = await Notes();
        Assert.AreEqual(1, notes.Count(note => note == Text("Note.Unconfirmed", _invoice.Reference, Sats(24_500), Sats(24_500), 1)));
        Assert.IsFalse(notes.Any(note => note.Contains(SdkData.Txid, StringComparison.Ordinal)), "no transaction in a note");
        Assert.AreEqual(PaymentPhase.Unconfirmed, PaymentRules.PhaseOf(await TheOrder(), invoice, Shop.Time.UnixNow));
    }

    [TestMethod]
    [DynamicData(nameof(Paid))]
    public async Task Paid_marks_the_order_paid_through_GrandNode_with_the_reference(SdkPaymentStatus status, string note, string result, object[] says)
    {
        Reports(status);
        Assert.IsTrue(await CheckNow());

        var order = await TheOrder();
        Assert.AreEqual(GrandPaymentStatus.Paid, order.PaymentStatusId);
        Assert.AreEqual(24.50, order.PaidAmount);
        var payment = await Shop.Payment(_order.OrderGuid);
        Assert.AreEqual(TransactionStatus.Paid, payment.TransactionStatus);
        Assert.AreEqual(_invoice.Reference, payment.CaptureTransactionId);
        Assert.AreEqual(result, payment.CaptureTransactionResult);
        Assert.AreEqual(1, Shop.MarkedPaid, "GrandNode's processing of a paid order ran");
        var notes = await Notes();
        Assert.Contains("Order has been marked as paid", notes);
        Assert.Contains(Text(note, [_invoice.Reference, .. says]), notes);
        Assert.IsFalse(notes.Any(note => System.Text.RegularExpressions.Regex.IsMatch(note, @"(?<![0-9,])0 sats")), "never 0 sats for a Lightning payment");
        var invoice = await Invoice();
        Assert.IsTrue(invoice.Final);
        Assert.IsNull(invoice.NextCheckOnUtc);
        Assert.AreEqual(PaymentPhase.Paid, PaymentRules.PhaseOf(order, invoice, Shop.Time.UnixNow));
        Assert.HasCount(0, Shop.Emails(), "nothing for the store owner to settle");
    }

    [TestMethod]
    public async Task Completes_the_order_once_whatever_checks_it_again()
    {
        Reports(SdkData.PaidLightning());
        await CheckNow();
        Assert.IsFalse(await CheckNow(), "a final invoice is never checked again");
        Assert.IsFalse(await Shop.With<PaymentChecker, bool>(checker => checker.Check(_invoice.Id, SattlemeDefaults.PageInterval, _timeout)));
        await Shop.RunAsync(provider => provider.GetRequiredKeyedService<IScheduleTask>(SattlemeDefaults.CheckTaskName).Execute());

        Assert.AreEqual(1, Shop.MarkedPaid);
        Assert.AreEqual(1, Shop.Gateway.Statuses);
    }

    [TestMethod]
    public async Task Completes_the_order_once_when_the_page_and_the_background_check_at_once()
    {
        var release = new TaskCompletionSource();
        Shop.Gateway.Status = async (_, _) =>
        {
            await release.Task;
            return SdkData.PaidLightning();
        };
        var checks = Enumerable.Range(0, 4).Select(_ => CheckNow()).ToList();
        await WaitUntil(() => Shop.Gateway.Statuses >= 1);
        await Task.Delay(300);
        release.SetResult();
        var ran = await Task.WhenAll(checks);

        Assert.AreEqual(1, ran.Count(done => done), "one check holds the order at a time");
        Assert.AreEqual(1, Shop.Gateway.Statuses);
        Assert.AreEqual(1, Shop.MarkedPaid);
    }

    [TestMethod]
    public async Task Expired_ends_the_invoice_with_a_note()
    {
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        Reports(SdkData.Expired());
        await CheckNow();

        var invoice = await Invoice();
        Assert.AreEqual("expired", invoice.State);
        Assert.IsTrue(invoice.Final);
        Assert.Contains(Text("Note.Expired", _invoice.Reference), await Notes());
        var order = await TheOrder();
        Assert.AreEqual(GrandPaymentStatus.Pending, order.PaymentStatusId);
        Assert.AreEqual(PaymentPhase.Expired, PaymentRules.PhaseOf(order, invoice, Shop.Time.UnixNow));
        Assert.IsFalse(PaymentRules.MayBePaid(invoice));
        Assert.HasCount(0, Shop.Emails());
    }

    [TestMethod]
    public async Task Expired_with_something_received_tells_the_store_owner_what_reached_the_wallet()
    {
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        Reports(SdkData.Expired(5_000));
        await CheckNow();

        var invoice = await Invoice();
        Assert.IsTrue(invoice.Final);
        Assert.AreEqual(5_000, invoice.Received);
        var note = Text("Note.Underpaid", _invoice.Reference, Sats(5_000), Sats(24_500));
        Assert.Contains(note, await Notes());
        Assert.IsTrue(Shop.Log.Messages(LogLevel.Warning).Any(message => message.Contains("underpaid", StringComparison.Ordinal)));
        Assert.AreEqual(GrandPaymentStatus.Pending, (await TheOrder()).PaymentStatusId);
        var email = Shop.Emails().Single();
        Assert.AreEqual("owner@shop.example", email.To);
        Assert.AreEqual(Text("Alert.Subject", (await TheOrder()).OrderNumber), email.Subject);
        Assert.Contains(System.Net.WebUtility.HtmlEncode(note), email.Body);
    }

    [TestMethod]
    public async Task Expired_reported_before_the_end_of_the_grace_period_is_not_final()
    {
        Shop.Time.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(60));
        Reports(SdkData.Expired());
        await CheckNow();

        var invoice = await Invoice();
        Assert.IsFalse(invoice.Final, "a payment of its last seconds may still be found");
        Assert.IsTrue(PaymentRules.MayBePaid(invoice));
        Assert.AreEqual(PaymentPhase.Ended, PaymentRules.PhaseOf(await TheOrder(), invoice, Shop.Time.UnixNow));
        Assert.DoesNotContain(Text("Note.Expired", _invoice.Reference), await Notes());

        Shop.Time.Advance(TimeSpan.FromSeconds(61));
        await CheckNow();
        invoice = await Invoice();
        Assert.IsTrue(invoice.Final);
        Assert.AreEqual(PaymentPhase.Expired, PaymentRules.PhaseOf(await TheOrder(), invoice, Shop.Time.UnixNow));
    }

    [TestMethod]
    public async Task Compares_the_invoice_with_what_the_order_still_owes()
    {
        // 30.00 CHF, 5.50 of it refunded: the order owes 24.50, the invoice's price.
        var order = await Shop.ChangeOrder((await Shop.AddOrder(30)).OrderGuid, stored => stored.RefundedAmount = 5.50);
        var made = await Again(order);
        Assert.AreEqual("24.50", Shop.Gateway.Orders.Last().Fiat!.Amount);
        Reports(SdkData.PaidLightning());
        await Check(made.Invoice!.Id);

        Assert.AreEqual(GrandPaymentStatus.Paid, (await Shop.Order(order.OrderGuid)).PaymentStatusId);
    }

    [TestMethod]
    public async Task Notes_a_payment_short_of_the_invoice_s_amount_by_how_much()
    {
        Reports(SdkData.PaidOnchain(24_400));
        await CheckNow();

        Assert.AreEqual(GrandPaymentStatus.Paid, (await TheOrder()).PaymentStatusId, "the merchant's tolerance accepted it");
        var notes = await Notes();
        Assert.Contains(Text("Note.PaidOnchain", _invoice.Reference, Sats(24_400), Sats(24_500), 1), notes);
        Assert.Contains(Text("Note.PaidShort", _invoice.Reference, Sats(100)), notes);
    }

    [TestMethod]
    public async Task Notes_an_overpayment_in_two_transactions_by_how_much()
    {
        Reports(SdkPaymentStatus.Paid.Onchain("25300", [SdkData.Txid, new string('b', 64)]));
        await CheckNow();

        Assert.AreEqual(GrandPaymentStatus.Paid, (await TheOrder()).PaymentStatusId);
        var notes = await Notes();
        Assert.Contains(Text("Note.PaidOnchain", _invoice.Reference, Sats(25_300), Sats(24_500), 2), notes);
        Assert.Contains(Text("Note.PaidOver", _invoice.Reference, Sats(800)), notes);
        Assert.IsFalse(notes.Any(note => note.Contains(SdkData.Txid, StringComparison.Ordinal)), "no transaction in a note");
    }

    [TestMethod]
    public async Task Notes_a_mixed_payment_in_all_with_its_transactions_and_its_rest_s_invoices()
    {
        // 20 000 sats on-chain, the rest of 4 500 in two Lightning invoices of the rest: 24 500 in all.
        Reports(SdkPaymentStatus.Paid.Mixed("24500", [SdkData.Txid], [SdkData.Preimage, new string('2', 64)]));
        await CheckNow();

        var notes = await Notes();
        Assert.Contains(Text("Note.PaidMixed", _invoice.Reference, Sats(24_500), Sats(24_500), 1, 2), notes);
        Assert.AreEqual(2, notes.Count(note => note.Contains(_invoice.Reference, StringComparison.Ordinal)), "made, then paid: the exact amount");
    }

    [TestMethod]
    public async Task Completes_an_order_the_merchant_accepted_at_what_it_received_as_the_tolerance_does()
    {
        // 15 000 of 24 500 sats came on-chain: more short than any tolerance. The merchant accepted
        // the order at that in its app (SPEC.md §31): being confirmed, then paid, received below sats.
        Reports(SdkData.OpenWithRest(_invoice.ExpiresAt, 15_000, 9_500));
        await CheckNow();
        Reports(SdkData.Unconfirmed(15_000, 1));
        await CheckNow();

        var invoice = await Invoice();
        Assert.AreEqual("unconfirmed", invoice.State);
        Assert.AreEqual(PaymentPhase.Unconfirmed, PaymentRules.PhaseOf(await TheOrder(), invoice, Shop.Time.UnixNow));

        Reports(SdkData.PaidOnchain(15_000));
        Assert.IsTrue(await CheckNow());

        var order = await TheOrder();
        Assert.AreEqual(GrandPaymentStatus.Paid, order.PaymentStatusId, "never left pending for the amount alone");
        Assert.AreEqual(_invoice.Reference, (await Shop.Payment(_order.OrderGuid)).CaptureTransactionId);
        Assert.AreEqual(1, Shop.MarkedPaid);
        // Its notes: made, being confirmed, paid, and how much came (the tolerance's note); no other
        // total, no underpayment, nothing for the store owner to settle.
        CollectionAssert.AreEqual(new[]
        {
            Text("Note.Unconfirmed", _invoice.Reference, Sats(15_000), Sats(24_500), 1),
            Text("Note.PaidOnchain", _invoice.Reference, Sats(15_000), Sats(24_500), 1),
            Text("Note.PaidShort", _invoice.Reference, Sats(9_500))
        }, (await Notes()).Where(note => note.Contains(_invoice.Reference, StringComparison.Ordinal)).Skip(1).ToList());
        Assert.HasCount(0, Shop.Emails());
        invoice = await Invoice();
        Assert.IsTrue(invoice.Final);
        Assert.AreEqual(PaymentPhase.Paid, PaymentRules.PhaseOf(order, invoice, Shop.Time.UnixNow));
    }

    [TestMethod]
    public async Task Notes_nothing_more_when_the_exact_amount_came()
    {
        Reports(SdkData.PaidOnchain(24_500));
        await CheckNow();

        Assert.AreEqual(2, (await Notes()).Count(note => note.Contains(_invoice.Reference, StringComparison.Ordinal)), "made, then paid");
    }

    [TestMethod]
    public async Task A_total_changed_since_the_invoice_keeps_the_payment_pending_and_tells_the_store_owner()
    {
        // The admin edited the order's totals (Admin → Sales → Orders → Edit), then the old amount came.
        await Shop.ChangeOrder(_order.OrderGuid, order => order.OrderTotal = 30);
        Reports(SdkData.PaidLightning());
        await CheckNow();

        var order = await TheOrder();
        Assert.AreEqual(GrandPaymentStatus.Pending, order.PaymentStatusId);
        Assert.AreEqual((int)OrderStatusSystem.Pending, order.OrderStatusId);
        Assert.AreEqual(0, Shop.MarkedPaid);
        var note = Text("Note.PaidOtherTotal", _invoice.Reference, Sats(24_500), "24.50 CHF", "30.00 CHF");
        Assert.Contains(note, await Notes());
        Assert.Contains(System.Net.WebUtility.HtmlEncode(note), Shop.Emails().Single().Body);
        var invoice = await Invoice();
        Assert.IsTrue(invoice.Final, "never completed later on its own");
        Assert.AreEqual(PaymentPhase.Review, PaymentRules.PhaseOf(order, invoice, Shop.Time.UnixNow));
    }

    [TestMethod]
    public async Task A_payment_recorded_otherwise_since_the_invoice_keeps_the_payment_pending()
    {
        // The admin recorded a partial payment (Payment transactions → Partially paid): the order owes less.
        await Shop.ChangeOrder(_order.OrderGuid, order => order.PaidAmount = 10);
        Reports(SdkData.PaidLightning());
        await CheckNow();

        Assert.AreEqual(GrandPaymentStatus.Pending, (await TheOrder()).PaymentStatusId);
        Assert.Contains(Text("Note.PaidOtherTotal", _invoice.Reference, Sats(24_500), "24.50 CHF", "14.50 CHF"), await Notes());
    }

    [TestMethod]
    public async Task A_payment_of_a_cancelled_order_leaves_it_cancelled_and_tells_the_store_owner()
    {
        // Cancelled by hand (Admin → Orders → Change status), which no guard stops: the bitcoin came all the same.
        await Shop.ChangeOrder(_order.OrderGuid, order => order.OrderStatusId = (int)OrderStatusSystem.Cancelled);
        Reports(SdkData.PaidOnchain(24_500));
        await CheckNow();

        var order = await TheOrder();
        Assert.AreEqual((int)OrderStatusSystem.Cancelled, order.OrderStatusId);
        Assert.AreEqual(GrandPaymentStatus.Pending, order.PaymentStatusId);
        Assert.AreEqual(0, Shop.MarkedPaid);
        var note = Text("Note.PaidCancelled", _invoice.Reference, Sats(24_500));
        Assert.Contains(note, await Notes());
        Assert.Contains(System.Net.WebUtility.HtmlEncode(note), Shop.Emails().Single().Body);
        var invoice = await Invoice();
        Assert.IsTrue(invoice.Final);
        Assert.AreEqual(PaymentPhase.Review, PaymentRules.PhaseOf(order, invoice, Shop.Time.UnixNow));
    }

    [TestMethod]
    public async Task A_payment_of_an_order_paid_otherwise_tells_the_store_owner()
    {
        await Shop.ChangeOrder(_order.OrderGuid, order => order.PaymentStatusId = GrandPaymentStatus.Paid);
        Reports(SdkData.PaidLightning());
        await CheckNow();

        Assert.AreEqual(0, Shop.MarkedPaid);
        Assert.Contains(Text("Note.PaidTwice", _invoice.Reference, Sats(24_500)), await Notes());
        Assert.HasCount(1, Shop.Emails());
        Assert.IsTrue((await Invoice()).Final);
    }

    private async Task ChangePayment(Action<PaymentTransaction> change)
    {
        await Shop.RunAsync(async provider =>
        {
            var payments = (Grand.Business.Core.Interfaces.Checkout.Payments.IPaymentTransactionService)provider.GetService(
                typeof(Grand.Business.Core.Interfaces.Checkout.Payments.IPaymentTransactionService))!;
            var payment = await payments.GetOrderByGuid(_order.OrderGuid);
            change(payment);
            await payments.UpdatePaymentTransaction(payment);
        });
    }

    [TestMethod]
    public async Task A_completion_that_stopped_after_GrandNode_marked_the_order_paid_is_finished_by_the_next_check()
    {
        // GrandNode's MarkAsPaidCommand stored the transaction and the order paid, then what follows a
        // payment threw (its messages): the order is paid, this check's notes are not written.
        Shop.FailProcessingPaid = true;
        Reports(SdkData.PaidLightning());
        await CheckNow();
        var invoice = await Invoice();
        Assert.IsFalse(invoice.Final);
        Assert.AreEqual("apply", invoice.Error);
        Assert.AreEqual(GrandPaymentStatus.Paid, (await TheOrder()).PaymentStatusId);
        Assert.AreEqual(_invoice.Reference, (await Shop.Payment(_order.OrderGuid)).CaptureTransactionId);
        var paidNote = Text("Note.PaidLightning", _invoice.Reference, Sats(24_500));
        Assert.DoesNotContain(paidNote, await Notes());

        // The next check sees the order paid by this very invoice: its notes, never "paid twice".
        Shop.FailProcessingPaid = false;
        Shop.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.IsTrue(await CheckNow());
        invoice = await Invoice();
        Assert.IsTrue(invoice.Final);
        Assert.AreEqual("", invoice.Error);
        var notes = await Notes();
        Assert.AreEqual(1, notes.Count(note => note == paidNote));
        Assert.DoesNotContain(Text("Note.PaidTwice", _invoice.Reference, Sats(24_500)), notes);
        Assert.HasCount(0, Shop.Emails(), "nothing for the store owner to settle");
        Assert.AreEqual(1, Shop.ProcessedWith.Count, "GrandNode's processing is never run again by the plugin");
        Assert.IsTrue(Shop.Log.Messages(LogLevel.Warning).Any(message => message.Contains("stopped before its end", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task A_completion_that_stopped_between_GrandNode_s_two_writes_is_done_again()
    {
        // The transaction stored paid with this invoice's reference, the order not (its database
        // failed in between): GrandNode refuses to mark a paid transaction paid.
        await ChangePayment(payment =>
        {
            payment.TransactionStatus = TransactionStatus.Paid;
            payment.PaidAmount = payment.TransactionAmount;
            payment.CaptureTransactionId = _invoice.Reference;
        });
        Reports(SdkData.PaidLightning());
        await CheckNow();

        Assert.AreEqual(GrandPaymentStatus.Paid, (await TheOrder()).PaymentStatusId);
        Assert.AreEqual(TransactionStatus.Paid, (await Shop.Payment(_order.OrderGuid)).TransactionStatus);
        Assert.AreEqual(1, Shop.MarkedPaid);
        var notes = await Notes();
        Assert.Contains(Text("Note.PaidLightning", _invoice.Reference, Sats(24_500)), notes);
        Assert.DoesNotContain(Text("Note.PaidNotMarked", _invoice.Reference, Sats(24_500)), notes);
        Assert.HasCount(0, Shop.Emails());
        Assert.IsTrue((await Invoice()).Final);
    }

    [TestMethod]
    public async Task A_payment_GrandNode_cannot_mark_paid_tells_the_store_owner()
    {
        // The payment transaction was voided by hand in the admin (Payment transactions → Void (offline)).
        await Shop.RunAsync(async provider =>
        {
            var payments = (Grand.Business.Core.Interfaces.Checkout.Payments.IPaymentTransactionService)provider.GetService(
                typeof(Grand.Business.Core.Interfaces.Checkout.Payments.IPaymentTransactionService))!;
            var payment = await payments.GetOrderByGuid(_order.OrderGuid);
            payment.TransactionStatus = TransactionStatus.Voided;
            await payments.UpdatePaymentTransaction(payment);
        });
        Reports(SdkData.PaidLightning());
        await CheckNow();

        Assert.AreEqual(GrandPaymentStatus.Pending, (await TheOrder()).PaymentStatusId);
        Assert.Contains(Text("Note.PaidNotMarked", _invoice.Reference, Sats(24_500)), await Notes());
        Assert.HasCount(1, Shop.Emails());
    }

    [TestMethod]
    public async Task A_completion_that_failed_in_GrandNode_is_done_again_later()
    {
        Shop.FailMarkingPaid = true;
        Reports(SdkData.PaidLightning());
        Assert.IsTrue(await CheckNow());

        var invoice = await Invoice();
        Assert.IsFalse(invoice.Final);
        Assert.AreEqual("apply", invoice.Error);
        Assert.IsTrue(Shop.Log.Messages(LogLevel.Error).Any(message => message.Contains("apply", StringComparison.Ordinal)));
        Assert.AreEqual(GrandPaymentStatus.Pending, (await TheOrder()).PaymentStatusId);

        Shop.FailMarkingPaid = false;
        Shop.Time.Advance(TimeSpan.FromMinutes(1));
        await CheckNow();
        Assert.AreEqual(1, Shop.MarkedPaid);
        Assert.AreEqual(GrandPaymentStatus.Paid, (await TheOrder()).PaymentStatusId);
        Assert.IsTrue((await Invoice()).Final);
    }

    [TestMethod]
    public async Task A_completion_cut_short_after_the_order_was_marked_paid_is_not_done_twice()
    {
        // GrandNode marked the order paid with this reference, then the process stopped before the invoice was final.
        await Shop.ChangeOrder(_order.OrderGuid, order => order.PaymentStatusId = GrandPaymentStatus.Paid);
        await Shop.RunAsync(async provider =>
        {
            var payments = (Grand.Business.Core.Interfaces.Checkout.Payments.IPaymentTransactionService)provider.GetService(
                typeof(Grand.Business.Core.Interfaces.Checkout.Payments.IPaymentTransactionService))!;
            var payment = await payments.GetOrderByGuid(_order.OrderGuid);
            payment.CaptureTransactionId = _invoice.Reference;
            payment.TransactionStatus = TransactionStatus.Paid;
            await payments.UpdatePaymentTransaction(payment);
        });
        Reports(SdkData.PaidLightning());
        await CheckNow();

        Assert.AreEqual(0, Shop.MarkedPaid);
        var notes = await Notes();
        Assert.DoesNotContain(Text("Note.PaidTwice", _invoice.Reference, Sats(24_500)), notes);
        Assert.AreEqual(1, notes.Count(note => note == Text("Note.PaidLightning", _invoice.Reference, Sats(24_500))), "its paid note, written now");
        Assert.HasCount(0, Shop.Emails());
        Assert.IsTrue((await Invoice()).Final);
    }

    [TestMethod]
    public async Task A_completion_that_wrote_its_notes_but_could_not_store_its_invoice_final_never_writes_them_twice()
    {
        // Paid on-chain, short (the tolerance): GrandNode marked the order paid, the plugin wrote its two
        // notes, then the invoice could not be stored final: the next check finds the order paid by it.
        Reports(SdkData.PaidOnchain(24_400));
        await CheckNow();
        await ChangeInvoice(_invoice.Id, invoice =>
        {
            invoice.Final = false;
            invoice.NextCheckOnUtc = Shop.Time.UtcNow;
        });
        Shop.Time.Advance(TimeSpan.FromMinutes(1));
        await CheckNow();

        var notes = await Notes();
        Assert.AreEqual(1, notes.Count(note => note == Text("Note.PaidOnchain", _invoice.Reference, Sats(24_400), Sats(24_500), 1)));
        Assert.AreEqual(1, notes.Count(note => note == Text("Note.PaidShort", _invoice.Reference, Sats(100))));
        Assert.AreEqual(1, Shop.MarkedPaid);
        Assert.IsTrue((await Invoice()).Final);
    }

    [TestMethod]
    [DynamicData(nameof(CheckErrors))]
    public async Task A_failed_check_is_counted_and_done_again_later(Exception error, string code, LogLevel level)
    {
        ArgumentNullException.ThrowIfNull(error);
        Shop.Time.Advance(TimeSpan.FromMinutes(30));
        Shop.Gateway.Status = (_, _) => throw error;
        await CheckNow();

        var invoice = await Invoice();
        Assert.AreEqual(code, invoice.Error);
        Assert.AreEqual(1, invoice.Errors);
        Assert.IsFalse(invoice.Final);
        Assert.AreEqual(Shop.Time.UtcNow + SattlemeDefaults.OpenInterval, invoice.NextCheckOnUtc);
        Assert.AreEqual(1, Shop.Log.Messages(level).Count(message => message.Contains(code, StringComparison.Ordinal)));
        Assert.AreEqual(0, Shop.Database.GetCollection<SattlemeLock>(nameof(SattlemeLock)).Count(), "the lock is released");

        // Failing again: later each time, logged once.
        await CheckNow();
        invoice = await Invoice();
        Assert.AreEqual(2, invoice.Errors);
        Assert.AreEqual(Shop.Time.UtcNow + (2 * SattlemeDefaults.OpenInterval), invoice.NextCheckOnUtc);
        Assert.AreEqual(1, Shop.Log.Messages(level).Count(message => message.Contains(code, StringComparison.Ordinal)));
        Assert.AreEqual(0, Shop.MarkedPaid);

        Reports(SdkData.Expired());
        await CheckNow();
        invoice = await Invoice();
        Assert.AreEqual(0, invoice.Errors);
        Assert.AreEqual("", invoice.Error);
        Assert.IsTrue(invoice.Final);
    }

    [TestMethod]
    public async Task Checks_at_most_every_few_seconds_for_the_payment_page()
    {
        var page = SattlemeDefaults.PageInterval;
        Task<bool> PageCheck()
        {
            return Shop.With<PaymentChecker, bool>(checker => checker.Check(_invoice.Id, page, _timeout));
        }

        Assert.IsTrue(await PageCheck());
        Assert.IsFalse(await PageCheck());
        Shop.Time.Advance(page - TimeSpan.FromSeconds(1));
        Assert.IsFalse(await PageCheck());
        Shop.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.IsTrue(await PageCheck());

        Assert.AreEqual(2, Shop.Gateway.Statuses);
    }

    [TestMethod]
    public async Task An_invoice_of_an_order_not_placed_yet_waits_for_it_then_is_logged()
    {
        var placed = await Place(Guid.NewGuid());
        Reports(SdkData.PaidLightning());
        await Check(placed.Invoice!.Id);
        Assert.IsFalse((await Stored(placed.Invoice.Id)).Final, "GrandNode may still be storing the order");

        Shop.Time.Advance(PaymentChecker.PlacementWait + TimeSpan.FromSeconds(1));
        await Check(placed.Invoice.Id);

        Assert.IsTrue((await Stored(placed.Invoice.Id)).Final);
        Assert.IsTrue(Shop.Log.Messages(LogLevel.Error).Any(message =>
            message.Contains(placed.Invoice.Reference, StringComparison.Ordinal) && message.Contains("no order", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Never_checks_without_a_key()
    {
        await Shop.ChangeSettings(settings => settings.ProtectedIntegrationKey = "");
        await CheckNow();

        Assert.AreEqual(0, Shop.Gateway.Statuses);
        Assert.AreEqual("no_key", (await Invoice()).Error);
    }

    [TestMethod]
    public async Task Skips_an_invoice_whose_order_is_locked()
    {
        var held = await Shop.With<SattlemeStore, string?>(store =>
            store.TryLock(SattlemeStore.OrderLock(_order.OrderGuid), Shop.Time.UtcNow, Shop.Time.UtcNow + TimeSpan.FromMinutes(1)));
        Assert.IsNotNull(held);

        Assert.IsFalse(await CheckNow());
        Assert.AreEqual(0, Shop.Gateway.Statuses);

        // A holder that stopped: its lock is taken once its time is over.
        Shop.Time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.IsTrue(await CheckNow());
    }
}
