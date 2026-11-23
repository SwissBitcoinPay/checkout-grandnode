namespace Payments.Sattleme;

/// <summary>
///     The plugin's names and rules: its system name, routes, resources, and how long and how often it
///     waits (README.md, "Background checks").
/// </summary>
public static class SattlemeDefaults
{
    #region Names

    /// <summary>The payment method's system name, and its folder under Plugins/.</summary>
    public const string ProviderSystemName = "Payments.Sattleme";

    /// <summary>The prefix of the plugin's translation resources.</summary>
    public const string ResourcePrefix = "Plugins.Payments.Sattleme.";

    /// <summary>The method's name at checkout when the merchant gives it none (a resource).</summary>
    public const string FriendlyName = ResourcePrefix + "FriendlyName";

    /// <summary>The configuration page in the admin area (Admin → Configuration → Payments → Payment methods).</summary>
    public const string ConfigurationUrl = "/Admin/Sattleme/Configure";

    /// <summary>The plugin's static files (the payment page's script and style).</summary>
    public const string ContentPath = "/Plugins/" + ProviderSystemName + "/Content/";

    /// <summary>The scheduled task of the background checks, as GrandNode names it (and lists it).</summary>
    public const string CheckTaskName = "Check the Bitcoin payments (sattle.me)";

    /// <summary>The order reference of each invoice: this prefix, then 128 random bits in hex.</summary>
    public const string ReferencePrefix = "gn-";

    /// <summary>The widget zone of the customer's order page (Grand.Web Views/Order/Details.cshtml).</summary>
    public const string OrderDetailsZone = "orderdetails_page_overview";

    /// <summary>The widget zone of the order's tabs in the admin and store areas (Order/Partials/WidgetZone.DetailsTabs).</summary>
    public const string AdminOrderTabsZone = "order_details_tabs";

    /// <summary>The routes of the plugin.</summary>
    public static class Route
    {
        /// <summary>What the checkout says of the method (GrandNode's "payment info" step).</summary>
        public const string PaymentInfo = "Plugin.Payments.Sattleme.PaymentInfo";

        /// <summary>The page where the customer pays.</summary>
        public const string Pay = "Plugin.Payments.Sattleme.Pay";

        /// <summary>What the payment page asks, every few seconds, for news of the payment.</summary>
        public const string Status = "Plugin.Payments.Sattleme.Status";

        /// <summary>The page's button to check the payment, without JavaScript.</summary>
        public const string Check = "Plugin.Payments.Sattleme.Check";

        /// <summary>A new invoice, once the last one ended unpaid.</summary>
        public const string NewInvoice = "Plugin.Payments.Sattleme.NewInvoice";
    }

    #endregion

    #region Invoices

    /// <summary>How many minutes the customer has to pay an invoice: the bounds of the setting, and its default.</summary>
    public const int MinMinutes = 1;

    /// <inheritdoc cref="MinMinutes" />
    public const int MaxMinutes = 60;

    /// <inheritdoc cref="MinMinutes" />
    public const int DefaultMinutes = 15;

    /// <summary>The shortest invoice the SDK makes (seconds).</summary>
    public const int MinInvoiceSeconds = 60;

    /// <summary>
    ///     The SDK may report a payment made in an invoice's last seconds up to this long after its end
    ///     (the specification's grace period, in seconds): an invoice may be paid until then.
    /// </summary>
    public const int GraceSeconds = 120;

    /// <summary>Per relay request and per HTTP request of the SDK, connection and body included, in milliseconds.</summary>
    public const int RelayTimeoutMs = 5_000;

    /// <inheritdoc cref="RelayTimeoutMs" />
    public const int HttpTimeoutMs = 8_000;

    /// <summary>Making an invoice, in the customer's request.</summary>
    public static readonly TimeSpan CreateTimeout = TimeSpan.FromSeconds(25);

    /// <summary>Verifying a key the admin enters.</summary>
    public static readonly TimeSpan VerifyTimeout = TimeSpan.FromSeconds(15);

    /// <summary>One check of a payment.</summary>
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    ///     A request that waited longer than this for another one holding the order (making its invoice),
    ///     makes none: two calls to the SDK in a row could outlast the request.
    /// </summary>
    public static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);

    /// <summary>The order's lock outlives the longest work done under it by this much (a holder that stopped never keeps it).</summary>
    public static readonly TimeSpan LeaseMargin = TimeSpan.FromSeconds(60);

    /// <summary>
    ///     An invoice ends this long before the moment GrandNode could cancel its order (its task
    ///     "Cancel unpaid and pending orders"), its grace period included.
    /// </summary>
    public static readonly TimeSpan DeadlineMargin = TimeSpan.FromMinutes(5);

    #endregion

    #region Checks

    /// <summary>The scheduled task runs this often (minutes): GrandNode's scheduler counts in minutes.</summary>
    public const int CheckTaskMinutes = 1;

    /// <summary>Between two background checks of an invoice that can still be paid.</summary>
    public static readonly TimeSpan OpenInterval = TimeSpan.FromSeconds(60);

    /// <summary>Between two background checks of an invoice past its end whose final status is not known yet.</summary>
    public static readonly TimeSpan SettlingInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    ///     The last check of an invoice's grace period is due this long before its end, and the first one
    ///     after it this long after.
    /// </summary>
    public static readonly TimeSpan EndMargin = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     A run of the scheduled task may start up to this much less than its period after the last one
    ///     (GrandNode's BackgroundServiceTask starts a run once a period passed since the last one's start,
    ///     LastStartUtc, which it stamps just before the task executes; on several servers, whichever loop
    ///     claims it first): an invoice a run checked is due again a wait after that run's start less this,
    ///     so that the run a wait later checks it (PaymentRules.NextCheck).
    /// </summary>
    public static readonly TimeSpan RunSlack = TimeSpan.FromSeconds(5);

    /// <summary>The customer's payment page has its invoice checked at most this often.</summary>
    public static readonly TimeSpan PageInterval = TimeSpan.FromSeconds(5);

    /// <summary>After failed checks, the next one waits twice as long each time, up to this.</summary>
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(30);

    /// <summary>
    ///     An invoice whose final status is still unknown this long after it was made is no longer checked
    ///     (an on-chain payment unconfirmed for months): its order is then settled by hand.
    /// </summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(90);

    /// <summary>One run of the scheduled task checks invoices for this long at most.</summary>
    public static readonly TimeSpan TaskBudget = TimeSpan.FromSeconds(45);

    /// <summary>Invoices checked per run of the scheduled task, at most.</summary>
    public const int TaskBatch = 20;

    #endregion
}
