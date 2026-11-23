using Grand.Domain.Localization;
using Grand.SharedKernel.Extensions;
using GrandSattleme.Sattleme.Checkout;
using Payments.Sattleme.Services;
using Payments.Sattleme.Tests.Support;
using System.Text.RegularExpressions;

namespace Payments.Sattleme.Tests;

/// <summary>
///     The plugin's texts: English, French, German and Italian, the same resources and placeholders in
///     each, every resource the code and the views use present, read as GrandNode imports a language
///     file.
/// </summary>
[TestClass]
public sealed partial class TranslationTests
{
    private static readonly string[] _languages = ["en", "fr", "de", "it"];

    /// <summary>GrandNode's own resources the plugin's pages use (its admin's).</summary>
    private static readonly string[] _grandNodeResources = ["Admin.Plugins.Saved", "Admin.Common.Save"];

    [GeneratedRegex(@"\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex("\"Plugins\\.Payments\\.Sattleme\\.([A-Za-z.]+[A-Za-z])\"")]
    private static partial Regex Literal();

    [GeneratedRegex("\"((?:Admin|AdditionalFee|Alert|Checkout|Configure|Currency|Enabled|Error|ErrorCode|Fields|Key|MinutesToPay|Note|Order|Pay|PaymentInfo|State|Uninstall|Widget)\\.[A-Za-z.]*[A-Za-z]|FriendlyName)\"")]
    private static partial Regex Relative();

    /// <summary>The resources of a language file, as GrandNode's TranslationService.ImportResourcesFromXml reads them (its schema checked).</summary>
    private static Dictionary<string, (string Value, string Area)> Read(string language)
    {
        var xml = File.ReadAllText(Path.Combine(Repository.Plugin, "Localization", language + ".xml"));
        var document = XmlExtensions.LanguageXmlDocument(xml);
        return XmlExtensions.ParseTranslationResources(document).ToDictionary(resource => resource.Name, resource => (resource.Value, resource.Area));
    }

    [TestMethod]
    public void Every_language_has_every_resource()
    {
        var english = Read("en");
        Assert.IsTrue(english.Count > 100);
        foreach (var language in _languages)
        {
            var pack = Read(language);
            CollectionAssert.AreEquivalent(english.Keys.ToList(), pack.Keys.ToList(), language);
            Assert.IsTrue(pack.Values.All(resource => resource.Value.Length > 0), language);
            Assert.IsTrue(pack.Values.All(resource => Enum.TryParse<TranslationResourceArea>(resource.Area, out var area) && area == TranslationResourceArea.Plugin), language);
            Assert.IsTrue(pack.Keys.All(name => name.StartsWith(SattlemeDefaults.ResourcePrefix.ToLowerInvariant(), StringComparison.Ordinal)), language);
            Assert.AreEqual(english.Count, PluginTexts.Pack(language).Count, "the files embedded in the assembly");
        }
    }

    [TestMethod]
    public void Every_translation_has_the_placeholders_of_the_English_text()
    {
        var english = Read("en");
        foreach (var language in _languages.Skip(1))
        {
            var pack = Read(language);
            foreach (var (name, (value, _)) in english)
            {
                var expected = Placeholder().Matches(value).Select(match => match.Groups[1].Value).Order().ToList();
                var actual = Placeholder().Matches(pack[name].Value).Select(match => match.Groups[1].Value).Order().ToList();
                CollectionAssert.AreEqual(expected, actual, $"{language}: {name}");
                _ = string.Format(CultureInfo.InvariantCulture, pack[name].Value, [.. Enumerable.Range(0, 5).Select(i => (object)i)]);
            }
        }
    }

    [TestMethod]
    public void German_is_spelled_as_in_Switzerland()
    {
        Assert.IsFalse(Read("de").Values.Any(resource => resource.Value.Contains('ß', StringComparison.Ordinal)));
    }

    [TestMethod]
    public void No_text_names_another_platform()
    {
        foreach (var language in _languages)
            foreach (var (name, (value, _)) in Read(language))
            {
                Assert.DoesNotContain("nopCommerce", value, name);
                Assert.DoesNotContain("WooCommerce", value, name);
            }
    }

