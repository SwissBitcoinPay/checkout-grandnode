using Grand.Business.Core.Interfaces.Common.Configuration;
using Grand.Business.Core.Interfaces.Common.Stores;
using Grand.Domain.Payments;
using GrandSattleme.Sattleme.Checkout;
using Microsoft.Extensions.Logging;
using Payments.Sattleme.Domain;
using GrandPaymentStatus = Grand.Domain.Payments.PaymentStatus;
using Order = Grand.Domain.Orders.Order;
using SdkOrder = GrandSattleme.Sattleme.Checkout.Order;

namespace Payments.Sattleme.Services;

/// <summary>The price an invoice is asked for: the order's total, in its currency.</summary>
/// <param name="Amount">As the SDK takes it: <c>24.50</c>.</param>
/// <param name="Currency">ISO 4217, in the SDK's table of currencies.</param>
public sealed record PriceToPay(string Amount, string Currency);

/// <summary>An invoice made (or an earlier one of the order handed out again), or why none is.</summary>
public sealed class MakeResult
{
    private MakeResult(SattlemeInvoice? invoice, bool paid, string? refusal, string? errorCode, object[] arguments)
    {
        Invoice = invoice;
        Paid = paid;
        Refusal = refusal;
        ErrorCode = errorCode;
        RefusalArguments = arguments;
    }

    /// <summary>The order's invoice that may be paid, when one is made.</summary>
    public SattlemeInvoice? Invoice { get; }

    /// <summary>The SDK reported its reference paid already (an earlier try made it, and it was paid).</summary>
    public bool Paid { get; }

    /// <summary>When none is made: the plugin's resource that tells the customer why (a composite format).</summary>
    public string? Refusal { get; }

    /// <summary>The arguments of <see cref="Refusal" /> (a DateTime is in UTC: shown in the customer's time zone).</summary>
    public object[] RefusalArguments { get; }

    /// <summary>When none is made because a call failed: its code (SPEC.md §5, or the plugin's own).</summary>
    public string? ErrorCode { get; }

    /// <summary>An invoice made.</summary>
    public static MakeResult Made(SattlemeInvoice invoice, bool paid)
    {
        return new MakeResult(invoice, paid, null, null, []);
    }

    /// <summary>No invoice, for the reason <paramref name="refusal" />.</summary>
    public static MakeResult Refused(string refusal, string? errorCode = null, params object[] arguments)
    {
        return new MakeResult(null, false, refusal, errorCode, arguments);
    }
}

