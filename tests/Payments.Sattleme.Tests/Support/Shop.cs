using Grand.Business.Checkout.Commands.Handlers.Orders;
using Grand.Business.Checkout.Queries.Handlers.Orders;
using Grand.Business.Checkout.Services.Orders;
using Grand.Business.Checkout.Services.Payments;
using Grand.Business.Common.Services.Configuration;
using Grand.Business.Common.Services.Directory;
using Grand.Business.Common.Services.Localization;
using Grand.Business.Common.Services.Stores;
using Grand.Business.Core.Commands.Checkout.Orders;
using Grand.Business.Core.Events.Checkout.Orders;
using Grand.Business.Core.Interfaces.Catalog.Discounts;
using Grand.Business.Core.Interfaces.Catalog.Prices;
using Grand.Business.Core.Interfaces.Catalog.Products;
using Grand.Business.Core.Interfaces.Checkout.Orders;
using Grand.Business.Core.Interfaces.Checkout.Payments;
using Grand.Business.Core.Interfaces.Checkout.Shipping;
using Grand.Business.Core.Interfaces.Common.Configuration;
using Grand.Business.Core.Interfaces.Common.Directory;
using Grand.Business.Core.Interfaces.Common.Localization;
using Grand.Business.Core.Interfaces.Common.Stores;
using Grand.Business.Core.Interfaces.Messages;
using Grand.Business.Core.Interfaces.System.ScheduleTasks;
using Grand.Business.Core.Queries.Checkout.Orders;
using Grand.Business.Core.Utilities.Checkout;
using Grand.Business.Messages.Services;
using Grand.Data;
using Grand.Data.LiteDb;
using Grand.Domain.Common;
using Grand.Domain.Configuration;
using Grand.Domain.Customers;
using Grand.Domain.Directory;
using Grand.Domain.Localization;
using Grand.Domain.Messages;
using Grand.Domain.Orders;
using Grand.Domain.Payments;
using Grand.Domain.Shipping;
using Grand.Domain.Stores;
using Grand.Domain.Tasks;
using Grand.Domain.Tax;
using Grand.Domain.Vendors;
using Grand.Infrastructure;
using Grand.Infrastructure.Caching;
using Grand.Infrastructure.Configuration;
using Grand.Infrastructure.Plugins;
using Grand.Mediator;
using LiteDB;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Payments.Sattleme.Services;
using GrandPaymentStatus = Grand.Domain.Payments.PaymentStatus;
using Order = Grand.Domain.Orders.Order;

namespace Payments.Sattleme.Tests.Support;

/// <summary>
///     A GrandNode shop as the plugin sees it: GrandNode's own services (orders and their notes, payment
///     transactions, settings, languages and texts, stores, e-mails) and its handlers of the commands
///     the plugin sends (mark as paid, cancel), on an in-memory LiteDB database through GrandNode's
///     LiteDB repository; the plugin's services as its StartupApplication registers them, after
///     GrandNode's mediator scanned the plugin's assembly (as StartupBase does); the plugin installed
///     (its texts, settings, task); a store with a key, in CHF; its clock; and the SDK faked. Each
///     request is a scope of its own, as in GrandNode.
/// </summary>
public sealed class Shop : IDisposable
{
    private readonly MemoryStream _data;
    private int _markedPaid;

    /// <summary>
    ///     The shop every test starts from, made once: its database (copied for each shop, which saves
    ///     installing the plugin's texts for each test) and the identifiers of its entities.
    /// </summary>
    private static readonly Lazy<Snapshot> _template = new(MakeTemplate);

    /// <summary>
    ///     The shop's key ring: one for every shop of the tests (the template's settings hold a key it
    ///     protected).
    /// </summary>
    private static readonly IDataProtectionProvider _protection = new EphemeralDataProtectionProvider();

    /// <summary>A shop whose store has a key, in CHF, its plugin installed.</summary>
    public Shop()
        : this(_template.Value)
    {
    }

