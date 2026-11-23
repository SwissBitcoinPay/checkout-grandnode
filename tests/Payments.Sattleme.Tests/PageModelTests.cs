using GrandSattleme.Sattleme.Checkout;
using Payments.Sattleme.Domain;
using Payments.Sattleme.Models;
using Payments.Sattleme.Services;
using Payments.Sattleme.Tests.Support;
using Order = Grand.Domain.Orders.Order;

namespace Payments.Sattleme.Tests;

/// <summary>What the payment page, the order's page and the admin's tab show, in each state.</summary>
[TestClass]
public sealed class PageModelTests : ShopTests
{
    private SattlemeInvoice _invoice = null!;
    private Order _order = null!;
    private SattlemeOrder _record = null!;

    [TestInitialize]
    public async Task PlaceAnOrder()
    {
        (_order, _invoice) = await Placed();
        _record = await RecordOf(_order);
    }

    private async Task<SattlemeOrder> RecordOf(Order order)
    {
        return (await Shop.With<SattlemeStore, SattlemeOrder?>(store => store.GetOrder(order.OrderGuid)))!;
    }

    private async Task Reports(PaymentStatus status)
    {
        Shop.Gateway.Status = (_, _) => Task.FromResult(status);
        Shop.Time.Advance(SattlemeDefaults.PageInterval);
        await Check(_invoice.Id);
    }

    private async Task<PaymentPageModel> Page(Order? order = null)
    {
        order ??= _order;
        var record = await RecordOf(order);
        var invoice = (await Shop.Invoices(order.OrderGuid)).Last();
        var stored = await Shop.Order(order.OrderGuid);
        return await Shop.With<PaymentPages, PaymentPageModel>(pages => pages.PreparePage(record, stored, invoice));
    }

    private static string Number(long value)
    {
        return value.ToString("N0", CultureInfo.CurrentCulture);
    }

    [TestMethod]
    public async Task Open_shows_one_QR_code_the_wallet_link_the_invoice_the_address_the_amounts_and_the_time_left()
    {
        Shop.Time.Advance(TimeSpan.FromSeconds(75));
        var page = await Page();

        Assert.AreEqual("open", page.Phase);
        Assert.AreEqual(StoredInvoice.Of(_invoice)!.PaymentUri, page.Uri);
        Assert.StartsWith("<svg", page.QrSvg!);
        Assert.EndsWith("</svg>", page.QrSvg!);
        Assert.AreEqual(StoredInvoice.Of(_invoice)!.Bolt11, page.Lightning);
        Assert.AreEqual(SdkData.Address, page.Address);
        Assert.IsTrue(page.HasOnchain);
        Assert.AreEqual(Number(24_500), page.ToPaySats);
        Assert.AreEqual("0.000245", page.ToPayBtc);
        Assert.AreEqual("CHF 24.50", page.Price, "formatted by GrandNode's price formatter");
        Assert.AreEqual(825, page.SecondsLeft);
        Assert.AreEqual("13:45", page.TimeLeft);
        Assert.AreEqual(3, page.PollSeconds);
        Assert.AreEqual(_order.OrderNumber.ToString(CultureInfo.CurrentCulture), page.OrderNumber);
        Assert.AreEqual($"/orderdetails/{_order.Id}", page.OrderUrl);
        Assert.AreEqual($"/sattleme/status/{_order.OrderGuid:N}?k={_record.PageToken}", page.StatusUrl);
        Assert.AreEqual($"/sattleme/check/{_order.OrderGuid:N}", page.CheckUrl, "the secret goes in the form, never in a form's address");
        Assert.AreEqual(_record.PageToken, page.Token);
    }

    [TestMethod]
    public async Task A_Lightning_only_invoice_shows_no_address()
    {
        Shop.Gateway.Create = (order, _) => Task.FromResult(SdkData.InvoiceFor(order, Shop.Time.UnixNow, onchain: false));
        var (order, _) = await Placed(0.50);
        var page = await Page(order);

        Assert.StartsWith("lightning:", page.Uri!);
        Assert.IsNull(page.Address);
        Assert.IsFalse(page.HasOnchain);
    }

