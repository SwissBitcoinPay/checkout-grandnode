using Grand.Business.Core.Interfaces.Cms;
using Grand.Business.Core.Interfaces.Common.Localization;

namespace Payments.Sattleme;

/// <summary>
///     The plugin's blocks on the order's pages (GrandNode's widgets, active once the plugin is
///     installed: Admin → Content → Widgets): the customer's order page says where its Bitcoin payment is
///     and links to the payment page; the order's page in the admin and store areas has a tab with its
///     invoices.
/// </summary>
public class SattlemeWidgetProvider(ITranslationService translationService) : IWidgetProvider
{
    /// <inheritdoc />
    public string ConfigurationUrl => SattlemeDefaults.ConfigurationUrl;

    /// <inheritdoc />
    public string SystemName => SattlemeDefaults.ProviderSystemName;

    /// <inheritdoc />
    public string FriendlyName => translationService.GetResource(SattlemeDefaults.ResourcePrefix + "Widget.Name");

    /// <inheritdoc />
    public int Priority => 0;

    /// <inheritdoc />
    public IList<string> LimitedToStores => [];

    /// <inheritdoc />
    public IList<string> LimitedToGroups => [];

    /// <inheritdoc />
    public Task<IList<string>> GetWidgetZones()
    {
        return Task.FromResult<IList<string>>([SattlemeDefaults.OrderDetailsZone, SattlemeDefaults.AdminOrderTabsZone]);
    }

    /// <inheritdoc />
    public Task<string> GetPublicViewComponentName(string widgetZone)
    {
        return Task.FromResult(widgetZone == SattlemeDefaults.AdminOrderTabsZone ? "SattlemeAdminOrder" : "SattlemeOrderPayment");
    }
}
