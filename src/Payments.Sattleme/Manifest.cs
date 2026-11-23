using Grand.Infrastructure.Plugins;
using Payments.Sattleme;

// SupportedVersion is stated (GrandNode resolves it from Grand.Infrastructure's version otherwise):
// the admin's upload of an archive reads it from the attribute itself (PluginController.Upload).
[assembly: PluginInfo(
    FriendlyName = "Bitcoin (sattle.me)",
    Group = "Payment methods",
    SystemName = SattlemeDefaults.ProviderSystemName,
    Author = "sattle.me",
    SupportedVersion = "2.4",
    Version = "1.0.0")]
