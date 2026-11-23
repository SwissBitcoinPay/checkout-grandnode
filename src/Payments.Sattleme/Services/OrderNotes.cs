using Grand.Business.Core.Interfaces.Checkout.Orders;
using Grand.Business.Core.Interfaces.Common.Localization;
using Grand.Business.Core.Interfaces.Messages;
using Grand.Domain.Common;
using Grand.Domain.Localization;
using Grand.Domain.Messages;
using Grand.Domain.Orders;
using Microsoft.Extensions.Logging;
using System.Net;

namespace Payments.Sattleme.Services;

/// <summary>
///     The notes the plugin writes in an order's history (the admin's order page, Order notes), in the
///     admin area's default language (LanguageSettings.DefaultAdminLanguageId). They never hold an
///     address or a transaction (those lead to the customer's coins: the order's page shows them from
///     the invoice, which the deletion of the customer empties). A note the merchant must act on
///     (bitcoin that came for an order the plugin could not complete) is also sent to the store
///     owner's e-mail address (GrandNode's default e-mail account, as GrandNode's own messages to the
///     store owner), through GrandNode's queue of e-mails: GrandNode has no "on hold" state that would
///     list such orders.
/// </summary>
public class OrderNotes(
    IOrderService orderService,
    ITranslationService translationService,
    ILanguageService languageService,
    LanguageSettings languageSettings,
    IQueuedEmailService queuedEmailService,
    IEmailAccountService emailAccountService,
    EmailAccountSettings emailAccountSettings,
    ILogger<OrderNotes> logger)
{
    /// <summary>
    ///     Adds the note <paramref name="resource" /> (a resource of the plugin, a composite format) to
    ///     <paramref name="order" />, with <paramref name="arguments" /> (numbers of sats written as the
    ///     admin language writes numbers, a <see cref="NoteResource" /> as its text in that language).
    /// </summary>
    public virtual async Task Add(Order order, string resource, params object[] arguments)
    {
        ArgumentNullException.ThrowIfNull(order);
        var (text, _) = await Text(resource, arguments);
        await orderService.InsertOrderNote(new OrderNote {
            OrderId = order.Id,
            Note = text,
            DisplayToCustomer = false
        });
    }

    /// <summary>
    ///     Adds the note, as <see cref="Add" />, unless the order already has a note of exactly that text
    ///     (what a check that stopped half-way may have written already).
    /// </summary>
    public virtual async Task AddOnce(Order order, string resource, params object[] arguments)
    {
        ArgumentNullException.ThrowIfNull(order);
        var (text, _) = await Text(resource, arguments);
        if ((await orderService.GetOrderNotes(order.Id)).Any(note => note.Note == text))
            return;
        await orderService.InsertOrderNote(new OrderNote {
            OrderId = order.Id,
            Note = text,
            DisplayToCustomer = false
        });
    }

    /// <summary>
    ///     Adds the note, as <see cref="Add" />, and sends it to the store owner: the bitcoin came, and
    ///     the order needs the merchant (a failure to send it is logged, never thrown).
    /// </summary>
    public virtual async Task Alert(Order order, string resource, params object[] arguments)
    {
        ArgumentNullException.ThrowIfNull(order);
        await Add(order, resource, arguments);
        try
        {
            var account = await emailAccountService.GetEmailAccountById(emailAccountSettings.DefaultEmailAccountId ?? "");
            if (account is null || string.IsNullOrEmpty(account.Email))
            {
                logger.LogWarning("sattle.me: no default e-mail account: the store owner was not told of the order {OrderNumber}", order.OrderNumber);
                return;
            }

            var (text, languageId) = await Text(resource, arguments);
            var subject = string.Format(CultureInfo.InvariantCulture,
                await Resource("Alert.Subject", languageId), order.OrderNumber);
            await queuedEmailService.InsertQueuedEmail(new QueuedEmail {
                PriorityId = QueuedEmailPriority.High,
                From = account.Email,
                FromName = account.DisplayName,
                To = account.Email,
                ToName = account.DisplayName,
                Subject = subject,
                Body = "<p>" + WebUtility.HtmlEncode(text) + "</p>",
                EmailAccountId = account.Id,
                Reference = Reference.Order,
                ObjectId = order.Id
            });
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "sattle.me: the store owner could not be told of the order {OrderNumber}", order.OrderNumber);
        }
    }

    /// <summary>The note's text in the admin's language, and that language.</summary>
    private async Task<(string Text, string LanguageId)> Text(string resource, object[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var language = await languageService.GetLanguageById(languageSettings.DefaultAdminLanguageId ?? "")
                       ?? (await languageService.GetAllLanguages(true)).FirstOrDefault();
        var languageId = language?.Id ?? "";
        var culture = CultureOf(language?.LanguageCulture);
        var format = await Resource(resource, languageId);
        var values = new object[arguments.Length];
        for (var i = 0; i < arguments.Length; i++)
            values[i] = arguments[i] switch {
                long sats => sats.ToString("N0", culture),
                NoteResource name => await Resource(name.Name, languageId),
                var other => other
            };
        try
        {
            return (string.Format(culture, format, values), languageId);
        }
        catch (FormatException)
        {
            return (format + " " + string.Join(" ", values), languageId);
        }
    }

    /// <summary>The plugin's resource <paramref name="name" /> in the language <paramref name="languageId" />; the name itself when it has none.</summary>
    private Task<string> Resource(string name, string languageId)
    {
        var text = translationService.GetResource(SattlemeDefaults.ResourcePrefix + name, languageId, "", true);
        return Task.FromResult(string.IsNullOrEmpty(text) ? name : text);
    }

    private static CultureInfo CultureOf(string? name)
    {
        try
        {
            return string.IsNullOrEmpty(name) ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(name);
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture;
        }
    }
}

/// <summary>An argument of a note: the plugin's resource <paramref name="Name" />, in the note's language.</summary>
/// <param name="Name">The resource's name, after the plugin's prefix.</param>
public sealed record NoteResource(string Name);
