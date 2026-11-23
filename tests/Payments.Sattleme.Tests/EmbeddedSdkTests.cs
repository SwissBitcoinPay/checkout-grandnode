using GrandSattleme.Sattleme.Checkout;
using GrandSattleme.Sattleme.Checkout.Internal;
using GrandSattleme.Sattleme.Checkout.Internal.Crypto;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Payments.Sattleme.Services;
using Payments.Sattleme.Tests.Support;
using System.Text.Json;

namespace Payments.Sattleme.Tests;

/// <summary>
///     The SDK as the plugin ships it (its sources compiled under the plugin's names, NBitcoin.Secp256k1
///     with them), against the SDK's own conformance vectors that touch the cryptography: integration
///     keys, BIP-340 signatures, NIP-44 encryption. And the real client, made by the plugin, without the
///     network.
/// </summary>
[TestClass]
public sealed class EmbeddedSdkTests
{
    private static byte[] Hex(string hex)
    {
        return Convert.FromHexString(hex);
    }

    private static JsonElement Vectors(params string[] path)
    {
        return JsonDocument.Parse(File.ReadAllText(Repository.File(["sdk", .. path]))).RootElement;
    }

    [TestMethod]
    public void Reads_the_integration_keys_of_the_specification()
    {
        var cases = Vectors("spec", "vectors", "integration-keys.json").GetProperty("cases").EnumerateArray().ToList();
        Assert.IsTrue(cases.Count > 10);
        foreach (var vector in cases)
        {
            var name = vector.GetProperty("name").GetString() ?? "";
            var key = vector.GetProperty("key").ValueKind == JsonValueKind.String ? vector.GetProperty("key").GetString() : null;
            var expected = vector.GetProperty("expected");
            if (expected.TryGetProperty("error", out var error))
            {
                var thrown = Assert.Throws<SattlemeException>(() => IntegrationKey.Parse(key), name);
                Assert.AreEqual(error.GetString(), thrown.Code, name);
                continue;
            }

            var parsed = IntegrationKey.Parse(key);
            Assert.AreEqual(expected.GetProperty("teamPublicKey").GetString(), parsed.TeamPublicKey, name);
            Assert.AreEqual(expected.GetProperty("integrationKey").GetString(), Convert.ToHexStringLower(parsed.Key), name);
            CollectionAssert.AreEqual(expected.GetProperty("relays").EnumerateArray().Select(relay => relay.GetString()).ToArray(), parsed.Relays.ToArray(), name);
        }
    }

    [TestMethod]
    public void Signs_and_verifies_as_BIP_340_says()
    {
        var rows = File.ReadAllLines(Repository.File("sdk", "tests", "Sattleme.Checkout.Tests", "Vectors", "bip340", "test-vectors.csv"))
            .Skip(1).Where(line => line.Length > 0).Select(line => line.Split(',')).ToList();
        Assert.HasCount(19, rows);
        // An event's id, the only message the SDK signs or verifies, is 32 bytes: the vectors of other lengths are left out, as the SDK's own tests do.
        var cases = rows.Where(row => row[4].Length == 64).ToList();
        Assert.HasCount(15, cases);
        foreach (var row in cases)
        {
            var secret = row[1].ToLowerInvariant();
            var publicKey = row[2].ToLowerInvariant();
            var aux = row[3].ToLowerInvariant();
            var message = row[4].ToLowerInvariant();
            var signature = row[5].ToLowerInvariant();
            var valid = row[6] == "TRUE";
            if (secret.Length > 0)
            {
                Assert.AreEqual(publicKey, Secp256k1.PublicKeyOf(Hex(secret)), row[0]);
                Assert.AreEqual(signature, Convert.ToHexStringLower(Secp256k1.Sign(Hex(message), Hex(secret), Hex(aux))), row[0]);
            }

            Assert.AreEqual(valid, Secp256k1.Verify(signature, message, publicKey), row[0]);
        }
    }

