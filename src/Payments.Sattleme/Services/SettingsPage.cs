using Grand.Business.Core.Interfaces.Common.Configuration;
using Grand.Business.Core.Interfaces.Common.Directory;
using Grand.Business.Core.Interfaces.Common.Localization;
using Grand.Domain.Payments;
using GrandSattleme.Sattleme.Checkout;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging;
using Payments.Sattleme.Models;

namespace Payments.Sattleme.Services;

/// <summary>
///     The configuration page's work, for the admin (for every store, or the store of their scope) and
///     for a store manager (for their store): the settings shown, then saved. A key entered is verified
///     first (the SDK refuses what is not an integration key, then reads the integration on its relays:
///     a removed one is refused), saved protected, never shown again nor sent back, never logged.
/// </summary>
public class SettingsPage(
    ISettingService settingService,
    ILanguageService languageService,
    ICurrencyService currencyService,
    ITranslationService translationService,
    IntegrationKeys keys,
    ISattlemeGateway gateway,
    ILogger<SettingsPage> logger)
{
    /// <summary>What the page shows of the settings of <paramref name="storeScope" /> (empty: every store's).</summary>
    public virtual async Task<ConfigurationModel> Prepare(string storeScope)
    {
        var settings = await settingService.LoadSetting<SattlemePaymentSettings>(storeScope ?? "");
        var model = new ConfigurationModel {
            MinutesToPay = settings.MinutesToPay,
            DisplayOrder = settings.DisplayOrder,
            AdditionalFee = settings.AdditionalFee,
            AdditionalFeePercentage = settings.AdditionalFeePercentage
        };
        foreach (var language in await languageService.GetAllLanguages(true))
        {
            var text = settings.Texts.FirstOrDefault(text => text.LanguageId == language.Id);
            model.Texts.Add(new ConfigurationTextModel {
                LanguageId = language.Id,
                LanguageName = language.Name,
                Title = text?.Title,
                Description = text?.Description
            });
        }

        return await Complete(model, storeScope ?? "");
    }

    /// <summary>
    ///     Saves the page's settings for <paramref name="storeScope" />: a key entered only once verified.
    ///     Null when saved (with the message to show), else the page again, with what to correct.
    /// </summary>
    public virtual async Task<(ConfigurationModel? Invalid, string Message)> Save(ConfigurationModel model, string storeScope,
        ModelStateDictionary modelState)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(modelState);
        storeScope ??= "";
        var settings = await settingService.LoadSetting<SattlemePaymentSettings>(storeScope);

        // The key entered never goes back to the browser, whatever happens below.
        var entered = model.IntegrationKey?.Trim();
        model.IntegrationKey = null;
        modelState.Remove(nameof(model.IntegrationKey));

        if (model.MinutesToPay is < SattlemeDefaults.MinMinutes or > SattlemeDefaults.MaxMinutes)
            modelState.AddModelError(nameof(model.MinutesToPay), Resource("MinutesToPay.Range"));
        if (model.AdditionalFee < 0 || double.IsNaN(model.AdditionalFee) || double.IsInfinity(model.AdditionalFee))
            modelState.AddModelError(nameof(model.AdditionalFee), Resource("AdditionalFee.Range"));
        string? business = null;
        if (!string.IsNullOrEmpty(entered))
        {
            var (verified, error) = await Verify(entered);
            if (error is not null)
                modelState.AddModelError(nameof(model.IntegrationKey), error);
            business = verified;
        }

        if (!modelState.IsValid)
            return (await Complete(model, storeScope), "");

        settings.MinutesToPay = model.MinutesToPay;
        settings.DisplayOrder = model.DisplayOrder;
        settings.AdditionalFee = model.AdditionalFee;
        settings.AdditionalFeePercentage = model.AdditionalFeePercentage;
        settings.Texts = model.Texts
            .Where(text => !string.IsNullOrEmpty(text.LanguageId)
                           && (!string.IsNullOrWhiteSpace(text.Title) || !string.IsNullOrWhiteSpace(text.Description)))
            .Select(text => new SattlemeCheckoutText {
                LanguageId = text.LanguageId,
                Title = (text.Title ?? "").Trim(),
                Description = (text.Description ?? "").Trim()
            })
            .ToList();
        if (business is not null)
            settings.ProtectedIntegrationKey = keys.Protect(entered!);
        else if (model.RemoveKey)
            settings.ProtectedIntegrationKey = "";
        await settingService.SaveSetting(settings, storeScope);

        // Offered or not: GrandNode's own list of active payment methods, of the same scope.
        var paymentSettings = await settingService.LoadSetting<PaymentSettings>(storeScope);
        var active = paymentSettings.ActivePaymentProviderSystemNames.Contains(SattlemeDefaults.ProviderSystemName);
        var message = business is null
            ? translationService.GetResource("Admin.Plugins.Saved")
            : string.Format(CultureInfo.CurrentCulture, Resource("Key.Verified"), business);
        if (model.Enabled != active)
        {
            if (model.Enabled && keys.KeyOf(settings) is null)
            {
                message += " " + Resource("Enabled.NeedsKey");
            }
            else
            {
                if (model.Enabled)
                    paymentSettings.ActivePaymentProviderSystemNames.Add(SattlemeDefaults.ProviderSystemName);
                else
                    paymentSettings.ActivePaymentProviderSystemNames.Remove(SattlemeDefaults.ProviderSystemName);
                await settingService.SaveSetting(paymentSettings, storeScope);
            }
        }

        await settingService.ClearCache();
        return (null, message);
    }

    /// <summary>
    ///     Checks a key the admin enters: an integration key (the SDK's construction), of an integration
    ///     the merchant still has (its channel read on the relays). Gives the merchant's business name, or
    ///     why the key is refused, in plain words.
    /// </summary>
    public virtual async Task<(string? Business, string? Error)> Verify(string key)
    {
        ISattlemeClient client;
        try
        {
            client = gateway.ClientOf(key);
        }
        catch (InvalidKeyException)
        {
            return (null, Resource("Key.Invalid"));
        }

        try
        {
            using var timeout = new CancellationTokenSource(SattlemeDefaults.VerifyTimeout);
            var merchant = await client.GetMerchant(timeout.Token);
            return (merchant.BusinessName, null);
        }
        catch (RevokedException)
        {
            return (null, Resource("Key.Revoked"));
        }
        catch (ChannelNotFoundException notFound)
        {
            return (null, Resource(notFound.NewerFormat ? "Key.Newer" : "Key.NotFound"));
        }
        catch (Exception exception)
        {
            logger.LogWarning("sattle.me: an integration key could not be verified: {Code}: {Message}",
                PaymentRules.ErrorCode(exception), exception.Message);
            return (null, Resource("Key.Unverified"));
        }
    }

    /// <summary>What the page says of the key and of the currencies, and whether the method is offered.</summary>
    private async Task<ConfigurationModel> Complete(ConfigurationModel model, string storeScope)
    {
        model.StoreScope = storeScope;
        var settings = await settingService.LoadSetting<SattlemePaymentSettings>(storeScope);
        var paymentSettings = await settingService.LoadSetting<PaymentSettings>(storeScope);
        model.Enabled = paymentSettings.ActivePaymentProviderSystemNames.Contains(SattlemeDefaults.ProviderSystemName);
        model.KeyStatus = string.IsNullOrEmpty(settings.ProtectedIntegrationKey)
            ? Resource("Key.None")
            : keys.KeyOf(settings) is null
                ? Resource("Key.Unreadable")
                : Resource("Key.Saved");
        var unsupported = (await currencyService.GetAllCurrencies(storeId: storeScope))
            .Where(currency => Currencies.DigitsOf(currency.CurrencyCode ?? "") is null)
            .Select(currency => currency.CurrencyCode)
            .ToList();
        model.CurrencyWarning = unsupported.Count == 0
            ? null
            : string.Format(CultureInfo.CurrentCulture, Resource("Currency.Unsupported"), string.Join(", ", unsupported));
        var languages = await languageService.GetAllLanguages(true);
        foreach (var text in model.Texts)
            text.LanguageName = languages.FirstOrDefault(language => language.Id == text.LanguageId)?.Name ?? "";
        return model;
    }

    private string Resource(string name)
    {
        return translationService.GetResource(SattlemeDefaults.ResourcePrefix + name);
    }
}
