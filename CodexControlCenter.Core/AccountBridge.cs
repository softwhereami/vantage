using System.IO.Pipes;
using System.Text.Json;

namespace CodexControlCenter.Core;

// Local sibling Vantage processes only. A grant is regenerated on each sharing session.
// The only write operation delivers plain text to the recipient's review queue.
public sealed record SharedChat(int Profile,string Chat,string Thread,Guid Grant,string Name,string Transcript,string Status)
{
    public string Key => $"account-{Profile}/{Chat}";
    public bool Matches(SharedChat other) => Profile==other.Profile && Grant!=Guid.Empty && Grant==other.Grant &&
        Chat==other.Chat && Thread==other.Thread;
}
public sealed record AccountRequest(int Profile, string? Chat=null,string? Thread=null,Guid Grant=default,
    Guid Request=default,string? Draft=null);
public sealed record AccountReply(SharedChat[] Chats,string? Result=null);

public static class AccountBridge
{
    public static bool Allows(SharedChat chat,AccountRequest request) =>
        request.Profile==chat.Profile && request.Chat==chat.Chat && request.Thread==chat.Thread &&
        request.Grant==chat.Grant && chat.Grant!=Guid.Empty && request.Request!=Guid.Empty &&
        request.Draft is { Length:>0 and <=16000 } && !string.IsNullOrWhiteSpace(request.Draft);

    private static async Task<T> Read<T>(Stream stream,CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header,token);
        var size = BitConverter.ToInt32(header);
        if (size is <1 or >524288) throw new InvalidDataException("Invalid account message.");
        var payload = new byte[size];
        await stream.ReadExactlyAsync(payload,token);
        return JsonSerializer.Deserialize<T>(payload) ?? throw new InvalidDataException("Empty account message.");
    }

    private static async Task Write<T>(Stream stream,T item,CancellationToken token)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(item);
        if(payload.Length>524288) throw new InvalidDataException("Account message too large.");
        await stream.WriteAsync(BitConverter.GetBytes(payload.Length),token);
        await stream.WriteAsync(payload,token);
    }

    public static async Task<AccountReply> RequestAsync(string pipe,AccountRequest request,CancellationToken token)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        using var client=new NamedPipeClientStream(".",pipe,PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous,System.Security.Principal.TokenImpersonationLevel.Identification);
        await client.ConnectAsync(750,deadline.Token);
        await Write(client,request,deadline.Token);
        return await Read<AccountReply>(client,deadline.Token);
    }

    public static async Task ServeAsync(string pipe,Func<AccountRequest,AccountReply> handle,CancellationToken token)
    {
        while(!token.IsCancellationRequested)
        {
            using var server=new NamedPipeServerStream(pipe,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            await server.WaitForConnectionAsync(token);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var request=await Read<AccountRequest>(server,deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                var reply=handle(request);
                await Write(server,reply,deadline.Token);
            }
            catch(Exception ex) when (ex is IOException or InvalidDataException or JsonException or OperationCanceledException) { }
        }
    }
}
