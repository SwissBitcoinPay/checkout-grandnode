namespace Payments.Sattleme.Models;

/// <summary>What the checkout says of the method (GrandNode's "payment info" step), as plain text.</summary>
/// <param name="Description">The merchant's description, or the plugin's.</param>
/// <param name="Next">How the payment goes once the order is placed, and the time to pay.</param>
public sealed record PaymentInfoModel(string Description, string Next);
