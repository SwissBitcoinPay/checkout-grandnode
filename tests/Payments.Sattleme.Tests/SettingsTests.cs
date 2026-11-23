using Grand.Business.Core.Interfaces.Common.Configuration;
using Grand.Domain.Directory;
using Grand.Domain.Payments;
using Grand.Domain.Permissions;
using Grand.Web.Common.Filters;
using Grand.Web.Common.Security.Authorization;
using GrandSattleme.Sattleme.Checkout;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Payments.Sattleme.Models;
using Payments.Sattleme.Services;
using Payments.Sattleme.Tests.Support;
using System.Reflection;

namespace Payments.Sattleme.Tests;

/// <summary>The configuration page: the key verified, kept encrypted and never shown; the other settings; the method offered or not.</summary>
[TestClass]
public sealed class SettingsTests : ShopTests
{
    private Task<ConfigurationModel> Prepare(string scope = "")
    {
        return Shop.With<SettingsPage, ConfigurationModel>(page => page.Prepare(scope));
    }

    private async Task<(ConfigurationModel? Invalid, string Message, ModelStateDictionary State)> Save(ConfigurationModel model, string scope = "")
    {
        var state = new ModelStateDictionary();
        var (invalid, message) = await Shop.With<SettingsPage, (ConfigurationModel?, string)>(page => page.Save(model, scope, state));
        return (invalid, message, state);
    }

    private Task<SattlemePaymentSettings> Settings(string scope = "")
    {
        return Shop.With<ISettingService, SattlemePaymentSettings>(settings => settings.LoadSetting<SattlemePaymentSettings>(scope));
    }

    private Task<PaymentSettings> Payments(string scope = "")
    {
        return Shop.With<ISettingService, PaymentSettings>(settings => settings.LoadSetting<PaymentSettings>(scope));
    }

    private Task<string?> KeyOf(SattlemePaymentSettings settings)
    {
        return Shop.With<IntegrationKeys, string?>(keys => Task.FromResult(keys.KeyOf(settings)));
    }

    [TestMethod]
    public async Task Shows_the_settings_and_never_the_key()
    {
        var model = await Prepare();

        Assert.IsNull(model.IntegrationKey);
        Assert.AreEqual(English["Key.Saved"], model.KeyStatus);
        Assert.IsTrue(model.Enabled);
        Assert.AreEqual(15, model.MinutesToPay);
        Assert.HasCount(1, model.Texts);
        Assert.AreEqual("English", model.Texts[0].LanguageName);
        Assert.IsNull(model.CurrencyWarning);
    }

    [TestMethod]
    public async Task Saves_a_verified_key_encrypted_and_never_sends_it_back()
    {
        var model = await Prepare();
        model.IntegrationKey = "  " + SdkData.OtherKey + " ";

        var (invalid, message, _) = await Save(model);

        Assert.IsNull(invalid);
        Assert.AreEqual(Text("Key.Verified", "Sunrise Bakery"), message);
        Assert.IsNull(model.IntegrationKey, "never back to the browser");
        Assert.AreEqual(1, Shop.Gateway.Merchants, "its integration read on its relays");
        var settings = await Settings();
        Assert.DoesNotContain(SdkData.OtherKey, settings.ProtectedIntegrationKey);
        Assert.DoesNotContain(SdkData.OtherKey[12..40], settings.ProtectedIntegrationKey);
        Assert.AreEqual(SdkData.OtherKey, await KeyOf(settings));
        Assert.IsNull((await Prepare()).IntegrationKey);
        Assert.DoesNotContain(SdkData.OtherKey[12..40], Shop.Log.All());
        var stored = string.Join("\n", Shop.Database.GetCollection("Setting").FindAll().Select(setting => setting["Metadata"].AsString));
        Assert.DoesNotContain(SdkData.OtherKey[12..40], stored);
    }

    [TestMethod]
    public async Task Keeps_the_saved_key_when_none_is_entered()
    {
        var model = await Prepare();
        model.MinutesToPay = 20;

        var (invalid, message, _) = await Save(model);

        Assert.IsNull(invalid);
        // GrandNode's own text, Admin.Plugins.Saved (its language pack is not in the test shop: its name).
        Assert.AreEqual("admin.plugins.saved", message);
        Assert.AreEqual(0, Shop.Gateway.Merchants);
        var settings = await Settings();
        Assert.AreEqual(SdkData.Key, await KeyOf(settings));
        Assert.AreEqual(20, settings.MinutesToPay);
    }