    private Shop(Snapshot? template)
    {
        // GrandNode's mapping of its entities to LiteDB (its IStartupBase, run at start).
        new LiteDBStartupBase().Execute();
        Time = new ManualTime();
        Gateway = new FakeGateway(Time);
        var data = new MemoryStream();
        if (template is not null)
        {
            data.Write(template.Data);
            data.Position = 0;
        }

        _data = data;
        Database = new LiteDatabase(data) { UtcDate = true };
        Store = new Store { Name = "Sunrise Bakery", Shortcut = "SB", Url = "https://shop.example/" };
        English = new Language { Name = "English", LanguageCulture = "en-US", UniqueSeoCode = "en", Published = true, DisplayOrder = 1 };
        Customer = new Customer { Email = "anna@example.org" };
        if (template is not null)
        {
            Store.Id = template.StoreId;
            English.Id = template.LanguageId;
            Customer.Id = template.CustomerId;
            Tasks.All.AddRange(template.Tasks.Select(task => new ScheduleTask {
                Id = task.Id,
                ScheduleTaskName = task.ScheduleTaskName,
                Enabled = task.Enabled,
                TimeInterval = task.TimeInterval
            }));
        }
        Work = new TestWork { CurrentCustomer = Customer, WorkingLanguage = English, WorkingCurrency = Chf };
        Context = new TestContext {
            WorkContext = Work,
            StoreContext = new TestStore { CurrentStore = Store, CurrentHost = new DomainHost { Url = Store.Url, HostName = "shop" } }
        };

        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(Log));
        services.AddSingleton(Database);
        services.AddSingleton<IAuditInfoProvider>(new Audit(Time));
        services.AddScoped(typeof(IRepository<>), typeof(LiteDBRepository<>));
        services.AddScoped<IDatabaseContext, LiteDBContext>();
        services.AddMemoryCache();
        services.AddSingleton(new CacheConfig { DefaultCacheTimeMinutes = 60 });
        services.AddSingleton<ICacheBase, MemoryCacheBase>();
        services.AddSingleton<IContextAccessor>(Context);
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor());
        services.AddSingleton<LinkGenerator>(new FakeLinks());
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton(_protection);
        services.AddSingleton<IScheduleTaskService>(Tasks);

        // GrandNode's services.
        services.AddScoped<IOrderService, OrderService>();
        services.AddScoped<IPaymentTransactionService, PaymentTransactionService>();
        services.AddScoped<ISettingService, SettingService>();
        services.AddScoped<ILanguageService, LanguageService>();
        services.AddScoped<ITranslationService, TranslationService>();
        services.AddScoped<IPluginTranslateResource, PluginTranslateResource>();
        services.AddScoped<IStoreService, StoreService>();
        services.AddScoped<IQueuedEmailService, QueuedEmailService>();
        services.AddScoped<IEmailAccountService, EmailAccountService>();
        services.AddScoped<IDateTimeService, DateTimeService>();
        services.AddSingleton(Currencies.Object);
        services.AddSingleton(Prices.Object);
        services.AddSingleton(Calculation.Object);
        services.AddSingleton(Payments.Object);
        foreach (var mock in new Mock[] {
                     Shipments, new Mock<IProductService>(), new Mock<IInventoryManageService>(), new Mock<IProductReservationService>(),
                     new Mock<IAuctionService>(), new Mock<IDiscountService>()
                 })
            services.AddSingleton(mock.GetType().GetGenericArguments()[0], mock.Object);
        Shipments.Setup(service => service.GetShipmentsByOrder(It.IsAny<string>())).ReturnsAsync([]);
        Currencies.Setup(service => service.GetCurrencyByCode(It.IsAny<string>()))
            .ReturnsAsync((string code) => code == "CHF" ? Chf : code == "EUR" ? Eur : null);
        Currencies.Setup(service => service.GetAllCurrencies(It.IsAny<bool>(), It.IsAny<string>())).ReturnsAsync(() => [.. ShopCurrencies]);
        Currencies.Setup(service => service.ConvertFromPrimaryStoreCurrency(It.IsAny<double>(), It.IsAny<Currency>()))
            .ReturnsAsync((double amount, Currency currency) => amount * currency.Rate);
        Prices.Setup(formatter => formatter.FormatPrice(It.IsAny<double>(), It.IsAny<Currency>()))
            .Returns((double amount, Currency currency) => $"{currency.CurrencyCode} {amount.ToString("0.00", CultureInfo.InvariantCulture)}");

        // GrandNode's settings, those of the current store (Grand.Web.Common's AddSettings).
        AddSettings<SattlemePaymentSettings>(services);
        AddSettings<SystemSettings>(services);
        AddSettings<EmailAccountSettings>(services);
        AddSettings<LanguageSettings>(services);
        AddSettings<PaymentSettings>(services);
        AddSettings<DateTimeSettings>(services);

        // GrandNode's mediator and its handlers of what the plugin sends; what those send in turn is
        // other parts of GrandNode, recorded here.
        services.AddTransient<IMediator, Grand.Mediator.Mediator>();
        services.AddTransient<IRequestHandler<MarkAsPaidCommand, bool>>(provider => new Failable<MarkAsPaidCommand>(
            ActivatorUtilities.CreateInstance<MarkAsPaidCommandHandler>(provider), () => FailMarkingPaid));
        services.AddTransient<IRequestHandler<CanMarkPaymentTransactionAsPaidQuery, bool>, CanMarkPaymentTransactionAsPaidQueryHandler>();
        services.AddTransient<IRequestHandler<CancelOrderCommand, bool>, CancelOrderCommandHandler>();
        services.AddTransient<IRequestHandler<CanCancelOrderQuery, bool>, CanCancelOrderQueryHandler>();
        services.AddSingleton<IRequestHandler<SetOrderStatusCommand, bool>>(new SetOrderStatus());
        services.AddSingleton<IRequestHandler<ReturnBackRedeemedLoyaltyPointsCommand, bool>>(new Answer<ReturnBackRedeemedLoyaltyPointsCommand>(() => { }));
        services.AddSingleton<IRequestHandler<CheckOrderStatusCommand, bool>>(new Answer<CheckOrderStatusCommand>(() => { }));
        // What GrandNode does once an order is paid (its OrderPaidEvent, its messages, which read the
        // store's host: MessageProviderService.CurrentHost, a NullReferenceException without a store
        // context): the store and the host it ran with are recorded.
        services.AddSingleton<IRequestHandler<ProcessOrderPaidCommand, bool>>(new Answer<ProcessOrderPaidCommand>(() =>
        {
            var host = Context.StoreContext.CurrentHost.Url;
            _ = Context.WorkContext.CurrentCustomer.Id;
            ProcessedWith.Add((Context.StoreContext.CurrentStore.Id, host));
            if (FailProcessingPaid)
                throw new InvalidOperationException("an e-mail could not be queued");
            Interlocked.Increment(ref _markedPaid);
        }));
        // GrandNode's setters of the contexts, as a scheduled task without a request gets them: the
        // store's (its real StoreContextSetter) and GrandNode's background task customer.
        services.AddScoped<IStoreContextSetter, Grand.Web.Common.StoreContextSetter>();
        services.AddSingleton<IWorkContextSetter>(new BackgroundWork(English));
        // Grand.Web's handler of the customer's order page (a stand-in of its name: Support/GrandWeb).
        services.AddTransient<IRequestHandler<Grand.Web.Features.Models.Orders.GetOrderDetails, Grand.Web.Models.Orders.OrderDetailsModel>,
            Grand.Web.Features.Models.Orders.GetOrderDetailsHandler>();
        // The scan of every assembly GrandNode loads, the plugin's included, then the plugin's services.
        services.AddGrandMediator(typeof(StartupApplication).Assembly);
        // The plugin's class, as GrandNode registers it for each plugin it loads (PluginManager.RegisterPluginInterface).
        services.AddScoped<SattlemePaymentPlugin>();
        new StartupApplication().ConfigureServices(services, new ConfigurationBuilder().Build());
        services.AddSingleton<ISattlemeGateway>(Gateway);
        Services = services;
        Provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        if (template is not null)
            return;
        Run(async provider =>
        {
            await provider.GetRequiredService<IStoreService>().InsertStore(Store);
            await provider.GetRequiredService<ILanguageService>().InsertLanguage(English);
            var account = new EmailAccount { Email = "owner@shop.example", DisplayName = "Sunrise Bakery" };
            await provider.GetRequiredService<IEmailAccountService>().InsertEmailAccount(account);
            var settings = provider.GetRequiredService<ISettingService>();
            await settings.SaveSetting(new EmailAccountSettings { DefaultEmailAccountId = account.Id });
            await settings.SaveSetting(new LanguageSettings { DefaultAdminLanguageId = English.Id });
            await settings.SaveSetting(new DateTimeSettings { DefaultStoreTimeZoneId = "UTC" });
            await Plugin(provider).Install();
            var keys = provider.GetRequiredService<IntegrationKeys>();
            var plugin = await settings.LoadSetting<SattlemePaymentSettings>();
            plugin.ProtectedIntegrationKey = keys.Protect(SdkData.Key);
            await settings.SaveSetting(plugin);
            var payments = await settings.LoadSetting<PaymentSettings>();
            payments.ActivePaymentProviderSystemNames.Add(SattlemeDefaults.ProviderSystemName);
            await settings.SaveSetting(payments);
            await settings.ClearCache();
        });
    }

    /// <summary>The clock.</summary>
    public ManualTime Time { get; }

    /// <summary>The SDK.</summary>
    public FakeGateway Gateway { get; }

    /// <summary>The shop's database.</summary>
    public LiteDatabase Database { get; }

    /// <summary>The services, as registered.</summary>
    public IServiceCollection Services { get; }

    /// <summary>The application's services.</summary>
    public ServiceProvider Provider { get; }

    /// <summary>The store.</summary>
    public Store Store { get; }

    /// <summary>English, the shop's language, and its admin's.</summary>
    public Language English { get; }

    /// <summary>The customer of the requests.</summary>
    public Customer Customer { get; }

    /// <summary>The request's context: who asks, in which language and currency, in which store.</summary>
    public TestContext Context { get; }

    /// <summary>The request's work context.</summary>
    public TestWork Work { get; }

    /// <summary>What was logged.</summary>
    public LogSink Log { get; } = new();

    /// <summary>GrandNode's scheduled tasks.</summary>
    public ScheduleTasks Tasks { get; } = new();

    /// <summary>The franc (CHF), the store's currency.</summary>
    public static Currency Chf { get; } = new() { CurrencyCode = "CHF", Name = "Franc", Rate = 1, Published = true };

    /// <summary>The euro.</summary>
    public static Currency Eur { get; } = new() { CurrencyCode = "EUR", Name = "Euro", Rate = 1.05, Published = true };

    /// <summary>The currencies of the shop.</summary>
    public List<Currency> ShopCurrencies { get; } = [Chf];

    /// <summary>GrandNode's currencies.</summary>
    public Mock<ICurrencyService> Currencies { get; } = new();

    /// <summary>GrandNode's price formatter.</summary>
    public Mock<IPriceFormatter> Prices { get; } = new();

    /// <summary>GrandNode's order calculation.</summary>
    public Mock<IOrderCalculationService> Calculation { get; } = new();

    /// <summary>GrandNode's payment service (its CancelPayment, when an order is cancelled).</summary>
    public Mock<IPaymentService> Payments { get; } = new();

    /// <summary>GrandNode's shipments (none).</summary>
    public Mock<IShipmentService> Shipments { get; } = new();

    /// <summary>Whether GrandNode's MarkAsPaidCommand fails (its database down) before it changes anything.</summary>
    public bool FailMarkingPaid { get; set; }

    /// <summary>Whether GrandNode's processing of an order paid fails (an e-mail it cannot queue) after it marked the order paid.</summary>
    public bool FailProcessingPaid { get; set; }

    /// <summary>The store and the host each processing of an order paid ran with.</summary>
    public List<(string StoreId, string Host)> ProcessedWith { get; } = [];

    /// <summary>How many times GrandNode processed an order paid (ProcessOrderPaidCommand).</summary>
    public int MarkedPaid => Volatile.Read(ref _markedPaid);

    /// <inheritdoc />
    public void Dispose()
    {
        Provider.Dispose();
        Database.Dispose();
    }

    /// <summary>Runs <paramref name="work" /> in a request of its own.</summary>
    public void Run(Func<IServiceProvider, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        RunAsync(work).GetAwaiter().GetResult();
    }

    /// <summary>Runs <paramref name="work" /> in a request of its own.</summary>
    public async Task RunAsync(Func<IServiceProvider, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        await using var scope = Provider.CreateAsyncScope();
        await work(scope.ServiceProvider);
    }

    /// <summary>What <paramref name="work" /> gives, in a request of its own.</summary>
    public async Task<T> Ask<T>(Func<IServiceProvider, Task<T>> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        await using var scope = Provider.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    /// <summary>The service <typeparamref name="T" /> of a request of its own (for what needs no scope after).</summary>
    public async Task<TResult> With<T, TResult>(Func<T, Task<TResult>> work) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(work);
        await using var scope = Provider.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<T>());
    }

    /// <summary>
    ///     A customer places an order with the plugin, as GrandNode's PlaceOrderCommandHandler does: its
    ///     payment transaction, then the method's ProcessPayment, then, when it succeeded, the order stored
    ///     under the transaction's GUID and code. The order is null when the payment was refused.
    /// </summary>
    public async Task<(Order? Order, ProcessPaymentResult Result)> PlaceOrder(double total = 24.50, string currency = "CHF")
    {
        var payment = new PaymentTransaction {
            TransactionStatus = TransactionStatus.Pending,
            OrderCode = "ORD" + Random.Shared.Next(100000, 999999).ToString(CultureInfo.InvariantCulture),
            OrderGuid = Guid.NewGuid(),
            PaymentMethodSystemName = SattlemeDefaults.ProviderSystemName,
            StoreId = Store.Id,
            CustomerId = Customer.Id,
            TransactionAmount = total,
            CurrencyCode = currency,
            CurrencyRate = 1,
            CustomerEmail = Customer.Email,
            Temp = true
        };
        await RunAsync(provider => provider.GetRequiredService<IPaymentTransactionService>().InsertPaymentTransaction(payment));
        var result = await With<IPaymentProvider, ProcessPaymentResult>(method => method.ProcessPayment(payment));
        if (!result.Success)
            return (null, result);

        var order = await StoreOrder(payment.OrderGuid, payment.OrderCode, total, currency);
        // GrandNode's PlaceOrderCommandHandler, once it stored the order and its payment transaction.
        await RunAsync(provider => provider.GetRequiredService<IMediator>().Publish(new OrderPlacedEvent(order)));
        payment.Temp = false;
        payment.TransactionStatus = result.NewPaymentTransactionStatus;
        await RunAsync(provider => provider.GetRequiredService<IPaymentTransactionService>().UpdatePaymentTransaction(payment));
        return (order, result);
    }

    /// <summary>An order placed with the plugin, pending payment, with its payment transaction, and no invoice.</summary>
    public async Task<Order> AddOrder(double total = 24.50, string currency = "CHF")
    {
        var orderGuid = Guid.NewGuid();
        var code = "ORD" + Random.Shared.Next(100000, 999999).ToString(CultureInfo.InvariantCulture);
        await RunAsync(provider => provider.GetRequiredService<IPaymentTransactionService>().InsertPaymentTransaction(new PaymentTransaction {
            TransactionStatus = TransactionStatus.Pending,
            OrderCode = code,
            OrderGuid = orderGuid,
            PaymentMethodSystemName = SattlemeDefaults.ProviderSystemName,
            StoreId = Store.Id,
            CustomerId = Customer.Id,
            TransactionAmount = total,
            CurrencyCode = currency,
            CurrencyRate = 1
        }));
        return await StoreOrder(orderGuid, code, total, currency);
    }

    /// <summary>The order <paramref name="orderGuid" />, as stored now.</summary>
    public async Task<Order> Order(Guid orderGuid)
    {
        return await With<IOrderService, Order>(orders => orders.GetOrderByGuid(orderGuid));
    }

    /// <summary>Changes the order <paramref name="orderGuid" /> as an admin would, and stores it.</summary>
    public async Task<Order> ChangeOrder(Guid orderGuid, Action<Order> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return await With<IOrderService, Order>(async orders =>
        {
            var order = await orders.GetOrderByGuid(orderGuid);
            change(order);
            await orders.UpdateOrder(order);
            return order;
        });
    }

    /// <summary>The payment transaction of the order <paramref name="orderGuid" />, as stored now.</summary>
    public async Task<PaymentTransaction> Payment(Guid orderGuid)
    {
        return await With<IPaymentTransactionService, PaymentTransaction>(payments => payments.GetOrderByGuid(orderGuid));
    }

    /// <summary>The texts of the notes of <paramref name="order" />, in order.</summary>
    public async Task<IList<string>> Notes(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        var notes = await With<IOrderService, IList<OrderNote>>(orders => orders.GetOrderNotes(order.Id));
        return [.. notes.OrderBy(note => note.CreatedOnUtc).Select(note => note.Note)];
    }

    /// <summary>The e-mails queued.</summary>
    public IList<QueuedEmail> Emails()
    {
        return Database.GetCollection<QueuedEmail>(nameof(QueuedEmail)).FindAll().ToList();
    }

    /// <summary>The plugin's invoices of <paramref name="orderGuid" />, by attempt.</summary>
    public async Task<IList<Domain.SattlemeInvoice>> Invoices(Guid orderGuid)
    {
        return await With<SattlemeStore, IList<Domain.SattlemeInvoice>>(store => store.GetInvoices(orderGuid));
    }

    /// <summary>The plugin's settings of every store.</summary>
    public async Task ChangeSettings(Action<SattlemePaymentSettings> change, string storeId = "")
    {
        ArgumentNullException.ThrowIfNull(change);
        await RunAsync(async provider =>
        {
            var settings = provider.GetRequiredService<ISettingService>();
            var plugin = await settings.LoadSetting<SattlemePaymentSettings>(storeId);
            change(plugin);
            await settings.SaveSetting(plugin, storeId);
            await settings.ClearCache();
        });
    }

    /// <summary>Changes GrandNode's settings <typeparamref name="T" /> of every store.</summary>
    public async Task ChangeSetting<T>(Action<T> change) where T : ISettings, new()
    {
        ArgumentNullException.ThrowIfNull(change);
        await RunAsync(async provider =>
        {
            var settings = provider.GetRequiredService<ISettingService>();
            var setting = await settings.LoadSetting<T>();
            change(setting);
            await settings.SaveSetting(setting);
            await settings.ClearCache();
        });
    }

    private static Snapshot MakeTemplate()
    {
        using var shop = new Shop(null);
        // Everything written goes to the data file, which is copied as it is.
        shop.Database.Checkpoint();
        return new Snapshot(shop._data.ToArray(), shop.Store.Id, shop.English.Id, shop.Customer.Id, [.. shop.Tasks.All]);
    }

    /// <summary>
    ///     The plugin, as GrandNode's admin gets it to install or uninstall it (PluginInfo.Instance), its
    ///     list of installed plugins in the tests' folder.
    /// </summary>
    public static SattlemePaymentPlugin Plugin(IServiceProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        PluginPaths.Initialize(Path.Combine(AppContext.BaseDirectory, "InstalledPlugins.json"));
        var plugin = provider.GetRequiredService<SattlemePaymentPlugin>();
        plugin.PluginInfo = new PluginInfo { SystemName = SattlemeDefaults.ProviderSystemName, FriendlyName = "Bitcoin (sattle.me)" };
        return plugin;
    }

    private async Task<Order> StoreOrder(Guid orderGuid, string code, double total, string currency)
    {
        var order = new Order {
            OrderGuid = orderGuid,
            Code = code,
            StoreId = Store.Id,
            CustomerId = Customer.Id,
            OwnerId = Customer.Id,
            OrderStatusId = (int)OrderStatusSystem.Pending,
            PaymentStatusId = GrandPaymentStatus.Pending,
            ShippingStatusId = ShippingStatus.Pending,
            PaymentMethodSystemName = SattlemeDefaults.ProviderSystemName,
            CustomerCurrencyCode = currency,
            PrimaryCurrencyCode = "CHF",
            CurrencyRate = 1,
            OrderTotal = total,
            CustomerEmail = Customer.Email,
            CustomerLanguageId = English.Id
        };
        await RunAsync(async provider =>
        {
            var orders = provider.GetRequiredService<IOrderService>();
            await orders.InsertOrder(order);
        });
        return await Order(orderGuid);
    }

    private void AddSettings<T>(IServiceCollection services) where T : class, ISettings, new()
    {
        services.AddScoped(provider => provider.GetRequiredService<ISettingService>()
            .LoadSetting<T>(Context.StoreContext?.CurrentStore?.Id ?? "").GetAwaiter().GetResult());
    }
}