    [TestMethod]
    public async Task An_underpayment_shows_the_rest_to_pay()
    {
        await Reports(SdkData.OpenWithRest(_invoice.ExpiresAt, 20_000, 4_500));
        var page = await Page();

        Assert.AreEqual("underpaid", page.Phase);
        Assert.AreEqual("lightning:lnbc4500n1rest", page.Uri);
        Assert.AreEqual("lnbc4500n1rest", page.Lightning);
        Assert.IsNull(page.Address, "the rest's URI says how to pay it");
        Assert.AreEqual(Number(4_500), page.ToPaySats);
        Assert.AreEqual(Number(20_000), page.ReceivedSats);
        Assert.IsNotNull(page.QrSvg);
    }

    [TestMethod]
    public async Task An_underpayment_whose_rest_is_not_ready_says_so()
    {
        await Reports(SdkData.OpenWithRest(_invoice.ExpiresAt, 20_000, 4_500, restReady: false));
        var page = await Page();

        Assert.AreEqual("underpaid", page.Phase);
        Assert.IsNull(page.Uri);
        Assert.IsNull(page.QrSvg);
    }

    [TestMethod]
    public async Task Short_of_the_amount_and_accepted_by_the_merchant_the_page_says_being_confirmed()
    {
        // The merchant's acceptance (SPEC.md §31), or its tolerance: received below sats, no rest.
        await Reports(SdkData.Unconfirmed(15_000, 1));
        var page = await Page();

        Assert.AreEqual("unconfirmed", page.Phase);
        Assert.IsNull(page.Uri, "no rest to pay");
        Assert.IsNull(page.QrSvg);
        Assert.AreEqual(Number(15_000), page.ReceivedSats);
    }

    [TestMethod]
    public async Task Being_confirmed_shows_no_QR_code_and_asks_less_often()
    {
        await Reports(SdkData.Unconfirmed(24_500, 2));
        var page = await Page();

        Assert.AreEqual("unconfirmed", page.Phase);
        Assert.AreEqual(2, page.Confirmations);
        Assert.IsNull(page.Uri);
        Assert.IsNull(page.QrSvg);
        Assert.AreEqual(30, page.PollSeconds);
    }

    [TestMethod]
    public async Task Past_its_end_the_page_waits_for_the_final_status()
    {
        Shop.Time.Advance(TimeSpan.FromMinutes(16));
        var page = await Page();

        Assert.AreEqual("ended", page.Phase);
        Assert.IsNull(page.QrSvg);
        Assert.IsFalse(page.CanMakeNew, "not before a check found it expired");
        Assert.AreEqual(5, page.PollSeconds);
    }

