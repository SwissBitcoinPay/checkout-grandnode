using GrandSattleme.Sattleme.Checkout;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Payments.Sattleme.Services;

/// <summary>
///     The SDK's clients, one per integration key for the application (the SDK's README, "In a
///     platform's plugin": a singleton per key, thread-safe, holding no connection between calls), with
///     the plugin's timeouts, its warnings going to GrandNode's logging (the SDK never gives its logger
///     a secret).
/// </summary>
public class SattlemeGateway(ILoggerFactory loggerFactory) : ISattlemeGateway
{
    // By the key's SHA-256: the dictionary holds no copy of the key besides the client's own.
    private readonly ConcurrentDictionary<string, ISattlemeClient> _clients = new(StringComparer.Ordinal);
    private readonly ILogger _logger = loggerFactory.CreateLogger("Payments.Sattleme.Sdk");

    /// <inheritdoc />
    public ISattlemeClient ClientOf(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        if (_clients.TryGetValue(id, out var client))
            return client;

        // Made outside GetOrAdd's factory: an invalid key throws from here, before anything is stored.
        var made = new SdkClient(new SattlemeClient(new SattlemeClientOptions {
            Key = key,
            RelayTimeoutMs = SattlemeDefaults.RelayTimeoutMs,
            HttpTimeoutMs = SattlemeDefaults.HttpTimeoutMs,
            Logger = _logger
        }));
        return _clients.GetOrAdd(id, made);
    }

    /// <summary>The SDK's client, as the plugin asks it.</summary>
    private sealed class SdkClient(SattlemeClient client) : ISattlemeClient
    {
        public Task<Merchant> GetMerchant(CancellationToken cancellationToken)
        {
            return client.GetMerchantAsync(cancellationToken);
        }

        public Task<Invoice> CreateInvoice(Order order, CancellationToken cancellationToken)
        {
            return client.CreateInvoiceAsync(order, cancellationToken);
        }

        public Task<PaymentStatus> GetStatus(IInvoiceToCheck invoice, CancellationToken cancellationToken)
        {
            return client.GetStatusAsync(invoice, cancellationToken);
        }

        public override string ToString()
        {
            return client.ToString();
        }
    }
}
