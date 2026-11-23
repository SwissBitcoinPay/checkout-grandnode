using Grand.Business.Core.Interfaces.Common.Configuration;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;

namespace Payments.Sattleme.Services;

/// <summary>
///     The integration key at rest: protected with ASP.NET Core's data protection (GrandNode's key ring,
///     App_Data/DataProtectionKeys by default, or Redis or Azure as GrandNode is configured: its
///     ServiceCollectionExtensions.AddGrandDataProtection) in the settings store, unprotected only to
///     make the SDK's client of a store. GrandNode's own encryption service says to protect reversible
///     secrets this way (IEncryptionService.EncryptText: "use ASP.NET Core Data Protection"). The key
///     never leaves the server: no page, no model, no log.
/// </summary>
public class IntegrationKeys(IDataProtectionProvider dataProtection, ISettingService settingService)
{
    /// <summary>What every integration key starts with.</summary>
    public const string KeyPrefix = "sattleme_ck_";

    /// <summary>The purpose the keys are protected for: no other protector of the application reads them.</summary>
    public const string Purpose = "Payments.Sattleme.IntegrationKey.v1";

    private readonly IDataProtector _protector = dataProtection.CreateProtector(Purpose);

    /// <summary>What the settings store keeps of <paramref name="key" />.</summary>
    public virtual string Protect(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _protector.Protect(key);
    }

    /// <summary>
    ///     The key <paramref name="settings" /> hold, or null when they hold none, or one that cannot be
    ///     read (protected by a key ring the application no longer has, damaged): the admin enters it
    ///     again.
    /// </summary>
    public virtual string? KeyOf(SattlemePaymentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Unprotect(settings.ProtectedIntegrationKey);
    }

    /// <summary>The key set for <paramref name="storeId" /> (its own, else the one of all stores), or null.</summary>
    public virtual async Task<string?> KeyOfStore(string storeId)
    {
        return KeyOf(await settingService.LoadSetting<SattlemePaymentSettings>(storeId ?? ""));
    }

    /// <summary>Whether <paramref name="settings" /> hold a key that cannot be read (as opposed to none).</summary>
    public virtual bool IsUnreadable(SattlemePaymentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return !string.IsNullOrEmpty(settings.ProtectedIntegrationKey) && KeyOf(settings) is null;
    }

    private string? Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored))
            return null;
        try
        {
            var key = _protector.Unprotect(stored);
            return key.StartsWith(KeyPrefix, StringComparison.Ordinal) ? key : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
