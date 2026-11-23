using GrandSattleme.Sattleme.Checkout;
using Payments.Sattleme.Services;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Misc.SattlemeE2e;

/// <summary>
/// The SDK, faked for the end-to-end test: the real SDK still checks each key; invoices are made
/// here (1 000 sats per unit of the price), and paid in Lightning, or underpaid on-chain, when the
/// test says so (E2eController).
/// </summary>
public class E2eGateway : ISattlemeGateway
{
    private readonly ConcurrentDictionary<string, Invoice> _invoices = new();
    /// <summary>The proof of every payment of the fake (a preimage, in hex).</summary>
    public static readonly string Preimage = new('1', 64);

    private readonly ConcurrentDictionary<string, bool> _paid = new();
    private readonly ConcurrentDictionary<string, long> _received = new();

    /// <summary>The references of the invoices made, oldest first.</summary>
    public IList<string> References => [.. _invoices.Values.OrderBy(invoice => invoice.CreatedAt).Select(invoice => invoice.Ref)];

    /// <summary>The invoice of <paramref name="reference"/> is paid (with Lightning).</summary>
    public bool Pay(string reference)
    {
        return _invoices.ContainsKey(reference) && _paid.TryAdd(reference, true);
    }

    /// <summary>
    /// <paramref name="sats"/> of the invoice of <paramref name="reference"/> came on-chain, less
    /// than its amount: open with its rest until its end, then expired with what came.
    /// </summary>
    public bool Underpay(string reference, long sats)
    {
        return _invoices.TryGetValue(reference, out var invoice) && sats > 0 && sats < long.Parse(invoice.Sats, CultureInfo.InvariantCulture)
            && _received.TryAdd(reference, sats);
    }

    /// <inheritdoc/>
    public ISattlemeClient ClientOf(string key)
    {
        _ = new SattlemeClient(new SattlemeClientOptions { Key = key });
        return new Client(this);
    }

    private sealed class Client : ISattlemeClient
    {
        private readonly E2eGateway _gateway;

        public Client(E2eGateway gateway)
        {
            _gateway = gateway;
        }

        public Task<Merchant> GetMerchant(CancellationToken cancellationToken)
        {
            return Task.FromResult(new Merchant("E2E Bakery", "1", "100000000", 10));
        }

        public Task<Invoice> CreateInvoice(Order order, CancellationToken cancellationToken)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var amount = order.Fiat!.Amount;
            var sats = (long)(decimal.Parse(amount, CultureInfo.InvariantCulture) * 1000m);
            var bolt11 = "lnbc" + sats.ToString(CultureInfo.InvariantCulture) + "n1e2e" + order.Ref.Replace("-", "", StringComparison.Ordinal);
            const string address = "bc1pmzfrwwndsqmk5yh69yjr5lfgfg4ev8c0tsc06e";
            var json = new JsonObject {
                ["ref"] = order.Ref,
                ["bolt11"] = bolt11,
                // The hash the fake's proof of payment (Preimage) proves, as a real invoice's.
                ["paymentHash"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(Preimage))),
                ["verifyUrl"] = "https://wallet.example/verify/" + order.Ref,
                ["onchainAddress"] = address,
                ["paymentUri"] = $"bitcoin:{address}?amount={(sats / 100_000_000m).ToString("0.########", CultureInfo.InvariantCulture)}&lightning={bolt11}",
                ["sats"] = sats.ToString(CultureInfo.InvariantCulture),
                ["fiat"] = new JsonObject { ["amount"] = amount, ["currency"] = order.Fiat.Currency, ["minor"] = (decimal.Parse(amount, CultureInfo.InvariantCulture) * 100m).ToString("0", CultureInfo.InvariantCulture), ["digits"] = 2 },
                ["rate"] = new JsonObject { ["source"] = "e2e", ["currency"] = order.Fiat.Currency, ["price"] = "100000", ["fetchedAt"] = now, ["time"] = null },
                ["note"] = order.Note ?? order.Ref,
                ["createdAt"] = now,
                ["expiresAt"] = now + (order.DurationSeconds ?? 900),
                ["checkoutUrl"] = null,
                ["redirectUrl"] = null,
            };
            var invoice = Invoice.FromJson(json.ToJsonString());
            _gateway._invoices[order.Ref] = invoice;
            return Task.FromResult(invoice);
        }

        public Task<PaymentStatus> GetStatus(IInvoiceToCheck invoice, CancellationToken cancellationToken)
        {
            if (_gateway._paid.ContainsKey(invoice.Ref!))
                return Task.FromResult<PaymentStatus>(PaymentStatus.Paid.InLightning(Preimage));
            var received = _gateway._received.GetValueOrDefault(invoice.Ref!);
            var text = received.ToString(CultureInfo.InvariantCulture);
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= invoice.ExpiresAt + 120)
                return Task.FromResult<PaymentStatus>(new PaymentStatus.Expired(text));
            if (received == 0)
                return Task.FromResult<PaymentStatus>(new PaymentStatus.Open(invoice.ExpiresAt, "0", null));
            var rest = (long.Parse(invoice.Sats, CultureInfo.InvariantCulture) - received).ToString(CultureInfo.InvariantCulture);
            var bolt11 = "lnbc" + rest + "n1e2erest";
            return Task.FromResult<PaymentStatus>(new PaymentStatus.Open(invoice.ExpiresAt, text, new Rest(rest, bolt11, "lightning:" + bolt11)));
        }
    }
}
