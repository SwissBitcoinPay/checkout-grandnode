# sattle.me for GrandNode

A payment plugin for [GrandNode](https://grandnode.com): customers pay their orders in bitcoin, in
Lightning or on-chain, and the bitcoin goes straight to the merchant's
[sattle.me](https://sattle.me) wallet. It is built on the sattle.me checkout SDK for .NET,
`Sattleme.Checkout` ([source](https://github.com/sattleme/checkout-dotnet)), which makes and checks
the invoices: no sattle.me server, no API key of a third party, and the integration key can make
invoices that pay the merchant, never spend the funds.

- [How it works](#how-it-works)
- [Requirements](#requirements)
- [Installation](#installation)
- [Configuration](#configuration)
- [Payments and orders](#payments-and-orders)
- [Background checks](#background-checks)
- [Security](#security)
- [Privacy](#privacy)
- [Known limits](#known-limits)
- [Troubleshooting](#troubleshooting)
- [Development](#development)
- [Releases](#releases)
- [License](#license)

The GrandNode files cited below are those of its repository,
[grandnode/grandnode2](https://github.com/grandnode/grandnode2), at the tag `2.4.1` (commit
`e3ff098bc3f08fbac09dea0522871b792537e37c`).

## How it works

1. At checkout, the customer chooses **Bitcoin** (or the name the merchant gives the method). When
   they confirm the order, the plugin asks the SDK for its invoice (GrandNode's
   `IPaymentProvider.ProcessPayment`, before GrandNode stores the order): a Lightning invoice, a
   deposit address of the merchant's wallet, or both, depending on the amount (see
   [the SDK](https://github.com/sattleme/checkout-dotnet#on-chain-payments)). When none can be made,
   the order is not placed: the customer is told why, and may choose another payment method.
2. GrandNode then sends the customer to the plugin's payment page, in the shop's design and
   language (a redirection payment method, as GrandNode's own Stripe Checkout plugin:
   `CheckoutController.CompleteRedirectionPayment` asks the method where to go,
   `src/Web/Grand.Web/Controllers/CheckoutController.cs:780-802`). The page shows one QR code of
   the invoice (BIP-21 with `lightning=`, or `lightning:`), a button that opens the customer's
   wallet with it, the Lightning invoice and the address to copy, the amount (in bitcoin, in sats
   and in the order's currency), and the time left to pay; the rest of an underpayment, and "being
   confirmed" while an on-chain payment waits for its confirmations.
3. The page follows the payment on its own. Once the SDK reports it **paid**, the plugin marks the
   order paid through GrandNode (`MarkAsPaidCommand`, as the admin's "Mark as paid"), which then
   goes on as for any paid order (its status, its e-mails, its downloads).

The page is rendered on the server (the QR code is an inline SVG drawn from numbers); its small
script, a file of the plugin, only counts down, copies, and reloads the page when the payment
moved on. Without JavaScript, the page offers a button to check the payment. The order's page
(My account → Orders) says where its payment is and links to the payment page; in the admin area,
the order's page has a **Bitcoin payment (sattle.me)** tab with its invoices.

## Requirements

- **GrandNode 2.4** (the plugin's `SupportedVersion` is `2.4`): GrandNode loads a plugin only when
  that is its own major and minor version (`src/Core/Grand.Infrastructure/Plugins/
  PluginManager.cs:98`, `GrandVersion.cs:31`; the upload checks it too: `src/Web/Grand.Web.Admin/
  Controllers/PluginController.cs:331`). 2.4.1 is GrandNode's latest release (its tag of
  2026-11-06, a patch of 2.4.0; GrandNode keeps fixing 2.4 on its branch `2.4.x`, and 2.5 is in
  development, unreleased). The plugin targets GrandNode 2.4's framework, **.NET 10** (`net10.0`,
  `src/Build/Grand.Common.props:3`), a long-term support release of .NET, supported until
  2028-11-14, and is built and tested against GrandNode 2.4.1.
- GrandNode's database, either one it runs on: **MongoDB** (or a compatible one), or **LiteDB**
  (GrandNode's `Database:UseLiteDb`). The plugin's three collections go through GrandNode's
  repositories; the end-to-end test runs on LiteDB, the unit tests on LiteDB in memory.
- GrandNode's **scheduled tasks** running, as they do in any installation: GrandNode runs them in
  its web application (`BackgroundServiceTask`, registered by `TaskHandler.RegisterTasks`,
  `src/Web/Grand.Web/Program.cs:24`) ([Background checks](#background-checks)).
- A merchant account of sattle.me, and an **integration** created in its app.
- **Outbound connections** from the GrandNode server (never from the customer's browser):
  - the merchant's **Nostr relays**, over WebSocket (TLS): those the integration key names, or
    the merchant's app;
  - the merchant's **Lightning address** (breez.tips for a sattle.me account) and the URLs its
    provider gives (its callback, its verify URLs), over HTTPS;
  - the **rate sources**, one after the other until one answers: CoinGecko, mempool.space,
    Coinbase, Kraken, OpenNode;
  - for an invoice with a deposit address, the **block explorer**: **mempool.space**, or the
    merchant's own **Bitcoin node** when the merchant names one in the sattle.me app (the server
    then reads the chain from it, over HTTPS, or plain HTTP to an address of a local network, with
    mempool.space as its fallback unless the merchant chose none); and **api.blockcypher.com** for
    a transaction no check saw in time. A node on the merchant's own network answers only a server
    on that network: from any other, its fallback applies.

  Every request, and the handshake of each WebSocket, says `User-Agent: sattleme-Checkout/1`, and
  goes through the server's system proxy when it has one (.NET's default). See the SDK's
  [Outbound requests](https://github.com/sattleme/checkout-dotnet#outbound-requests).

## Installation

GrandNode has no marketplace: the plugin's archive (`Payments.Sattleme-<version>.zip`, one folder
`Payments.Sattleme`) is published in this repository's
[Releases](https://github.com/sattleme/checkout-grandnode/releases), with its `SHA256SUMS`; the
sattle.me app links to it.

1. Check the archive: `sha256sum --check --ignore-missing SHA256SUMS`, in the folder holding both.
2. **Admin → Plugins → Local plugins → Upload**, and choose the archive. GrandNode checks it (one
   folder at its root, a plugin for its version), copies it into its `Plugins/` directory, and
   restarts.
3. Find **Bitcoin (sattle.me)** in the list (group "Payment methods"), and click **Install**.
   GrandNode installs it and restarts: its settings, its texts in each of the shop's languages,
   its collections' indexes, its scheduled task, and its blocks on the order's pages.

Or copy the archive's folder into GrandNode's `Plugins/` directory, restart GrandNode, and install
it from the list as above. Uploading needs GrandNode's `Extensions:DisableUploadExtensions` to be
`false`, as it is by default (`src/Web/Grand.Web/App_Data/appsettings.json:128`). To update the
plugin, upload the new archive.

**Uninstalling** the plugin deletes its collections, that is its invoices and their checks: it
refuses while a payment may still come (an invoice that can still be paid, or a payment being
confirmed), and says how many.

## Configuration

1. In the sattle.me app, create an integration for your shop and copy its secret key
   (`sattleme_ck_…`).
2. In GrandNode, **Admin → Configuration → Payment → Payment methods → Bitcoin (sattle.me) →
   Configure** (or Admin → Plugins → Local plugins).
3. Enter the **integration key**. It is checked when you save it: the SDK refuses what is not an
   integration key, then reads the merchant of the integration on its relays, so that the key of
   an integration removed in the app, or of one the relays do not know, is refused. Once saved,
   it is never shown again: the page says whether a key is saved, and a new one replaces it.
   GrandNode's settings are per store, a store without its own taking those of all stores
   (`SettingService.LoadSetting`, `src/Business/Grand.Business.Common/Services/Configuration/
   SettingService.cs:195-212`): with the admin's store scope, a store may have a key of its own,
   and a store manager configures their store's. **Remove the key** removes the key of the scope
   shown.
4. **Enabled**: the method is offered at checkout. It needs a key.
5. **Time to pay**: how long the customer has to pay an invoice, 1 to 60 minutes (15 by default).
6. Optionally, the **name** of the method and its **description** at checkout, in each of the
   shop's languages (plain text). Without them, the method is called "Bitcoin", and the checkout
   says how a Bitcoin payment goes.
7. Optionally, an **additional fee**: an amount in the primary currency, or a percentage of the
   cart's subtotal; and the method's **display order**.

GrandNode's own restrictions of a payment method apply as well (Admin → Configuration → Payment →
Payment method restrictions).

The times the plugin's pages show (until when an invoice can be paid, the payment page's time
left, the admin tab's checks) are in GrandNode's time zone: the store's default time zone (Admin →
Configuration → Settings → General, **Default store time zone**, per store), which is the
server's with "Server time zone", as GrandNode installs it (often UTC in a container)
(`DateTimeService.CurrentTimeZone`, `src/Business/Grand.Business.Common/Services/Directory/
DateTimeService.cs:129-144`). The order's notes the plugin writes hold no time.

The method is offered only in a currency the SDK converts (its table of currencies): GrandNode
charges an order in the customer's currency (`Order.CustomerCurrencyCode`), and the method is hidden
for a currency the SDK does not know; the configuration page lists the shop's currencies it cannot
offer.

Change the key only while no Bitcoin payment is pending: each check uses the key set for the
order's store at its time, and an invoice with a deposit address made under another integration's
key would be judged without its records in the merchant's registry (its lease, its tolerance, the
invoices of its rest).

**Test mode.** sattle.me has no test network: payments are real bitcoin payments, to the
merchant's wallet.

## Payments and orders

| What the SDK reports                     | What the plugin does                                                                    |
| ---------------------------------------- | --------------------------------------------------------------------------------------- |
| An invoice was made                      | The order is placed, its payment **pending**; the customer goes to the payment page.    |
| `open`                                   | Waits. A new invoice only once a check after its end finds it expired.                   |
| `open` with `received` (on-chain, short) | The page shows what came and a QR code for the rest (the SDK asks for it).               |
| `unconfirmed`                            | Waits for 3 confirmations (about 30 minutes); a note on the order.                       |
| `paid` (Lightning, on-chain, or both)    | Marks the order **paid**, its capture transaction the invoice's reference; a note.       |
| `paid`, the order owing another amount   | Leaves the payment **pending**; a note and an e-mail to the store owner say what came.   |
| `paid` with `received` other than `sats` | Notes by how much: short (the merchant's tolerance or acceptance), or an overpayment.    |
| `paid`, the order cancelled meanwhile    | Leaves the order **cancelled**; a note and an e-mail to the store owner: to settle.     |
| `expired`                                | Notes it: the customer can get a new invoice on the payment page.                        |
| `expired` with `received` above 0        | Notes what reached the wallet, and e-mails the store owner; no new invoice.              |

`expired` is final as soon as the SDK reports it, even for an underpayment the merchant accepted in
the app but the check read late: the merchant settles that order by hand
([Known limits](#known-limits)).

- **Only a `paid` status completes an order**, from the SDK's own check of the invoice the order
  stored, on the server: never because the customer's browser says so. The order is marked paid
  once, through GrandNode's standard path, `CanMarkPaymentTransactionAsPaidQuery` then
  `MarkAsPaidCommand` (`src/Business/Grand.Business.Checkout/Commands/Handlers/Orders/
  MarkAsPaidCommandHandler.cs`), whichever check sees the payment first (the page's or the
  background's): each check holds the order's lock, and reads the order and its payment again
  under it.
- **One try, one reference.** Each invoice is asked for a random reference (`gn-` and 128 bits),
  stored before the SDK is asked, never used for another try nor taken from the order's number:
  no deleted order, restored backup or other installation can share it. A try that follows a
  failed one (a timeout) asks for the same reference: the SDK then hands out the invoice it may
  have made meanwhile (`InvoicePendingException`), never a second one, or reports it paid
  (`OrderPaidException`), and the order is completed by the next check.
- **The order locked.** The invoice is made, and each check runs, with the order locked in the
  database: a record inserted under the order's name, which a second insert cannot make (GrandNode
  refuses a duplicate key on MongoDB and LiteDB alike), deleted by its holder or once its time is
  over. GrandNode's conditional updates say nothing of whether they matched, and are not atomic on
  LiteDB: the lock never relies on them. Two requests at once (a double click, two servers) get
  one invoice.
- **One payable invoice per order.** A Lightning invoice cannot be revoked: until the order's
  invoice is known to have ended unpaid, the customer cannot get another one (the page says until
  when), so that the order is never paid twice. Known from its final status only, `expired` with
  nothing received, which a check after its end (its 120 seconds of grace included) gives: its
  time being over is not enough, a payment of its last seconds or an on-chain one dated in time is
  found by that check. Once the invoice expired, the payment page offers a new one; the order's
  **Retry payment** (My account → Orders, when GrandNode's `PaymentSettings.
  AllowRePostingPayments` is on, as it is by default) leads to it too. **Retry payment** is
  offered only while the payment page lets the customer pay (an invoice to pay, its final status
  being checked, or a new invoice to get: `IPaymentProvider.CanRePostRedirectPayment`, which
  GrandNode asks for the button and before redirecting, `GetOrderDetailsHandler.cs:216-218`,
  `OrderController.cs:174-190`): not while a payment is being confirmed, once one came, nor once
  an invoice ended with something received, for which no new invoice is made. The order's page
  then says what came, as the payment page does, and its Bitcoin block links to the payment page
  only while that page shows more than the block.
- **An order changed after its invoice.** GrandNode's admin can edit an order's totals in any
  state (`EditOrderTotals`, `src/Web/Grand.Web.AdminShared/Controllers/
  BaseOrderManagementController.cs:121-138`), and mark it partially paid. When an invoice is found
  paid, the plugin compares its price with what the order owes then, in the order's currency: its
  total (which GrandNode computes net of its gift vouchers and loyalty points), less what other
  payments paid (`Order.PaidAmount`), less what was refunded. When they differ, the order is never
  completed automatically. GrandNode has no "on hold" state (its order statuses are Pending,
  Processing, Complete and Cancelled: `src/Core/Grand.Domain/Orders/OrderStatusSystem.cs`): the
  payment stays **pending**, which GrandNode's admin lists as unpaid, a note says what came and
  what the order owes now, and the same goes to the store owner by e-mail (GrandNode's default
  e-mail account, through its queue of e-mails); the merchant settles the difference with the
  customer, then marks the order paid by hand (Admin → Sales → Payment transactions).
- **Deadlines.** GrandNode cancels unpaid orders only when its scheduled task "Cancel unpaid and
  pending orders" is enabled (it is not by default: `src/Modules/Grand.Module.Installer/Services/
  InstallDataScheduleTasks.cs:50-51`) and a number of days is set
  (`SystemSettings.DaysToCancelUnpaidOrder`): it then cancels the pending orders made before the
  day, in UTC, of that many days ago (`src/Modules/Grand.Module.ScheduledTasks/BackgroundServices/
  CancelOrderScheduledTask.cs:25-29`, `OrderService.CancelExpiredOrders`), freeing their stock. An
  invoice ends at least 5 minutes before its order may be cancelled so, its grace period included;
  when too little time is left, the method says so and the customer chooses another. Every
  cancellation of GrandNode goes through its `CancelOrderCommand` (that task, the admin's and the
  store manager's **Cancel order**, the customer's own when `OrderSettings.UserCanCancelUnpaidOrder`
  is on, off by default: `src/Web/Grand.Web/Controllers/OrderController.cs:98-115`). The plugin
  keeps it from cancelling an order while a payment of it may still come (its invoice can still
  be paid, or an on-chain payment is being confirmed), whoever asks, with a note saying why, and
  keeps the admin's **Cancel order** from being offered then (`CanCancelOrderQuery`,
  `BaseOrderManagementController.cs:39-54`); the admin's order page warns until when. Once
  something came (paid, or an underpayment that ended in the merchant's wallet), the customer's
  **Cancel order** and the task are refused too, with a note: the merchant settles the order with
  the customer, and may then cancel it from the admin area (a request of the admin's or the store
  manager's area). The customer's order page then offers no **Cancel order**: the plugin wraps
  GrandNode's handler of that page's model (`GetOrderDetails`, `src/Web/Grand.Web/Features/
  Handlers/Orders/GetOrderDetailsHandler.cs:147-154`), as it wraps the cancellation's, and the
  cancellation is refused all the same if asked. An order
  set to Cancelled by hand (**Change status**, which GrandNode applies without that command) and
  paid all the same stays cancelled: its note and the store owner's e-mail say the bitcoin
  reached the wallet, to refund the customer or restore the order and mark it paid.
- **Underpayments.** When less than the amount comes on-chain in time, the page shows the rest,
  as a Lightning invoice the SDK asks for. The merchant may accept an on-chain payment a little
  short of the amount (its tolerance, set in the sattle.me app): the SDK then reports it `paid`,
  and the order's notes say how much came. So it does when the merchant accepts by hand, in the
  sattle.me app, an order underpaid on-chain at what it received (the merchant's acceptance): being
  confirmed, then `paid` with `received` below `sats`, and the order is marked paid.
- **Refunds** are not automatic: a Lightning payment can only be refunded to an invoice of the
  customer's, an on-chain one to an address of theirs, which GrandNode never asks. Refund the
  customer from the wallet, then record it in GrandNode (**Refund (offline)** on the order's
  payment transaction).
- The admin's order page (its **Bitcoin payment (sattle.me)** tab) shows, for each invoice of the
  order: its reference, its state, the amount in sats and BTC and the price it was converted from,
  the note the merchant's app shows (the store's name and the order's code), the exchange rate
  (its source and time), what came (and, once paid, how: in Lightning, its Lightning invoice's
  amount; on-chain; or both, in all), the confirmations, the deposit address and the
  transactions (linked to mempool.space; for an underpayment, whose status lists none, the tab
  says they are those of the deposit address, on its page), each proof of payment (preimage) with the payment hash
  it proves (its SHA-256, computed: the hash the wallet shows beside the payment; the invoice's
  own, or that of an invoice of the rest of an underpayment, which the plugin does not keep), when
  it was made, ends, was last checked and is checked next, and its last error in plain words. The order's notes
  (admin only, in the admin's default language) log the invoices made, the payments being
  confirmed and paid, the underpayments, the payments left to the merchant, those of another
  amount than the invoice's, and why an invoice could not be made. A note of a payment says what
  came against the invoice's amount, and how: in Lightning (its Lightning invoice's amount),
  on-chain (in how many transactions) or both (the rest of an underpayment paid in Lightning: what
  came in all, the SDK giving no split of it; while being confirmed, the SDK does not say whether
  a Lightning payment of the rest is part of it).

## Background checks

The SDK has no webhooks: payments are checked, by the plugin, on the GrandNode server.

- While the customer's payment page is open: the page asks every few seconds, and the server
  checks the invoice at most every 5 seconds, whoever asks.
- In the background, GrandNode's scheduler runs the plugin's task, **Check the Bitcoin payments
  (sattle.me)**, every minute (Admin → System → Schedule tasks), one run at a time across the
  shop's servers (`ScheduleTaskService.TryClaimTaskRun`, called by `src/Web/Grand.Web.Common/
  Infrastructure/BackgroundServiceTask.cs:120`). On one server, a run starts a minute after the
  last one ended (the loop waits the task's period after each run: `BackgroundServiceTask.cs:91`);
  on several, a run may start as soon as a minute passed since the last one's start
  (`LastStartUtc`, `BackgroundServiceTask.cs:58-62`), on whichever server claims it. A run checks
  the invoices due when it starts. Each invoice is checked at every run while it can be paid, up
  to the end of its grace period (its end and 120 seconds: an on-chain payment a check lists by
  then came in time), at a run 10 seconds or more after that end (its final status), then at every
  fifth run, about every five minutes, until its final status is known (an on-chain payment being
  confirmed). After failed checks: one minute later, then twice as long each time, up to every 30
  minutes. Those waits count from the start of the run that made the check, less 5 seconds, so
  that the run a minute (or five) later takes it: counted from the check's end, which comes
  seconds after its run started, they would miss a run that starts a minute after the last one's
  start (every two minutes, every six). A run checks the invoices that are due, the longest due
  first, 20 at most and for about 45 seconds (each check is bounded at 20 seconds). An invoice
  whose payment page is open is checked by the page, at most every 5 seconds: a run skips it when
  the page's check holds it or just ended.

An invoice whose final status is still unknown after 90 days (an on-chain payment made in time,
still unconfirmed on a congested network) is no longer checked; a note says so on its order, whose
payment stays pending: check it in the sattle.me app and settle it by hand.

If the plugin finds a payment but GrandNode fails to mark its order paid (its database, a plugin
reacting to the payment), the invoice stays unsettled and a later check marks the order paid. If
GrandNode stops half-way (`MarkAsPaidCommand` stores the payment transaction, then the order paid,
then runs what follows a payment: the order's status, its messages), a later check finishes it:
an order already paid by this invoice gets the plugin's notes then, each written once, never a
"paid twice" alert; a payment transaction stored paid by this invoice while its order was not is
put back to pending, and the order marked paid. What GrandNode does after a payment is not run
again: its log says what failed.

## Security

- **The integration key** is stored in GrandNode's settings, **encrypted** with ASP.NET Core's
  data protection, as GrandNode says to protect reversible secrets (`IEncryptionService`,
  `src/Business/Grand.Business.Core/Interfaces/Common/Security/IEncryptionService.cs:64`), with
  GrandNode's key ring: `App_Data/DataProtectionKeys` by default, or Redis or Azure as GrandNode is
  configured (`AddGrandDataProtection`, `src/Web/Grand.Web.Common/Infrastructure/
  ServiceCollectionExtensions.cs:94-131`). A database alone (a dump, a backup) does not give the
  key; the key ring does, so keep `App_Data/DataProtectionKeys` as private as the database, and
  shared between the shop's servers. If the key ring is lost or replaced, the configuration page
  says the saved key cannot be read, and the method is not offered until the key is entered again.
  The key never goes back to the browser (the field is a password field without a value; a key
  refused is not sent back either), and never goes in a log, an exception, a page or a note of the
  plugin; the SDK never puts it, or a key derived from it, in a message or a representation.
- **One key, one shop.** Create an integration for your GrandNode shop, and use its key nowhere
  else. If it leaks, remove the integration in the sattle.me app and create a new one: the key can
  make invoices that pay you, never spend your funds.
- **Payment links** carry the order's GUID and a secret of the order (32 random bytes), compared
  in constant time: an order's number never opens them, and a wrong secret gets a 404. GrandNode
  sends only the order's customer to them (the plugin answers its redirection with the link only
  for that customer); like the order's own page, a payment link is the customer's. The pages are
  never cached (`Cache-Control: no-store`), never indexed (`noindex` in the page and
  `X-Robots-Tag`), send no referrer, and use no inline script of the plugin's. Nothing the browser
  sends decides an amount, a currency, a reference or a status: the page and its status show what
  the server's own checks found.
- **Forms.** Every change posts GrandNode's antiforgery token (the configuration, the new invoice,
  the check without JavaScript); the configuration page is the admin area's, for who may manage
  payment methods, and the store area's for a store manager, for their store only. What the pages show is encoded (the
  plugin's views write its texts as text; the order's notes are text, which GrandNode encodes).
- **Outbound requests.** The SDK connects to hosts the merchant chooses (its relays, its Lightning
  address, its Bitcoin node). It refuses IP addresses and `localhost`, follows no redirects and
  checks TLS, but a name may still lead to an address of your own network: if your GrandNode
  server sits in a network with services of its own, restrict what it can reach to public
  addresses (see the SDK's
  [Outbound requests](https://github.com/sattleme/checkout-dotnet#outbound-requests)). The
  merchant's Bitcoin node has a rule of its own: plain HTTP and an IPv4 address are allowed for a
  host of a local network (10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 100.64.0.0/10, or a name
  under `.local`), never `localhost`; the server sends it GET requests at mempool.space's paths,
  about deposit addresses only, and trusts what it shows as it trusts mempool.space. A server whose
  outbound connections are restricted to public addresses cannot reach such a node: its fallback
  then applies.
- **The SDK in the plugin.** GrandNode loads every `.dll` under its `Plugins/` directory into one
  context, the application's (`AssemblyLoadContext.Default.LoadFromAssemblyPath`,
  `src/Core/Grand.Infrastructure/Plugins/PluginManager.cs:221-247`), and its upload loads each
  `.dll` of an archive the same way to find the plugin (`PluginController.cs:324-346`): two
  plugins shipping an assembly of the same name share, or fail on, the first one loaded. Another
  plugin of the same shop may carry its own Bitcoin libraries: BTCPay Server's GrandNode plugin
  ([btcpayserver/grandnode](https://github.com/btcpayserver/grandnode), commit `56500b4`)
  references `BTCPayServer.Client`, and with it NBitcoin. So the plugin ships neither
  `Sattleme.Checkout.dll` nor `NBitcoin.Secp256k1.dll`, nor a QR code library of a common name:
  the SDK's sources (`sdk/`), `NBitcoin.Secp256k1`'s at the exact version the SDK pins (4.0.4, its
  repository's tag `NBitcoin.Secp256k1/v4.0.4`) and the QR code generator's
  (`Net.Codecrete.QrCodeGenerator` 3.2.1, tag `v3.2.1`), all MIT and pinned in `sdk/` and
  `vendor/` unchanged, are compiled into three assemblies of the plugin's own names
  (`Payments.Sattleme.Sdk`, `.Secp256k1`, `.QrCode`), their namespaces prefixed with
  `GrandSattleme.` (`src/Embedded/Embedded.targets`). It is the simplest reliable way: the SDK
  reads nothing of its own name at run time (no reflection, no embedded resource: its README, "In
  a platform's plugin"), so it builds and runs renamed as it is, with no tool to maintain beside
  the compiler. The tests check the archive's assemblies (their names, their references, every
  type under the prefix), that they are byte for byte the ones tested, and run the SDK's own
  vectors for integration keys, BIP-340 signatures and NIP-44 against them.
- Report a vulnerability privately: see [SECURITY.md](SECURITY.md).

## Privacy

- **What the plugin stores**, in GrandNode's database (its collections `SattlemeOrder`,
  `SattlemeInvoice` and `SattlemeLock`): for each order paid with Bitcoin, the secret of its
  payment page and its customer's identifier; for each invoice, its reference, the price it was
  asked for, the invoice as the SDK made it (amounts in sats and in the order's currency, exchange
  rate, Lightning invoice and, from 1,000 sats, a deposit address of the merchant's wallet) and
  what its checks found (its state, what came, the confirmations, the transactions, the proof of
  payment). No name, no e-mail, no IP address: the customer's are GrandNode's own.
- **What the GrandNode server sends**, and to whom (the SDK's
  [What `CreateInvoiceAsync` does](https://github.com/sattleme/checkout-dotnet#what-createinvoiceasync-does)):
  - the merchant's **Nostr relays**, encrypted for the merchant (NIP-44): each invoice, with its
    price and its note (the store's name and the order's code), which the merchant's app shows;
  - the merchant's **Lightning address** (breez.tips for a sattle.me account): asked for each
    invoice, its amount and, when the address accepts comments, its note, then for its payment;
  - the **rate sources**, one at a time until one answers: asked for the price of bitcoin;
  - the **block explorer**, for an invoice with an address: mempool.space, or the merchant's
    Bitcoin node when the merchant names one (and mempool.space too when the node does not answer
    and its fallback is mempool.space): the address and its transactions;
    **api.blockcypher.com**: a transaction, only for one no check saw in time.

  Each of them sees the GrandNode server's IP address, never the customer's: the customer's
  browser talks to the shop only (the payment page loads nothing from elsewhere).
- **Removing personal data.** When GrandNode deletes a customer (the admin's **Delete**, the
  customer's own **Delete account** when `CustomerSettings.AllowUsersToDeleteAccount` is on:
  `CustomerService.DeleteCustomer`, which keeps their orders, empties the customer's data, then
  publishes `EntityDeleted<Customer>`, `src/Business/Grand.Business.Customers/Services/
  CustomerService.cs:471-502`), the plugin removes what leads to the customer's coins on the
  blockchain from the invoices of their orders: the deposit address (and the payment URI that
  holds it), the transactions, and the rest's QR code. Their references, amounts, exchange rates,
  dates and states stay, for the merchant's accounting; so do their Lightning invoices, which name
  the merchant's node, never the customer's, and the proofs of payment. An invoice still being
  checked then (an on-chain payment being confirmed) loses them once final. The order's notes
  never hold an address nor a transaction. GrandNode's export of a customer's data (My account →
  Export, `src/Web/Grand.Web/Controllers/AccountController.cs:700-710`) offers plugins no hook:
  it holds no Bitcoin data, whose only link to the customer's coins is what the deletion above
  removes. What the merchant's relays received stays theirs: the merchant's app keeps its sales.

## Known limits

- **GrandNode 2.4 only**: GrandNode loads a plugin only for its own major and minor version
  ([Requirements](#requirements)); a new version of GrandNode needs a new version of the plugin.
- **Currencies.** The customer's currency must be one the SDK knows (its table of currencies) and
  one its rate sources price; the method is hidden otherwise. An amount it cannot convert, or out
  of the merchant's limits, is refused when the order is placed, with a message, and the customer
  chooses another method.
- **One method per order.** A placed order's page offers only **Retry payment** for its own
  method (`OrderController.RePostPayment`, `src/Web/Grand.Web/Controllers/OrderController.cs:
  174-190`): a customer whose invoice expired gets a new one, or orders again with another method.
- **Back to the payment page.** GrandNode's redirection after the order is placed works for 5
  minutes (`CheckoutController.cs:795`); after that, the order's page (My account → Orders) leads
  to the payment page.
- **Confirmations.** An on-chain payment is paid at 3 confirmations on the block explorer read
  (mempool.space, or the merchant's Bitcoin node), about 30 minutes: the order stays pending until
  then. What that one explorer shows decides whether the order is paid.
- **The merchant's Bitcoin node.** With its fallback set to none, while the node does not answer
  no deposit address is leased (an order payable on-chain only cannot be placed, others get a
  Lightning invoice only) and no on-chain payment is judged: the order stays pending until the
  node answers again (90 days at most, as for any invoice).
- **An underpayment accepted, read late.** `expired` is final for the plugin as soon as the SDK
  reports it. In one rare case the specification names
  ([SPEC.md §3](https://github.com/sattleme/checkout-spec/blob/1bd7966d0cff77c2538c00e8929b65f0796d9220/SPEC.md#3-data-model)),
  the merchant accepted an underpaid order in the sattle.me app, but a relay holding that
  acceptance failed at the check after the invoice's end: the SDK then reports `expired`, and the
  shop shows the order as ended underpaid, its payment pending (or the order cancelled), although
  the merchant accepted it. The plugin does not check that invoice again: the merchant settles the
  order by hand (marks it paid).
- **Time.** Making an invoice runs in the request that places the order, bounded at 25 seconds;
  a check, in the request of the payment page or in the scheduled task, at 20 seconds.
- **The scheduler** runs in GrandNode's web application: while it is stopped, no background check
  runs (the page's checks still do, while it is open). On LiteDB, GrandNode 2.4.0's scheduler may
  log an error for each task, the plugin's among them, in its first loop after a start (several
  tasks claiming their run at once: `ScheduleTaskService.TryClaimTaskRun`); the tasks run at the
  next minute. GrandNode 2.4.1 builds LiteDB's mappers before its first requests and tasks
  (`LiteDBMapperWarmup`, its fix of the first concurrent requests after a start): its end-to-end
  runs here logged none.
- **GrandNode's scheduled tasks run without their store's contexts** (GrandNode 2.4.1:
  `BackgroundServiceTask.WorkContext` sets them in AsyncLocal values, `ContextAccessor`, inside an
  awaited method of its own, so they never reach the task). The plugin's background checks set
  those of the order's store themselves, so that an order paid from the task is completed, and its
  messages sent, as from a request. Another task of the shop that sends a message (GrandNode's
  `MessageProviderService` reads the store's host) may fail with a `NullReferenceException`.
- **Deposit addresses.** Each invoice of 1,000 sats or more may lease an address of the
  integration's lot for its time: many orders left unpaid at once can empty it, the next ones are
  then payable in Lightning only until the merchant opens the app (see the SDK).

## Troubleshooting

The admin's order page (the Bitcoin payment tab) and the order's notes say what went wrong, in
plain words; GrandNode's log (the application's output, which GrandNode 2.4 writes through .NET's
logging: its console, or what the host collects; messages starting with `sattle.me:`) says it
too, without the key.

- **The key is refused when saving the settings.**
  - "This is not the secret key of a sattle.me integration": copy the whole key from the app,
    `sattleme_ck_` included.
  - "This integration was removed in the sattle.me app": create a new integration, and enter its
    key.
  - "This integration could not be found": the merchant's relays do not hold it (yet): open the
    sattle.me app, check the key, and try again.
  - "This integration needs a newer version of the sattle.me plugin": update the plugin.
  - "This key could not be verified": the server could not reach the sattle.me service. Check its
    outbound connections ([Requirements](#requirements)).
- **The method is not offered at checkout**: no key saved for the store (or one that cannot be
  read: "the shop's data protection keys changed": enter the key again), the method not enabled,
  or a currency the SDK does not convert (the configuration page lists them).
- **"Bitcoin payments are not available right now"**: GrandNode's log says why: an integration
  key no longer valid or removed, the integration not found on its relays, the merchant's Lightning
  address answering wrongly, or a clock that is off (keep the server's synchronized).
- **"The Bitcoin invoice could not be made right now"**: the relays, the Lightning address or the
  rate sources did not answer in time, or the amount can only be paid on-chain and no deposit
  address could be leased: none of the integration's was free (the merchant opens the app to give
  it more), or the merchant's Bitcoin node did not answer and its fallback is none. The customer
  tries again; if it goes on, check the server's outbound connections (and that it can reach the
  merchant's node, when the merchant set one).
- **"This order cannot be paid with Bitcoin"**: the SDK refused the amount or the currency
  ([Known limits](#known-limits)).
- **"Too little time is left to pay this order with Bitcoin before the shop cancels unpaid
  orders"**: GrandNode's task "Cancel unpaid and pending orders" would cancel the order before an
  invoice could end ([Payments and orders](#payments-and-orders), "Deadlines").
- **A payment stays pending.** The Bitcoin payment tab shows its last check and its next one. No
  check at all: the scheduled task **Check the Bitcoin payments (sattle.me)** must be enabled. An
  on-chain payment waits for 3 confirmations, about 30 minutes, longer with a low fee. When the
  merchant's Bitcoin node does not answer and its fallback is none, the checks of an invoice with
  an address fail (the tab's last error) until it answers again: never judged unpaid for want of
  an answer. "no final status after 90 days, its checks stopped": check the payment in the
  sattle.me app, and settle the order by hand.
- **The admin cannot cancel an order**: its invoice can still be paid, or its payment is being
  confirmed; the order's page says until when.
- **"The order was not cancelled: bitcoin came for it"** in the order's notes: the customer or the
  task "Cancel unpaid and pending orders" asked to cancel an order something came for. Settle it
  with the customer, then cancel it from the admin area if it is to be cancelled.
- **"… ended underpaid"** in the order's notes: less than the amount came, and reached the
  wallet: settle the difference with the customer.
- **"The order owes … now"** in the order's notes, the payment pending: the order changed after
  its invoice was made, then the invoice was paid. Settle the difference with the customer, then
  mark the order paid (or refund).
- **The plugin cannot be uninstalled**: a payment may still come for some orders; wait until their
  invoices are settled (or check them in the sattle.me app).

## Development

The checks need the .NET SDK of `global.json` (10.0.405) and git; the end-to-end test, Docker and
Python 3.

```shell
scripts/check.sh   # every check, as the CI runs them
e2e/run.sh         # the end-to-end test, with Docker
```

- **GrandNode's source.** The plugin is built as GrandNode's own plugins are (its
  `src/Plugins/Payments.StripeCheckout`: a Razor class library whose views are compiled into its
  assembly, referencing GrandNode's projects through `src/Build/Grand.Plugin.props`, which keeps
  GrandNode's assemblies out of the output), against GrandNode's source at the commit of its tag
  `2.4.1`, which `scripts/grandnode.sh [<dir>]` fetches (shallow and sparse: its core, business
  and web common projects) into `$GRANDNODE_DIR` or the ignored `.grandnode/`; it is never kept
  in this repository.
- **The checks**, in `scripts/check.sh`: the pinned copies (`dotnet run --project
  tools/Sattleme.Grand.Pins -c Release -- check`), the packages from the lockfiles (`dotnet
  restore Payments.Sattleme.sln --locked-mode`), the build in Release (GrandNode's
  `.editorconfig` rules and .NET's analyzers at `latest-recommended`, nullable references,
  warnings as errors), which also makes the archive (`artifacts/Release/
  Payments.Sattleme-1.0.0.zip`), the coding style (`dotnet format --verify-no-changes`), the
  tests, what the archive holds, and the brand (`scripts/brand.sh`).
- **The tests** (MSTest and Moq, as GrandNode's own tests; `tests/Payments.Sattleme.Tests`) run
  the plugin in a shop made of GrandNode's real services (its settings, translations, orders,
  payment transactions, mediator and its handlers) on LiteDB in memory. They never reach the
  network: the plugin makes every client of the SDK in one place, `ISattlemeGateway`, which the
  tests replace with a fake once the real SDK has checked the key. They cover every status the SDK
  reports and its errors, the lock, the completion done once, the cancellation guard, the
  deadlines, the schedule, the pages and their headers, the settings, the translations, the
  privacy hook, the archive, and the SDK's own vectors against the archive's assemblies.
- **The end-to-end test**, with Docker: `e2e/run.sh` builds the archives, runs GrandNode's
  official image (`grandnode/grandnode2:2.4.1`, pinned by its digest) on LiteDB, in a container of
  its own, removed afterwards; `e2e/drive.py` then installs GrandNode with its sample data, uploads
  and installs the plugin from its archive in the admin area, saves a key, orders a product with
  the method as a guest (cart, one-page checkout), checks the payment page (its QR code, wallet
  link, invoice, address, amounts, headers, script, its secret), has the invoice paid, and sees
  the order paid: once through the page's status, once through the scheduled task alone, the
  admin's **Cancel order** refused meanwhile, and the customer's page offering **Retry payment**
  but no **Cancel order** (the customer's cancellation turned on in GrandNode's settings); it
  checks the order's page of the customer, the admin's tab (what came in Lightning) and the
  order's notes (never an address nor an invoice). A third order, of a product that does not ship,
  is paid from the scheduled task alone: GrandNode completes it and sends its messages (with the
  contexts the plugin sets), the plugin notes the payment once, and no check fails. A fourth order,
  with a minute to pay ("You have 1 minute."), ends unpaid (its page then offers both buttons),
  gets a new invoice from the payment page, of which 100,000 of its 289,000 sats come on-chain:
  once it ended, both pages say only that much came, the order's page offers neither button nor
  the payment page, the customer's cancellation asked all the same is refused (the order stays
  pending), and the notes and the admin's tab say what came. Then GrandNode's log must hold no
  error or warning of the plugin but the two that fourth order causes on purpose. The SDK is
  replaced there by a fake (`e2e/FakeSdk`, a test-only plugin installed beside it, never
  shipped: the plugin has no switch for it). `E2E_KEEP=1 e2e/run.sh` keeps the container of a
  failed run, to look at it.
- **The CI** (`.github/workflows/ci.yml`) runs `scripts/check.sh`'s steps, and the end-to-end
  test, on GitHub-hosted runners.
- **The pinned copies.** `sdk/` holds the SDK's own files at a commit of
  [checkout-dotnet](https://github.com/sattleme/checkout-dotnet) (the project, its sources, and the
  vectors the tests run), unchanged, with `sdk/PIN.json` (the repository, the commit, the version,
  each file's SHA-256); `vendor/` holds NBitcoin.Secp256k1's and the QR code generator's the same
  way. To take a new version of the SDK, from a clone of checkout-dotnet:

  ```shell
  dotnet run --project tools/Sattleme.Grand.Pins -c Release -- import sdk <clone> [<commit>]
  ```

  (the clone's HEAD by default), which copies the files of that commit from git's objects (never
  the working tree), writes `sdk/PIN.json`, and checks them; then `scripts/check.sh`. A new SDK
  that pins another `NBitcoin.Secp256k1` takes it the same way (`import secp256k1 <clone> <tag>`).
- **Dependencies.** The plugin references no package: GrandNode brings its framework, and the
  SDK, NBitcoin.Secp256k1 and the QR code generator are compiled from their pinned sources. The
  tests use MSTest 4.5.3, Microsoft.NET.Test.Sdk 18.12.0 and Moq 4.21.0 (GrandNode 2.4.1's own
  tests use MSTest 4.4.1 and Microsoft.NET.Test.Sdk 18.10.1: its `Directory.Packages.props:60-63`),
  pinned in `Directory.Packages.props` and the lockfiles, and taken by hand. Dependabot proposes
  the actions' and the .NET SDK's updates, a week after each release, one pull request each; not
  the packages': the lockfiles hold GrandNode's packages, which a restore without GrandNode's
  source (as Dependabot's) leaves out (`.github/dependabot.yml`). GrandNode's own version (its
  tag in `scripts/grandnode.sh`, its image's digest in `e2e/run.sh`) is taken by hand too.
- **The translations** are GrandNode language packs, `Localization/en.xml` (the source), `fr.xml`,
  `de.xml` (written with ss, never ß) and `it.xml`, imported with GrandNode's
  `ITranslationService.ImportResourcesFromXml`: each language of the shop gets the pack of its
  two-letter code when the plugin is installed, English otherwise. The tests check that the four
  have the same resources and placeholders, and that every resource the code and the views use is
  there.

## Releases

GrandNode has no marketplace: the plugin's archive is a release of this repository on GitHub, which
the sattle.me app offers to download. A maintainer pushes a tag `vX.Y.Z` (the version of
`Directory.Build.props` and `Manifest.cs`, with its entry in `CHANGELOG.md`) on a commit of
`main`; [`release.yml`](.github/workflows/release.yml) runs the CI again, checks the tag, builds and
tests the archive at that commit, writes its `SHA256SUMS`, and creates the GitHub release with
both, with the workflow's own `GITHUB_TOKEN` (`contents: write` for that job alone, no stored
secret).

## License

MIT, see [LICENSE](LICENSE). The SDK, NBitcoin.Secp256k1 and the QR code generator are MIT too
(their licenses are in the archive, `licenses/`). The sattle.me name and logo (`logo.png`, the
brand's icon, shown in GrandNode's lists of plugins and payment methods) are not under that
license.
