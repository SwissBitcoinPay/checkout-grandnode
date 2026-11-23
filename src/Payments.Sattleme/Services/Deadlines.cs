using Grand.Business.Core.Interfaces.System.ScheduleTasks;
using Grand.Domain.Common;

namespace Payments.Sattleme.Services;

/// <summary>
///     When GrandNode would cancel an unpaid order, and with it free its stock (README.md, "Deadlines").
///     GrandNode's scheduled task "Cancel unpaid and pending orders", when it is enabled (it is not by
///     default: InstallDataScheduleTasks), cancels the orders whose payment and status are pending and
///     which were made before the day, in UTC, of SystemSettings.DaysToCancelUnpaidOrder days ago
///     (CancelOrderScheduledTask.CalculateStartCancelDate, OrderService.CancelExpiredOrders): an order
///     made at <c>t</c> can be cancelled from midnight after <c>t + days</c>. An invoice ends before
///     then, its grace period and a margin included; the order is also kept from being cancelled while
///     a payment of it may still come (CancelOrderGuard).
/// </summary>
public class Deadlines(SystemSettings systemSettings, IScheduleTaskService scheduleTaskService)
{
    /// <summary>The name GrandNode gives its task (Grand.Module.ScheduledTasks' StartupApplication).</summary>
    public const string CancelTaskName = "Cancel unpaid and pending orders";

    /// <summary>
    ///     The first moment GrandNode may cancel an unpaid order made at <paramref name="madeOnUtc" />, or
    ///     null when it cancels none (its task disabled, or no number of days set).
    /// </summary>
    public virtual async Task<DateTime?> CancellationOf(DateTime madeOnUtc)
    {
        if (systemSettings.DaysToCancelUnpaidOrder is not { } days)
            return null;
        var task = await scheduleTaskService.GetTaskByName(CancelTaskName);
        if (task is not { Enabled: true })
            return null;
        return EarliestCancellation(madeOnUtc, days);
    }

    /// <summary>
    ///     The first moment at which an order made at <paramref name="madeOnUtc" /> is one GrandNode's
    ///     task cancels with <paramref name="days" />: the first midnight (UTC) after <c>made + days</c>
    ///     (the task compares the order's date with <c>now.Date - days</c>).
    /// </summary>
    public static DateTime EarliestCancellation(DateTime madeOnUtc, int days)
    {
        return DateTime.SpecifyKind(madeOnUtc, DateTimeKind.Utc).AddDays(days).Date.AddDays(1);
    }

    /// <summary>
    ///     How long an invoice made at <paramref name="now" /> may last, in seconds: the merchant's time to
    ///     pay, bounded by <paramref name="cancellation" /> (its grace period and a margin before it).
    /// </summary>
    public static int DurationSeconds(int minutesToPay, DateTime now, DateTime? cancellation)
    {
        var seconds = Math.Clamp(minutesToPay, SattlemeDefaults.MinMinutes, SattlemeDefaults.MaxMinutes) * 60;
        if (cancellation is not { } end)
            return seconds;
        var left = (end - SattlemeDefaults.DeadlineMargin - now).TotalSeconds - SattlemeDefaults.GraceSeconds;
        return left < seconds ? (int)Math.Floor(Math.Max(left, 0)) : seconds;
    }
}
