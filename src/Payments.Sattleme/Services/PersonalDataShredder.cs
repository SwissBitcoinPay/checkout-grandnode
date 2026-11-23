using Microsoft.Extensions.Logging;
using Payments.Sattleme.Domain;
using System.Text.Json.Nodes;

namespace Payments.Sattleme.Services;

/// <summary>
///     Removes what leads to a customer's coins when GrandNode deletes the customer
///     (CustomerService.DeleteCustomer: the admin's Delete, the customer's own "Delete account", the
///     API; it keeps their orders, empties the customer's personal data, then publishes
///     EntityDeleted&lt;Customer&gt;). A Bitcoin payment holds no name nor e-mail, but an on-chain one is
///     public: the deposit address the customer paid, and the transactions that paid it, lead anyone
///     to the customer's coins and wallet on the blockchain. Those go from the invoices of the
///     customer's orders. What stays is not personal data on its own: the references, amounts, rates,
///     dates and states, the Lightning invoices (which name the merchant's node, never the customer's)
///     and the proofs of payment. An invoice whose final status is not known yet keeps what its checks
///     need until it is final (PaymentChecker shreds it then).
/// </summary>
public class PersonalDataShredder(SattlemeStore store, ILogger<PersonalDataShredder> logger, TimeProvider time)
{
    /// <summary>What replaces a value removed.</summary>
    public const string Removed = "█";

    /// <summary>The customer <paramref name="customerId" /> was deleted: their invoices lose what leads to their coins.</summary>
    public virtual async Task ShredCustomer(string customerId)
    {
        if (string.IsNullOrEmpty(customerId))
            return;
        foreach (var record in await store.GetOrdersOfCustomer(customerId))
        {
            await store.MarkOrderShredded(record.OrderGuid);
            // The order's invoices are written under its lock: a check under way ends first.
            var lockName = SattlemeStore.OrderLock(record.OrderGuid);
            var owner = await store.WaitLock(lockName, SattlemeDefaults.CheckTimeout + SattlemeDefaults.LeaseMargin,
                SattlemeDefaults.CreateTimeout + SattlemeDefaults.LeaseMargin, time);
            if (owner is null)
            {
                logger.LogError("sattle.me: the Bitcoin invoices of a deleted customer's order could not be emptied now: its lock is held");
                continue;
            }

            try
            {
                foreach (var invoice in await store.GetInvoices(record.OrderGuid))
                    await ShredIfFinal(invoice, true);
            }
            finally
            {
                await store.Unlock(lockName, owner);
            }
        }
    }

    /// <summary>
    ///     <paramref name="invoice" /> loses what led to the customer's coins, when it is final and its
    ///     customer's data was removed (<paramref name="removed" />); its order's lock held.
    /// </summary>
    public virtual async Task ShredIfFinal(SattlemeInvoice invoice, bool removed)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        if (!removed || !invoice.Final || invoice.Shredded)
            return;
        invoice.InvoiceJson = ShredInvoice(invoice.InvoiceJson);
        invoice.StatusJson = ShredStatus(invoice.StatusJson);
        invoice.Shredded = true;
        await store.SaveInvoice(invoice);
    }

    /// <summary>An invoice's JSON without its deposit address, which its payment URI (BIP-21) holds too.</summary>
    public static string? ShredInvoice(string? json)
    {
        if (json is null || JsonNode.Parse(json) is not JsonObject invoice)
            return json;
        if (invoice["onchainAddress"] is JsonValue)
        {
            invoice["onchainAddress"] = Removed;
            invoice["paymentUri"] = Removed;
        }

        return invoice.ToJsonString();
    }

    /// <summary>A status's JSON without the transactions that paid the invoice, nor the rest to pay (whose QR code holds the address).</summary>
    public static string? ShredStatus(string? json)
    {
        if (json is null || JsonNode.Parse(json) is not JsonObject status)
            return json;
        if (status["txids"] is JsonArray)
            status["txids"] = new JsonArray();
        if (status["rest"] is JsonObject)
            status["rest"] = null;
        return status.ToJsonString();
    }
}
