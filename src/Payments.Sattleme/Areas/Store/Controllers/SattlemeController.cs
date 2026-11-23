using Grand.Domain.Permissions;
using Grand.Infrastructure;
using Grand.Web.Common.Controllers;
using Grand.Web.Common.Filters;
using Grand.Web.Common.Security.Authorization;
using Microsoft.AspNetCore.Mvc;
using Payments.Sattleme.Models;
using Payments.Sattleme.Services;

namespace Payments.Sattleme.Areas.Store.Controllers;

/// <summary>
///     The configuration page of a store manager (GrandNode's store area: Store → Payment methods), for
///     the store they are bound to (Customer.StaffStoreId), as GrandNode's own payment plugins offer it:
///     each store may have its own integration key. Every change posts its antiforgery token.
/// </summary>
[Area("Store")]
[AuthorizeStore]
[AuthorizeMenu]
[PermissionAuthorize(PermissionSystemName.PaymentMethods)]
public class SattlemeController(SettingsPage page, IContextAccessor contextAccessor) : BasePaymentController
{
    /// <summary>The store the manager is bound to (AuthorizeStore refuses a manager without one).</summary>
    private string CurrentStoreId => contextAccessor.WorkContext.CurrentCustomer.StaffStoreId ?? "";

    /// <summary>The page, with the settings of the manager's store.</summary>
    [HttpGet]
    public async Task<IActionResult> Configure()
    {
        if (string.IsNullOrEmpty(CurrentStoreId))
            return Forbid();
        var model = await page.Prepare(CurrentStoreId);
        return View("~/Areas/Store/Views/Sattleme/Configure.cshtml", model);
    }

    /// <summary>Saves the settings of the manager's store: a key entered only once verified; then the page again, by a GET.</summary>
    [HttpPost]
    [AutoValidateAntiforgeryToken]
    public async Task<IActionResult> Configure(ConfigurationModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (string.IsNullOrEmpty(CurrentStoreId))
            return Forbid();
        var (invalid, message) = await page.Save(model, CurrentStoreId, ModelState);
        if (invalid is not null)
            return View("~/Areas/Store/Views/Sattleme/Configure.cshtml", invalid);
        Success(message);
        return RedirectToAction(nameof(Configure));
    }
}
