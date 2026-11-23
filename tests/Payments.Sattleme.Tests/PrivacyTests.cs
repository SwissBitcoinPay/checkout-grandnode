using Grand.Domain.Customers;
using Grand.Infrastructure.Events;
using Grand.Mediator;
using Payments.Sattleme.Models;
using Payments.Sattleme.Services;
using Payments.Sattleme.Tests.Support;
using System.Text.Json.Nodes;

namespace Payments.Sattleme.Tests;

/// <summary>A customer deleted: what leads to their coins goes from their invoices, what the checks need stays until the invoice is final.</summary>
[TestClass]
public sealed class PrivacyTests : ShopTests
{
    /// <summary>GrandNode's CustomerService.DeleteCustomer, as the plugin sees it: the event it publishes.</summary>
    private Task DeleteCustomer(Customer customer)
    {
        return Shop.RunAsync(provider => ((IMediator)provider.GetService(typeof(IMediator))!).Publish(new EntityDeleted<Customer>(customer)));
    }

    [TestMethod]
    public async Task Removes_the_address_and_transactions_of_the_customer_s_final_invoices()
    {
        var (order, invoice) = await Placed();
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.PaidOnchain(24_500));
        await Check(invoice.Id);
        Assert.Contains(SdkData.Address, (await Stored(invoice.Id)).InvoiceJson!);

        await DeleteCustomer(Shop.Customer);

        var stored = await Stored(invoice.Id);
        Assert.IsTrue(stored.Shredded);
        Assert.DoesNotContain(SdkData.Address, stored.InvoiceJson!);
        Assert.DoesNotContain(SdkData.Txid, stored.StatusJson!);
        var json = JsonNode.Parse(stored.InvoiceJson!)!;
        Assert.AreEqual(PersonalDataShredder.Removed, (string?)json["onchainAddress"]);
        Assert.AreEqual(PersonalDataShredder.Removed, (string?)json["paymentUri"]);
        Assert.AreEqual(invoice.Reference, (string?)json["ref"], "what is not personal stays");
        Assert.AreEqual("24500", (string?)json["sats"]);
        var admin = await Shop.With<PaymentPages, AdminOrderPaymentModel>(async pages =>
            await pages.PrepareAdminOrderPayment(order, await Shop.Invoices(order.OrderGuid)));
        Assert.IsTrue(admin.Invoices.Single().Shredded);
        Assert.HasCount(0, admin.Invoices.Single().Txids);
        Assert.IsFalse(admin.Invoices.Single().AddressLink);
    }

    [TestMethod]
    public async Task Keeps_what_the_checks_need_until_the_invoice_is_final()
    {
        var (_, invoice) = await Placed();
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.Unconfirmed(24_500, 1));
        await Check(invoice.Id);

        await DeleteCustomer(Shop.Customer);
        var pending = await Stored(invoice.Id);
        Assert.IsFalse(pending.Shredded);
        Assert.Contains(SdkData.Address, pending.InvoiceJson!, "its check still needs it");

        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.PaidOnchain(24_500));
        Shop.Time.Advance(TimeSpan.FromMinutes(5));
        await Check(invoice.Id);
        var final = await Stored(invoice.Id);
        Assert.IsTrue(final.Final);
        Assert.IsTrue(final.Shredded);
        Assert.DoesNotContain(SdkData.Address, final.InvoiceJson!);
        Assert.DoesNotContain(SdkData.Txid, final.StatusJson!);
    }

    [TestMethod]
    public async Task Leaves_other_customers_invoices_alone()
    {
        var (_, invoice) = await Placed();
        Shop.Gateway.Status = (_, _) => Task.FromResult(SdkData.PaidOnchain(24_500));
        await Check(invoice.Id);

        await DeleteCustomer(new Customer { Email = "someone@example.org" });

        Assert.IsFalse((await Stored(invoice.Id)).Shredded);
        Assert.Contains(SdkData.Address, (await Stored(invoice.Id)).InvoiceJson!);
    }

    [TestMethod]
    public void Removes_the_rest_s_QR_code_which_holds_the_address()
    {
        var status = """{"state":"open","received":"20000","rest":{"sats":"4500","bolt11":"lnbc1","paymentUri":"bitcoin:bc1qaddress"},"txids":["aa"]}""";

        var shredded = JsonNode.Parse(PersonalDataShredder.ShredStatus(status)!)!;

        Assert.IsNull(shredded["rest"]);
        Assert.HasCount(0, shredded["txids"]!.AsArray());
        Assert.AreEqual("20000", (string?)shredded["received"]);
    }
}
