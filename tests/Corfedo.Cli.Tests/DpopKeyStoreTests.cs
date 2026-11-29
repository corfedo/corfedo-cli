using System.Formats.Asn1;
using System.Security.Cryptography;
using Corfedo.Client.Authentication;
using Corfedo.Cli.Authentication;
using Xunit;

namespace Corfedo.Cli.Tests;

[Trait("Category", "Unit")]
public sealed class DpopKeyStoreTests
{
    [Theory]
    [InlineData(-34018L)] [InlineData(-4L)]
    public void Only_unavailable_enclave_errors_create_a_software_key(long status)
    {
        var kinds = new List<string>();
        using var stored = MacOSDpopKeyStore.Create(TestData.DpopKey.Tag, create: reference =>
        {
            kinds.Add(reference.Kind);
            if (reference.Kind == "secureEnclave") throw NativeError(status);
            return new(reference, CorfedoProofKey.CreateInMemory());
        });
        Assert.Equal(new[] { "secureEnclave", "softwareKeychain" }, kinds);
        Assert.Equal("softwareKeychain", stored.Reference.Kind);
        Assert.Equal("P-256", stored.Key.PublicJwk.Crv);
    }

    [Theory]
    [InlineData(-50L)] [InlineData(-25293L)] [InlineData(-25308L)] [InlineData(long.MaxValue)]
    public void Other_native_errors_fail_without_software_fallback(long status)
    {
        var calls = 0; var expected = NativeError(status);
        Assert.Same(expected, Assert.Throws<CliException>(() => MacOSDpopKeyStore.Create(TestData.DpopKey.Tag,
            create: _ => { calls++; throw expected; })));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Software_creation_failure_is_not_retried()
    {
        var calls = 0;
        Assert.Throws<CliException>(() => MacOSDpopKeyStore.Create(TestData.DpopKey.Tag, softwareOnly: true,
            create: _ => { calls++; throw NativeError(-34018); }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Der_signatures_are_converted_to_fixed_width_es256()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var data = "proof"u8.ToArray();
        var signature = MacOSDpopKeyStore.RawSignature(ec.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        Assert.Equal(64, signature.Length);
        Assert.True(ec.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        Assert.Throws<AsnContentException>(() => MacOSDpopKeyStore.RawSignature([0, 0]));
    }
    private static CliException NativeError(long status)
    { var error = new CliException("proof_key_unavailable", 9); error.Data["status"] = status; return error; }
}
