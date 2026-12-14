using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nebula.Jellyfin.Plugin.Crypto;

/// <summary>
/// Primitivas criptográficas y descifrado de enlaces del catálogo Nebula.
/// </summary>
public static class NebulaCrypto
{
    public const string DefaultFingerprint = "ccaac3cf9cef6032";
    public const int MaxUnpackBytes = 512 * 1024 * 1024;
    private const string Base32Chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private static readonly byte[] LegacyAesMaterial =
        Convert.FromBase64String("hTh8uRnL5bX8PZC6Tc3t46nVDFfBpB6Tjw3qazQThpexpg8bLdimevNHj5vJR0nP");

    public static byte[] HmacSha256(byte[] key, params byte[][] parts)
    {
        using var hmac = new HMACSHA256(key);
        using var ms = new MemoryStream();
        foreach (var part in parts)
        {
            ms.Write(part, 0, part.Length);
        }

        return hmac.ComputeHash(ms.ToArray());
    }

    public static (byte[] EncKey, byte[] MacKey) Derive(byte[] key)
    {
        var enc = HmacSha256(key, Encoding.ASCII.GetBytes("nbx/enc"))[..16];
        var mac = HmacSha256(key, Encoding.ASCII.GetBytes("nbx/mac"));
        return (enc, mac);
    }

    public static byte[] OpenBox(byte[] encKey, byte[] macKey, ReadOnlySpan<byte> box)
    {
        if (box.Length < 32)
        {
            throw new InvalidDataException("Objeto cifrado demasiado corto.");
        }

        var iv = box[..16];
        var ciphertext = box[16..^16];
        var tag = box[^16..];

        var computed = HmacSha256(macKey, iv.ToArray(), ciphertext.ToArray());
        if (!CryptographicOperations.FixedTimeEquals(computed.AsSpan(0, 16), tag))
        {
            throw new CryptographicException("Objeto dañado o clave incorrecta (HMAC inválido).");
        }

        return Aes128CtrTransform(encKey, iv, ciphertext);
    }

    public static byte[] Aes128CtrTransform(byte[] key16, ReadOnlySpan<byte> iv16, ReadOnlySpan<byte> input)
    {
        if (key16.Length != 16 || iv16.Length != 16)
        {
            throw new ArgumentException("AES-128-CTR requiere clave e IV de 16 bytes.");
        }

        using var aes = Aes.Create();
        aes.Key = key16;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var encryptor = aes.CreateEncryptor();

        var counter = iv16.ToArray();
        var keystream = new byte[16];
        var output = new byte[input.Length];

        var offset = 0;
        while (offset < input.Length)
        {
            encryptor.TransformBlock(counter, 0, 16, keystream, 0);
            var blockLen = Math.Min(16, input.Length - offset);
            for (var i = 0; i < blockLen; i++)
            {
                output[offset + i] = (byte)(input[offset + i] ^ keystream[i]);
            }

            offset += blockLen;
            IncrementBigEndian128(counter);
        }

        return output;
    }

    private static void IncrementBigEndian128(byte[] counter)
    {
        for (var i = 15; i >= 0; i--)
        {
            if (++counter[i] != 0)
            {
                break;
            }
        }
    }

    public static JsonDocument Unpack(ReadOnlySpan<byte> plain)
    {
        if (plain.Length < 4)
        {
            throw new InvalidDataException("Objeto descomprimible inválido.");
        }

        var length = BinaryPrimitives.ReadUInt32BigEndian(plain[..4]);
        if (length > plain.Length - 4)
        {
            throw new InvalidDataException("Longitud declarada mayor que los datos.");
        }

        var compressed = plain.Slice(4, (int)length).ToArray();
        using var inputStream = new MemoryStream(compressed);
        using var zlib = new ZLibStream(inputStream, CompressionMode.Decompress);
        using var outStream = new MemoryStream();

        var buffer = new byte[65536];
        int read;
        while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (outStream.Length + read > MaxUnpackBytes)
            {
                throw new InvalidDataException("Objeto descomprimido excede el límite permitido.");
            }

            outStream.Write(buffer, 0, read);
        }

