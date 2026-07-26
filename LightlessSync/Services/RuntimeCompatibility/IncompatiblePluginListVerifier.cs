using System.Security.Cryptography;
using LightlessSync.API.Dto;

namespace LightlessSync.Services.RuntimeCompatibility;

internal static class IncompatiblePluginListVerifier
{
    private const string PublicKeySpkiBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAErFYfiHLrSe48/oTcpQCn0ll26+uAl9rqOA+S4rqO/haf16v6HO7c5jG0RMjyCaXOXxVVKBACOSw6p3IR3dKcFw==";

    private const long MaxClockSkewSeconds = 600;

    public static string CreateNonce()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes);
    }

    public static bool Verify(SignedIncompatiblePluginListDto? response, string expectedNonce)
    {
        if (response is null
            || string.IsNullOrEmpty(response.Signature)
            || !string.Equals(response.Nonce, expectedNonce, StringComparison.Ordinal))
        {
            return false;
        }

        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Math.Abs(nowUnix - response.IssuedAtUnixSeconds) > MaxClockSkewSeconds)
        {
            return false;
        }

        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(response.Signature);
        }
        catch (FormatException)
        {
            return false;
        }

        var payload = IncompatiblePluginListCanonicalizer.BuildSignaturePayload(
            response.Plugins, response.IssuedAtUnixSeconds, response.Nonce);

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKeySpkiBase64), out _);
            return ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
