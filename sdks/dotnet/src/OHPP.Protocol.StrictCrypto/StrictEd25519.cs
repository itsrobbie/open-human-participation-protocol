using System.Numerics;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace OHPP.Protocol.StrictCrypto;

/// <summary>
/// Pure Ed25519 verification foundation for ST-05, backed only by
/// BouncyCastle.Cryptography 2.7.0 library operations. Enforces the ST-05
/// acceptance profile before the pure verification equation: 32-byte raw
/// public key and 64-byte signature, canonical S in [0, L), and canonical
/// full validation (non-identity prime-order points with canonical
/// re-encoding) for both public key A and signature point R. No custom
/// elliptic-curve math, no signing, no key generation and no credential
/// handling. A true result is cryptographic verification only; grants,
/// lifetimes and effects remain with callers.
/// </summary>
public static class StrictEd25519
{
    // L = 2^252 + 27742317777372353535851937790883648493 (RFC 8032 section 5.1).
    private static readonly BigInteger L =
        BigInteger.Parse("1000000000000000000000000000000014def9dea2f79cd65812631a5cf5d3ed",
            System.Globalization.NumberStyles.HexNumber);

    public static bool Verify(ReadOnlySpan<byte> publicKey32, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature64)
    {
        try
        {
            if (publicKey32.Length != 32 || signature64.Length != 64) return false;
            if (!CanonicalScalarS(signature64.Slice(32))) return false;
            if (!Ed25519.ValidatePublicKeyFull(publicKey32)) return false;
            if (!Ed25519.ValidatePublicKeyFull(signature64[..32])) return false;
            if (!ReencodesCanonically(publicKey32)) return false;
            if (!ReencodesCanonically(signature64[..32])) return false;
            return Ed25519.Verify(signature64, publicKey32, message);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool CanonicalScalarS(ReadOnlySpan<byte> sBytes)
    {
        // Little-endian unsigned S must satisfy 0 <= S < L.
        var s = new BigInteger(sBytes.ToArray().Concat(new byte[] { 0 }).ToArray());
        return s.Sign >= 0 && s < L;
    }

    private static bool ReencodesCanonically(ReadOnlySpan<byte> point32)
    {
        var point = Ed25519.ValidatePublicKeyFullExport(point32);
        var reencoded = new byte[32];
        Ed25519.EncodePublicPoint(point, reencoded.AsSpan());
        return reencoded.AsSpan().SequenceEqual(point32);
    }
}
