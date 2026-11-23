using Grand.Business.Core.Events.Checkout.Orders;
using Grand.Domain.Customers;
using Grand.Domain.Localization;
using Grand.Infrastructure.Events;
using Grand.Mediator;
using Microsoft.Extensions.DependencyInjection;
using Payments.Sattleme.Services;

namespace Payments.Sattleme.Infrastructure;

/// <summary>
///     What the plugin does when GrandNode publishes these events:
///     <list type="bullet">
///         <item>
///             a customer deleted (CustomerService.DeleteCustomer, which keeps their orders): their
///             invoices lose what leads to their coins;
///         </item>
///         <item>a language created (LanguageService.InsertLanguage): it gets the plugin's texts;</item>
///         <item>
///             an order placed with the plugin (PlaceOrderCommandHandler publishes OrderPlacedEvent once
///             it stored the order): its notes say which invoice was made for it (made before the order
///             was stored, when it could have none).
///         </item>
///     </list>
///     GrandNode registers the event handlers of every plugin it loads, installed or not
///     (StartupBase.AddMediator), but a plugin's services only once it is installed (its
///     StartupApplication): these do nothing until then.
/// </summary>
public class PluginEvents(IServiceProvider services) :
    INotificationHandler<EntityDeleted<Customer>>,
    INotificationHandler<EntityInserted<Language>>,
    INotificationHandler<OrderPlacedEvent>
{
    /// <inheritdoc />
    public async Task Handle(EntityDeleted<Customer> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (services.GetService<PersonalDataShredder>() is { } shredder && notification.Entity is { } customer)
            await shredder.ShredCustomer(customer.Id);
    }

    /// <inheritdoc />
    public async Task Handle(EntityInserted<Language> notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (services.GetService<PluginTexts>() is { } texts && notification.Entity is { } language)
            await texts.Install(language);
    }

    /// <inheritdoc />
    public async Task Handle(OrderPlacedEvent notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (notification.Order is { PaymentMethodSystemName: SattlemeDefaults.ProviderSystemName } order
            && services.GetService<InvoiceMaker>() is { } maker)
            await maker.OrderPlaced(order);
    }
}
