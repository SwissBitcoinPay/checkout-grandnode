using GrandSattleme.Net.Codecrete.QrCodeGenerator;
using Payments.Sattleme.Services;
using Payments.Sattleme.Tests.Support;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Payments.Sattleme.Tests;

/// <summary>
///     What the pages are made of: the QR code drawn on the server from numbers alone, the views
///     encoding what they show and loading no script but the plugin's file, the key's field.
/// </summary>
[TestClass]
public sealed partial class PageSafetyTests
{
    private const string Uri = "bitcoin:bc1pmzfrwwndsqmk5yh69yjr5lfgfg4ev8c0tsc06e?amount=0.000245&lightning=lnbc245u1fake";

    [GeneratedRegex(@"M(\d+) (\d+)h(\d+)v1h-\3z")]
    private static partial Regex Runs();

    private static string View(params string[] path)
    {
        return File.ReadAllText(Path.Combine([Repository.Plugin, .. path]));
    }

    private static IEnumerable<string> Views()
    {
        return Directory.GetFiles(Repository.Plugin, "*.cshtml", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                           && !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Draws_the_QR_code_as_an_inline_SVG_of_the_payment_URI()
    {
        var svg = QrSvg.Of(Uri, "QR code")!;
        var document = XDocument.Parse(svg);
        var code = QrCode.EncodeText(Uri, QrCode.Ecc.Medium);
        var size = code.Size + (2 * QrSvg.QuietZone);

        Assert.AreEqual("svg", document.Root!.Name.LocalName);
        Assert.AreEqual($"0 0 {size} {size}", (string?)document.Root.Attribute("viewBox"));
        Assert.AreEqual("img", (string?)document.Root.Attribute("role"));
        // Every dark module, and nothing else, is covered by the path's runs.
        var path = (string)document.Root.Elements().Single(element => element.Name.LocalName == "path").Attribute("d")!;
        var dark = new HashSet<(int, int)>();
        foreach (Match run in Runs().Matches(path))
        {
            var x = int.Parse(run.Groups[1].Value, CultureInfo.InvariantCulture);
            var y = int.Parse(run.Groups[2].Value, CultureInfo.InvariantCulture);
            var width = int.Parse(run.Groups[3].Value, CultureInfo.InvariantCulture);
            for (var i = 0; i < width; i++)
                Assert.IsTrue(dark.Add((x + i - QrSvg.QuietZone, y - QrSvg.QuietZone)));
        }

        for (var y = 0; y < code.Size; y++)
            for (var x = 0; x < code.Size; x++)
                Assert.AreEqual(code.GetModule(x, y), dark.Contains((x, y)), $"({x}, {y})");
    }

    [TestMethod]
    public void The_QR_code_holds_nothing_but_numbers_and_its_label_encoded()
    {
        var svg = QrSvg.Of(Uri, "<script>alert(\"x\")</script> & co")!;

        Assert.DoesNotContain("<script", svg);
        Assert.Contains("aria-label=\"&lt;script&gt;alert(&quot;x&quot;)&lt;/script&gt; &amp; co\"", svg);
        Assert.DoesNotContain(Uri, svg, "the URI is drawn, never written");
        Assert.MatchesRegex("^[<>a-zA-Z0-9 =\"/:.#\\-]*$", Regex.Replace(svg, "aria-label=\"[^\"]*\"", ""));
    }

    [TestMethod]
    public void A_text_too_long_for_a_QR_code_gets_none()
    {
        Assert.IsNull(QrSvg.Of(new string('a', 5000), "QR code"));
    }

    [TestMethod]
    public void The_payment_page_loads_its_script_from_the_plugin_and_has_none_inline()
    {
        var page = View("Views", "SattlemePayment", "Pay.cshtml");

        var scripts = Regex.Matches(page, "<script[^>]*>").Select(match => match.Value).ToList();
        Assert.HasCount(1, scripts);
        Assert.Contains("asp-src=\"@(SattlemeDefaults.ContentPath)pay.js\"", scripts[0]);
        Assert.Contains("asp-location=\"Footer\"", scripts[0]);
        Assert.Contains("<script defer asp-location=\"Footer\" asp-src=\"@(SattlemeDefaults.ContentPath)pay.js\" asp-order=\"1000\"></script>", page,
            "an empty element: no code inline");
        Assert.DoesNotContain(" on", Regex.Replace(page, "\\s+", " ").Replace(" onchain", "", StringComparison.Ordinal)
            .Replace(" OnchainNote", "", StringComparison.Ordinal), "no event handler attribute");
        Assert.Contains("<meta name=\"robots\" content=\"noindex, nofollow\">", page);
        Assert.Contains("action=\"@Model.CheckUrl\"", page, "a button to check again without JavaScript");
        Assert.AreEqual(2, Regex.Count(page, Regex.Escape("@Html.AntiForgeryToken()")), "each form posts its token");
        Assert.StartsWith("/Plugins/Payments.Sattleme/", SattlemeDefaults.ContentPath, "served by the shop: no other host");
        var script = File.ReadAllText(Path.Combine(Repository.Plugin, "Content", "pay.js"));
        foreach (var unsafeThing in new[] { "http://", "https://", "innerHTML", "outerHTML", "eval(", "document.write", "new Function" })
            Assert.DoesNotContain(unsafeThing, script);
        var style = File.ReadAllText(Path.Combine(Repository.Plugin, "Content", "pay.css"));
        Assert.DoesNotContain("url(", style, "no request to another host");
    }

    [TestMethod]
    public void The_views_encode_what_they_show()
    {
        foreach (var file in Views())
        {
            var view = File.ReadAllText(file);
            var raw = Regex.Matches(view, @"Html\.Raw\(([^)]*)\)").Select(match => match.Groups[1].Value).ToList();
            Assert.IsTrue(raw.Count == 0 || raw.SequenceEqual(["Model.QrSvg"]), file + ": " + string.Join(", ", raw));
            Assert.DoesNotContain("IHtmlContent", view, file);
            Assert.DoesNotContain("HtmlString", view, file);
        }
    }

    [TestMethod]
    public void The_key_field_is_a_password_field_of_a_model_that_never_holds_the_saved_key()
    {
        var settings = View("Areas", "Admin", "Views", "Sattleme", "_Settings.cshtml");

        var field = Regex.Match(settings, "<input id=\"IntegrationKey\"[^>]*>").Value;
        Assert.Contains("type=\"password\"", field);
        Assert.Contains("autocomplete=\"new-password\"", field);
        Assert.DoesNotContain("value=", field);
        Assert.DoesNotContain("asp-for", field, "nothing binds a value to it");
        foreach (var name in new[] { "Admin", "Store" })
        {
            var page = View("Areas", name, "Views", "Sattleme", "Configure.cshtml");
            Assert.Contains("<form", page);
            Assert.Contains("method=\"post\"", page);
        }
    }

    [TestMethod]
    public void The_order_tabs_title_is_encoded_once()
    {
        // GrandNode's tab strip writes an item's text as HTML: the plugin encodes it.
        var tab = View("Views", "Shared", "Components", "SattlemeAdminOrder", "Default.cshtml");

        Assert.Contains("<tabstrip-item text=\"@System.Net.WebUtility.HtmlEncode(", tab);
    }

    [TestMethod]
    public void The_explorer_links_are_of_mempool_space_and_of_a_checked_address_or_transaction()
    {
        var tab = View("Views", "Shared", "Components", "SattlemeAdminOrder", "Default.cshtml");

        var links = Regex.Matches(tab, "href=\"([^\"]*)\"").Select(match => match.Groups[1].Value).ToList();
        Assert.IsTrue(links.Count >= 2);
        foreach (var link in links)
            Assert.StartsWith("https://mempool.space/", link);
        Assert.Contains("rel=\"noopener noreferrer\"", tab);
    }
}