        return JsonDocument.Parse(outStream.ToArray());
    }

    public static string NormalizeCode(string? code)
    {
        var clean = (code ?? string.Empty).Trim().ToUpperInvariant()
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);
        return clean
            .Replace('0', 'O')
            .Replace('1', 'I')
            .Replace('8', 'B');
    }

    public static bool IsValidBase32Code(string normalized)
    {
        return normalized.Length == 20 && normalized.All(c => Base32Chars.Contains(c));
    }

    public static (string SlotId, byte[] EncKey, byte[] MacKey) SlotKeys(string code)
    {
        var raw = Encoding.UTF8.GetBytes(NormalizeCode(code));
        var slotBytes = HmacSha256(raw, Encoding.ASCII.GetBytes("nbx/slot-id"))[..6];
        var slotId = Convert.ToHexString(slotBytes).ToLowerInvariant();
        var slotSecret = HmacSha256(raw, Encoding.ASCII.GetBytes("nbx/slot-key"));
        var (enc, mac) = Derive(slotSecret);
        return (slotId, enc, mac);
    }

    public static JsonDocument VerifyManifest(byte[] rawManifest, string expectedFingerprint = DefaultFingerprint)
    {
        using var outerDoc = JsonDocument.Parse(rawManifest);
        var root = outerDoc.RootElement;

        var payload = Convert.FromBase64String(root.GetProperty("p").GetString() ?? throw new InvalidDataException("Falta 'p'."));
        var signature = Convert.FromBase64String(root.GetProperty("s").GetString() ?? throw new InvalidDataException("Falta 's'."));
        var publicKey = Convert.FromBase64String(root.GetProperty("k").GetString() ?? throw new InvalidDataException("Falta 'k'."));

        var fpr = Convert.ToHexString(SHA256.HashData(publicKey)[..8]).ToLowerInvariant();
        if (!string.Equals(fpr, expectedFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new CryptographicException($"El manifiesto no pertenece al catálogo esperado ({fpr}).");
        }

        if (!Ed25519.Verify(publicKey, payload, signature))
        {
            throw new CryptographicException("Firma Ed25519 del manifiesto inválida.");
        }

        return JsonDocument.Parse(payload);
    }

    public static string Sha256HexPrefix(byte[] data, int byteCount)
    {
        var digest = SHA256.HashData(data);
        return Convert.ToHexString(digest.AsSpan(0, byteCount)).ToLowerInvariant();
    }

    /// <summary>
    /// Descifra un enlace (o lo devuelve tal cual si ya empieza por http).
    /// </summary>
    public static string DecryptLink(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return string.Empty;
        }

        if (token.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            || token.StartsWith("nebula://", StringComparison.OrdinalIgnoreCase))
        {
            return token;
        }

        var normalized = token.Replace('-', '+').Replace('_', '/');
        var mod = normalized.Length % 4;
        if (mod > 0)
        {
            normalized = normalized.PadRight(normalized.Length + (4 - mod), '=');
        }

        var cipher = Convert.FromBase64String(normalized);
        var iv = LegacyAesMaterial[..16];
        var key = LegacyAesMaterial[16..];

        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var encryptor = aes.CreateEncryptor();

        // AES-256-OFB: cada bloque de keystream se obtiene cifrando el bloque de keystream anterior (iniciando en IV).
        var feedback = (byte[])iv.Clone();
        var plain = new byte[cipher.Length];
        var offset = 0;
        while (offset < cipher.Length)
        {
            encryptor.TransformBlock(feedback, 0, 16, feedback, 0);
            var blockLen = Math.Min(16, cipher.Length - offset);
            for (var i = 0; i < blockLen; i++)
            {
                plain[offset + i] = (byte)(cipher[offset + i] ^ feedback[i]);
            }

            offset += blockLen;
        }

        return Encoding.UTF8.GetString(plain);
    }
}
