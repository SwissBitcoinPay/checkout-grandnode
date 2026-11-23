using Grand.Business.Core.Interfaces.Common.Localization;

namespace Payments.Sattleme.Services;

/// <summary>
///     The method's name and description at checkout, in the customer's language: the merchant's for
///     that language (SattlemePaymentSettings.Texts), else the plugin's ("Bitcoin", and how a Bitcoin
///     payment goes). Plain text: GrandNode's views encode them.
/// </summary>
public class CheckoutTexts(ITranslationService translationService)
{
    /// <summary>The method's name in the language <paramref name="languageId" />.</summary>
    public virtual string Title(SattlemePaymentSettings settings, string? languageId)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var own = TextOf(settings, languageId)?.Title;
        return string.IsNullOrWhiteSpace(own) ? Resource(SattlemeDefaults.FriendlyName, languageId) : own.Trim();
    }

    /// <summary>The method's description in the language <paramref name="languageId" />.</summary>
    public virtual string Description(SattlemePaymentSettings settings, string? languageId)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var own = TextOf(settings, languageId)?.Description;
        return string.IsNullOrWhiteSpace(own) ? Resource(SattlemeDefaults.ResourcePrefix + "Checkout.Description", languageId) : own.Trim();
    }

    private static SattlemeCheckoutText? TextOf(SattlemePaymentSettings settings, string? languageId)
    {
        return string.IsNullOrEmpty(languageId) ? null : settings.Texts.FirstOrDefault(text => text.LanguageId == languageId);
    }

    private string Resource(string name, string? languageId)
    {
        return string.IsNullOrEmpty(languageId) ? translationService.GetResource(name) : translationService.GetResource(name, languageId);
    }
}
