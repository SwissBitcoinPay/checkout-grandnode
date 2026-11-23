using Grand.Business.Core.Interfaces.Common.Configuration;
using Grand.Business.Core.Interfaces.Common.Localization;
using Grand.Business.Core.Interfaces.System.ScheduleTasks;
using Grand.Data;
using Grand.Domain.Cms;
using Grand.Domain.Localization;
using Grand.Domain.Tasks;
using Grand.Infrastructure.Plugins;
using Grand.SharedKernel;
using Payments.Sattleme.Domain;
using Payments.Sattleme.Services;

namespace Payments.Sattleme;

/// <summary>
///     The plugin: what its installation sets up and its removal takes away. GrandNode installs a plugin
///     from its list (Admin → Plugins → Local plugins → Install), then restarts: only then are the
///     plugin's own services registered (its StartupApplication), so this class uses GrandNode's alone.
/// </summary>
public class SattlemePaymentPlugin(
    ISettingService settingService,
    ILanguageService languageService,
    ITranslationService translationService,
    IRepository<TranslationResource> translations,
    IScheduleTaskService scheduleTaskService,
    IDatabaseContext databaseContext,
    IRepository<SattlemeOrder> orders,
    IRepository<SattlemeInvoice> invoices) : BasePlugin, IPlugin
{
    /// <inheritdoc />
    public override string ConfigurationUrl()
    {
        return SattlemeDefaults.ConfigurationUrl;
    }

    /// <summary>
    ///     Installs the plugin: its settings (no key yet: the method is not offered before one is saved),
    ///     its texts in each of the shop's languages, the indexes of its collections, its scheduled task,
    ///     and its blocks on the order's pages (a widget, active).
    /// </summary>
    public override async Task Install()
    {
        await settingService.SaveSetting(await settingService.LoadSetting<SattlemePaymentSettings>());
        await new PluginTexts(languageService, translationService, translations).Install();

        await databaseContext.CreateIndex(invoices, OrderBuilder<SattlemeInvoice>.Create().Ascending(invoice => invoice.OrderGuid),
            "SattlemeInvoice_OrderGuid");
        await databaseContext.CreateIndex(invoices, OrderBuilder<SattlemeInvoice>.Create().Ascending(invoice => invoice.NextCheckOnUtc),
            "SattlemeInvoice_NextCheckOnUtc");
        await databaseContext.CreateIndex(orders, OrderBuilder<SattlemeOrder>.Create().Ascending(order => order.CustomerId),
            "SattlemeOrder_CustomerId");

        if (await scheduleTaskService.GetTaskByName(SattlemeDefaults.CheckTaskName) is null)
            await scheduleTaskService.InsertTask(new ScheduleTask {
                ScheduleTaskName = SattlemeDefaults.CheckTaskName,
                Enabled = true,
                StopOnError = false,
                TimeInterval = SattlemeDefaults.CheckTaskMinutes
            });

        var widgets = await settingService.LoadSetting<WidgetSettings>();
        if (!widgets.ActiveWidgetSystemNames.Contains(SattlemeDefaults.ProviderSystemName))
        {
            widgets.ActiveWidgetSystemNames.Add(SattlemeDefaults.ProviderSystemName);
            await settingService.SaveSetting(widgets);
        }

        await settingService.ClearCache();
        await base.Install();
    }

    /// <summary>
    ///     The text of a refused uninstallation for <paramref name="unsettled" /> invoices: one in the
    ///     singular, more in the plural (GrandNode's resources have no plural forms: two resources).
    /// </summary>
    public static string PendingResource(long unsettled)
    {
        return unsettled == 1 ? "Uninstall.PendingOne" : "Uninstall.Pending";
    }

    /// <summary>
    ///     Uninstalls the plugin: refused while a payment may still come for an invoice (one that can
    ///     still be paid, or whose payment is being confirmed). Otherwise its settings, texts, task, blocks
    ///     and collections (its invoices and their checks) are removed.
    /// </summary>
    public override async Task Uninstall()
    {
        var unsettled = await invoices.CountAsync(invoices.Table.Where(invoice => !invoice.Final && invoice.InvoiceJson != null));
        if (unsettled > 0)
            throw new GrandException(string.Format(CultureInfo.CurrentCulture,
                translationService.GetResource(SattlemeDefaults.ResourcePrefix + PendingResource(unsettled)), unsettled));

        await settingService.DeleteSetting<SattlemePaymentSettings>();
        await new PluginTexts(languageService, translationService, translations).Uninstall();

        if (await scheduleTaskService.GetTaskByName(SattlemeDefaults.CheckTaskName) is { } task)
            await scheduleTaskService.DeleteTask(task);

        var widgets = await settingService.LoadSetting<WidgetSettings>();
        if (widgets.ActiveWidgetSystemNames.Remove(SattlemeDefaults.ProviderSystemName))
            await settingService.SaveSetting(widgets);

        await databaseContext.DeleteTable(nameof(SattlemeInvoice));
        await databaseContext.DeleteTable(nameof(SattlemeOrder));
        await databaseContext.DeleteTable(nameof(SattlemeLock));

        await settingService.ClearCache();
        await base.Uninstall();
    }
}
