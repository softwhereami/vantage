using System.Security.Cryptography;
using System.Text.Json;

namespace CodexControlCenter.Core;

// No network or installer. The publisher key must be pinned outside the supplied package.
public sealed class ReleaseTrust
{
    private readonly byte[] _publisher;
    public ReleaseTrust(ReadOnlySpan<byte> trustedPublisher) => _publisher = trustedPublisher.ToArray();
    public static ReleaseTrust FromPublicKey(byte[] trustedPublisher) => new(trustedPublisher);

    public sealed record Manifest(string Product, string Version, string Runtime, long Size,
        string Sha256, DateTimeOffset ValidUntil, string Notes);

    public Manifest? Verify(ReadOnlySpan<byte> manifest, ReadOnlySpan<byte> signature, DateTimeOffset now)
    {
        if (_publisher.Length == 0 || manifest.Length is 0 or > 65536 || signature.Length != 64) return null;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(_publisher, out int read);
            if (read != _publisher.Length || key.KeySize != 256 ||
                !key.VerifyData(manifest,signature,HashAlgorithmName.SHA256)) return null;
            var info = JsonSerializer.Deserialize<Manifest>(manifest);
            if (info is not { Product:"Vantage", Runtime:"win-x64", Size: > 0 and <= 2147483648,
                Sha256.Length:64, Notes.Length: <= 16384 } || !info.Sha256.All(Uri.IsHexDigit) ||
                !Version.TryParse(info.Version,out var version) || version.Build < 0 || version.Revision >= 0 ||
                version.ToString(3) != info.Version || info.ValidUntil <= now) return null;
            return info;
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException or JsonException) { return null; }
    }

    public bool VerifyUpdate(ReadOnlySpan<byte> manifest,ReadOnlySpan<byte> signature,Stream zip,
        Version current, DateTimeOffset now)
    {
        var info = Verify(manifest,signature,now);
        if (info is null || !zip.CanSeek || !zip.CanRead || zip.Length != info.Size ||
            new Version(info.Version) <= current) return false;
        zip.Position = 0;
        return Convert.ToHexString(SHA256.HashData(zip)).Equals(info.Sha256,StringComparison.OrdinalIgnoreCase);
    }

    public bool MatchesPartyRelease(ReadOnlySpan<byte> manifest, ReadOnlySpan<byte> signature, DateTimeOffset now,
        string localVersion, string peerVersion, string relayVersion) =>
        Verify(manifest,signature,now) is { } release && release.Version == localVersion &&
        release.Version == peerVersion && release.Version == relayVersion;
}