/// <summary>Who changes the database, and when: the test's clock.</summary>
public sealed class Audit(ManualTime time) : IAuditInfoProvider
{
    /// <inheritdoc />
    public string GetCurrentUser()
    {
        return "test";
    }

    /// <inheritdoc />
    public DateTime GetCurrentDateTime()
    {
        return time.UtcNow;
    }
}

/// <summary>
///     The context of a request (GrandNode's ContextAccessor); in <see cref="Background" />, that of
///     GrandNode 2.4.1's scheduled tasks: none, and what is set kept in AsyncLocal values, as
///     GrandNode's ContextAccessor keeps them (flowing to the calls of the flow that sets them only).
/// </summary>
public sealed class TestContext : IContextAccessor
{
    private readonly AsyncLocal<Contexts?> _background = new();
    private IWorkContext _work = new TestWork();
    private IStoreContext _store = new TestStore();

    /// <inheritdoc />
    public IWorkContext WorkContext {
        get => _background.Value is { } background ? background.Work! : _work;
        set {
            if (_background.Value is { } background)
                _background.Value = background with { Work = value };
            else
                _work = value;
        }
    }

    /// <inheritdoc />
    public IStoreContext StoreContext {
        get => _background.Value is { } background ? background.Store! : _store;
        set {
            if (_background.Value is { } background)
                _background.Value = background with { Store = value };
            else
                _store = value;
        }
    }

