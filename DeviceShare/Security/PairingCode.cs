using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace DeviceShare.Security;

/// <summary>
/// The 6-digit code both computers show during pairing. Derived from both certificate fingerprints,
/// so a man-in-the-middle (who must present a different certificate to each side) produces
/// different codes on the two screens.
/// </summary>
public static class PairingCode
{
    /// <summary>Order-independent: Compute(a, b) == Compute(b, a).</summary>
    public static string Compute(string fingerprintA, string fingerprintB)
    {
        var a = Convert.FromHexString(fingerprintA);
        var b = Convert.FromHexString(fingerprintB);
        var (first, second) = a.AsSpan().SequenceCompareTo(b) <= 0 ? (a, b) : (b, a);

        var hash = SHA256.HashData([.. first, .. second]);
        var value = BinaryPrimitives.ReadUInt32BigEndian(hash) % 1_000_000;
        return value.ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>"123456" → "123 456".</summary>
    public static string Format(string code) => code.Length == 6 ? $"{code[..3]} {code[3..]}" : code;
}