    /// <summary>The resources the plugin's code and views name: literally, or built from a known list.</summary>
    private static IEnumerable<string> Used()
    {
        var files = Directory.GetFiles(Repository.Plugin, "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(Repository.Plugin, "*.cshtml", SearchOption.AllDirectories))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                           && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (Match match in Literal().Matches(text))
                yield return match.Groups[1].Value;
            foreach (Match match in Relative().Matches(text))
                if (!_grandNodeResources.Contains(match.Groups[1].Value))
                    yield return match.Groups[1].Value;
        }

        foreach (var phase in Enum.GetNames<PaymentPhase>())
            yield return "Order.Status." + phase.ToLowerInvariant();
        foreach (var state in new[] { "none", "unchecked", "uncheckedFailed", "open", "unconfirmed", "paid", "expired", "expiredUnderpaid", "abandoned" })
            yield return "State." + state;
        foreach (var code in ErrorCodes())
            yield return "ErrorCode." + code;
        // The fields' labels (GrandResourceDisplayName) and their hints (GrandNode's admin-field adds ".Hint").
        foreach (var field in new[] { "Enabled", "IntegrationKey", "RemoveKey", "MinutesToPay", "DisplayOrder", "AdditionalFee", "AdditionalFeePercentage", "Title", "Description" })
            yield return "Fields." + field + ".Hint";
    }

    /// <summary>Every error code a record can hold: the SDK's (its exceptions' codes) and the plugin's own.</summary>
    private static IEnumerable<string> ErrorCodes()
    {
        var sdk = new SattlemeException[] {
            new NetworkException("x"), new RevokedException(), new ChannelNotFoundException(false), new InvalidKeyException(),
            new InvalidOptionException("p", "m"), new InvalidOrderException("p", "m"), new InvalidInvoiceException("m"),
            new UnsupportedCurrencyException("XXX", "s"), new RateException("m"), new CheckoutUnavailableException(),
            new OnchainUnavailableException()
        }.Select(error => error.Code);
        return [.. sdk, "timeout", "no_key", "mismatch", "error", "apply", "busy", "currency", "deadline"];
    }

    [TestMethod]
    public void Every_resource_the_plugin_uses_is_translated()
    {
        var english = Read("en");
        var used = Used().Distinct().ToList();
        Assert.IsTrue(used.Count > 100);
        foreach (var name in used)
            Assert.IsTrue(english.ContainsKey((SattlemeDefaults.ResourcePrefix + name).ToLowerInvariant()), name);
    }

    [TestMethod]
    public void Every_resource_of_the_packs_is_used()
    {
        var used = Used().Select(name => (SattlemeDefaults.ResourcePrefix + name).ToLowerInvariant()).ToHashSet();
        var unused = Read("en").Keys.Where(name => !used.Contains(name)).ToList();
        Assert.HasCount(0, unused, string.Join(", ", unused));
    }

    [TestMethod]
    [DataRow("en", "minute", "minutes", "Bitcoin invoice", "Bitcoin invoices")]
    [DataRow("fr", "minute", "minutes", "facture", "factures")]
    [DataRow("de", "Minute", "Minuten", "Bitcoin-Rechnung", "Bitcoin-Rechnungen")]
    [DataRow("it", "minuto", "minuti", "fattura", "fatture")]
    public void Says_one_in_the_singular_and_more_in_the_plural(string language, string minute, string minutes, string invoice, string invoices)
    {
        var pack = PluginTexts.Pack(language);
        var culture = CultureInfo.GetCultureInfo(language);
        string Format(string name, int count)
        {
            return string.Format(culture, pack[SattlemeDefaults.ResourcePrefix + name], count);
        }

        Assert.MatchesRegex($@"\b1 {minute}\b", Format(Controllers.SattlemePaymentController.NextResource(1), 1));
        foreach (var count in new[] { 2, 15, 60 })
            Assert.MatchesRegex($@"\b{count} {minutes}\b", Format(Controllers.SattlemePaymentController.NextResource(count), count));
        Assert.MatchesRegex($@"\b1 {invoice}\b", Format(SattlemePaymentPlugin.PendingResource(1), 1));
        Assert.MatchesRegex($@"\b2 {invoices}\b", Format(SattlemePaymentPlugin.PendingResource(2), 2));
        Assert.DoesNotContain("(", Format(SattlemePaymentPlugin.PendingResource(2), 2) + Format(SattlemePaymentPlugin.PendingResource(1), 1));
    }

    [TestMethod]
    [DataRow("en", "en-US", "en")]
    [DataRow("de", "de-CH", "de")]
    [DataRow("", "fr-CH", "fr")]
    [DataRow("it", "it-CH", "it")]
    [DataRow("rm", "rm-CH", "en")]
    [DataRow("es", "es-ES", "en")]
    public void Gives_each_language_its_pack_English_otherwise(string seoCode, string culture, string pack)
    {
        Assert.AreEqual(pack, PluginTexts.LanguageOf(new Language { UniqueSeoCode = seoCode, LanguageCulture = culture }));
    }
}
