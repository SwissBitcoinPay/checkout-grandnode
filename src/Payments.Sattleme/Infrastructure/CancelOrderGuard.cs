using Grand.Business.Core.Commands.Checkout.Orders;
using Grand.Business.Core.Queries.Checkout.Orders;
using Grand.Domain.Orders;
using Grand.Mediator;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Payments.Sattleme.Services;
using System.Reflection;

namespace Payments.Sattleme.Infrastructure;

/// <summary>
///     Keeps an order paid with Bitcoin from being cancelled (README.md, "Deadlines"): by anyone while a
///     payment of it may still come (its invoice can still be paid, an on-chain payment of it is being
///     confirmed, or it was paid and its completion is under way); and, once something came (paid, or an
///     underpayment that ended in the merchant's wallet), by anyone but the shop's staff: the customer's
///     "Cancel order" and GrandNode's task "Cancel unpaid and pending orders" are refused, the admin's and
///     the store manager's Cancel is not, the merchant settling the order. Every cancellation of GrandNode
///     goes through its CancelOrderCommand (the admin's and store manager's Cancel, the customer's "Cancel
///     order", the task), whose handler this guard wraps; the admin's Cancel button is shown, and accepted,
///     only when GrandNode's CanCancelOrderQuery says so, which it wraps too. The customer's order page
///     offers "Cancel order" only when its model says so (GetOrderDetails, Grand.Web's), whose handler it
///     wraps as well when GrandNode registered one. A Lightning invoice cannot be revoked: an order
///     cancelled then paid is the merchant's to settle by hand.
/// </summary>
public class CancelOrderGuard(SattlemeStore store, IHttpContextAccessor httpContextAccessor)
{
    /// <summary>
    ///     GrandNode's request that prepares the customer's page of an order (Grand.Web's GetOrderDetails),
    ///     and its model (OrderDetailsModel), with the properties the guard reads and sets. The plugin is
    ///     built against GrandNode's core, business and web common projects, not Grand.Web: it knows them
    ///     by their names, as Grand.Web 2.4 declares them.
    /// </summary>
    public const string OrderDetailsRequest = "Grand.Web.Features.Models.Orders.GetOrderDetails";

    /// <inheritdoc cref="OrderDetailsRequest" />
    public const string OrderDetailsModel = "Grand.Web.Models.Orders.OrderDetailsModel";

    /// <inheritdoc cref="OrderDetailsRequest" />
    public const string CanCancelProperty = "UserCanCancelUnpaidOrder";

    /// <summary>The areas of the shop's staff: the admin area, and the store manager's.</summary>
    private static readonly string[] _staffAreas = ["Admin", "Store"];

    /// <summary>Whether a payment of <paramref name="order" /> may still come.</summary>
    public virtual async Task<bool> PaymentMayStillCome(Order order)
    {
        return await Refusal(order, true) is not null;
    }

    /// <summary>
    ///     Why <paramref name="order" /> may not be cancelled (the plugin's note that says it), or null when
    ///     it may (PaymentRules.CancelRefusal); <paramref name="byStaff" />: asked by the shop's staff.
    /// </summary>
    public virtual async Task<string?> Refusal(Order order, bool byStaff)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (order.PaymentMethodSystemName != SattlemeDefaults.ProviderSystemName)
            return null;
        return PaymentRules.CancelRefusal(await store.GetInvoices(order.OrderGuid), byStaff);
    }

    /// <summary>
    ///     Whether the request being served is one of the shop's staff: a page of the admin area or of the
    ///     store manager's (the route's area). The customer's "Cancel order" is a page of the shop, and
    ///     GrandNode's task runs outside any request.
    /// </summary>
    public virtual bool AskedByStaff()
    {
        var area = httpContextAccessor.HttpContext?.Request.RouteValues["area"] as string;
        return area is not null && _staffAreas.Contains(area, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Wraps GrandNode's handlers of <see cref="CancelOrderCommand" /> and <see cref="CanCancelOrderQuery" />
    ///     with the guard, and the handler of the customer's order page (Grand.Web's GetOrderDetails) when
    ///     one is registered; false when either of the first two is missing. GrandNode registers its
    ///     handlers before the plugins' services (StartupBase.ConfigureServices: AddMediator, then each
    ///     IStartupApplication), and its mediator takes a request's last registered handler (Grand.Mediator's
    ///     RequestHandlerWrapper: IServiceProvider.GetService), so the guard's comes last. The guards are
    ///     generic types, which the mediator's scan of every assembly, the plugin's included, skips
    ///     (MediatorServiceCollectionExtensions.AddGrandMediator): only this registration adds them.
    /// </summary>
    public static bool Register(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var cancel = services.LastOrDefault(service => service.ServiceType == typeof(IRequestHandler<CancelOrderCommand, bool>));
        var canCancel = services.LastOrDefault(service => service.ServiceType == typeof(IRequestHandler<CanCancelOrderQuery, bool>));
        if (cancel?.ImplementationType is not { } cancelType || canCancel?.ImplementationType is not { } canCancelType)
            return false;
        RegisterOrderDetails(services);
        if (IsGuard(cancelType) && IsGuard(canCancelType))
            return true;

        services.TryAddTransient(cancelType);
        services.TryAddTransient(canCancelType);
        services.AddTransient(typeof(IRequestHandler<CancelOrderCommand, bool>),
            typeof(GuardedCancelOrderCommandHandler<>).MakeGenericType(cancelType));
        services.AddTransient(typeof(IRequestHandler<CanCancelOrderQuery, bool>),
            typeof(GuardedCanCancelOrderQueryHandler<>).MakeGenericType(canCancelType));
        return true;
    }

    /// <summary>
    ///     Wraps the handler of the customer's order page (<see cref="OrderDetailsRequest" />), so that its
    ///     model offers no "Cancel order" for an order the guard keeps from it; false when GrandNode
    ///     registered none (the request, its model, or their properties are not the ones the guard knows).
    /// </summary>
    public static bool RegisterOrderDetails(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var details = services.LastOrDefault(service => service.ServiceType is { IsGenericType: true } type
                                                        && type.GetGenericTypeDefinition() == typeof(IRequestHandler<,>)
                                                        && type.GenericTypeArguments[0].FullName == OrderDetailsRequest
                                                        && type.GenericTypeArguments[1].FullName == OrderDetailsModel);
        if (details?.ImplementationType is not { } handlerType)
            return false;
        var request = details.ServiceType.GenericTypeArguments[0];
        var model = details.ServiceType.GenericTypeArguments[1];
        if (request.GetProperty("Order") is not { CanRead: true } order || order.PropertyType != typeof(Order)
            || model.GetProperty(CanCancelProperty) is not { CanRead: true, CanWrite: true } canCancel || canCancel.PropertyType != typeof(bool))
            return false;
        if (handlerType.IsGenericType && handlerType.GetGenericTypeDefinition() == typeof(GuardedOrderDetailsHandler<,,>))
            return true;

        services.TryAddTransient(handlerType);
        services.AddTransient(details.ServiceType, typeof(GuardedOrderDetailsHandler<,,>).MakeGenericType(request, model, handlerType));
        return true;
    }

    private static bool IsGuard(Type type)
    {
        return type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(GuardedCancelOrderCommandHandler<>)
                                      || type.GetGenericTypeDefinition() == typeof(GuardedCanCancelOrderQueryHandler<>));
    }
}

