using Grand.Business.Core.Commands.Checkout.Orders;
using Grand.Business.Core.Interfaces.Checkout.Orders;
using Grand.Business.Core.Interfaces.Checkout.Payments;
using Grand.Business.Core.Queries.Checkout.Orders;
using Grand.Infrastructure;
using Grand.Mediator;
using GrandSattleme.Sattleme.Checkout;
using Microsoft.Extensions.Logging;
using Payments.Sattleme.Domain;
using Order = Grand.Domain.Orders.Order;
using SdkPaymentStatus = GrandSattleme.Sattleme.Checkout.PaymentStatus;
using TransactionStatus = Grand.Domain.Payments.TransactionStatus;

namespace Payments.Sattleme.Services;

/// <summary>
///     Checks the payment of an invoice, and applies what the SDK found to its order (README.md,
///     "Payments and orders"):
///     <list type="bullet">
///         <item>
///             only a <c>paid</c> status of the SDK's own check of the invoice the order stored marks the
///             order paid, never the browser; exactly once (the check holds the order's lock, and reads
///             the order and its payment again under it), through GrandNode's standard path
///             (CanMarkPaymentTransactionAsPaidQuery, then MarkAsPaidCommand, as its admin's "Mark as
///             paid"), the invoice's reference as the payment's capture transaction id;
///         </item>
///         <item>
///             <c>expired</c>: never paid, for good; with something received (an on-chain underpayment),
///             a note says what reached the wallet, to settle by hand;
///         </item>
///         <item><c>unconfirmed</c>: waits (3 confirmations, about 30 minutes), with a note once.</item>
///     </list>
///     Two checks of one order never run at once, and checks in a row are harmless: the SDK's checks
///     are made to be repeated, and settling is idempotent.
/// </summary>
public class PaymentChecker(
    SattlemeStore store,
    IntegrationKeys keys,
    ISattlemeGateway gateway,
    IOrderService orderService,
    IPaymentTransactionService paymentTransactionService,
    IMediator mediator,
    OrderNotes notes,
    PersonalDataShredder shredder,
    IContextAccessor contextAccessor,
    IStoreContextSetter storeContextSetter,
    IWorkContextSetter workContextSetter,
    ILogger<PaymentChecker> logger,
    TimeProvider time)
{
    /// <summary>
    ///     An invoice made when its order was placed, whose order GrandNode has not stored after this long,
    ///     belongs to no order (the placement failed after it was made).
    /// </summary>
    public static readonly TimeSpan PlacementWait = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     Checks the payment of the invoice <paramref name="invoiceId" /> now, the SDK's call bounded by
    ///     <paramref name="timeout" />, and applies what was found to its order. Skipped (false) when the
    ///     invoice is final or not made, when its order's lock is held (another check, an invoice being
    ///     made), or when a check of it ended less than <paramref name="minInterval" /> ago.
    ///     <paramref name="run" />: when the scheduled task's run that asks it started (its next check
    ///     counts from then: PaymentRules.NextCheck), null for the payment page.
    /// </summary>
    public virtual async Task<bool> Check(string invoiceId, TimeSpan minInterval, TimeSpan timeout, DateTime? run = null)
    {
        var invoice = await store.GetInvoice(invoiceId);
        if (invoice?.InvoiceJson is null || invoice.Final)
            return false;
        var lockName = SattlemeStore.OrderLock(invoice.OrderGuid);
        var now = UtcNow();
        var owner = await store.TryLock(lockName, now, now + timeout + SattlemeDefaults.LeaseMargin);
        if (owner is null)
            return false;
        try
        {
            // Read again under the lock: what another check stored meanwhile counts.
            invoice = await store.GetInvoice(invoiceId);
            if (invoice?.InvoiceJson is null || invoice.Final)
                return false;
            if (minInterval > TimeSpan.Zero && invoice.CheckedOnUtc is { } checkedOn && checkedOn > now - minInterval)
                return false;

            // The contexts of the order's store, where the check runs without any: GrandNode 2.4.1's
            // scheduler means to give each task its store's (BackgroundServiceTask.WorkContext), but sets
            // them inside an awaited method of its own, and its ContextAccessor keeps them in AsyncLocal
            // values, which never flow back to the caller: every scheduled task runs without them. What
            // GrandNode does once an order is paid needs them (its messages read
            // StoreContext.CurrentHost: MessageProviderService). Set here, in this method's own flow, they
            // reach every call of this check, and end with it. A request's own are kept.
            if (contextAccessor.StoreContext is null || contextAccessor.WorkContext is null)
            {
                var storeId = (await store.GetOrder(invoice.OrderGuid))?.StoreId ?? "";
                if (contextAccessor.StoreContext is null)
                    contextAccessor.StoreContext = await storeContextSetter.InitializeStoreContext(storeId);
                if (contextAccessor.WorkContext is null)
                    contextAccessor.WorkContext = await workContextSetter.InitializeWorkContext(storeId);
            }

            await CheckLocked(invoice, timeout, run);
            return true;
        }
        finally
        {
            await store.Unlock(lockName, owner);
        }
    }

    private DateTime UtcNow()
    {
        return time.GetUtcNow().UtcDateTime;
    }

    private async Task CheckLocked(SattlemeInvoice invoice, TimeSpan timeout, DateTime? run)
    {
        SdkPaymentStatus status;
        try
        {
            var record = await store.GetOrder(invoice.OrderGuid);
            var key = (record is null ? null : await keys.KeyOfStore(record.StoreId)) ?? throw new MissingKeyException();
            using var cancel = new CancellationTokenSource(timeout, time);
            status = await gateway.ClientOf(key).GetStatus(InvoiceToCheck.FromJson(invoice.InvoiceJson!), cancel.Token);
        }
        catch (Exception exception)
        {
            await Fail(invoice, exception, PaymentRules.ErrorCode(exception), run);
            return;
        }

        try
        {
            await Settle(invoice, status, run);
        }
        catch (Exception exception)
        {
            // GrandNode could not take the update (its database, a plugin reacting to the payment): the
            // invoice is not final, and a later check applies its status again.
            await Fail(invoice, exception, "apply", run);
        }
    }

    /// <summary>A check failed: counted, its next one later, logged when it starts failing or fails otherwise.</summary>
    private async Task Fail(SattlemeInvoice invoice, Exception exception, string code, DateTime? run)
    {
        var now = UtcNow();
        var previous = invoice.Error;
        invoice.Error = code;
        invoice.Errors++;
        invoice.CheckedOnUtc = now;
        invoice.NextCheckOnUtc = PaymentRules.NextCheck(invoice.ExpiresAt, invoice.Errors, now, run);
        await store.SaveInvoice(invoice);
        if (code == previous)
            return;
        if (code is "error" or "apply")
            logger.LogError(exception, "sattle.me: the check of the Bitcoin invoice {Reference} failed: {Code}", invoice.Reference, code);
        else
            logger.LogWarning("sattle.me: the check of the Bitcoin invoice {Reference} failed: {Code}: {Message}",
                invoice.Reference, code, exception.Message);
    }

    /// <summary>
    ///     Stores what the check found and updates the order: paid when paid, its invoice final when paid
    ///     or expired. Final only once the order was updated, so that a check that stops half-way is
    ///     simply done again.
    /// </summary>
    private async Task Settle(SattlemeInvoice invoice, SdkPaymentStatus status, DateTime? run)
    {
        var previous = invoice.State;
        var received = PaymentRules.ReceivedOf(status);
        invoice.StatusJson = status.ToJson();
        invoice.State = PaymentRules.StateOf(status);
        invoice.Received = received;
        invoice.CheckedOnUtc = UtcNow();
        invoice.Error = "";
        await store.SaveInvoice(invoice);

        var order = await orderService.GetOrderByGuid(invoice.OrderGuid);
        var final = false;
        switch (status)
        {
            case SdkPaymentStatus.Paid paid:
                final = await Complete(invoice, order, paid);
                break;
            // Final only from a check made after the end of its grace period (the SDK reports expired only
            // then): until then, a payment of its last seconds may still be found.
            case SdkPaymentStatus.Expired when time.GetUtcNow().ToUnixTimeSeconds() >= invoice.ExpiresAt + SattlemeDefaults.GraceSeconds:
                final = await Expire(invoice, order, received);
                break;
            // What came, against the invoice's amount. The status does not say how much of it came in
            // Lightning (the rest of an underpayment, when one was paid): the note says so.
            case SdkPaymentStatus.Unconfirmed unconfirmed when previous != "unconfirmed" && order is not null:
                await notes.Add(order, "Note.Unconfirmed", invoice.Reference, received, StoredInvoice.Of(invoice)?.Sats ?? 0L,
                    unconfirmed.Confirmations);
                break;
        }

        invoice.Final = final;
        invoice.NextCheckOnUtc = final ? null : PaymentRules.NextCheck(invoice.ExpiresAt, 0, UtcNow(), run);
        invoice.Errors = 0;
        await store.SaveInvoice(invoice);
        if (final)
            await shredder.ShredIfFinal(invoice, (await store.GetOrder(invoice.OrderGuid))?.Shredded == true);
    }

    /// <summary>
    ///     The invoice was paid: its order is marked paid, once. Whether the invoice is final (false:
    ///     checked again, the completion not done yet).
    /// </summary>
    private async Task<bool> Complete(SattlemeInvoice invoice, Order? order, SdkPaymentStatus.Paid paid)
    {
        var sats = StoredInvoice.Of(invoice)?.Sats ?? 0;
        // What came: in Lightning, the invoice's own amount (its status gives no received); on-chain
        // or mixed, what the status says came in time.
        var came = PaymentRules.CameOf(paid, sats);
        if (order is null)
        {
            // Its order is being placed (the invoice is made before GrandNode stores it): a later check
            // completes it. Long after, it belongs to no order: the bitcoin came all the same.
            if (UtcNow() - invoice.MadeOnUtc < PlacementWait)
                return false;
            logger.LogError("sattle.me: the Bitcoin invoice {Reference} was paid ({Came} sats came), and no order of it was placed: settle it by hand",
                invoice.Reference, came);
            return true;
        }

        var payment = await paymentTransactionService.GetOrderByGuid(order.OrderGuid);
        if (PaymentRules.IsPaid(order))
        {
            // Paid by this invoice: a completion that stopped before its end. GrandNode's MarkAsPaidCommand
            // stores the payment transaction (with this invoice's reference, set below), then the order
            // paid, then runs what follows a payment (the order's status, its messages): when that throws,
            // the order is paid, and this check's notes were not written. They are now, each unless the
            // order has it already (a check that wrote them, then could not store its invoice final).
            if (payment?.CaptureTransactionId == invoice.Reference)
            {
                logger.LogWarning("sattle.me: the order {OrderNumber} was marked paid by the Bitcoin invoice {Reference}, and GrandNode's processing of it stopped before its end: see its log",
                    order.OrderNumber, invoice.Reference);
                await NotePaid(order, invoice, paid, sats, came, true);
                return true;
            }

            // Paid otherwise: then the order was paid twice, which the merchant settles.
            await notes.Alert(order, "Note.PaidTwice", invoice.Reference, came);
            await NoteAmount(order, invoice, paid, sats);
            logger.LogWarning("sattle.me: the Bitcoin invoice {Reference} was paid, and the order {OrderNumber} was paid otherwise: settle it by hand",
                invoice.Reference, order.OrderNumber);
            return true;
        }

        // Whatever the order became, the bitcoin came: the plugin never refuses it, and says what to
        // settle. A cancelled order stays cancelled (GrandNode has no "on hold" state, and its
        // cancellation gave back the stock, the loyalty points and the discounts, which no change of
        // status takes again: CancelOrderCommandHandler): the merchant reinstates it, or refunds.
        if (PaymentRules.IsCancelled(order))
        {
            await notes.Alert(order, "Note.PaidCancelled", invoice.Reference, came);
            await NoteAmount(order, invoice, paid, sats);
            logger.LogWarning("sattle.me: the Bitcoin invoice {Reference} of the cancelled order {OrderNumber} was paid: settle it by hand",
                invoice.Reference, order.OrderNumber);
            return true;
        }

        // What the order still owes now (amount and currency: its total, less its other payments and
        // refunds) against the invoice's price: an admin may edit an order's totals and items in any
        // state (Admin → Sales → Orders → Edit: BaseOrderManagementController.EditOrderTotals,
        // SaveOrderItem). Paid at the invoice's amount, an order that owes another amount is never
        // completed: GrandNode has no "on hold" state, so its payment stays pending (the orders its
        // admin lists as payment pending), with a note sent to the store owner, for the merchant to
        // settle the difference and mark it paid by hand.
        var owed = PaymentRules.Owed(order);
        var price = InvoiceMaker.PriceOf(owed, order.CustomerCurrencyCode);
        if (order.PaymentMethodSystemName != SattlemeDefaults.ProviderSystemName
            || price is null || !PaymentRules.SamePrice(invoice, price.Amount, price.Currency))
        {
            var owes = price is null
                ? owed.ToString("0.##########", CultureInfo.InvariantCulture) + " " + order.CustomerCurrencyCode
                : $"{price.Amount} {price.Currency}";
            await notes.Alert(order, "Note.PaidOtherTotal", invoice.Reference, came, $"{invoice.PriceAmount} {invoice.PriceCurrency}", owes);
            await NoteAmount(order, invoice, paid, sats);
            logger.LogWarning("sattle.me: the Bitcoin invoice {Reference} was paid at {Price} {Currency}, and the order {OrderNumber} owes {Owes} now: its payment stays pending, settle it by hand",
                invoice.Reference, invoice.PriceAmount, invoice.PriceCurrency, order.OrderNumber, owes);
            return true;
        }

        // A completion of this invoice that stopped between GrandNode's two writes: its payment transaction
        // paid, with this invoice's reference, the order not. GrandNode then refuses to mark it paid again
        // (CanMarkPaymentTransactionAsPaidQuery): the transaction is put back as it was, and the order is
        // marked paid as it would have been.
        if (payment is { TransactionStatus: TransactionStatus.Paid } && payment.CaptureTransactionId == invoice.Reference)
        {
            payment.TransactionStatus = TransactionStatus.Pending;
            payment.PaidAmount = 0;
            await paymentTransactionService.UpdatePaymentTransaction(payment);
        }

        if (payment is null || !await mediator.Send(new CanMarkPaymentTransactionAsPaidQuery { PaymentTransaction = payment }))
        {
            await notes.Alert(order, "Note.PaidNotMarked", invoice.Reference, came);
            await NoteAmount(order, invoice, paid, sats);
            return true;
        }

        payment.CaptureTransactionId = invoice.Reference;
        payment.CaptureTransactionResult = paid.Method switch {
            PaymentMethod.Lightning => "paid: lightning",
            PaymentMethod.Onchain => "paid: on-chain",
            _ => "paid: on-chain and lightning"
        };
        await mediator.Send(new MarkAsPaidCommand { PaymentTransaction = payment });
        await NotePaid(order, invoice, paid, sats, came, false);
        return true;
    }

    /// <summary>
    ///     The notes of an order this invoice paid: how it was paid and what came, against the invoice's
    ///     amount; on-chain, how many transactions (never which: a note holds no transaction), and in
    ///     Lightning by how many invoices of the rest. The status gives no split of what came between the
    ///     two. <paramref name="once" />: each note unless the order has it already.
    /// </summary>
    private async Task NotePaid(Order order, SattlemeInvoice invoice, SdkPaymentStatus.Paid paid, long sats, long came, bool once)
    {
        Func<Order, string, object[], Task> add = once ? notes.AddOnce : notes.Add;
        switch (paid.Method)
        {
            case PaymentMethod.Lightning:
                await add(order, "Note.PaidLightning", [invoice.Reference, sats]);
                break;
            case PaymentMethod.Onchain:
                await add(order, "Note.PaidOnchain", [invoice.Reference, came, sats, paid.Txids.Count]);
                break;
            default:
                await add(order, "Note.PaidMixed", [invoice.Reference, came, sats, paid.Txids.Count, paid.Preimages.Count]);
                break;
        }

        await NoteAmount(order, invoice, paid, sats, once);
    }

    /// <summary>
    ///     A payment that received another amount than the invoice's: less, which only the merchant's
    ///     tolerance or the merchant's acceptance in its app makes the SDK report paid (on-chain), or more
    ///     (an overpayment). A note says by how much. Never a reason to leave the order unpaid: the SDK's
    ///     paid status decides that. <paramref name="once" />: unless the order has that note already.
    /// </summary>
    private async Task NoteAmount(Order order, SattlemeInvoice invoice, SdkPaymentStatus.Paid paid, long sats, bool once = false)
    {
        Func<Order, string, object[], Task> add = once ? notes.AddOnce : notes.Add;
        var came = PaymentRules.CameOf(paid, sats);
        if (came < sats)
            await add(order, "Note.PaidShort", [invoice.Reference, sats - came]);
        else if (came > sats)
            await add(order, "Note.PaidOver", [invoice.Reference, came - sats]);
    }

    /// <summary>The invoice ended unpaid: final; with something received, a note says what to settle.</summary>
    private async Task<bool> Expire(SattlemeInvoice invoice, Order? order, long received)
    {
        var sats = StoredInvoice.Of(invoice)?.Sats ?? 0;
        if (received > 0)
        {
            // Some bitcoin came, less than the amount: it reached the merchant's wallet, the order is not
            // paid. The merchant settles it with the customer.
            logger.LogWarning("sattle.me: the Bitcoin invoice {Reference} ended underpaid: {Received} of {Sats} sats",
                invoice.Reference, received, sats);
            if (order is not null)
                await notes.Alert(order, "Note.Underpaid", invoice.Reference, received, sats);
        }
        else if (order is not null)
        {
            await notes.Add(order, "Note.Expired", invoice.Reference);
        }

        return true;
    }
}
