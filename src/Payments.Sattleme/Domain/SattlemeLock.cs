using Grand.Domain;

namespace Payments.Sattleme.Domain;

/// <summary>
///     A lock in the shop's database: held by whoever inserted the record of its name (its identifier,
///     unique in its collection on every database GrandNode runs on), until it deletes it or its time
///     is over (a holder that stopped never keeps it).
/// </summary>
public class SattlemeLock : BaseEntity
{
    /// <summary>Who holds it: a random secret of the holder's.</summary>
    public string Owner { get; set; } = "";

    /// <summary>Until when it is held.</summary>
    public DateTime HeldUntilUtc { get; set; }
}
