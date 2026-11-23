using Grand.Infrastructure.ModelBinding;

namespace Payments.Sattleme.Models;

/// <summary>
///     The configuration page (the admin's, and a store manager's for their store). The integration key
///     is write-only: the page never holds the saved one (it says whether one is saved), and a key
///     entered is never sent back to the browser.
/// </summary>
public class ConfigurationModel
{
    /// <summary>The store whose settings are shown (empty: every store's).</summary>
    public string StoreScope { get; set; } = "";

    /// <summary>Whether the payment method is offered (GrandNode's list of active payment methods, of that store).</summary>
    [GrandResourceDisplayName("Plugins.Payments.Sattleme.Fields.Enabled")]
    public bool Enabled { get; set; }

    /// <summary>A new integration key, as entered; null on the way to the browser.</summary>
    [GrandResourceDisplayName("Plugins.Payments.Sattleme.Fields.IntegrationKey")]
    public string? IntegrationKey { get; set; }

    /// <summary>Whether a key is saved for the store shown, and whether it can be read, in words.</summary>
    public string KeyStatus { get; set; } = "";

    /// <summary>Whether to remove the key saved for the store shown.</summary>
    [GrandResourceDisplayName("Plugins.Payments.Sattleme.Fields.RemoveKey")]
    public bool RemoveKey { get; set; }

    /// <summary>How many minutes the customer has to pay an invoice.</summary>
    [GrandResourceDisplayName("Plugins.Payments.Sattleme.Fields.MinutesToPay")]
    public int MinutesToPay { get; set; } = SattlemeDefaults.DefaultMinutes;

    /// <summary>Where the method stands in the list of payment methods.</summary>
    [GrandResourceDisplayName("Plugins.Payments.Sattleme.Fields.DisplayOrder")]
    public int DisplayOrder { get; set; }

    /// <summary>The additional fee.</summary>
    [GrandResourceDisplayName("Plugins.Payments.Sattleme.Fields.AdditionalFee")]
    public double AdditionalFee { get; set; }

    /// <summary>Whether the additional fee is a percentage of the cart's subtotal.</summary>
    [GrandResourceDisplayName("Plugins.Payments.Sattleme.Fields.AdditionalFeePercentage")]
    public bool AdditionalFeePercentage { get; set; }

    /// <summary>The shop's currencies the SDK does not convert: the method is not offered to a customer paying in one.</summary>
    public string? CurrencyWarning { get; set; }

    /// <summary>The name and description of the method at checkout, per language.</summary>
    public IList<ConfigurationTextModel> Texts { get; set; } = [];
}

/// <summary>The name and description of the method at checkout, in one language.</summary>
public class ConfigurationTextModel
{
    /// <summary>The language.</summary>
    public string LanguageId { get; set; } = "";

    /// <summary>Its name, for the form's labels.</summary>
    public string LanguageName { get; set; } = "";

    /// <summary>The method's name at checkout; empty: the plugin's.</summary>
    [GrandResourceDisplayName("Plugins.Payments.Sattleme.Fields.Title")]
    public string? Title { get; set; }

    /// <summary>The description at checkout; empty: the plugin's.</summary>
    [GrandResourceDisplayName("Plugins.Payments.Sattleme.Fields.Description")]
    public string? Description { get; set; }
}
