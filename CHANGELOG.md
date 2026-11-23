# Changelog

## 1.0.0 - 2026-11-23

First version: Bitcoin payments, in Lightning or on-chain, to the merchant's sattle.me wallet, for
GrandNode 2.4 (on .NET 10; built and tested against 2.4.1), on the sattle.me checkout SDK for .NET
(`Sattleme.Checkout` 1.0.0, commit `946eb62` of
[checkout-dotnet](https://github.com/sattleme/checkout-dotnet), compiled in under the plugin's own
names).

- A redirection payment method: the invoice is made when the order is placed, then the customer
  pays it on the plugin's page in the shop (one QR code drawn on the server, the wallet link, the
  Lightning invoice and the address to copy, the amounts, the time left, the rest of an
  underpayment, the confirmations), which works without JavaScript and is never cached nor
  indexed; the order's page links to it while it lets the customer pay, and says what came of an
  underpayment.
- A random reference per invoice, stored before the SDK is asked; the order locked in the database
  around the invoice's making and each check; one invoice that may be paid per order; only the
  SDK's `paid` status of the server's own check completes the order, once, through GrandNode's
  `MarkAsPaidCommand`, the reference as the capture transaction id; an order that owes another
  amount by then, or was cancelled by hand, stays as it is, with a note and an e-mail to the store
  owner. Each note says what came, how (Lightning, on-chain, or both), against what the invoice
  asked.
- An invoice ends before GrandNode's task "Cancel unpaid and pending orders" may cancel its order;
  no cancellation goes through while a payment of the order may still come, and once something
  came only the shop's staff may cancel it (the customer's page then offers no "Cancel order",
  nor "Retry payment" where no new invoice is made).
- Background checks by GrandNode's scheduler, at every run while an invoice can be paid, around
  the end of its grace period, then about every five minutes until its final status is known, for
  90 days at most; `expired` is final as soon as the SDK reports it.
- On-chain payments read on one block explorer: mempool.space, or the merchant's own Bitcoin node
  when the merchant names one in the sattle.me app (mempool.space as its fallback unless the
  merchant chose none).
- The integration key verified when saved, kept encrypted with the shop's data protection keys,
  never shown again; settings per store; the order's Bitcoin tab in the admin; a deleted
  customer's addresses and transactions removed from their invoices.
- English, French, German and Italian.
- Distributed as a GitHub release of this repository (the archive GrandNode's admin uploads, and
  its SHA256SUMS), made by the release workflow.
