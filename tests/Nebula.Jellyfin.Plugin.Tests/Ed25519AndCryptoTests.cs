using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nebula.Jellyfin.Plugin.Crypto;
using Xunit;

namespace Nebula.Jellyfin.Plugin.Tests;

public class Ed25519AndCryptoTests
{
    // RFC 8032 Section 7.1 TEST 1 (empty message)
    [Fact]
    public void Ed25519_Rfc8032_Test1_ValidatesAndRejectsTampered()
    {
        var pk = Convert.FromHexString("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a");
        var sig = Convert.FromHexString(
            "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e06522490155" +
            "5fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b");

        Assert.True(Ed25519.Verify(pk, ReadOnlySpan<byte>.Empty, sig));

        var tamperedSig = (byte[])sig.Clone();
        tamperedSig[0] ^= 0x01;
        Assert.False(Ed25519.Verify(pk, ReadOnlySpan<byte>.Empty, tamperedSig));
        Assert.False(Ed25519.Verify(pk, "x"u8, sig));
    }

    // RFC 8032 Section 7.1 TEST 3 ("af82")
    [Fact]
    public void Ed25519_Rfc8032_Test3_Validates()
    {
        var pk = Convert.FromHexString("fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025");
        var msg = Convert.FromHexString("af82");
        var sig = Convert.FromHexString(
            "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac" +
            "18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a");

        Assert.True(Ed25519.Verify(pk, msg, sig));
    }

    [Fact]
    public void NormalizeCode_NormalizesAmbiguousCharacters()
    {
        var normalized = NebulaCrypto.NormalizeCode("018ab-cde f");
        Assert.Equal("OIBABCDEF", normalized);
    }

    [Fact]
    public void OpenBoxAndUnpack_Roundtrip_SucceedsAndRejectsTamper()
    {
        var secret = Encoding.UTF8.GetBytes("test-data-key-32-bytes-long-1234");
        var (enc, mac) = NebulaCrypto.Derive(secret);

        var json = Encoding.UTF8.GetBytes("{\"hello\":\"nebula\",\"n\":42}");
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(json, 0, json.Length);
            }

            compressed = ms.ToArray();
        }

        var plain = new byte[4 + compressed.Length + 5];
        BinaryPrimitives.WriteUInt32BigEndian(plain.AsSpan(0, 4), (uint)compressed.Length);
        compressed.CopyTo(plain, 4);

        var iv = RandomNumberGenerator.GetBytes(16);
        var cipher = NebulaCrypto.Aes128CtrTransform(enc, iv, plain);
        var tag = NebulaCrypto.HmacSha256(mac, iv, cipher)[..16];

        var box = new byte[16 + cipher.Length + 16];
        iv.CopyTo(box, 0);
        cipher.CopyTo(box, 16);
        tag.CopyTo(box, 16 + cipher.Length);

        var opened = NebulaCrypto.OpenBox(enc, mac, box);
        using var doc = NebulaCrypto.Unpack(opened);
        Assert.Equal("nebula", doc.RootElement.GetProperty("hello").GetString());
        Assert.Equal(42, doc.RootElement.GetProperty("n").GetInt32());

        box[^1] ^= 0xFF;
        Assert.Throws<CryptographicException>(() => NebulaCrypto.OpenBox(enc, mac, box));
    }

    [Fact]
    public void DecryptLink_PassesThroughPlainHttpAndNebulaUrls()
    {
        const string httpUrl = "https://1fichier.com/?abc123XYZ";
        const string nebulaUrl = "nebula://1ec2a75d0b81b7";
        Assert.Equal(httpUrl, NebulaCrypto.DecryptLink(httpUrl));
        Assert.Equal(nebulaUrl, NebulaCrypto.DecryptLink(nebulaUrl));
    }
}
