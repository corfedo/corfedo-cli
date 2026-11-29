using System.Security.Cryptography;
using Corfedo.Client.Authentication;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Cli.Authentication.Linux;

/// <summary>A P-256 proof key in process memory while in use. Its PKCS#8 encoding stays in the profile's credential store.</summary>
internal sealed class SoftwareProofKey : CorfedoProofKey
{
    private readonly ECDsa key;
    private readonly object gate = new();

    private SoftwareProofKey(ECDsa key) => this.key = key;

    internal static SoftwareProofKey Create() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    /// <summary>Opens a stored key; anything other than a P-256 private key is rejected as unusable.</summary>
    internal static SoftwareProofKey Import(ReadOnlySpan<byte> pkcs8)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportPkcs8PrivateKey(pkcs8, out var read);
            if (read != pkcs8.Length || key.KeySize != 256
                || key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                throw new CryptographicException("A P-256 proof key is required.");
            return new(key);
        }
        catch (CryptographicException) { key.Dispose(); throw new CliException("proof_key_unavailable", 9); }
    }

    /// <summary>Returns the PKCS#8 encoding. The caller clears it after storing it.</summary>
    internal byte[] Export() { lock (gate) return key.ExportPkcs8PrivateKey(); }

    public override JsonWebKey PublicJwk
    {
        get
        {
            lock (gate)
            {
                var point = key.ExportParameters(false).Q;
                return new() { Kty = "EC", Crv = "P-256", X = Base64UrlEncoder.Encode(point.X!), Y = Base64UrlEncoder.Encode(point.Y!) };
            }
        }
    }

    public override byte[] Sign(ReadOnlySpan<byte> message)
    {
        lock (gate) return key.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    public override void Dispose() { lock (gate) key.Dispose(); }
}
