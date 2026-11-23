using Grand.Business.Core.Interfaces.System.ScheduleTasks;
using GrandSattleme.Sattleme.Checkout;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Payments.Sattleme.Domain;
using Payments.Sattleme.Services;
using Payments.Sattleme.Tests.Support;
using GrandPaymentStatus = Grand.Domain.Payments.PaymentStatus;

namespace Payments.Sattleme.Tests;

/// <summary>When the background checks look at an invoice, and what a run of the task does.</summary>
[TestClass]
public sealed class ScheduleTests : ShopTests
{
    private static readonly DateTime _now = new(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc);
    private static readonly long _nowUnix = new DateTimeOffset(_now).ToUnixTimeSeconds();

    private Task RunTask()
    {
        return Shop.RunAsync(provider => provider.GetRequiredKeyedService<IScheduleTask>(SattlemeDefaults.CheckTaskName).Execute());
    }

    private async Task<SattlemeInvoice> Make()
    {
        return (await Again(await Shop.AddOrder())).Invoice!;
    }

    [TestMethod]
    public void Checks_every_minute_while_the_invoice_can_be_paid()
    {
        Assert.AreEqual(_now.AddMinutes(1), PaymentRules.NextCheck(_nowUnix + 600, 0, _now));
    }

    [TestMethod]
    public void Checks_just_before_and_just_after_the_end_of_the_grace_period()
    {
        // The grace period ends 120 s after the invoice: checked 10 s before, then 10 s after.
        var end = _now.AddSeconds(20);
        Assert.AreEqual(end - SattlemeDefaults.EndMargin, PaymentRules.NextCheck(_nowUnix - 100, 0, _now));
        Assert.AreEqual(end + SattlemeDefaults.EndMargin, PaymentRules.NextCheck(_nowUnix - 100, 0, end - SattlemeDefaults.EndMargin));
    }

    [TestMethod]
    public void Waits_at_least_a_few_seconds_between_two_checks()
    {
        Assert.IsTrue(PaymentRules.NextCheck(_nowUnix - 115, 0, _now) - _now >= SattlemeDefaults.PageInterval);
    }