/// <summary>
///     Makes the invoices of orders (README.md, "Payments and orders"). The first one when the customer
///     places the order (GrandNode's IPaymentProvider.ProcessPayment, before it stores the order: a
///     refusal then lets the customer choose another payment method), a new one from the payment page
///     once the last one ended unpaid. For each:
///     <list type="bullet">
///         <item>
///             a record with a new random reference (128 bits of the CSPRNG), stored before the SDK is
///             asked for an invoice of it; a try that follows a failed one asks for the same reference,
///             and the SDK hands out the invoice it may have made meanwhile, or reports it paid;
///         </item>
///         <item>
///             the order locked in the database around the SDK's call (SattlemeStore.TryLock): two
///             requests at once (a double click, two servers) get one invoice;
///         </item>
///         <item>one invoice that may be paid per order: a new one only once the last ended unpaid;</item>
///         <item>an invoice that ends before GrandNode may cancel the order (Deadlines).</item>
///     </list>
/// </summary>
public class InvoiceMaker(
    SattlemeStore store,
    IntegrationKeys keys,
    ISattlemeGateway gateway,
    ISettingService settingService,
    IStoreService storeService,
    OrderNotes notes,
    Deadlines deadlines,
    ILogger<InvoiceMaker> logger,
    TimeProvider time)
{
    /// <summary>
    ///     The invoice of an order being placed (<paramref name="paymentTransaction" />, GrandNode's
    ///     ProcessPayment): made before GrandNode stores the order, under its GUID, for its total in the
    ///     customer's currency.
    /// </summary>
    public virtual async Task<MakeResult> MakeForPlacement(PaymentTransaction paymentTransaction)
    {
        ArgumentNullException.ThrowIfNull(paymentTransaction);
        if (paymentTransaction.OrderGuid == Guid.Empty)
            return MakeResult.Refused("Error.Unavailable", "error");
        var price = PriceOf(paymentTransaction.TransactionAmount, paymentTransaction.CurrencyCode);
        if (price is null)
            return MakeResult.Refused("Error.NotPayable", "currency");
        var now = UtcNow();
        var record = await store.GetOrMakeOrder(paymentTransaction.OrderGuid, paymentTransaction.StoreId,
            paymentTransaction.CustomerId, now);
        // The order is stored after this, at about this time: GrandNode may cancel it from then on.
        return await Make(record, price, null, paymentTransaction.OrderCode, await deadlines.CancellationOf(now));
    }

    /// <summary>
    ///     A new invoice for the placed order <paramref name="order" />, whose last invoice ended unpaid
    ///     (or made none): the payment page's "new invoice".
    /// </summary>
    public virtual async Task<MakeResult> MakeAgain(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (PaymentRules.IsCancelled(order) || order.PaymentStatusId != GrandPaymentStatus.Pending
                                            || order.PaymentMethodSystemName != SattlemeDefaults.ProviderSystemName)
            return MakeResult.Refused("Error.NotPending");
        var price = PriceOf(PaymentRules.Owed(order), order.CustomerCurrencyCode);
        if (price is null)
            return MakeResult.Refused("Error.NotPayable", "currency");
        var record = await store.GetOrMakeOrder(order.OrderGuid, order.StoreId, order.CustomerId, UtcNow());
        await store.SetOrderId(order.OrderGuid, order.Id);
        return await Make(record, price, order, order.Code, await deadlines.CancellationOf(order.CreatedOnUtc));
    }

    /// <summary>
    ///     The order made under <paramref name="order" />'s GUID was placed (GrandNode's OrderPlacedEvent):
    ///     its record learns its identifier, and its notes say which invoice was made for it.
    /// </summary>
    public virtual async Task OrderPlaced(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        await store.SetOrderId(order.OrderGuid, order.Id);
        foreach (var invoice in await store.GetInvoices(order.OrderGuid))
            if (StoredInvoice.Of(invoice) is { } made)
                await notes.Add(order, "Note.Created", invoice.Reference, made.Sats);
    }

    /// <summary>
    ///     The price of <paramref name="total" /> in <paramref name="currency" />, as the SDK takes it;
    ///     null when that currency is not one the SDK converts, or the total is not above 0.
    /// </summary>
    public static PriceToPay? PriceOf(double total, string? currency)
    {
        if (string.IsNullOrEmpty(currency) || Currencies.DigitsOf(currency) is not { } digits)
            return null;
        return PaymentRules.PriceAmount(total, digits) is { } amount ? new PriceToPay(amount, currency) : null;
    }

    private DateTime UtcNow()
    {
        return time.GetUtcNow().UtcDateTime;
    }

    private async Task<MakeResult> Make(SattlemeOrder record, PriceToPay price, Order? order, string? code,
        DateTime? cancellation)
    {
        var key = await keys.KeyOfStore(record.StoreId);
        if (key is null)
        {
            logger.LogWarning("sattle.me: no Bitcoin invoice can be made: no integration key is set for the store, or the one saved cannot be read");
            return MakeResult.Refused("Error.Unavailable", "no_key");
        }

        // The order's lock: another request making its invoice, or checking it, holds it until it is done.
        var lockName = SattlemeStore.OrderLock(record.OrderGuid);
        var started = time.GetTimestamp();
        string? owner;
        while (true)
        {
            var now = UtcNow();
            owner = await store.TryLock(lockName, now, now + SattlemeDefaults.CreateTimeout + SattlemeDefaults.LeaseMargin);
            if (owner is not null)
                break;
            if (time.GetElapsedTime(started) > SattlemeDefaults.CreateTimeout + SattlemeDefaults.LockWait)
                return MakeResult.Refused("Error.TryAgain", "busy");
            await Task.Delay(SattlemeStore.LockPoll, time);
        }

        var waited = time.GetElapsedTime(started);
        try
        {
            return await MakeLocked(record, price, order, code, key, waited, cancellation);
        }
        finally
        {
            await store.Unlock(lockName, owner);
        }
    }

    private async Task<MakeResult> MakeLocked(SattlemeOrder record, PriceToPay price, Order? order, string? code,
        string key, TimeSpan waited, DateTime? cancellation)
    {
        var invoices = await store.GetInvoices(record.OrderGuid);
        var now = UtcNow();
        var unixNow = time.GetUtcNow().ToUnixTimeSeconds();

        // One invoice that may be paid per order: that one (its page shows where it is), never a
        // second one.
        if (invoices.FirstOrDefault(PaymentRules.MayBePaid) is { } payable)
            return PaymentRules.SamePrice(payable, price.Amount, price.Currency)
                ? MakeResult.Made(payable, payable.State == "paid")
                : Busy(payable, unixNow);

        var last = invoices.LastOrDefault();
        if (last is { Final: true, State: "paid" })
            return MakeResult.Refused("Error.NotPending");
        if (last is { Final: true, Received: > 0 })
            return MakeResult.Refused("Error.Underpaid");

        // Waited long for another request that made no invoice: two calls in a row could outlast this one.
        if (waited > SattlemeDefaults.LockWait)
            return MakeResult.Refused("Error.TryAgain", "busy");

        var settings = await settingService.LoadSetting<SattlemePaymentSettings>(record.StoreId);
        var seconds = Deadlines.DurationSeconds(settings.MinutesToPay, now, cancellation);
        if (seconds < SattlemeDefaults.MinInvoiceSeconds)
            return MakeResult.Refused("Error.Deadline", "deadline");

        // A try that made no invoice (a timeout, an error) asks for the same reference again.
        SattlemeInvoice attempt;
        if (last is { InvoiceJson: null, Final: false } && PaymentRules.SamePrice(last, price.Amount, price.Currency))
        {
            attempt = last;
        }
        else
        {
            attempt = new SattlemeInvoice {
                OrderGuid = record.OrderGuid,
                Attempt = (last?.Attempt ?? 0) + 1,
                Reference = SattlemeDefaults.ReferencePrefix + SattlemeStore.NewSecret(16),
                PriceAmount = price.Amount,
                PriceCurrency = price.Currency,
                MadeOnUtc = now
            };
            await store.InsertInvoice(attempt);
        }

        string? json = null;
        var paid = false;
        Exception? failure = null;
        using (var timeout = new CancellationTokenSource(SattlemeDefaults.CreateTimeout, time))
        {
            try
            {
                var invoice = await gateway.ClientOf(key).CreateInvoice(new SdkOrder {
                    Ref = attempt.Reference,
                    Fiat = new Price(price.Amount, price.Currency),
                    DurationSeconds = seconds,
                    Note = await NoteOf(record.StoreId, code)
                }, timeout.Token);
                json = invoice.ToJson();
            }
            catch (InvoicePendingException pending)
            {
                // An earlier try of this reference failed once the SDK had made its invoice: that one.
                json = pending.Invoice.ToJson();
            }
            catch (OrderPaidException orderPaid)
            {
                // That invoice was paid already (this server lost it): stored, then checked, which
                // marks the order paid as any check does.
                json = orderPaid.Invoice.ToJson();
                paid = true;
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        }

        if (json is not null && Mismatch(json, price) is { } mismatch)
            failure = mismatch;
        if (failure is not null)
            return await Refuse(attempt, order, failure);

        var made = StoredInvoice.Of(new SattlemeInvoice { InvoiceJson = json })!;
        attempt.InvoiceJson = json;
        attempt.ExpiresAt = made.ExpiresAt;
        attempt.NextCheckOnUtc = UtcNow();
        attempt.Error = "";
        await store.SaveInvoice(attempt);
        if (order is not null)
            await notes.Add(order, "Note.Created", attempt.Reference, made.Sats);
        return MakeResult.Made(attempt, paid);
    }

    /// <summary>
    ///     Why the order cannot get a new invoice while <paramref name="payable" /> may still be paid: it
    ///     can be paid until a time; its time is over and its final status is being checked; or a payment
    ///     of it is being confirmed.
    /// </summary>
    private static MakeResult Busy(SattlemeInvoice payable, long now)
    {
        if (payable.Received > 0 || payable.State is "unconfirmed" or "paid")
            return MakeResult.Refused("Error.Confirming");
        var end = payable.ExpiresAt + SattlemeDefaults.GraceSeconds;
        return now < end
            ? MakeResult.Refused("Error.Pending", null, DateTimeOffset.FromUnixTimeSeconds(end).UtcDateTime)
            : MakeResult.Refused("Error.Checking");
    }

    /// <summary>Why the invoice <paramref name="json" /> must not be shown: it is not of the price asked.</summary>
    private static MismatchException? Mismatch(string json, PriceToPay price)
    {
        var made = StoredInvoice.Of(new SattlemeInvoice { InvoiceJson = json });
        var same = made is { FiatAmount: { } amount, FiatCurrency: { } currency }
                   && currency == price.Currency
                   && decimal.TryParse(amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var asked)
                   && asked == decimal.Parse(price.Amount, CultureInfo.InvariantCulture);
        return same
            ? null
            : new MismatchException($"an invoice of {made?.FiatAmount} {made?.FiatCurrency}, for a price of {price.Amount} {price.Currency}");
    }

    /// <summary>Logs why no invoice was made (never the key: the SDK's messages hold none), then tells the customer.</summary>
    private async Task<MakeResult> Refuse(SattlemeInvoice attempt, Order? order, Exception failure)
    {
        var code = PaymentRules.ErrorCode(failure);
        attempt.Error = code;
        await store.SaveInvoice(attempt);
        var transient = failure is SattlemeException { Retryable: true } || code == "timeout";
        var ofOrder = failure is InvalidOrderException or UnsupportedCurrencyException;
        if (transient || ofOrder)
            logger.LogWarning("sattle.me: no Bitcoin invoice for the reference {Reference}: {Code}: {Message}",
                attempt.Reference, code, failure.Message);
        else
            logger.LogError(code == "error" ? failure : null, "sattle.me: no Bitcoin invoice for the reference {Reference}: {Code}: {Message}",
                attempt.Reference, code, failure.Message);
        if (order is not null)
            await notes.Add(order, "Note.Failed", attempt.Reference, new NoteResource("ErrorCode." + code));
        return MakeResult.Refused(transient ? "Error.TryAgain" : ofOrder ? "Error.NotPayable" : "Error.Unavailable", code);
    }

    /// <summary>
    ///     What the merchant's app shows of the sale: the store's name and the order's code (GrandNode's
    ///     Order.Code, which its admin finds orders by; the order has no number yet when its first invoice
    ///     is made), 100 characters at most, no control character (the SDK refuses them).
    /// </summary>
    private async Task<string> NoteOf(string storeId, string? code)
    {
        var shop = await storeService.GetStoreById(storeId ?? "");
        var tag = code ?? "";
        var runes = (shop?.Name ?? "").EnumerateRunes()
            .Select(rune => Rune.IsControl(rune) || Rune.IsWhiteSpace(rune) ? new Rune(' ') : rune)
            .ToList();
        var words = string.Concat(runes.Select(rune => rune.ToString())).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var name = string.Join(' ', words).EnumerateRunes().ToList();
        // In code points, as the SDK counts them: the name, then " · " and the tag.
        var room = tag.Length == 0 ? 100 : 100 - 3 - tag.Length;
        if (name.Count > room)
            name = [.. name.Take(room - 1), new Rune('…')];
        var cleaned = string.Concat(name.Select(rune => rune.ToString())).Trim();
        if (cleaned.Length == 0)
            return tag.Length == 0 ? "GrandNode" : tag;
        return tag.Length == 0 ? cleaned : $"{cleaned} · {tag}";
    }
}
