using Grand.Business.Core.Interfaces.Common.Localization;
using Grand.Data;
using Grand.Domain.Localization;
using System.Xml.Linq;

namespace Payments.Sattleme.Services;

/// <summary>
///     The plugin's texts: English source strings, and their French, German and Italian translations,
///     each in the format of GrandNode's language files (Localization/en.xml, fr.xml, de.xml, it.xml,
///     embedded in the plugin's assembly). Each language of the shop gets the texts of its language (by
///     its two-letter code: de for de-CH), English otherwise, through GrandNode's own import of a
///     language file (TranslationService.ImportResourcesFromXml: one refresh of its cache per
///     language); a language added later gets its own when it is created (PluginEvents).
/// </summary>
public class PluginTexts(
    ILanguageService languageService,
    ITranslationService translationService,
    IRepository<TranslationResource> resources)
{
    /// <summary>The languages the plugin is translated into, English first (the source).</summary>
    public static readonly IReadOnlyList<string> Languages = ["en", "fr", "de", "it"];

    /// <summary>Installs the texts in every language of the shop.</summary>
    public virtual async Task Install()
    {
        foreach (var language in await languageService.GetAllLanguages(true))
            await Install(language);
    }

    /// <summary>Installs the texts in <paramref name="language" />: its own, or English's.</summary>
    public virtual async Task Install(Language language)
    {
        ArgumentNullException.ThrowIfNull(language);
        await translationService.ImportResourcesFromXml(language, Xml(LanguageOf(language)));
    }

    /// <summary>
    ///     Removes the texts, from every language (GrandNode restarts once a plugin is uninstalled: its
    ///     cache of texts goes with it).
    /// </summary>
    public virtual async Task Uninstall()
    {
        foreach (var name in Pack("en").Keys.Select(name => name.ToLowerInvariant()))
            await resources.DeleteManyAsync(resource => resource.Name == name);
    }

    /// <summary>The language file of <paramref name="code" /> (en, fr, de, it), as embedded.</summary>
    public static string Xml(string code)
    {
        var name = $"{typeof(PluginTexts).Assembly.GetName().Name}.Localization.{code}.xml";
        using var stream = typeof(PluginTexts).Assembly.GetManifestResourceStream(name)
                           ?? throw new InvalidOperationException($"No texts in {code}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>The texts of the language <paramref name="code" /> (en, fr, de, it), by their resource's name.</summary>
    public static IReadOnlyDictionary<string, string> Pack(string code)
    {
        var document = XDocument.Parse(Xml(code));
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var resource in document.Root!.Elements("Resource"))
            texts[(string)resource.Attribute("Name")!] = (string?)resource.Element("Value") ?? "";
        return texts;
    }

    /// <summary>The texts' language of <paramref name="language" />: by its two-letter code (de for de-CH), English otherwise.</summary>
    public static string LanguageOf(Language language)
    {
        ArgumentNullException.ThrowIfNull(language);
        var code = (string.IsNullOrEmpty(language.UniqueSeoCode) ? language.LanguageCulture?.Split('-')[0] : language.UniqueSeoCode)
            ?.ToLowerInvariant();
        return code is not null && Languages.Contains(code) ? code : "en";
    }
}
