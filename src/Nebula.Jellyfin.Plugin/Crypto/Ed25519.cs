using System.Numerics;
using System.Security.Cryptography;

namespace Nebula.Jellyfin.Plugin.Crypto;

/// <summary>
/// Verificador RFC 8032 Ed25519 en C# puro (sin dependencias externas).
/// </summary>
public static class Ed25519
{
    private static readonly BigInteger P = (BigInteger.One << 255) - 19;
    private static readonly BigInteger L = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493");
    private static readonly BigInteger D = Mod(
        BigInteger.Parse("-121665") * ModInverse(BigInteger.Parse("121666"), P),
        P);
    private static readonly BigInteger TwoD = Mod(2 * D, P);
    private static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) / 4, P);
    private static readonly BigInteger PMinus5Div8 = (P - 5) / 8;

    private static readonly Point BasePoint = InitBasePoint();

    private readonly record struct Point(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T);

    private static Point InitBasePoint()
    {
        var y = Mod(4 * ModInverse(5, P), P);
        var yBytes = ToLittleEndian32(y);
        // x de B es par (bit 0 = 0), así que el bit de signo ya es 0.
        if (!TryDecompress(yBytes, out var b))
        {
            throw new InvalidOperationException("No se pudo inicializar el punto base Ed25519.");
        }

        return b;
    }

    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != 32 || signature.Length != 64)
        {
            return false;
        }

        if (!TryDecompress(publicKey, out var aPoint))
        {
            return false;
        }

        var rBytes = signature[..32];
        if (!TryDecompress(rBytes, out var rPoint))
        {
            return false;
        }

        var s = FromLittleEndian(signature[32..64]);
        if (s >= L)
        {
            return false;
        }

        var digestInput = new byte[32 + 32 + message.Length];
        rBytes.CopyTo(digestInput);
        publicKey.CopyTo(digestInput.AsSpan(32));
        message.CopyTo(digestInput.AsSpan(64));

        var h = SHA512.HashData(digestInput);
        var k = FromLittleEndian(h) % L;

        var lhs = ScalarMul(BasePoint, s);
        var rhs = Add(rPoint, ScalarMul(aPoint, k));
        return PointsEqual(lhs, rhs);
    }

    private static bool TryDecompress(ReadOnlySpan<byte> encoded, out Point point)
    {
        point = default;
        if (encoded.Length != 32)
        {
            return false;
        }

        var sign = (encoded[31] >> 7) & 1;
        Span<byte> copy = stackalloc byte[32];
        encoded.CopyTo(copy);
        copy[31] &= 0x7F;

        var y = FromLittleEndian(copy);
        if (y >= P)
        {
            return false;
        }

        var y2 = Mod(y * y, P);
        var u = Mod(y2 - 1, P);
        var v = Mod(D * y2 + 1, P);

        var v3 = Mod(BigInteger.ModPow(v, 3, P), P);
        var v7 = Mod(v3 * v3 * v, P);
        var uv7 = Mod(u * v7, P);
        var x = Mod(u * v3 * BigInteger.ModPow(uv7, PMinus5Div8, P), P);

        var vx2 = Mod(v * x * x, P);
        if (vx2 != u)
        {
            if (vx2 == Mod(-u, P))
            {
                x = Mod(x * SqrtM1, P);
                vx2 = Mod(v * x * x, P);
            }

            if (vx2 != u)
            {
                return false;
            }
        }

        if (x.IsZero && sign == 1)
        {
            return false;
        }

        if ((x.IsEven ? 0 : 1) != sign)
        {
            x = P - x;
        }

        point = new Point(x, y, BigInteger.One, Mod(x * y, P));
        return true;
    }

    private static Point Add(in Point p1, in Point p2)
    {
        var a = Mod((p1.Y - p1.X) * (p2.Y - p2.X), P);
        var b = Mod((p1.Y + p1.X) * (p2.Y + p2.X), P);
        var c = Mod(p1.T * TwoD * p2.T, P);
        var d = Mod(2 * p1.Z * p2.Z, P);

        var e = Mod(b - a, P);
        var f = Mod(d - c, P);
        var g = Mod(d + c, P);
        var h = Mod(b + a, P);

        return new Point(
            Mod(e * f, P),
            Mod(g * h, P),
            Mod(f * g, P),
            Mod(e * h, P));
    }

    private static Point ScalarMul(Point p, BigInteger scalar)
    {
        var acc = new Point(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);
        while (scalar > BigInteger.Zero)
        {
            if (!scalar.IsEven)
            {
                acc = Add(acc, p);
            }

            p = Add(p, p);
            scalar >>= 1;
        }

        return acc;
    }

    private static bool PointsEqual(in Point p1, in Point p2)
    {
        var xEq = Mod(p1.X * p2.Z - p2.X * p1.Z, P).IsZero;
        var yEq = Mod(p1.Y * p2.Z - p2.Y * p1.Z, P).IsZero;
        return xEq && yEq;
    }

    private static BigInteger FromLittleEndian(ReadOnlySpan<byte> bytes)
        => new(bytes, isUnsigned: true, isBigEndian: false);

    private static byte[] ToLittleEndian32(BigInteger value)
    {
        var raw = value.ToByteArray(isUnsigned: true, isBigEndian: false);
        if (raw.Length == 32)
        {
            return raw;
        }

        var outBytes = new byte[32];
        Array.Copy(raw, outBytes, Math.Min(raw.Length, 32));
        return outBytes;
    }

    private static BigInteger Mod(BigInteger a, BigInteger m)
    {
        var r = a % m;
        return r.Sign < 0 ? r + m : r;
    }

    private static BigInteger ModInverse(BigInteger a, BigInteger m)
        => BigInteger.ModPow(Mod(a, m), m - 2, m);
}