    [TestMethod]
    public void Checks_every_five_minutes_until_the_status_is_final()
    {
        Assert.AreEqual(_now.AddMinutes(5), PaymentRules.NextCheck(_nowUnix - 3600, 0, _now));
    }

    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(2, 2)]
    [DataRow(3, 4)]
    [DataRow(5, 16)]
    [DataRow(6, 30)]
    [DataRow(40, 30)]
    public void Checks_less_often_after_failures(int errors, int minutes)
    {
        Assert.AreEqual(_now.AddMinutes(minutes), PaymentRules.NextCheck(_nowUnix - 3600, errors, _now));
    }

    [TestMethod]
    public async Task A_run_checks_the_invoices_due_the_longest_due_first()
    {
        var first = await Make();
        var second = await Make();
        var later = await Make();
        await ChangeInvoice(first.Id, invoice => invoice.NextCheckOnUtc = Shop.Time.UtcNow.AddSeconds(-30));
        await ChangeInvoice(second.Id, invoice => invoice.NextCheckOnUtc = Shop.Time.UtcNow.AddSeconds(-90));
        await ChangeInvoice(later.Id, invoice => invoice.NextCheckOnUtc = Shop.Time.UtcNow.AddSeconds(30));
        var checkedReferences = new List<string>();
        Shop.Gateway.Status = (invoice, _) =>
        {
            checkedReferences.Add(invoice.Ref!);
            return Task.FromResult(SdkData.Open(invoice.ExpiresAt));
        };

        await RunTask();

        CollectionAssert.AreEqual(new[] { second.Reference, first.Reference }, checkedReferences);
        // Due again a minute after the run's start, less its slack: at the next run.
        Assert.AreEqual(Shop.Time.UtcNow + SattlemeDefaults.OpenInterval - SattlemeDefaults.RunSlack, (await Stored(first.Id)).NextCheckOnUtc);
    }

    [TestMethod]
    public void Counts_a_run_s_checks_from_the_run_s_start()
    {
        // A check that ended 8 s after its run started: due again a period after the run's start, less
        // the slack, so that the next run (a minute or more after this one's start) checks it.
        var run = _now.AddSeconds(-8);
        var slack = SattlemeDefaults.RunSlack;
        Assert.AreEqual(run.AddMinutes(1) - slack, PaymentRules.NextCheck(_nowUnix + 600, 0, _now, run));
        Assert.AreEqual(run.AddMinutes(5) - slack, PaymentRules.NextCheck(_nowUnix - 3600, 0, _now, run));
        Assert.AreEqual(run.AddMinutes(4) - slack, PaymentRules.NextCheck(_nowUnix - 3600, 3, _now, run));
        // The end of the grace period still decides the checks around it.
        var end = _now.AddSeconds(20);
        Assert.AreEqual(end - SattlemeDefaults.EndMargin, PaymentRules.NextCheck(_nowUnix - 100, 0, _now, run));
        // Never sooner than a few seconds after the check.
        Assert.IsTrue(PaymentRules.NextCheck(_nowUnix - 3600, 0, _now, _now.AddMinutes(-10)) - _now >= SattlemeDefaults.PageInterval);
    }

    /// <summary>
    ///     GrandNode's scheduler, run after run: on one server, its loop waits the task's period after each
    ///     run ends (BackgroundServiceTask: Task.Delay), so a run starts a period after the last one ended
    ///     (<paramref name="afterEnd" />); on several, another server's loop may claim a run as soon as a
    ///     period passed since the last one's start (LastStartUtc), give or take a second or two. Each
    ///     check takes 3 s. The invoice can be paid for 15 minutes, its payment reported up to 2 minutes
    ///     later (its grace period); then an on-chain payment is being confirmed.
    /// </summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task A_run_checks_an_invoice_at_every_run_while_it_can_be_paid_then_at_every_fifth_run(bool afterEnd)
    {
        var invoice = await Make();
        var graceEnd = DateTimeOffset.FromUnixTimeSeconds(invoice.ExpiresAt + SattlemeDefaults.GraceSeconds).UtcDateTime;
        var run = 0;
        var checkedAt = new List<int>();
        var starts = new List<DateTime>();
        Shop.Gateway.Status = (checkedInvoice, _) =>
        {
            checkedAt.Add(run);
            Shop.Time.Advance(TimeSpan.FromSeconds(3));
            return Task.FromResult(Shop.Time.UnixNow < checkedInvoice.ExpiresAt + SattlemeDefaults.GraceSeconds
                ? SdkData.Open(checkedInvoice.ExpiresAt)
                : SdkData.Unconfirmed(24_500, 0));
        };
        var lastStart = Shop.Time.UtcNow;
        for (run = 1; run <= 40; run++)
        {
            var next = afterEnd
                ? Shop.Time.UtcNow + TimeSpan.FromMinutes(SattlemeDefaults.CheckTaskMinutes)
                : lastStart + TimeSpan.FromMinutes(SattlemeDefaults.CheckTaskMinutes) + TimeSpan.FromSeconds(run % 2 == 0 ? 2 : 0);
            Shop.Time.Advance(next - Shop.Time.UtcNow);
            lastStart = Shop.Time.UtcNow;
            starts.Add(lastStart);
            await RunTask();
        }

        // Every run until the first one 10 s or more after the end of its grace period (its final
        // status), then every fifth run (every five minutes) while its payment is being confirmed.
        var final = starts.FindIndex(start => start >= graceEnd + SattlemeDefaults.EndMargin) + 1;
        CollectionAssert.AreEqual(Enumerable.Range(1, final).ToList(), checkedAt.Take(final).ToList());
        var later = checkedAt.Skip(final - 1).ToList();
        Assert.IsTrue(later.Count >= 4);
        CollectionAssert.AreEqual(Enumerable.Repeat(5, later.Count - 1).ToList(), later.Zip(later.Skip(1), (a, b) => b - a).ToList());
        Assert.AreEqual("unconfirmed", (await Stored(invoice.Id)).State);
    }

    [TestMethod]
    public async Task A_run_without_GrandNode_s_contexts_completes_the_order_with_those_of_its_store()
    {
        // GrandNode 2.4.1 runs its scheduled tasks without contexts (BackgroundServiceTask sets them in
        // an awaited method of its own: AsyncLocal values that never reach the task); what follows a
        // payment reads the store's host (its messages).
        var order = await Shop.AddOrder();
        var invoice = (await Again(order)).Invoice!;
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.PaidLightning());
        Shop.Time.Advance(TimeSpan.FromMinutes(1));

        await Shop.Context.Background(async () =>
        {
            Assert.IsNull(Shop.Context.StoreContext);
            await RunTask();
            Assert.IsNull(Shop.Context.StoreContext, "the check's contexts end with it");
            Assert.IsNull(Shop.Context.WorkContext);
        });

        Assert.AreEqual(GrandPaymentStatus.Paid, (await Shop.Order(order.OrderGuid)).PaymentStatusId);
        CollectionAssert.AreEqual(new[] { (Shop.Store.Id, Shop.Store.Url) }, Shop.ProcessedWith.ToArray());
        Assert.AreEqual(1, Shop.MarkedPaid);
        var stored = await Stored(invoice.Id);
        Assert.IsTrue(stored.Final);
        Assert.AreEqual("", stored.Error);
        Assert.Contains(Text("Note.PaidLightning", invoice.Reference, "24,500"), await Shop.Notes(order));
        Assert.IsFalse(Shop.Log.Messages(LogLevel.Error).Any(), string.Join("; ", Shop.Log.Messages(LogLevel.Error)));
    }

    [TestMethod]
    public async Task A_run_checks_at_most_twenty_invoices()
    {
        for (var i = 0; i < SattlemeDefaults.TaskBatch + 3; i++)
            await Make();
        Shop.Time.Advance(TimeSpan.FromMinutes(1));

        await RunTask();

        Assert.AreEqual(SattlemeDefaults.TaskBatch, Shop.Gateway.Statuses);
        await RunTask();
        Assert.AreEqual(SattlemeDefaults.TaskBatch + 3, Shop.Gateway.Statuses);
    }

    [TestMethod]
    public async Task A_run_stops_checking_before_its_time_is_over()
    {
        for (var i = 0; i < 4; i++)
            await Make();
        Shop.Time.Advance(TimeSpan.FromMinutes(1));
        // Each check takes 9 s: the run stops once another one could end after its budget (45 s,
        // a check 20 s at most): after the third.
        Shop.Gateway.Status = (invoice, _) =>
        {
            Shop.Time.Advance(TimeSpan.FromSeconds(9));
            return Task.FromResult(SdkData.Open(invoice.ExpiresAt));
        };

        await RunTask();

        Assert.AreEqual(3, Shop.Gateway.Statuses);
    }

    [TestMethod]
    public async Task A_run_skips_an_invoice_the_page_just_checked()
    {
        var invoice = await Make();
        Shop.Time.Advance(TimeSpan.FromMinutes(1));
        await ChangeInvoice(invoice.Id, stored => stored.CheckedOnUtc = Shop.Time.UtcNow.AddSeconds(-2));

        await RunTask();

        Assert.AreEqual(0, Shop.Gateway.Statuses);
    }

    [TestMethod]
    public async Task Gives_up_after_90_days_and_tells_the_store_owner()
    {
        var order = await Shop.AddOrder();
        var invoice = (await Again(order)).Invoice!;
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Unconfirmed(24_500, 0));
        await Check(invoice.Id);
        Shop.Time.Advance(TimeSpan.FromDays(89));
        await RunTask();
        Assert.IsFalse((await Stored(invoice.Id)).Final);

        Shop.Time.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));
        Shop.Gateway.Status = (_, _) => throw new NetworkException("down");
        await RunTask();

        var stored = await Stored(invoice.Id);
        Assert.IsTrue(stored.Final);
        Assert.AreEqual("abandoned", stored.Error);
        Assert.IsNull(stored.NextCheckOnUtc);
        Assert.Contains(Text("Note.Abandoned", invoice.Reference, 90), await Shop.Notes(order));
        Assert.HasCount(1, Shop.Emails());
        Assert.IsTrue(Shop.Log.Messages(LogLevel.Warning).Any(message =>
            message.Contains(invoice.Reference, StringComparison.Ordinal) && message.Contains("90 days", StringComparison.Ordinal)));
        Assert.AreEqual(GrandPaymentStatus.Pending, (await Shop.Order(order.OrderGuid)).PaymentStatusId);
        var statuses = Shop.Gateway.Statuses;
        Shop.Time.Advance(TimeSpan.FromHours(1));
        await RunTask();
        Assert.AreEqual(statuses, Shop.Gateway.Statuses, "never checked again");
    }

    [TestMethod]
    public void The_task_runs_every_minute_and_a_run_fits_in_it()
    {
        // GrandNode runs a task every TimeInterval minutes, one run at a time across its servers
        // (BackgroundServiceTask, ScheduleTaskService.TryClaimTaskRun).
        var minutes = Shop.Tasks.All.Single(task => task.ScheduleTaskName == SattlemeDefaults.CheckTaskName).TimeInterval;
        Assert.AreEqual(1, minutes);
        Assert.IsTrue(SattlemeDefaults.TaskBudget < TimeSpan.FromMinutes(minutes));
        Assert.IsTrue(SattlemeDefaults.CheckTimeout + SattlemeDefaults.LeaseMargin < TimeSpan.FromMinutes(minutes) * 2);
    }

    [TestMethod]
    public async Task The_task_is_registered_under_its_name_as_GrandNode_finds_its_tasks()
    {
        // GrandNode starts a background loop for each keyed IScheduleTask (TaskHandler.RegisterTasks), named as its row.
        Assert.IsTrue(Shop.Services.Any(service => service.ServiceType == typeof(IScheduleTask) && service.IsKeyedService
                                                   && (string?)service.ServiceKey == SattlemeDefaults.CheckTaskName));
        var task = await Shop.Ask(provider => Task.FromResult(provider.GetRequiredKeyedService<IScheduleTask>(SattlemeDefaults.CheckTaskName)));
        Assert.IsInstanceOfType<SattlemeCheckTask>(task);
    }
}
