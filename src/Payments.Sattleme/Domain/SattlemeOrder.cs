using Grand.Domain;

namespace Payments.Sattleme.Domain;

/// <summary>
///     An order paid with Bitcoin: the secret of its payment page. Made with the order's first invoice,
///     before GrandNode stores the order (the invoice is made when the order is placed): its
///     identifier is the order's GUID (<see cref="IdOf" />), unique in its collection.
/// </summary>
public class SattlemeOrder : BaseEntity
{
    /// <summary>The order's GUID (GrandNode's Order.OrderGuid).</summary>
    public Guid OrderGuid { get; set; }

    /// <summary>The order's identifier once GrandNode stored it, else empty.</summary>
    public string OrderId { get; set; } = "";

    /// <summary>The order's store: its settings (the integration key) check its invoices.</summary>
    public string StoreId { get; set; } = "";

    /// <summary>The order's customer: their personal data is removed with theirs.</summary>
    public string CustomerId { get; set; } = "";

    /// <summary>
    ///     The secret of the payment page's link: 32 bytes of the CSPRNG in hex, compared in constant
    ///     time. With the order's GUID, it opens the page: never the order's number alone.
    /// </summary>
    public string PageToken { get; set; } = "";

    /// <summary>
    ///     The customer's personal data was removed (GrandNode's customer deletion): the order's invoices
    ///     lose what leads to their coins once final (their checks need it until then).
    /// </summary>
    public bool Shredded { get; set; }

    /// <summary>When the record was made (the plugin's clock).</summary>
    public DateTime MadeOnUtc { get; set; }

    /// <summary>The record's identifier of the order <paramref name="orderGuid" />.</summary>
    public static string IdOf(Guid orderGuid)
    {
        return "order-" + orderGuid.ToString("N");
    }
}
