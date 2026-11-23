using Grand.Infrastructure;
using Grand.Infrastructure.Plugins;
using Payments.Sattleme.Tests.Support;
using Sattleme.Grand.Pins;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace Payments.Sattleme.Tests;

/// <summary>
///     The plugin as it ships: its archive holds exactly its files, in the shape GrandNode's upload takes;
///     its assemblies are of its own names with every embedded type under the prefix (never
///     Sattleme.Checkout.dll nor NBitcoin.Secp256k1.dll: GrandNode loads every plugin's assemblies into
///     one context, where another plugin's copy of those, of another version, would be the one used);
///     and the pinned copies it is built from are unchanged.
/// </summary>
[TestClass]
public sealed class PackageTests
{
    /// <summary>The assemblies of the archive: the plugin's, and the SDK, NBitcoin.Secp256k1 and the QR code generator under its names.</summary>
    private static readonly string[] _assemblyFiles =
    [
        "Payments.Sattleme.dll",
        "Payments.Sattleme.Sdk.dll",
        "Payments.Sattleme.Secp256k1.dll",
        "Payments.Sattleme.QrCode.dll"
    ];

    private static readonly string[] _embedded = ["Payments.Sattleme.Sdk", "Payments.Sattleme.Secp256k1", "Payments.Sattleme.QrCode"];

    /// <summary>Names no assembly of the plugin may have, nor reference: the original packages'.</summary>
    private static readonly string[] _foreign = ["Sattleme.Checkout", "NBitcoin.Secp256k1", "NBitcoin", "Net.Codecrete.QrCodeGenerator"];

    private static IEnumerable<Assembly> Loaded()
    {
        yield return typeof(SattlemePaymentProvider).Assembly;
        yield return typeof(GrandSattleme.Sattleme.Checkout.SattlemeClient).Assembly;
        yield return typeof(GrandSattleme.NBitcoin.Secp256k1.ECPrivKey).Assembly;
        yield return typeof(GrandSattleme.Net.Codecrete.QrCodeGenerator.QrCode).Assembly;
    }

    private static IEnumerable<(string Name, MetadataReader Reader, PEReader Pe)> Assemblies()
    {
        foreach (var name in _assemblyFiles)
        {
            var pe = new PEReader(File.OpenRead(Path.Combine(Repository.PackageFolder, name)));
            yield return (name, pe.GetMetadataReader(), pe);
        }
    }

    [TestMethod]
    public void The_pinned_copies_are_unchanged()
    {
        foreach (var pin in Pins.All)
            Assert.HasCount(0, Pins.Check(Repository.Root, pin), pin.Name);
    }