    [TestMethod]
    public async Task Expired_unpaid_offers_a_new_invoice_underpaid_does_not()
    {
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        await Reports(SdkData.Expired());
        var page = await Page();
        Assert.AreEqual("expired", page.Phase);
        Assert.IsTrue(page.CanMakeNew);
        Assert.IsFalse(page.HasReceived);
        Assert.IsNull(page.PollSeconds);

        var (order, invoice) = await Placed();
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Expired(5_000));
        await Check(invoice.Id);
        var underpaid = await Page(order);
        Assert.AreEqual("expired", underpaid.Phase);
        Assert.IsTrue(underpaid.HasReceived);
        Assert.IsFalse(underpaid.CanMakeNew);
    }

    [TestMethod]
    public async Task Paid_says_so_and_stops_asking()
    {
        await Reports(SdkData.PaidLightning());
        var page = await Page();

        Assert.AreEqual("paid", page.Phase);
        Assert.IsNull(page.PollSeconds);
        Assert.IsNull(page.Uri);
    }

    [TestMethod]
    public async Task The_admin_sees_what_came_for_an_invoice_paid_in_Lightning_never_0_sats()
    {
        await Reports(SdkData.PaidLightning());
        Assert.AreEqual(0, (await Shop.Invoices(_order.OrderGuid)).Single().Received, "the SDK's received: none in Lightning");
        var model = await Shop.With<PaymentPages, AdminOrderPaymentModel>(async pages =>
            await pages.PrepareAdminOrderPayment(await Shop.Order(_order.OrderGuid), await Shop.Invoices(_order.OrderGuid)));

        var invoice = model.Invoices.Single();
        Assert.AreEqual(English["State.paid"], invoice.State);
        Assert.AreEqual(string.Format(CultureInfo.CurrentCulture, English["Admin.ReceivedLightning"], Number(24_500)), invoice.Received);
        Assert.IsNotEmpty(invoice.Proofs);
    }

    [TestMethod]
    public async Task The_admin_sees_each_proof_of_payment_with_the_payment_hash_it_proves()
    {
        await Reports(SdkData.PaidLightning());
        var invoice = await AdminInvoice();

        // The invoice's own Lightning payment: the SHA-256 of its preimage is the invoice's payment hash.
        var proof = invoice.Proofs.Single();
        Assert.AreEqual(SdkData.Preimage, proof.Preimage);
        Assert.AreEqual(StoredInvoice.Of(_invoice)!.PaymentHash, proof.PaymentHash);
        Assert.AreEqual(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(SdkData.Preimage))), proof.PaymentHash);
        Assert.IsTrue(proof.OfInvoice);

        // A preimage of an invoice of the rest: its own hash, not the invoice's; one not in hex: none.
        var rest = PaymentPages.ProofOf(new string('2', 64), StoredInvoice.Of(_invoice)!.PaymentHash);
        Assert.IsFalse(rest.OfInvoice);
        Assert.AreEqual(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(new string('2', 64)))), rest.PaymentHash);
        Assert.IsNull(PaymentPages.ProofOf("not hex", StoredInvoice.Of(_invoice)!.PaymentHash).PaymentHash);
    }

    [TestMethod]
    public async Task The_admin_is_not_told_an_invoice_paid_in_Lightning_can_still_be_paid()
    {
        // Paid in Lightning, and GrandNode could not mark the order paid yet: a later check completes it.
        Shop.FailMarkingPaid = true;
        await Reports(SdkData.PaidLightning());
        var stored = (await Shop.Invoices(_order.OrderGuid)).Single();
        Assert.IsFalse(stored.Final);
        Assert.IsTrue(PaymentRules.SomethingCame(stored));
        var model = await Shop.With<PaymentPages, AdminOrderPaymentModel>(async pages =>
            await pages.PrepareAdminOrderPayment(await Shop.Order(_order.OrderGuid), await Shop.Invoices(_order.OrderGuid)));

        Assert.AreEqual(English["Admin.Warning.Confirming"], model.Warning);
    }

    [TestMethod]
    public async Task The_admin_sees_what_came_while_open_being_confirmed_or_paid_on_chain()
    {
        async Task<string?> Received()
        {
            var model = await Shop.With<PaymentPages, AdminOrderPaymentModel>(async pages =>
                await pages.PrepareAdminOrderPayment(await Shop.Order(_order.OrderGuid), await Shop.Invoices(_order.OrderGuid)));
            return model.Invoices.Single().Received;
        }

        await Reports(SdkData.Open(_invoice.ExpiresAt));
        Assert.IsNull(await Received(), "nothing came");
        await Reports(SdkData.OpenWithRest(_invoice.ExpiresAt, 20_000, 4_500));
        Assert.AreEqual(Number(20_000) + " sats", await Received());
        await Reports(SdkData.Unconfirmed(24_500, 1));
        Assert.AreEqual(Number(24_500) + " sats", await Received());
        await Reports(SdkData.PaidOnchain(24_600));
        Assert.AreEqual(string.Format(CultureInfo.CurrentCulture, English["Admin.ReceivedOnchain"], Number(24_600)), await Received());
    }

    private async Task<OrderPaymentModel> OrderBlock()
    {
        var invoice = (await Shop.Invoices(_order.OrderGuid)).Last();
        var order = await Shop.Order(_order.OrderGuid);
        return await Shop.With<PaymentPages, OrderPaymentModel>(pages => Task.FromResult(pages.PrepareOrderPayment(_record, order, invoice)));
    }

    [TestMethod]
    public async Task The_order_s_block_says_what_came_of_an_underpayment_and_links_to_the_page_only_while_it_helps()
    {
        var block = await OrderBlock();
        Assert.AreEqual("open", block.Phase);
        Assert.IsTrue(block.ShowPayLink, "an invoice to pay");
        Assert.IsFalse(block.HasReceived);

        await Reports(SdkData.OpenWithRest(_invoice.ExpiresAt, 5_000, 19_500));
        Assert.IsTrue((await OrderBlock()).ShowPayLink, "the rest to pay");

        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        await Reports(SdkData.Expired(5_000));
        block = await OrderBlock();
        Assert.AreEqual("expired", block.Phase);
        Assert.IsTrue(block.HasReceived);
        Assert.AreEqual(Number(5_000), block.ReceivedSats);
        Assert.AreEqual(Number(24_500), block.Sats);
        Assert.IsFalse(block.ShowPayLink, "no new invoice after an underpayment: the page has nothing more");
        Assert.IsFalse((await Page()).CanMakeNew);
    }

    [TestMethod]
    public async Task The_order_s_block_links_to_the_page_for_a_new_invoice_but_not_once_paid_or_being_confirmed()
    {
        await Reports(SdkData.Unconfirmed(24_500, 1));
        Assert.IsTrue((await OrderBlock()).ShowPayLink, "the page follows the confirmations");
        await Reports(SdkData.PaidOnchain(24_500));
        Assert.IsFalse((await OrderBlock()).ShowPayLink, "paid");

        var (other, invoice) = await Placed();
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Expired());
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        await Check(invoice.Id);
        var record = await RecordOf(other);
        var block = await Shop.With<PaymentPages, OrderPaymentModel>(async pages =>
            pages.PrepareOrderPayment(record, await Shop.Order(other.OrderGuid), (await Shop.Invoices(other.OrderGuid)).Last()));
        Assert.AreEqual("expired", block.Phase);
        Assert.IsFalse(block.HasReceived);
        Assert.IsTrue(block.ShowPayLink, "a new invoice to get");
    }

    [TestMethod]
    public async Task Cancelled_says_so()
    {
        await Shop.ChangeOrder(_order.OrderGuid, order => order.OrderStatusId = (int)Grand.Domain.Orders.OrderStatusSystem.Cancelled);
        var page = await Page();

        Assert.AreEqual("cancelled", page.Phase);
        Assert.IsNull(page.Uri);
        Assert.IsFalse(page.CanMakeNew);
    }

    [TestMethod]
    public async Task The_version_changes_with_what_the_page_shows()
    {
        var open = (await Page()).Version;
        await Reports(SdkData.Open(_invoice.ExpiresAt));
        Assert.AreEqual(open, (await Page()).Version, "nothing new: no reload");
        await Reports(SdkData.Unconfirmed(24_500, 0));
        var unconfirmed = (await Page()).Version;
        Assert.AreNotEqual(open, unconfirmed);
        await Reports(SdkData.Unconfirmed(24_500, 1));
        Assert.AreNotEqual(unconfirmed, (await Page()).Version);
    }

    [TestMethod]
    [DataRow("javascript:alert(1)")]
    [DataRow("https://evil.example/")]
    [DataRow("data:text/html,<script>alert(1)</script>")]
    public async Task Never_links_to_anything_but_a_payment_URI(string uri)
    {
        Shop.Gateway.Create = (order, _) =>
        {
            var json = SdkData.InvoiceJson(order.Ref, order.Fiat!.Amount, order.Fiat.Currency, Shop.Time.UnixNow, Shop.Time.UnixNow + 900, order.Note!);
            json["paymentUri"] = uri;
            return Task.FromResult(Invoice.FromJson(json.ToJsonString()));
        };
        var (order, _) = await Placed();
        var page = await Page(order);

        Assert.IsNull(page.Uri);
        Assert.IsNull(page.QrSvg);
    }

    [TestMethod]
    public async Task The_admin_sees_the_reference_amounts_rate_address_transactions_proof_and_checks()
    {
        await Reports(SdkData.PaidMixed(24_500));
        var model = await Shop.With<PaymentPages, AdminOrderPaymentModel>(async pages =>
            await pages.PrepareAdminOrderPayment(await Shop.Order(_order.OrderGuid), await Shop.Invoices(_order.OrderGuid)));

        var invoice = model.Invoices.Single();
        Assert.AreEqual(_invoice.Reference, invoice.Reference);
        Assert.AreEqual(English["State.paid"], invoice.State);
        Assert.Contains("BTC", invoice.Amount);
        Assert.Contains("24.50 CHF", invoice.Amount);
        Assert.Contains("sats", invoice.Amount);
        Assert.Contains("100000", invoice.Rate!);
        Assert.Contains("coingecko", invoice.Rate!);
        Assert.AreEqual(string.Format(CultureInfo.CurrentCulture, English["Admin.ReceivedMixed"], Number(24_500)), invoice.Received);
        Assert.AreEqual(SdkData.Address, invoice.Address);
        Assert.IsTrue(invoice.AddressLink);
        CollectionAssert.AreEqual(new[] { SdkData.Txid }, invoice.Txids.ToArray());
        // A mixed payment's preimage, that of an invoice of the rest (not kept), its hash computed.
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(SdkData.Preimage)));
        CollectionAssert.AreEqual(new[] { new AdminProofModel(SdkData.Preimage, hash, hash == StoredInvoice.Of(_invoice)!.PaymentHash) }, invoice.Proofs.ToArray());
        Assert.AreEqual("Sunrise Bakery · " + _order.Code, invoice.Note);
        Assert.IsNotNull(invoice.LastCheck);
        Assert.IsNull(invoice.NextCheck);
        Assert.IsNull(invoice.Error);
        Assert.IsNull(model.Warning);
    }

    [TestMethod]
    public async Task The_admin_reads_errors_in_plain_words_and_is_warned_while_a_payment_may_come()
    {
        Shop.Gateway.Status = (_, _) => throw new NetworkException("down");
        await Check(_invoice.Id);
        var model = await Shop.With<PaymentPages, AdminOrderPaymentModel>(async pages =>
            await pages.PrepareAdminOrderPayment(await Shop.Order(_order.OrderGuid), await Shop.Invoices(_order.OrderGuid)));

        Assert.AreEqual(English["ErrorCode.network"], model.Invoices.Single().Error);
        var end = DateTimeOffset.FromUnixTimeSeconds(_invoice.ExpiresAt + SattlemeDefaults.GraceSeconds).UtcDateTime.ToString("G", CultureInfo.CurrentCulture);
        Assert.AreEqual(string.Format(CultureInfo.CurrentCulture, English["Admin.Warning.Payable"], end), model.Warning);
        Assert.AreEqual("something_new", await Shop.With<PaymentPages, string>(pages => Task.FromResult(pages.ErrorText("something_new"))));
    }

    private async Task<AdminInvoiceModel> AdminInvoice()
    {
        var model = await Shop.With<PaymentPages, AdminOrderPaymentModel>(async pages =>
            await pages.PrepareAdminOrderPayment(await Shop.Order(_order.OrderGuid), await Shop.Invoices(_order.OrderGuid)));
        return model.Invoices.Single();
    }

    [TestMethod]
    public async Task The_admin_reads_an_invoice_that_ended_underpaid_as_such()
    {
        await Reports(SdkData.OpenWithRest(_invoice.ExpiresAt, 2_155, 22_345));
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        await Reports(SdkData.Expired(2_155));

        var invoice = await AdminInvoice();
        Assert.AreEqual(English["State.expiredUnderpaid"], invoice.State);
        Assert.AreEqual(Number(2_155) + " sats", invoice.Received);
        // Its status gives no transactions: none invented, those of the deposit address, linked.
        Assert.HasCount(0, invoice.Txids);
        Assert.IsTrue(invoice.TransactionsAtAddress);
        Assert.AreEqual(SdkData.Address, invoice.Address);
        Assert.IsTrue(invoice.AddressLink);
    }

    [TestMethod]
    public async Task The_admin_is_sent_to_the_deposit_address_only_for_what_came_without_listed_transactions()
    {
        Assert.IsFalse((await AdminInvoice()).TransactionsAtAddress, "nothing came");
        await Reports(SdkData.OpenWithRest(_invoice.ExpiresAt, 2_155, 22_345));
        Assert.IsTrue((await AdminInvoice()).TransactionsAtAddress, "an underpayment, open");
        await Reports(SdkData.Unconfirmed(24_500, 1));
        var invoice = await AdminInvoice();
        Assert.IsFalse(invoice.TransactionsAtAddress, "its transactions listed");
        CollectionAssert.AreEqual(new[] { SdkData.Txid }, invoice.Txids.ToArray());
        await Reports(SdkData.PaidLightning());
        Assert.IsFalse((await AdminInvoice()).TransactionsAtAddress, "paid in Lightning: nothing came on-chain");
    }

    [TestMethod]
    public async Task The_admin_reads_an_invoice_that_ended_with_nothing_received_as_unpaid()
    {
        Shop.Time.Advance(TimeSpan.FromMinutes(20));
        await Reports(SdkData.Expired());

        var invoice = await AdminInvoice();
        Assert.AreEqual(English["State.expired"], invoice.State);
        Assert.IsNull(invoice.Received);
    }

    [TestMethod]
    public async Task The_admin_reads_an_invoice_never_checked_and_one_whose_checks_failed_for_what_they_are()
    {
        var invoice = await AdminInvoice();
        Assert.AreEqual(English["State.unchecked"], invoice.State);
        Assert.IsNull(invoice.LastCheck);

        // mempool.space did not answer: no status read, the check failed, and is done again.
        Shop.Gateway.Status = (_, _) => throw new NetworkException("down");
        await Check(_invoice.Id);
        invoice = await AdminInvoice();
        Assert.AreEqual(English["State.uncheckedFailed"], invoice.State);
        Assert.AreNotEqual(English["State.unchecked"], invoice.State);
        Assert.IsNotNull(invoice.LastCheck);
        Assert.AreEqual(English["ErrorCode.network"], invoice.Error);
        Assert.IsNotNull(invoice.NextCheck);

        // A status read, then a check that failed: the last status stays the state.
        await Reports(SdkData.Open(_invoice.ExpiresAt));
        Shop.Gateway.Status = (_, _) => throw new NetworkException("down");
        Shop.Time.Advance(TimeSpan.FromMinutes(1));
        await Check(_invoice.Id);
        invoice = await AdminInvoice();
        Assert.AreEqual(English["State.open"], invoice.State);
        Assert.AreEqual(English["ErrorCode.network"], invoice.Error);
    }

    [TestMethod]
    public async Task The_admin_reads_an_invoice_that_could_not_be_made()
    {
        Shop.Gateway.Create = (_, _) => throw new RateException("no rate");
        var order = await Shop.AddOrder();
        await Again(order);
        var model = await Shop.With<PaymentPages, AdminOrderPaymentModel>(async pages =>
            await pages.PrepareAdminOrderPayment(order, await Shop.Invoices(order.OrderGuid)));

        var invoice = model.Invoices.Single();
        Assert.AreEqual(English["State.none"], invoice.State);
        Assert.AreEqual(English["ErrorCode.rate"], invoice.Error);
        Assert.AreEqual("24.50 CHF", invoice.Amount);
        Assert.IsNull(model.Warning);
    }

    [TestMethod]
    public void Writes_bitcoins_exactly()
    {
        Assert.AreEqual("0.00049", PaymentPages.Btc(49_000));
        Assert.AreEqual("1", PaymentPages.Btc(100_000_000));
        Assert.AreEqual("0.00000001", PaymentPages.Btc(1));
    }
}
