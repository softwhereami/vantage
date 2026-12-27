using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace CodexControlCenter.Core;

// One private, invitation-only connection. There are no file, URL, command or tool requests.
public sealed record PartyInvite(string Address,int Port,string Certificate,string Ticket)
{
    public static bool Private(IPAddress ip) => ip.GetAddressBytes() is
        [10,_,_,_] or [172,>=16 and <=31,_,_] or [192,168,_,_] or [127,0,0,1] or [100,>=64 and <=127,_,_];

    public string Encode() => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this));
    public static PartyInvite Parse(string code)
    {
        if (code.Length is >1024 or 0) throw new InvalidDataException("Invalid invite.");
        var invite = JsonSerializer.Deserialize<PartyInvite>(Convert.FromBase64String(code));
        if (invite is not {Port:>=1024 and <=65535, Certificate.Length:64, Ticket.Length:64}
            || !IPAddress.TryParse(invite.Address,out var ip) || !Private(ip) ||
            !invite.Certificate.All(Uri.IsHexDigit) || !invite.Ticket.All(Uri.IsHexDigit))
            throw new InvalidDataException("Choose a private IPv4 address and a valid invitation.");
        return invite;
    }
}

public sealed record PartyMessage(long Sequence,string Kind,string Text);

public sealed class PartyLink : IDisposable
{
    private sealed record Hello(string Build,string Ticket);
    private readonly Stream stream;
    private readonly SemaphoreSlim writing = new(1,1);
    private long sent, received;
    private long readingGrant;
    public long ReadingGrant => Interlocked.Read(ref readingGrant);
    public bool MayShare => ReadingGrant != 0;
    private bool disposed;
    internal PartyLink(Stream stream) => this.stream = stream;
    public void Dispose() { if (!disposed) { disposed = true; stream.Dispose(); } }

    private static async Task WriteAsync<T>(Stream stream,T value,CancellationToken token)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(value);
        if (data.Length is 0 or >196608) throw new InvalidDataException("Message too large.");
        await stream.WriteAsync(BitConverter.GetBytes(data.Length),token);
        await stream.WriteAsync(data,token);
    }

    private static async Task<T> ReadAsync<T>(Stream stream,CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header,token);
        var length = BitConverter.ToInt32(header);
        if (length is <1 or >196608) throw new InvalidDataException("Invalid message size.");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data,token);
        return JsonSerializer.Deserialize<T>(data) ?? throw new InvalidDataException();
    }

    private static X509Certificate2 LoadHostCertificate(byte[] pfx)
    {
        try { return X509CertificateLoader.LoadPkcs12(pfx,null); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    public static async Task<PartyLink> HostAsync(IPAddress address,string build,Action<string> inviteReady,CancellationToken token)
    {
        if (!PartyInvite.Private(address)) throw new InvalidDataException("Choose a private LAN or VPN address.");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Vantage",key,HashAlgorithmName.SHA256);
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(4));
        // Schannel requires a key container. Import with the default temporary lifetime.
        var pfx=ephemeral.Export(X509ContentType.Pkcs12);
        using var cert=LoadHostCertificate(pfx);
        var listener = new TcpListener(address,0);
        using var expiry = CancellationTokenSource.CreateLinkedTokenSource(token);
        expiry.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            listener.Start(1);
            var invite = new PartyInvite(address.ToString(),((IPEndPoint)listener.LocalEndpoint).Port,
                cert.GetCertHashString(HashAlgorithmName.SHA256),Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
            inviteReady(invite.Encode());
            var client = await listener.AcceptTcpClientAsync(expiry.Token);
            listener.Stop();
            var tls = new SslStream(client.GetStream());
            try
            {
                expiry.CancelAfter(TimeSpan.FromSeconds(12));
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 },expiry.Token);
                var hello = await ReadAsync<Hello>(tls,expiry.Token);
                if (hello.Ticket != invite.Ticket || hello.Build != build) throw new AuthenticationException("Invite or build mismatch.");
                await WriteAsync(tls,new Hello(build,"accepted"),expiry.Token);
                return new(tls);
            }
            catch { tls.Dispose(); client.Dispose(); throw; }
        }
        finally { listener.Stop(); }
    }

    public static async Task<PartyLink> JoinAsync(string code,string build,CancellationToken token)
    {
        var invite = PartyInvite.Parse(code);
        using var expiry = CancellationTokenSource.CreateLinkedTokenSource(token);
        expiry.CancelAfter(TimeSpan.FromSeconds(12));
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Parse(invite.Address),invite.Port,expiry.Token);
            var tls = new SslStream(client.GetStream(),false,(_,cert,_,_) =>
                cert?.GetCertHashString(HashAlgorithmName.SHA256) == invite.Certificate);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost="Vantage",
                EnabledSslProtocols=SslProtocols.Tls12 | SslProtocols.Tls13 },expiry.Token);
            await WriteAsync(tls,new Hello(build,invite.Ticket),expiry.Token);
            var hello = await ReadAsync<Hello>(tls,expiry.Token);
            if (hello.Build != build || hello.Ticket != "accepted") throw new AuthenticationException("Build mismatch.");
            return new(tls);
        }
        catch { client.Dispose(); throw; }
    }

    private static bool Valid(string kind,string? text) => text is not null && kind switch
    {
        "chat" => text.Length is >0 and <=4000,
        "share" => text.Length is >0 and <=20000,
        "clear" or "allow" or "deny" => text.Length == 0,
        "ack" => long.TryParse(text,out var id) && id>0,
        _ => false
    };

    public async Task<long> SendAsync(string kind,string text,CancellationToken token,long reviewedGrant=0)
    {
        if (!Valid(kind,text)) throw new InvalidDataException("Invalid Party message.");
        bool Stale() => kind=="share" && (reviewedGrant==0 || reviewedGrant!=ReadingGrant);
        if(Stale()) throw new InvalidOperationException("Review sharing with the current permission.");
        await writing.WaitAsync(token);
        try
        {
            if(Stale()) throw new InvalidOperationException("Reading was revoked.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var message = new PartyMessage(++sent,kind,text);
            await WriteAsync(stream,message,timeout.Token);
            return message.Sequence;
        }
        catch (InvalidOperationException) when (Stale()) { throw; }
        catch { Dispose(); throw; }
        finally { writing.Release(); }
    }

    public async Task<PartyMessage> ReceiveAsync(CancellationToken token)
    {
        var row = await ReadAsync<PartyMessage>(stream,token);
        if (row.Sequence != received+1 || !Valid(row.Kind,row.Text)) throw new InvalidDataException("Unexpected Party message.");
        if(row.Kind is "allow" or "deny")Interlocked.Exchange(ref readingGrant,row.Kind=="allow" ? row.Sequence : 0);
        received = row.Sequence;
        return row;
    }
}