    [TestMethod]
    public void The_SDK_is_pinned_from_its_repository_at_a_commit()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Repository.File("sdk", "PIN.json")));
        var pin = document.RootElement;
        Assert.AreEqual("https://github.com/sattleme/checkout-dotnet", pin.GetProperty("repository").GetString());
        Assert.MatchesRegex("^[0-9a-f]{40}$", pin.GetProperty("commit").GetString()!);
        Assert.AreEqual("1.0.0", pin.GetProperty("version").GetString());
        Assert.IsTrue(pin.GetProperty("files").EnumerateObject().Count() > 40);
    }

    [TestMethod]
    public void The_archive_holds_one_folder_with_the_plugin_s_files_only()
    {
        Assert.IsTrue(File.Exists(Repository.Archive), Repository.Archive);
        using var archive = ZipFile.OpenRead(Repository.Archive);
        var files = archive.Entries.Where(entry => entry.Name.Length > 0).Select(entry => entry.FullName).Order(StringComparer.Ordinal).ToList();

        var expected = _assemblyFiles.Select(name => "Payments.Sattleme/" + name)
            .Concat(["Payments.Sattleme/logo.png", "Payments.Sattleme/Content/pay.js", "Payments.Sattleme/Content/pay.css"])
            .Concat(new[] { "LICENSE", "Sattleme.Checkout.LICENSE", "NBitcoin.Secp256k1.LICENSE", "QrCodeGenerator.LICENSE" }
                .Select(name => "Payments.Sattleme/licenses/" + name))
            .Order(StringComparer.Ordinal).ToList();
        CollectionAssert.AreEqual(expected, files);
        Assert.IsFalse(files.Any(file => file.EndsWith("/Sattleme.Checkout.dll", StringComparison.Ordinal)
                                         || file.EndsWith("/NBitcoin.Secp256k1.dll", StringComparison.Ordinal)));
        Assert.IsFalse(files.Any(file => file.EndsWith(".pdb", StringComparison.Ordinal) || file.EndsWith(".deps.json", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void The_archive_is_in_the_shape_GrandNode_s_upload_takes()
    {
        // PluginController.Upload: exactly one root directory entry (one '/', at its end); the first
        // assembly whose PluginInfo names GrandNode's version is the plugin's, its folder the plugin's.
        using var archive = ZipFile.OpenRead(Repository.Archive);
        var roots = archive.Entries.Where(entry => entry.FullName.Count(ch => ch == '/') == 1 && entry.FullName.EndsWith('/')).ToList();
        Assert.HasCount(1, roots);
        Assert.AreEqual("Payments.Sattleme/", roots[0].FullName);
        Assert.AreEqual("Payments.Sattleme/Payments.Sattleme.dll", archive.Entries.First(entry => entry.FullName.Contains(".dll", StringComparison.Ordinal)).FullName,
            "the plugin's assembly first: the upload loads the archive's assemblies in its order until it finds the plugin");
        Assert.IsTrue(archive.Entries.All(entry => entry.FullName.StartsWith("Payments.Sattleme/", StringComparison.Ordinal)));
        Assert.IsTrue(archive.Entries.All(entry => !entry.FullName.Contains('\\', StringComparison.Ordinal) && !entry.FullName.Contains("..", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void The_archive_is_the_same_for_the_same_build()
    {
        using var archive = ZipFile.OpenRead(Repository.Archive);
        Assert.IsTrue(archive.Entries.All(entry => entry.LastWriteTime == new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
    }

    [TestMethod]
    public void The_archive_s_files_are_those_the_tests_run()
    {
        using var archive = ZipFile.OpenRead(Repository.Archive);
        foreach (var name in _assemblyFiles)
        {
            using var stream = archive.GetEntry("Payments.Sattleme/" + name)!.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var loaded = Loaded().Single(assembly => assembly.GetName().Name + ".dll" == name);
            Assert.AreEqual(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(loaded.Location))), Convert.ToHexString(SHA256.HashData(buffer.ToArray())), name);
        }

        foreach (var (entry, file) in new[] { ("logo.png", "logo.png"), ("Content/pay.js", "Content/pay.js"), ("Content/pay.css", "Content/pay.css") })
        {
            using var stream = archive.GetEntry("Payments.Sattleme/" + entry)!.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(Repository.Plugin, file)), buffer.ToArray(), entry);
        }
    }

    [TestMethod]
    public void The_plugin_describes_version_1_0_0_for_GrandNode_2_4()
    {
        var info = typeof(SattlemePaymentProvider).Assembly.GetCustomAttribute<PluginInfoAttribute>()!;

        Assert.AreEqual(SattlemeDefaults.ProviderSystemName, info.SystemName);
        Assert.AreEqual("1.0.0", info.Version);
        Assert.AreEqual(GrandVersion.SupportedPluginVersion, info.SupportedVersion, "GrandNode loads a plugin of its own version only");
        Assert.AreEqual("2.4", info.SupportedVersion);
        Assert.AreEqual("Payment methods", info.Group);
        var authors = XDocument.Load(Repository.File("Directory.Build.props")).Descendants("Authors").Single().Value;
        Assert.AreEqual(authors, info.Author, "the author metadata: the name alone");
        Assert.AreEqual("1.0.0", Repository.Version);
        Assert.AreEqual("1.0.0", typeof(SattlemePaymentProvider).Assembly.GetName().Version!.ToString(3));
    }

    [TestMethod]
    public void No_assembly_has_or_references_the_names_of_the_original_packages()
    {
        foreach (var (name, reader, pe) in Assemblies())
            using (pe)
            {
                Assert.AreEqual(name, reader.GetString(reader.GetAssemblyDefinition().Name) + ".dll");
                var references = reader.AssemblyReferences.Select(handle => reader.GetString(reader.GetAssemblyReference(handle).Name)).ToList();
                Assert.HasCount(0, references.Intersect(_foreign), name);
                Assert.IsTrue(references.Where(reference => reference.StartsWith("Payments.", StringComparison.Ordinal)).All(_embedded.Contains), name);
            }
    }

    [TestMethod]
    public void Every_type_of_the_embedded_assemblies_is_under_the_prefix()
    {
        foreach (var (name, reader, pe) in Assemblies())
            using (pe)
            {
                if (name == "Payments.Sattleme.dll")
                    continue;
                foreach (var handle in reader.TypeDefinitions)
                {
                    var type = reader.GetTypeDefinition(handle);
                    var space = reader.GetString(type.Namespace);
                    var typeName = reader.GetString(type.Name);
                    if (!type.GetDeclaringType().IsNil || typeName == "<Module>" || typeName.StartsWith('<'))
                        continue;
                    var isPublic = (type.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.Public;
                    // The compiler's own attributes (Nullable…, Embedded): internal, one per assembly.
                    if (!isPublic && space is "Microsoft.CodeAnalysis" or "System.Runtime.CompilerServices" or "System.Diagnostics.CodeAnalysis")
                        continue;
                    Assert.StartsWith("GrandSattleme.", space, $"{name}: {space}.{typeName}");
                }
            }
    }

    [TestMethod]
    public void The_plugin_reaches_the_SDK_through_the_prefixed_names_only()
    {
        var referenced = typeof(SattlemePaymentProvider).Assembly.GetReferencedAssemblies().Select(reference => reference.Name ?? "").ToList();

        Assert.Contains("Payments.Sattleme.Sdk", referenced);
        Assert.Contains("Payments.Sattleme.QrCode", referenced);
        Assert.HasCount(0, referenced.Intersect(_foreign));
        Assert.AreEqual("Payments.Sattleme.Sdk", typeof(GrandSattleme.Sattleme.Checkout.SattlemeClient).Assembly.GetName().Name);
    }

    [TestMethod]
    public void The_plugin_ships_none_of_GrandNode_s_assemblies()
    {
        var folder = Directory.GetFiles(Repository.PackageFolder, "*.dll").Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        CollectionAssert.AreEqual(_assemblyFiles.Order(StringComparer.Ordinal).ToList(), folder);
        var references = typeof(SattlemePaymentProvider).Assembly.GetReferencedAssemblies().Select(reference => reference.Name!).ToList();
        Assert.IsTrue(references.Any(reference => reference.StartsWith("Grand.", StringComparison.Ordinal)), "built against GrandNode");
    }
}