    public static IEnumerable<object[]> Refusals =>
    [
        [new RevokedException(), "Key.Revoked"],
        [new ChannelNotFoundException(false), "Key.NotFound"],
        [new ChannelNotFoundException(true), "Key.Newer"],
        [new NetworkException("relays unreachable"), "Key.Unverified"],
        [new OperationCanceledException(), "Key.Unverified"]
    ];

    [TestMethod]
    [DynamicData(nameof(Refusals))]
    public async Task Refuses_a_key_with_why_in_plain_words_and_never_echoes_it(Exception error, string text)
    {
        Shop.Gateway.Merchant = _ => throw error;
        var model = await Prepare();
        model.IntegrationKey = SdkData.OtherKey;

        var (invalid, _, state) = await Save(model);

        Assert.IsNotNull(invalid);
        Assert.IsNull(invalid.IntegrationKey);
        Assert.AreEqual(English[text], state[nameof(ConfigurationModel.IntegrationKey)]!.Errors.Single().ErrorMessage);
        Assert.AreEqual(SdkData.Key, await KeyOf(await Settings()), "the saved key stays");
        Assert.DoesNotContain(SdkData.OtherKey[12..40], Shop.Log.All());
    }

    [TestMethod]
    [DataRow("sattleme_ck_damaged")]
    [DataRow("not a key")]
    [DataRow("sattleme_ck_qEVejHuCZpF4XMmBSw5p7iZYxCtm20XxzT1fnJ9VB8o")]
    public async Task Verifies_a_key_with_the_real_SDK_which_refuses_an_invalid_one(string key)
    {
        var model = await Prepare();
        model.IntegrationKey = key;

        var (invalid, _, state) = await Save(model);

        Assert.IsNotNull(invalid);
        Assert.AreEqual(English["Key.Invalid"], state[nameof(ConfigurationModel.IntegrationKey)]!.Errors.Single().ErrorMessage);
        Assert.AreEqual(0, Shop.Gateway.Merchants);
        Assert.DoesNotContain(key, Shop.Log.All());
    }

    [TestMethod]
    [DataRow(0, false)]
    [DataRow(1, true)]
    [DataRow(60, true)]
    [DataRow(61, false)]
    public async Task Takes_a_time_to_pay_of_1_to_60_minutes(int minutes, bool valid)
    {
        var model = await Prepare();
        model.MinutesToPay = minutes;

        var (invalid, _, state) = await Save(model);

        Assert.AreEqual(valid, invalid is null);
        if (!valid)
            Assert.AreEqual(English["MinutesToPay.Range"], state[nameof(ConfigurationModel.MinutesToPay)]!.Errors.Single().ErrorMessage);
        Assert.AreEqual(valid ? minutes : 15, (await Settings()).MinutesToPay);
    }

    [TestMethod]
    public async Task Refuses_a_negative_fee()
    {
        var model = await Prepare();
        model.AdditionalFee = -1;

        var (invalid, _, state) = await Save(model);

        Assert.IsNotNull(invalid);
        Assert.AreEqual(English["AdditionalFee.Range"], state[nameof(ConfigurationModel.AdditionalFee)]!.Errors.Single().ErrorMessage);
    }

    [TestMethod]
    public async Task Saves_the_name_and_description_of_each_language()
    {
        var model = await Prepare();
        model.Texts[0].Title = "  Bitcoin ⚡ ";
        model.Texts[0].Description = "Pay <b>now</b>.";

        await Save(model);

        var text = (await Settings()).Texts.Single();
        Assert.AreEqual(Shop.English.Id, text.LanguageId);
        Assert.AreEqual("Bitcoin ⚡", text.Title);
        Assert.AreEqual("Pay <b>now</b>.", text.Description, "plain text, which GrandNode's views encode");
        var shown = await Prepare();
        Assert.AreEqual("Bitcoin ⚡", shown.Texts[0].Title);
    }

