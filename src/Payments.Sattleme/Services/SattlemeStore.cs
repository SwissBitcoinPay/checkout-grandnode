using Grand.Data;
using Grand.SharedKernel;
using Payments.Sattleme.Domain;
using System.Security.Cryptography;

namespace Payments.Sattleme.Services;

/// <summary>
///     The plugin's records in the shop's database (MongoDB, or LiteDB), through GrandNode's
///     repositories. An order's invoices are written only under the order's lock: a record inserted
///     under a name, which no second insert of that name can make (DuplicateKeyGrandException, on every
///     database GrandNode runs on), deleted by its holder or once its time is over. GrandNode's
///     conditional updates say nothing of whether they matched (IRepository.UpdateOneAsync), and are
///     not atomic on LiteDB (a read, then a write): the plugin's locks never rely on them.
/// </summary>
public class SattlemeStore(
    IRepository<SattlemeOrder> orders,
    IRepository<SattlemeInvoice> invoices,
    IRepository<SattlemeLock> locks)
{
    #region Orders

    /// <summary>The record of the order <paramref name="orderGuid" />, or null.</summary>
    public virtual async Task<SattlemeOrder?> GetOrder(Guid orderGuid)
    {
        return await orders.GetByIdAsync(SattlemeOrder.IdOf(orderGuid));
    }

    /// <summary>The records of the orders of the customer <paramref name="customerId" />.</summary>
    public virtual async Task<IList<SattlemeOrder>> GetOrdersOfCustomer(string customerId)
    {
        return await orders.ToListAsync(orders.Table.Where(order => order.CustomerId == customerId));
    }

    /// <summary>
    ///     The record of the order <paramref name="orderGuid" />, made (with the secret of its payment
    ///     page) when it has none. Two requests making it at once get the same one.
    /// </summary>
    public virtual async Task<SattlemeOrder> GetOrMakeOrder(Guid orderGuid, string storeId, string customerId, DateTime now)
    {
        var existing = await GetOrder(orderGuid);
        if (existing is not null)
            return existing;

        var made = new SattlemeOrder {
            Id = SattlemeOrder.IdOf(orderGuid),
            OrderGuid = orderGuid,
            StoreId = storeId ?? "",
            CustomerId = customerId ?? "",
            PageToken = NewSecret(32),
            MadeOnUtc = now
        };
        try
        {
            return await orders.InsertAsync(made);
        }
        catch (DuplicateKeyGrandException)
        {
            // Another request made it first: that one.
            return await GetOrder(orderGuid) ?? throw new InvalidOperationException("The order's record could not be made");
        }
    }

    /// <summary>Records that the customer of the order <paramref name="orderGuid" /> had their personal data removed.</summary>
    public virtual async Task MarkOrderShredded(Guid orderGuid)
    {
        var record = await GetOrder(orderGuid);
        if (record is { Shredded: false })
            await orders.UpdateField(record.Id, order => order.Shredded, true);
    }

    /// <summary>Records the identifier GrandNode gave the order <paramref name="orderGuid" />.</summary>
    public virtual async Task SetOrderId(Guid orderGuid, string orderId)
    {
        var record = await GetOrder(orderGuid);
        if (record is not null && record.OrderId != orderId)
            await orders.UpdateField(record.Id, order => order.OrderId, orderId);
    }

    #endregion

    #region Locks

    /// <summary>
    ///     Takes the lock <paramref name="name" /> until <paramref name="until" />, unless someone holds
    ///     it (until a time after <paramref name="now" />): the holder's secret, to release it, or null.
    /// </summary>
    public virtual async Task<string?> TryLock(string name, DateTime now, DateTime until)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var owner = NewSecret(16);
        if (await TryInsertLock(name, owner, until))
            return owner;

        // Held: by a holder that stopped, once its time is over. Deleted only then (the condition is
        // part of the deletion, atomic), and taken by whichever insert comes first.
        await locks.DeleteManyAsync(held => held.Id == name && held.HeldUntilUtc < now);
        return await TryInsertLock(name, owner, until) ? owner : null;
    }

    /// <summary>
    ///     Takes the lock <paramref name="name" /> for <paramref name="holdFor" />, trying every quarter of
    ///     a second for <paramref name="waitFor" /> at most: the holder's secret, or null.
    /// </summary>
    public virtual async Task<string?> WaitLock(string name, TimeSpan holdFor, TimeSpan waitFor, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        var started = time.GetTimestamp();
        while (true)
        {
            var now = time.GetUtcNow().UtcDateTime;
            if (await TryLock(name, now, now + holdFor) is { } owner)
                return owner;
            if (time.GetElapsedTime(started) > waitFor)
                return null;
            await Task.Delay(LockPoll, time);
        }
    }

    /// <summary>How often a request waiting for a lock tries to take it.</summary>
    public static readonly TimeSpan LockPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>Releases the lock <paramref name="name" /> that <paramref name="owner" /> holds (nothing when it no longer does).</summary>
    public virtual async Task Unlock(string name, string owner)
    {
        await locks.DeleteManyAsync(held => held.Id == name && held.Owner == owner);
    }

    /// <summary>The name of the lock of the order <paramref name="orderGuid" />: its invoices are made and checked under it.</summary>
    public static string OrderLock(Guid orderGuid)
    {
        return "order-" + orderGuid.ToString("N");
    }

    private async Task<bool> TryInsertLock(string name, string owner, DateTime until)
    {
        try
        {
            await locks.InsertAsync(new SattlemeLock { Id = name, Owner = owner, HeldUntilUtc = until });
            return true;
        }
        catch (DuplicateKeyGrandException)
        {
            return false;
        }
    }

    #endregion

    #region Invoices

    /// <summary>The record <paramref name="id" />, or null.</summary>
    public virtual async Task<SattlemeInvoice?> GetInvoice(string id)
    {
        return string.IsNullOrEmpty(id) ? null : await invoices.GetByIdAsync(id);
    }

    /// <summary>The invoices of the order <paramref name="orderGuid" />, oldest first.</summary>
    public virtual async Task<IList<SattlemeInvoice>> GetInvoices(Guid orderGuid)
    {
        return await invoices.ToListAsync(invoices.Table
            .Where(invoice => invoice.OrderGuid == orderGuid)
            .OrderBy(invoice => invoice.Attempt));
    }

    /// <summary>Stores a new try of an order, its reference made: before the SDK is asked for an invoice of it.</summary>
    public virtual async Task InsertInvoice(SattlemeInvoice invoice)
    {
        await invoices.InsertAsync(invoice);
    }

    /// <summary>Stores the record <paramref name="invoice" /> as it is (its order's lock held).</summary>
    public virtual async Task SaveInvoice(SattlemeInvoice invoice)
    {
        await invoices.UpdateAsync(invoice);
    }

    /// <summary>The invoices whose background check is due at <paramref name="now" />, the longest due first.</summary>
    public virtual async Task<IList<SattlemeInvoice>> GetDue(DateTime now, int take)
    {
        return await invoices.ToListAsync(invoices.Table
            .Where(invoice => !invoice.Final && invoice.InvoiceJson != null && invoice.NextCheckOnUtc != null
                              && invoice.NextCheckOnUtc <= now)
            .OrderBy(invoice => invoice.NextCheckOnUtc)
            .Take(take));
    }

    /// <summary>The invoices made before <paramref name="madeBefore" /> whose final status is still unknown.</summary>
    public virtual async Task<IList<SattlemeInvoice>> GetUnsettledMadeBefore(DateTime madeBefore, int take)
    {
        return await invoices.ToListAsync(invoices.Table
            .Where(invoice => !invoice.Final && invoice.InvoiceJson != null && invoice.MadeOnUtc < madeBefore)
            .OrderBy(invoice => invoice.MadeOnUtc)
            .Take(take));
    }

    /// <summary>How many invoices are made and not final: a payment may still come for each.</summary>
    public virtual async Task<int> CountUnsettled()
    {
        return await invoices.CountAsync(invoices.Table.Where(invoice => !invoice.Final && invoice.InvoiceJson != null));
    }

    #endregion

    #region Utilities

    /// <summary><paramref name="bytes" /> bytes of the operating system's CSPRNG, in hex.</summary>
    public static string NewSecret(int bytes)
    {
        return Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));
    }

    #endregion
}
