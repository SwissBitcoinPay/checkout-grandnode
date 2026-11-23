using Grand.Business.Core.Interfaces.Checkout.Orders;
using Grand.Business.Core.Interfaces.System.ScheduleTasks;
using Microsoft.Extensions.Logging;

namespace Payments.Sattleme.Services;

/// <summary>
///     The background checks (README.md, "Background checks"): the SDK has no webhooks, so GrandNode's
///     scheduler runs this task every minute (its BackgroundServiceTask, one run at a time across the
///     shop's servers: ScheduleTaskService.TryClaimTaskRun). Each run checks the invoices whose check is
///     due when it starts, the longest due first (PaymentRules.NextCheck says when, counted from the
///     run's start: at every run while an invoice can be paid, around the end of its grace period, then
///     every fifth run until its final status is known, less often after failures), at most 20 and for
///     about 45 seconds, then gives up on the invoices still unsettled 90 days after they were made,
///     with a note on their order.
/// </summary>
public class SattlemeCheckTask(
    SattlemeStore store,
    PaymentChecker checker,
    PersonalDataShredder shredder,
    IOrderService orderService,
    OrderNotes notes,
    ILogger<SattlemeCheckTask> logger,
    TimeProvider time) : IScheduleTask
{
    /// <inheritdoc />
    public async Task Execute()
    {
        var started = time.GetTimestamp();
        var now = time.GetUtcNow().UtcDateTime;

        foreach (var invoice in await store.GetDue(now, SattlemeDefaults.TaskBatch))
        {
            // A check that could end after the run's budget waits for the next run: the others first.
            if (SattlemeDefaults.TaskBudget - time.GetElapsedTime(started) < SattlemeDefaults.CheckTimeout)
                break;
            // Skipped when the payment page's check holds its order or just ended: that check set when it is
            // due again (the page checks it every few seconds meanwhile).
            await checker.Check(invoice.Id, SattlemeDefaults.PageInterval, SattlemeDefaults.CheckTimeout, now);
        }

        foreach (var invoice in await store.GetUnsettledMadeBefore(now - SattlemeDefaults.GiveUpAfter, SattlemeDefaults.TaskBatch))
            await GiveUp(invoice.Id);
    }

    /// <summary>No final status after 90 days: the invoice is no longer checked, and its order says so.</summary>
    private async Task GiveUp(string invoiceId)
    {
        var invoice = await store.GetInvoice(invoiceId);
        if (invoice is null)
            return;
        var lockName = SattlemeStore.OrderLock(invoice.OrderGuid);
        var now = time.GetUtcNow().UtcDateTime;
        var owner = await store.TryLock(lockName, now, now + SattlemeDefaults.CheckTimeout + SattlemeDefaults.LeaseMargin);
        if (owner is null)
            return;
        try
        {
            invoice = await store.GetInvoice(invoiceId);
            if (invoice is null || invoice.Final)
                return;
            invoice.Final = true;
            invoice.Error = "abandoned";
            invoice.NextCheckOnUtc = null;
            await store.SaveInvoice(invoice);
            await shredder.ShredIfFinal(invoice, (await store.GetOrder(invoice.OrderGuid))?.Shredded == true);
            logger.LogWarning("sattle.me: the Bitcoin invoice {Reference} had no final status after {Days} days: its checks stopped",
                invoice.Reference, SattlemeDefaults.GiveUpAfter.Days);
            var order = await orderService.GetOrderByGuid(invoice.OrderGuid);
            if (order is not null)
                await notes.Alert(order, "Note.Abandoned", invoice.Reference, SattlemeDefaults.GiveUpAfter.Days);
        }
        finally
        {
            await store.Unlock(lockName, owner);
        }
    }
}
