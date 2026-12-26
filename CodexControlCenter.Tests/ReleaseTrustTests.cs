using CodexControlCenter.Core;
using System.Security.Cryptography;
using System.Text.Json;

namespace CodexControlCenter.Tests;

public sealed class ReleaseTrustTests
{
    [Fact]
    public void PackageMustBeCurrentPublisherSignedAndUntampered()
    {
        var now = DateTimeOffset.UtcNow;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trust = new ReleaseTrust(key.ExportSubjectPublicKeyInfo());
        var bytes = "fixture"u8.ToArray();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new ReleaseTrust.Manifest("Vantage","1.2.3","win-x64",
            bytes.Length,Convert.ToHexString(SHA256.HashData(bytes)),now.AddMinutes(1),"Local fixture"));
        var sig = key.SignData(payload,HashAlgorithmName.SHA256);
        using var file = new MemoryStream(bytes);
        Assert.True(trust.VerifyUpdate(payload,sig,file,new Version(1,2,2),now));
        Assert.False(trust.VerifyUpdate(payload,sig,file,new Version(1,2,3),now));
        bytes[0] ^= 1;
        Assert.False(trust.VerifyUpdate(payload,sig,file,new Version(1,2,2),now));
        Assert.True(trust.MatchesPartyRelease(payload,sig,now,"1.2.3","1.2.3","1.2.3"));
        foreach (var wrong in new[] {"1.2.2","1.2.4","","1.2.3.0"," 1.2.3"})
        {
            Assert.False(trust.MatchesPartyRelease(payload,sig,now,wrong,"1.2.3","1.2.3"));
            Assert.False(trust.MatchesPartyRelease(payload,sig,now,"1.2.3",wrong,"1.2.3"));
            Assert.False(trust.MatchesPartyRelease(payload,sig,now,"1.2.3","1.2.3",wrong));
        }
        Assert.Null(trust.Verify(payload,sig,now.AddMinutes(1)));
        Assert.Null(new ReleaseTrust([]).Verify(payload,sig,now));
        using var wrongKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Null(new ReleaseTrust(wrongKey.ExportSubjectPublicKeyInfo()).Verify(payload,sig,now));
        payload[0] ^= 1;
        Assert.Null(trust.Verify(payload,sig,now));
    }
}
