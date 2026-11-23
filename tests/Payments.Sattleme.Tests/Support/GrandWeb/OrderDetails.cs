using Grand.Domain.Orders;
using Grand.Mediator;
using Grand.Web.Models.Orders;

namespace Grand.Web.Features.Models.Orders
{
    /// <summary>
    ///     Stands for Grand.Web's request of the customer's page of an order, which the plugin's guard
    ///     knows by its name: what the guard reads of it.
    /// </summary>
    public sealed class GetOrderDetails : IRequest<OrderDetailsModel>
    {
        /// <summary>The order of the page.</summary>
        public Order Order { get; set; } = null!;
    }

    /// <summary>Stands for Grand.Web's handler of the request: "Cancel order" offered as GrandNode offers it.</summary>
    public sealed class GetOrderDetailsHandler : IRequestHandler<GetOrderDetails, OrderDetailsModel>
    {
        /// <inheritdoc />
        public Task<OrderDetailsModel> Handle(GetOrderDetails request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            return Task.FromResult(new OrderDetailsModel {
                Id = request.Order.Id,
                UserCanCancelUnpaidOrder = request.Order.OrderStatusId == (int)OrderStatusSystem.Pending
            });
        }
    }
}

namespace Grand.Web.Models.Orders
{
    /// <summary>Stands for Grand.Web's model of the customer's page of an order: what the plugin's guard sets.</summary>
    public sealed class OrderDetailsModel
    {
        /// <summary>The order.</summary>
        public string Id { get; set; } = "";

        /// <summary>Whether the page offers "Cancel order".</summary>
        public bool UserCanCancelUnpaidOrder { get; set; }
    }
}
