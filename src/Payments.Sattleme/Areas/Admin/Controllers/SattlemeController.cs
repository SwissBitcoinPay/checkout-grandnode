using Grand.Domain.Permissions;
using Grand.Web.Common.Controllers;
using Grand.Web.Common.Filters;
using Grand.Web.Common.Helpers;
using Grand.Web.Common.Security.Authorization;
using Microsoft.AspNetCore.Mvc;
using Payments.Sattleme.Models;
using Payments.Sattleme.Services;

namespace Payments.Sattleme.Areas.Admin.Controllers;

/// <summary>
///     The configuration page in the admin area (Admin → Configuration → Payments → Payment methods →
///     Bitcoin (sattle.me)): who may manage payment methods sees it, for every store or the store of the
///     admin's scope (GrandNode's store scope); every change posts its antiforgery token.
/// </summary>
[AuthorizeAdmin]
[Area("Admin")]
[PermissionAuthorize(PermissionSystemName.PaymentMethods)]
public class SattlemeController(SettingsPage page, IAdminStoreService adminStoreService) : BasePaymentController
{
    /// <summary>The page, with the settings of the admin's store scope.</summary>
    [HttpGet]
    public async Task<IActionResult> Configure()
    {
        var model = await page.Prepare(await adminStoreService.GetActiveStore());
        return View("~/Areas/Admin/Views/Sattleme/Configure.cshtml", model);
    }

    /// <summary>Saves the settings: a key entered only once verified; then the page again, by a GET.</summary>
    [HttpPost]
    [AutoValidateAntiforgeryToken]
    public async Task<IActionResult> Configure(ConfigurationModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var (invalid, message) = await page.Save(model, await adminStoreService.GetActiveStore(), ModelState);
        if (invalid is not null)
            return View("~/Areas/Admin/Views/Sattleme/Configure.cshtml", invalid);
        Success(message);
        return RedirectToAction(nameof(Configure));
    }
}
