namespace Payments.Sattleme.Models;

/// <summary>What the order's page in the admin and store areas shows of its Bitcoin invoices, the latest first.</summary>
public class AdminOrderPaymentModel
{
    /// <summary>A warning, while a payment of the order may still come; null otherwise.</summary>
    public string? Warning { get; set; }

    /// <summary>The order's invoices, the latest first.</summary>
    public IList<AdminInvoiceModel> Invoices { get; } = [];
}

/// <summary>One invoice of an order, as the admin sees it (the view encodes every text).</summary>
public class AdminInvoiceModel
{
    /// <summary>Its reference, the order's sale in the merchant's app.</summary>
    public string Reference { get; set; } = "";

    /// <summary>Its state, in words.</summary>
    public string State { get; set; } = "";

    /// <summary>The amount in sats and BTC, and the price it was converted from.</summary>
    public string Amount { get; set; } = "";

    /// <summary>The exchange rate: the price of one bitcoin, its source and when it was read.</summary>
    public string? Rate { get; set; }

    /// <summary>What the merchant's app shows of the sale.</summary>
    public string? Note { get; set; }

    /// <summary>When it was made, ends, was last checked and is checked next.</summary>
    public string Created { get; set; } = "";

    /// <inheritdoc cref="Created" />
    public string? Expires { get; set; }

    /// <inheritdoc cref="Created" />
    public string? LastCheck { get; set; }

    /// <inheritdoc cref="Created" />
    public string? NextCheck { get; set; }

    /// <summary>What came, in sats (and how, once paid), once checked and when something came.</summary>
    public string? Received { get; set; }

    /// <summary>The confirmations of its on-chain payment.</summary>
    public int? Confirmations { get; set; }

    /// <summary>Its deposit address, and whether it is one mempool.space can show (letters and digits only).</summary>
    public string? Address { get; set; }

    /// <inheritdoc cref="Address" />
    public bool AddressLink { get; set; }

    /// <summary>Its on-chain transactions (64 hex digits each: linked to mempool.space).</summary>
    public IList<string> Txids { get; set; } = [];

    /// <summary>
    ///     Whether something came on-chain that the last status lists no transaction of (an underpayment:
    ///     the SDK's open and expired statuses give what came, not its transactions): the tab says they are
    ///     those of the deposit address, on its page. Never invented.
    /// </summary>
    public bool TransactionsAtAddress { get; set; }

    /// <summary>The proofs of its Lightning payments: each preimage, with the payment hash it proves.</summary>
    public IList<AdminProofModel> Proofs { get; set; } = [];

    /// <summary>The last error, in plain words; null when none.</summary>
    public string? Error { get; set; }

    /// <summary>Whether what led to the customer's coins was removed (the customer was deleted).</summary>
    public bool Shredded { get; set; }
}

/// <summary>
///     The proof of one Lightning payment: its preimage, and the payment hash it proves (the SHA-256 of the
///     preimage, computed), which the merchant finds beside the payment in the wallet.
/// </summary>
/// <param name="Preimage">The preimage, in hex, as the SDK's status gives it.</param>
/// <param name="PaymentHash">Its SHA-256, in hex; null when the preimage is not 32 bytes in hex.</param>
/// <param name="OfInvoice">
///     Whether it is the invoice's own Lightning invoice's (its payment hash); otherwise that of a Lightning
///     invoice of the rest of an underpayment, which the plugin does not keep.
/// </param>
public sealed record AdminProofModel(string Preimage, string? PaymentHash, bool OfInvoice);