    /// <summary>Runs <paramref name="work" /> as GrandNode 2.4.1 runs a scheduled task: without contexts.</summary>
    public async Task Background(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        _background.Value = new Contexts(null, null);
        await work();
    }

    private sealed record Contexts(IWorkContext? Work, IStoreContext? Store);
}

/// <summary>GrandNode's work context of a scheduled task (WorkContextSetter without a request): its background task customer.</summary>
public sealed class BackgroundWork(Language language) : IWorkContextSetter
{
    /// <inheritdoc />
    public Task<IWorkContext> InitializeWorkContext(string? storeId = null)
    {
        return Task.FromResult<IWorkContext>(new TestWork {
            CurrentCustomer = new Customer { SystemName = SystemCustomerNames.BackgroundTask },
            WorkingLanguage = language
        });
    }
}

/// <summary>Who asks, in which language and currency.</summary>
public sealed class TestWork : IWorkContext
{
    /// <inheritdoc />
    public Customer CurrentCustomer { get; set; } = new();

    /// <inheritdoc />
    public Customer OriginalCustomerIfImpersonated { get; set; } = null!;

    /// <inheritdoc />
    public Vendor CurrentVendor { get; set; } = null!;

    /// <inheritdoc />
    public Language WorkingLanguage { get; set; } = new();