/// <summary>
///     GrandNode's cancellation of an order (<typeparamref name="TInner" />, its handler), unless the guard
///     keeps the order from it: then nothing is cancelled (false), and its notes say why.
/// </summary>
public sealed class GuardedCancelOrderCommandHandler<TInner>(
    TInner inner,
    CancelOrderGuard guard,
    OrderNotes notes,
    ILogger<CancelOrderGuard> logger) : IRequestHandler<CancelOrderCommand, bool>
    where TInner : class, IRequestHandler<CancelOrderCommand, bool>
{
    /// <summary>GrandNode's handler, wrapped.</summary>
    public TInner Inner => inner;

    /// <inheritdoc />
    public async Task<bool> Handle(CancelOrderCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Order is { } order && await guard.Refusal(order, guard.AskedByStaff()) is { } refusal)
        {
            logger.LogWarning("sattle.me: the order {OrderNumber} was not cancelled: {Reason}", order.OrderNumber,
                refusal == "Note.KeptFromCancellation" ? "a Bitcoin payment of it may still come" : "bitcoin came for it, which the merchant settles");
            await notes.Add(order, refusal);
            return false;
        }

        return await inner.Handle(request, cancellationToken);
    }
}

/// <summary>
///     GrandNode's answer to whether an order can be cancelled (<typeparamref name="TInner" />, its
///     handler; the admin's and the store manager's Cancel), no while a payment of it may still come.
/// </summary>
public sealed class GuardedCanCancelOrderQueryHandler<TInner>(
    TInner inner,
    CancelOrderGuard guard) : IRequestHandler<CanCancelOrderQuery, bool>
    where TInner : class, IRequestHandler<CanCancelOrderQuery, bool>
{
    /// <summary>GrandNode's handler, wrapped.</summary>
    public TInner Inner => inner;

    /// <inheritdoc />
    public async Task<bool> Handle(CanCancelOrderQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Order is { } order && await guard.PaymentMayStillCome(order))
            return false;
        return await inner.Handle(request, cancellationToken);
    }
}

/// <summary>
///     GrandNode's model of the customer's page of an order (<typeparamref name="TModel" />, made by
///     <typeparamref name="TInner" /> for <typeparamref name="TRequest" />: Grand.Web's GetOrderDetails),
///     its "Cancel order" taken away when the guard keeps the customer from cancelling the order. The
///     guard still refuses the cancellation whatever a page shows (a theme's own view, a link).
/// </summary>
public sealed class GuardedOrderDetailsHandler<TRequest, TModel, TInner>(
    TInner inner,
    CancelOrderGuard guard) : IRequestHandler<TRequest, TModel>
    where TRequest : IRequest<TModel>
    where TInner : class, IRequestHandler<TRequest, TModel>
{
    private static readonly PropertyInfo _order = typeof(TRequest).GetProperty("Order")!;
    private static readonly PropertyInfo _canCancel = typeof(TModel).GetProperty(CancelOrderGuard.CanCancelProperty)!;

    /// <summary>GrandNode's handler, wrapped.</summary>
    public TInner Inner => inner;

    /// <inheritdoc />
    public async Task<TModel> Handle(TRequest request, CancellationToken cancellationToken)
    {
        var model = await inner.Handle(request, cancellationToken);
        if (model is not null && _canCancel.GetValue(model) is true && _order.GetValue(request) is Order order
            && await guard.Refusal(order, false) is not null)
            _canCancel.SetValue(model, false);
        return model;
    }
}