    [TestMethod]
    public async Task Offers_the_method_only_with_a_key()
    {
        await Shop.ChangeSettings(settings => settings.ProtectedIntegrationKey = "");
        var payments = await Payments();
        payments.ActivePaymentProviderSystemNames.Remove(SattlemeDefaults.ProviderSystemName);
        await Shop.RunAsync(async provider =>
        {
            var service = (ISettingService)provider.GetService(typeof(ISettingService))!;
            await service.SaveSetting(payments);
        });
        var model = await Prepare();
        Assert.AreEqual(English["Key.None"], model.KeyStatus);
        model.Enabled = true;

        var (_, message, _) = await Save(model);
        Assert.Contains(English["Enabled.NeedsKey"], message);
        Assert.DoesNotContain(SattlemeDefaults.ProviderSystemName, (await Payments()).ActivePaymentProviderSystemNames);

        model = await Prepare();
        model.Enabled = true;
        model.IntegrationKey = SdkData.Key;
        await Save(model);
        Assert.Contains(SattlemeDefaults.ProviderSystemName, (await Payments()).ActivePaymentProviderSystemNames);

        model = await Prepare();
        model.Enabled = false;
        await Save(model);
        Assert.DoesNotContain(SattlemeDefaults.ProviderSystemName, (await Payments()).ActivePaymentProviderSystemNames);
    }

    [TestMethod]
    public async Task Removes_the_key_when_asked()
    {
        var model = await Prepare();
        model.RemoveKey = true;

        await Save(model);

        Assert.AreEqual("", (await Settings()).ProtectedIntegrationKey);
        Assert.AreEqual(English["Key.None"], (await Prepare()).KeyStatus);
    }

    [TestMethod]
    public async Task Says_when_the_saved_key_cannot_be_read()
    {
        await Shop.ChangeSettings(settings => settings.ProtectedIntegrationKey = "CfDJ8protected-by-another-key-ring");

        Assert.AreEqual(English["Key.Unreadable"], (await Prepare()).KeyStatus);
    }

    [TestMethod]
    public async Task Warns_when_a_currency_of_the_shop_cannot_be_converted()
    {
        Shop.ShopCurrencies.Add(new Currency { CurrencyCode = "XAU", Name = "Gold" });
        Shop.ShopCurrencies.Add(Shop.Eur);

        Assert.AreEqual(Text("Currency.Unsupported", "XAU"), (await Prepare()).CurrencyWarning);
    }

    [TestMethod]
    public async Task A_store_s_settings_are_its_own()
    {
        var model = await Prepare(Shop.Store.Id);
        model.MinutesToPay = 30;
        model.IntegrationKey = SdkData.OtherKey;

        await Save(model, Shop.Store.Id);

        Assert.AreEqual(30, (await Settings(Shop.Store.Id)).MinutesToPay);
        Assert.AreEqual(SdkData.OtherKey, await KeyOf(await Settings(Shop.Store.Id)));
        Assert.AreEqual(15, (await Settings()).MinutesToPay, "the settings of every store stay");
        Assert.AreEqual(SdkData.Key, await KeyOf(await Settings()));
        Assert.AreEqual(Shop.Store.Id, (await Prepare(Shop.Store.Id)).StoreScope);
    }

    [TestMethod]
    public void Only_admins_who_manage_payment_methods_see_the_page_and_every_change_posts_its_antiforgery_token()
    {
        var admin = typeof(Areas.Admin.Controllers.SattlemeController);
        Assert.IsNotNull(admin.GetCustomAttribute<AuthorizeAdminAttribute>());
        Assert.AreEqual("Admin", admin.GetCustomAttribute<AreaAttribute>()!.RouteValue);
        Assert.AreEqual(PermissionSystemName.PaymentMethods, admin.GetCustomAttribute<PermissionAuthorizeAttribute>()!.Permission);
        var store = typeof(Areas.Store.Controllers.SattlemeController);
        Assert.IsNotNull(store.GetCustomAttribute<AuthorizeStoreAttribute>());
        Assert.AreEqual("Store", store.GetCustomAttribute<AreaAttribute>()!.RouteValue);
        Assert.AreEqual(PermissionSystemName.PaymentMethods, store.GetCustomAttribute<PermissionAuthorizeAttribute>()!.Permission);
        foreach (var type in new[] { admin, store })
        {
            var post = type.GetMethods().Single(method => method.Name == "Configure" && method.GetParameters().Length == 1);
            Assert.IsNotNull(post.GetCustomAttribute<HttpPostAttribute>());
            Assert.IsNotNull(post.GetCustomAttribute<AutoValidateAntiforgeryTokenAttribute>());
            var get = type.GetMethods().Single(method => method.Name == "Configure" && method.GetParameters().Length == 0);
            Assert.IsNotNull(get.GetCustomAttribute<HttpGetAttribute>());
        }

        Assert.IsNull(typeof(ConfigurationModel).GetProperty(nameof(SattlemePaymentSettings.ProtectedIntegrationKey)),
            "the page's model holds no saved key");
    }
}
