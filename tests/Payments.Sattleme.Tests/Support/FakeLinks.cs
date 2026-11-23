using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Payments.Sattleme.Tests.Support;

/// <summary>
///     The shop's links, by route name: the plugin's routes (EndpointProvider) and GrandNode's order
///     page ("OrderDetails", Grand.Web's EndpointProvider), the other values in the query.
/// </summary>
public sealed class FakeLinks : LinkGenerator
{
    private static readonly Dictionary<string, string> _patterns = new() {
        [SattlemeDefaults.Route.PaymentInfo] = "/Plugins/Sattleme/PaymentInfo",
        [SattlemeDefaults.Route.Pay] = "/sattleme/pay/{orderGuid}",
        [SattlemeDefaults.Route.Status] = "/sattleme/status/{orderGuid}",
        [SattlemeDefaults.Route.Check] = "/sattleme/check/{orderGuid}",
        [SattlemeDefaults.Route.NewInvoice] = "/sattleme/new-invoice/{orderGuid}",
        ["OrderDetails"] = "/orderdetails/{orderId}"
    };

    /// <inheritdoc />
    public override string? GetPathByAddress<TAddress>(HttpContext httpContext, TAddress address, RouteValueDictionary values,
        RouteValueDictionary? ambientValues = null, PathString? pathBase = null, FragmentString fragment = default, LinkOptions? options = null)
    {
        return PathOf(address, values);
    }

    /// <inheritdoc />
    public override string? GetPathByAddress<TAddress>(TAddress address, RouteValueDictionary values, PathString pathBase = default,
        FragmentString fragment = default, LinkOptions? options = null)
    {
        return PathOf(address, values);
    }

    /// <inheritdoc />
    public override string? GetUriByAddress<TAddress>(HttpContext httpContext, TAddress address, RouteValueDictionary values,
        RouteValueDictionary? ambientValues = null, string? scheme = null, HostString? host = null, PathString? pathBase = null,
        FragmentString fragment = default, LinkOptions? options = null)
    {
        return "https://shop.example" + PathOf(address, values);
    }

    /// <inheritdoc />
    public override string? GetUriByAddress<TAddress>(TAddress address, RouteValueDictionary values, string scheme, HostString host,
        PathString pathBase = default, FragmentString fragment = default, LinkOptions? options = null)
    {
        return "https://shop.example" + PathOf(address, values);
    }

    private static string? PathOf<TAddress>(TAddress address, RouteValueDictionary values)
    {
        if (address is not RouteValuesAddress { RouteName: { } name } || !_patterns.TryGetValue(name, out var pattern))
            return null;
        var query = new List<string>();
        foreach (var (key, value) in values)
        {
            var text = Uri.EscapeDataString(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
            if (pattern.Contains("{" + key + "}", StringComparison.Ordinal))
                pattern = pattern.Replace("{" + key + "}", text, StringComparison.Ordinal);
            else
                query.Add(key + "=" + text);
        }

        return query.Count == 0 ? pattern : pattern + "?" + string.Join('&', query);
    }
}
