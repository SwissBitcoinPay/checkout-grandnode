using Grand.Domain.Configuration;

namespace Payments.Sattleme;

/// <summary>
///     The plugin's settings, in GrandNode's settings store, for all stores or for one (the admin's
///     store scope, or a store manager's own store), as GrandNode's payment methods keep theirs. Whether
///     the method is offered is GrandNode's own list of active payment methods
///     (PaymentSettings.ActivePaymentProviderSystemNames).
/// </summary>
public class SattlemePaymentSettings : ISettings
{
    /// <summary>
    ///     The integration's secret key (<c>sattleme_ck_…</c>), protected with ASP.NET Core's data
    ///     protection (IntegrationKeys): never shown again once saved, never sent to the browser. Empty
    ///     when none.
    /// </summary>
    public string ProtectedIntegrationKey { get; set; } = "";

    /// <summary>How many minutes the customer has to pay an invoice: 1 to 60.</summary>
    public int MinutesToPay { get; set; } = SattlemeDefaults.DefaultMinutes;

    /// <summary>Where the method stands in the list of payment methods.</summary>
    public int DisplayOrder { get; set; }

    /// <summary>An additional fee, as GrandNode's own payment methods charge one (in the primary currency).</summary>
    public double AdditionalFee { get; set; }

    /// <summary>Whether <see cref="AdditionalFee" /> is a percentage of the cart's subtotal.</summary>
    public bool AdditionalFeePercentage { get; set; }

    /// <summary>
    ///     The method's name and description at checkout, per language (plain text); a language without
    ///     them gets the plugin's: "Bitcoin", and how a Bitcoin payment goes.
    /// </summary>
    public List<SattlemeCheckoutText> Texts { get; set; } = [];
}

/// <summary>The method's name and description at checkout in one language.</summary>
public class SattlemeCheckoutText
{
    /// <summary>The language (GrandNode's Language.Id).</summary>
    public string LanguageId { get; set; } = "";

    /// <summary>The name of the method; empty: the plugin's.</summary>
    public string Title { get; set; } = "";

    /// <summary>What the checkout says of it; empty: the plugin's.</summary>
    public string Description { get; set; } = "";
}
