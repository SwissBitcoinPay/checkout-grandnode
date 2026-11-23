using Grand.Business.Core.Interfaces.Catalog.Prices;
using Grand.Business.Core.Interfaces.Checkout.Orders;
using Grand.Business.Core.Interfaces.Common.Directory;
using Grand.Business.Core.Interfaces.Common.Localization;
using Grand.Domain.Orders;
using Grand.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Payments.Sattleme.Domain;
using Payments.Sattleme.Models;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using GrandPaymentStatus = Grand.Domain.Payments.PaymentStatus;

namespace Payments.Sattleme.Services;

/// <summary>
///     The payment page and the order pages' blocks: who may open the payment page (the secret of its
///     link, compared in constant time), and what they show.
/// </summary>
public class PaymentPages(
    SattlemeStore store,
    IOrderService orderService,
    ICurrencyService currencyService,
    IPriceFormatter priceFormatter,
    IDateTimeService dateTimeService,
    ITranslationService translationService,
    IContextAccessor contextAccessor,
    LinkGenerator linkGenerator,
    IHttpContextAccessor httpContextAccessor,
    TimeProvider time)
{
    private static readonly Regex _txidPattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex _hashPattern = new("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex _addressPattern = new("^[a-z0-9]{14,90}$", RegexOptions.CultureInvariant);

    /// <summary>
    ///     The order of the payment page's link (its GUID <paramref name="orderGuid" />, in hex, and its
    ///     secret <paramref name="token" />), with the plugin's record of it; null when the link is not one
    ///     (an order's number or GUID alone never opens it).
    /// </summary>
    public virtual async Task<(SattlemeOrder Record, Order Order)?> Authorize(string? orderGuid, string? token)
    {
        if (!Guid.TryParseExact(orderGuid ?? "", "N", out var guid) || string.IsNullOrEmpty(token) || token.Length != 64)
            return null;
        var record = await store.GetOrder(guid);
        if (record is null || !SameSecret(record.PageToken, token))
            return null;
        var order = await orderService.GetOrderByGuid(guid);
        if (order is null || order.Deleted || order.PaymentMethodSystemName != SattlemeDefaults.ProviderSystemName)
            return null;
        return (record, order);
    }

    /// <summary>Whether two secrets are the same, compared in constant time.</summary>
    public static bool SameSecret(string? expected, string? given)
    {
        if (string.IsNullOrEmpty(expected) || given is null)
            return false;
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(given);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>The order's last invoice (its last try), or null.</summary>
    public virtual async Task<SattlemeInvoice?> LastInvoice(Guid orderGuid)
    {
        return (await store.GetInvoices(orderGuid)).LastOrDefault();
    }

    /// <summary>The payment page of <paramref name="order" />, whose last invoice is <paramref name="invoice" /> (null: none made).</summary>
    public virtual async Task<PaymentPageModel> PreparePage(SattlemeOrder record, Order order, SattlemeInvoice? invoice)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(order);
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var phase = PaymentRules.PhaseOf(order, invoice, now);
        var stored = invoice is null ? null : StoredInvoice.Of(invoice);
        var values = new { orderGuid = record.OrderGuid.ToString("N"), k = record.PageToken };
        var linkValues = new { orderGuid = record.OrderGuid.ToString("N") };
        var model = new PaymentPageModel {
            Phase = PhaseName(phase),
            OrderNumber = order.OrderNumber.ToString(CultureInfo.CurrentCulture),
            OrderUrl = Path("OrderDetails", new { orderId = order.Id }),
            OrderGuid = record.OrderGuid.ToString("N"),
            Token = record.PageToken,
            StatusUrl = Path(SattlemeDefaults.Route.Status, values),
            CheckUrl = Path(SattlemeDefaults.Route.Check, linkValues),
            NewInvoiceUrl = Path(SattlemeDefaults.Route.NewInvoice, linkValues),
            CanMakeNew = order.PaymentStatusId == GrandPaymentStatus.Pending && !PaymentRules.IsCancelled(order)
                                                                             && (phase == PaymentPhase.None || (phase == PaymentPhase.Expired && !PaymentRules.SomethingCame(invoice!))),
            Version = Version(phase, invoice, stored),
            PollSeconds = phase switch {
                PaymentPhase.Open or PaymentPhase.Underpaid or PaymentPhase.Arrived => 3,
                PaymentPhase.Ended => 5,
                PaymentPhase.Unconfirmed => 30,
                _ => null
            }
        };
        if (stored is null)
            return model;

        var underpaid = phase == PaymentPhase.Underpaid;
        var toPay = underpaid ? stored.RestSats ?? 0 : stored.Sats;
        var uri = underpaid ? stored.RestPaymentUri : stored.PaymentUri;
        var show = phase is PaymentPhase.Open or PaymentPhase.Underpaid;
        uri = uri is not null && (uri.StartsWith("bitcoin:", StringComparison.Ordinal) || uri.StartsWith("lightning:", StringComparison.Ordinal))
            ? uri
            : null;
        model.HasOnchain = stored.OnchainAddress is not null;
        model.Sats = Sats(stored.Sats);
        model.ToPaySats = Sats(toPay);
        model.ToPayBtc = Btc(toPay);
        model.ReceivedSats = Sats(stored.Received);
        model.HasReceived = stored.Received > 0;
        model.Confirmations = stored.Confirmations ?? 0;
        model.Price = await Price(stored);
        model.SecondsLeft = Math.Max(0, stored.ExpiresAt - now);
        model.TimeLeft = $"{model.SecondsLeft / 60}:{model.SecondsLeft % 60:00}";
        model.Until = Time(stored.ExpiresAt, "t");
        if (show && uri is not null)
        {
            model.Uri = uri;
            model.QrSvg = QrSvg.Of(uri, Resource("Pay.QrLabel"));
            model.Lightning = underpaid ? stored.RestBolt11 : stored.Bolt11;
            // On-chain to the invoice's address when its URI says so (a rest below 1 000 sats is Lightning only).
            model.Address = uri.StartsWith("bitcoin:", StringComparison.Ordinal) ? stored.OnchainAddress : null;
        }

        return model;
    }

    /// <summary>What the payment page's script gets: where the payment is, and the page's version.</summary>
    public virtual (string Phase, string Version) PrepareStatus(Order order, SattlemeInvoice? invoice)
    {
        var phase = PaymentRules.PhaseOf(order, invoice, time.GetUtcNow().ToUnixTimeSeconds());
        return (PhaseName(phase), Version(phase, invoice, invoice is null ? null : StoredInvoice.Of(invoice)));
    }

    /// <summary>What the customer's order page says of its payment.</summary>
    public virtual OrderPaymentModel PrepareOrderPayment(SattlemeOrder record, Order order, SattlemeInvoice? invoice)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(order);
        var phase = PaymentRules.PhaseOf(order, invoice, time.GetUtcNow().ToUnixTimeSeconds());
        var stored = invoice is null ? null : StoredInvoice.Of(invoice);
        // Ended with something received: the block says what the payment page says (what came, of its
        // sats; the merchant settles it), and leads nowhere: the page has nothing more.
        var underpaid = phase == PaymentPhase.Expired && stored is { Received: > 0 };
        return new OrderPaymentModel {
            Phase = PhaseName(phase),
            PayUrl = Path(SattlemeDefaults.Route.Pay, new { orderGuid = record.OrderGuid.ToString("N"), k = record.PageToken }),
            Until = invoice?.InvoiceJson is null ? null : Time(invoice.ExpiresAt, "t"),
            HasReceived = underpaid,
            ReceivedSats = Sats(stored?.Received ?? 0),
            Sats = Sats(stored?.Sats ?? 0),
            ShowPayLink = phase is not (PaymentPhase.Paid or PaymentPhase.Cancelled or PaymentPhase.Review) && !underpaid
        };
    }

    /// <summary>What the order's page in the admin and store areas shows of its invoices, the latest first.</summary>
    public virtual async Task<AdminOrderPaymentModel> PrepareAdminOrderPayment(Order order, IList<SattlemeInvoice> invoices)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(invoices);
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var model = new AdminOrderPaymentModel();
        foreach (var invoice in invoices.OrderByDescending(invoice => invoice.Attempt))
            model.Invoices.Add(await PrepareAdminInvoice(invoice));

        if (invoices.FirstOrDefault(PaymentRules.MayBePaid) is { } payable)
        {
            var end = payable.ExpiresAt + SattlemeDefaults.GraceSeconds;
            // Payable while nothing came: not once paid (in Lightning: Received stays 0), nor while a
            // payment is being confirmed.
            model.Warning = now < end && !PaymentRules.SomethingCame(payable) && payable.State != "unconfirmed"
                ? string.Format(CultureInfo.CurrentCulture, Resource("Admin.Warning.Payable"), Time(end, "G"))
                : Resource("Admin.Warning.Confirming");
        }

        return model;
    }

    /// <summary>An error's code in plain words (the code itself when it is not known).</summary>
    public virtual string ErrorText(string code)
    {
        var languageId = contextAccessor.WorkContext?.WorkingLanguage?.Id ?? "";
        var text = translationService.GetResource(SattlemeDefaults.ResourcePrefix + "ErrorCode." + code, languageId, "", true);
        return string.IsNullOrEmpty(text) ? code : text;
    }

    /// <summary>An amount in sats, in bitcoins, exactly: 49 000 is 0.00049.</summary>
    public static string Btc(long sats)
    {
        return (sats / 100_000_000m).ToString("0.########", CultureInfo.InvariantCulture);
    }

    private async Task<AdminInvoiceModel> PrepareAdminInvoice(SattlemeInvoice invoice)
    {
        var stored = StoredInvoice.Of(invoice);
        var model = new AdminInvoiceModel {
            Reference = invoice.Reference,
            State = Resource(StateResource(invoice)),
            Created = Time(invoice.MadeOnUtc),
            LastCheck = invoice.CheckedOnUtc is { } checkedOn ? Time(checkedOn) : null,
            NextCheck = !invoice.Final && invoice.NextCheckOnUtc is { } next ? Time(next) : null,
            Error = string.IsNullOrEmpty(invoice.Error) || invoice.Error == "abandoned" ? null : ErrorText(invoice.Error),
            Shredded = invoice.Shredded,
            Amount = $"{invoice.PriceAmount} {invoice.PriceCurrency}"
        };
        if (stored is null)
            return model;

        model.Note = stored.Note;
        model.Amount = $"{Sats(stored.Sats)} sats ({Btc(stored.Sats)} BTC), {stored.FiatAmount ?? invoice.PriceAmount} {stored.FiatCurrency ?? invoice.PriceCurrency}";
        if (stored.RatePrice is not null)
            model.Rate = string.Format(CultureInfo.CurrentCulture, Resource("Admin.RateValue"),
                stored.RatePrice, stored.FiatCurrency, stored.RateSource,
                stored.RateFetchedAt is { } fetched ? Time(fetched, "G") : "");
        model.Expires = Time(stored.ExpiresAt, "G");
        model.Received = Received(stored);
        model.Confirmations = stored.Confirmations;
        model.Address = stored.OnchainAddress;
        model.AddressLink = stored.OnchainAddress is { } address && _addressPattern.IsMatch(address);
        model.Txids = [.. stored.Txids.Where(txid => _txidPattern.IsMatch(txid))];
        // What came of an underpayment (open with what came, or ended underpaid): its status gives no
        // transactions, and none was listed before (only a payment being confirmed or paid lists them).
        model.TransactionsAtAddress = model.Txids.Count == 0 && stored.Received > 0 && model.AddressLink;
        model.Proofs = [.. stored.Preimages.Select(preimage => ProofOf(preimage, stored.PaymentHash))];
        return await Task.FromResult(model);
    }

    /// <summary>
    ///     The proof of a Lightning payment: <paramref name="preimage" />, and the payment hash it proves, its
    ///     SHA-256 (computed: the status gives the preimage only), the invoice's own when it equals
    ///     <paramref name="invoiceHash" />.
    /// </summary>
    public static AdminProofModel ProofOf(string preimage, string? invoiceHash)
    {
        ArgumentNullException.ThrowIfNull(preimage);
        if (!_hashPattern.IsMatch(preimage))
            return new AdminProofModel(preimage, null, false);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Convert.FromHexString(preimage)));
        return new AdminProofModel(preimage, hash, string.Equals(hash, invoiceHash, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     What came, for the admin, once checked and when something came: in sats, and how once paid (in
    ///     Lightning: its Lightning invoice's amount, which the SDK's status does not repeat; on-chain; or
    ///     both, in all). Never "0 sats" for an invoice paid in Lightning.
    /// </summary>
    private string? Received(StoredInvoice stored)
    {
        if (stored.State is null || stored.Came == 0)
            return null;
        var resource = stored.State != "paid" ? null : stored.Method switch {
            "lightning" => "Admin.ReceivedLightning",
            "onchain" => "Admin.ReceivedOnchain",
            "mixed" => "Admin.ReceivedMixed",
            _ => null
        };
        return resource is null
            ? $"{Sats(stored.Came)} sats"
            : string.Format(CultureInfo.CurrentCulture, Resource(resource), Sats(stored.Came));
    }

    /// <summary>
    ///     The admin's words for the state of <paramref name="invoice" /> (a resource of the plugin): what its
    ///     last status says, "ended underpaid" for an invoice that ended with something received (as its
    ///     notes, the store owner's e-mail and the customer's pages say), or why there is none: not checked
    ///     yet, or checked without a status read (its checks failed: the tab shows the last error, and when
    ///     it is checked again).
    /// </summary>
    public static string StateResource(SattlemeInvoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        if (invoice.Error == "abandoned")
            return "State.abandoned";
        if (invoice.InvoiceJson is null)
            return "State.none";
        return invoice.State switch {
            null when invoice.CheckedOnUtc is null => "State.unchecked",
            null => "State.uncheckedFailed",
            "expired" when invoice.Received > 0 => "State.expiredUnderpaid",
            var state => "State." + state
        };
    }

    private string Resource(string name)
    {
        return translationService.GetResource(SattlemeDefaults.ResourcePrefix + name);
    }

    private async Task<string?> Price(StoredInvoice stored)
    {
        if (stored.FiatAmount is null || stored.FiatCurrency is null
                                      || !decimal.TryParse(stored.FiatAmount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount))
            return null;
        var currency = await currencyService.GetCurrencyByCode(stored.FiatCurrency);
        return currency is null
            ? $"{stored.FiatAmount} {stored.FiatCurrency}"
            : priceFormatter.FormatPrice((double)amount, currency);
    }

    private string Time(long unixSeconds, string format)
    {
        return dateTimeService.ConvertToUserTime(DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime, DateTimeKind.Utc)
            .ToString(format, CultureInfo.CurrentCulture);
    }

    private string Time(DateTime utc)
    {
        return dateTimeService.ConvertToUserTime(DateTime.SpecifyKind(utc, DateTimeKind.Utc), DateTimeKind.Utc)
            .ToString("G", CultureInfo.CurrentCulture);
    }

    private string Path(string routeName, object values)
    {
        var context = httpContextAccessor.HttpContext;
        return (context is null
            ? linkGenerator.GetPathByRouteValues(routeName, values)
            : linkGenerator.GetPathByRouteValues(context, routeName, values)) ?? "";
    }

    private static string PhaseName(PaymentPhase phase)
    {
        return phase.ToString().ToLowerInvariant();
    }

    /// <summary>An amount in sats, as the customer's language writes numbers.</summary>
    private static string Sats(long sats)
    {
        return sats.ToString("N0", CultureInfo.CurrentCulture);
    }

    /// <summary>What the page shows, in a few characters: its script reloads it when this changes.</summary>
    private static string Version(PaymentPhase phase, SattlemeInvoice? invoice, StoredInvoice? stored)
    {
        var shown = string.Join('|', phase, invoice?.Id, stored?.Received, stored?.RestBolt11, stored?.RestPaymentUri, stored?.Confirmations);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(shown)))[..16];
    }
}