    /// <inheritdoc />
    public Currency WorkingCurrency { get; set; } = new();

    /// <inheritdoc />
    public Store StoreManager { get; set; } = null!;

    /// <inheritdoc />
    public TaxDisplayType TaxDisplayType { get; set; }
}

/// <summary>The store of a request.</summary>
public sealed class TestStore : IStoreContext
{
    /// <inheritdoc />
    public Store CurrentStore { get; set; } = new();

    /// <inheritdoc />
    public DomainHost CurrentHost { get; set; } = null!;
}

/// <summary>GrandNode's scheduled tasks, kept in memory (their service is in a module).</summary>
public sealed class ScheduleTasks : IScheduleTaskService
{
    /// <summary>The tasks.</summary>
    public List<ScheduleTask> All { get; } = [];

    /// <inheritdoc />
    public Task<ScheduleTask> GetTaskById(string taskId)
    {
        return Task.FromResult(All.FirstOrDefault(task => task.Id == taskId)!);
    }

    /// <inheritdoc />
    public Task<ScheduleTask> GetTaskByName(string name)
    {
        return Task.FromResult(All.FirstOrDefault(task => task.ScheduleTaskName == name)!);
    }

    /// <inheritdoc />
    public Task<IList<ScheduleTask>> GetAllTasks()
    {
        return Task.FromResult<IList<ScheduleTask>>([.. All]);
    }