    [TestMethod]
    public void Encrypts_and_decrypts_as_NIP_44_says()
    {
        // The app's copy of the official vectors (github.com/paulmillr/nip44), as the SDK's own tests read it.
        var vectors = Vectors("spec", "vectors", "nip44", "nip44.vectors.json");
        var count = 0;
        foreach (var vector in vectors.GetProperty("get_conversation_key").EnumerateArray())
        {
            Assert.AreEqual(vector.GetProperty("conversation_key").GetString(),
                Convert.ToHexStringLower(Nip44.ConversationKey(Hex(vector.GetProperty("sec1").GetString()!), vector.GetProperty("pub2").GetString()!)));
            count++;
        }

        var messageKeys = vectors.GetProperty("get_message_keys");
        foreach (var vector in messageKeys.GetProperty("keys").EnumerateArray())
        {
            var (chachaKey, chachaNonce, hmacKey) = Nip44.MessageKeys(Hex(messageKeys.GetProperty("conversation_key").GetString()!),
                Hex(vector.GetProperty("nonce").GetString()!));
            Assert.AreEqual(vector.GetProperty("chacha_key").GetString(), Convert.ToHexStringLower(chachaKey));
            Assert.AreEqual(vector.GetProperty("chacha_nonce").GetString(), Convert.ToHexStringLower(chachaNonce));
            Assert.AreEqual(vector.GetProperty("hmac_key").GetString(), Convert.ToHexStringLower(hmacKey));
            count++;
        }

        foreach (var pair in vectors.GetProperty("calc_padded_len").EnumerateArray())
        {
            Assert.AreEqual(pair[1].GetInt32(), Nip44.PaddedLength(pair[0].GetInt32()));
            count++;
        }

        foreach (var vector in vectors.GetProperty("encrypt_decrypt").EnumerateArray())
        {
            var key = Hex(vector.GetProperty("conversation_key").GetString()!);
            Assert.AreEqual(vector.GetProperty("payload").GetString(),
                Nip44.EncryptWithNonce(vector.GetProperty("plaintext").GetString()!, key, Hex(vector.GetProperty("nonce").GetString()!)));
            Assert.AreEqual(vector.GetProperty("plaintext").GetString(), Nip44.Decrypt(vector.GetProperty("payload").GetString()!, key));
            count++;
        }

        foreach (var vector in vectors.GetProperty("invalid_get_conversation_key").EnumerateArray())
        {
            Assert.Throws<ArgumentException>(() => Nip44.ConversationKey(Hex(vector.GetProperty("sec1").GetString()!), vector.GetProperty("pub2").GetString()!),
                vector.GetProperty("note").GetString() ?? "");
            count++;
        }

        foreach (var vector in vectors.GetProperty("invalid_decrypt").EnumerateArray())
        {
            var error = Assert.Throws<Exception>(() => Nip44.Decrypt(vector.GetProperty("payload").GetString()!, Hex(vector.GetProperty("conversation_key").GetString()!)));
            Assert.IsTrue(error is FormatException or UnknownNip44VersionException, vector.GetProperty("note").GetString());
            count++;
        }

        Assert.IsTrue(count > 100);
    }

    [TestMethod]
    public void The_real_client_refuses_what_is_not_an_integration_key()
    {
        var gateway = new SattlemeGateway(NullLoggerFactory.Instance);

        Assert.Throws<InvalidKeyException>(() => gateway.ClientOf(""));
        Assert.Throws<InvalidKeyException>(() => gateway.ClientOf("sattleme_ck_damaged"));
        Assert.Throws<InvalidKeyException>(() => gateway.ClientOf(SdkData.Key.Replace("qEVej", "qEVe", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void The_real_client_is_made_once_per_key_without_the_network_and_never_shows_the_key()
    {
        var gateway = new SattlemeGateway(NullLoggerFactory.Instance);
        var client = gateway.ClientOf(SdkData.Key);

        Assert.AreSame(client, gateway.ClientOf(SdkData.Key));
        Assert.AreNotSame(client, gateway.ClientOf(SdkData.OtherKey));
        Assert.DoesNotContain(SdkData.Key, client.ToString()!);
        Assert.DoesNotContain(SdkData.Key[12..40], client.ToString()!);
    }

    [TestMethod]
    public void The_SDK_logs_through_GrandNode_s_logging()
    {
        var sink = new LogSink();
        using var factory = LoggerFactory.Create(logging => logging.AddProvider(sink));
        var gateway = new SattlemeGateway(factory);
        _ = gateway.ClientOf(SdkData.Key);

        Assert.DoesNotContain(SdkData.Key[12..40], sink.All());
    }
}