    /// <inheritdoc />
    public Task<ScheduleTask> InsertTask(ScheduleTask task)
    {
        All.Add(task);
        return Task.FromResult(task);
    }

    /// <inheritdoc />
    public Task UpdateTask(ScheduleTask task)
    {
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> TryClaimTaskRun(string taskId, DateTime? expectedLastStartUtc, DateTime runStartUtc, string instanceId)
    {
        return Task.FromResult(true);
    }

    /// <inheritdoc />
    public Task DeleteTask(ScheduleTask task)
    {
        All.Remove(task);
        return Task.CompletedTask;
    }
}

/// <summary>GrandNode's SetOrderStatusCommand, as far as the plugin sees it: the order's new status, stored.</summary>
public sealed class SetOrderStatus : IRequestHandler<SetOrderStatusCommand, bool>
{
    /// <inheritdoc />
    public Task<bool> Handle(SetOrderStatusCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Order.OrderStatusId = (int)request.Os;
        return Task.FromResult(true);
    }
}

/// <summary>A command of another part of GrandNode: answered, what it does recorded by <paramref name="done" />.</summary>
public sealed class Answer<TRequest>(Action done) : IRequestHandler<TRequest, bool> where TRequest : IRequest<bool>
{
    /// <inheritdoc />
    public Task<bool> Handle(TRequest request, CancellationToken cancellationToken)
    {
        done();
        return Task.FromResult(true);
    }
}

/// <summary>A handler of GrandNode that fails, before it does anything, while <paramref name="fails" /> says so.</summary>
public sealed class Failable<TRequest>(IRequestHandler<TRequest, bool> inner, Func<bool> fails) : IRequestHandler<TRequest, bool>
    where TRequest : IRequest<bool>
{
    /// <inheritdoc />
    public Task<bool> Handle(TRequest request, CancellationToken cancellationToken)
    {
        return fails() ? throw new InvalidOperationException("database down") : inner.Handle(request, cancellationToken);
    }
}

/// <summary>The database of a shop, and the identifiers of its store, language and customer, and its tasks.</summary>
internal sealed record Snapshot(byte[] Data, string StoreId, string LanguageId, string CustomerId, IReadOnlyList<ScheduleTask> Tasks);
