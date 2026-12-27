using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public class AccountBridgeTests
{
    [Fact]
    public void SecondaryProfileOnlyChangesChildEnvironment()
    {
        var home=Environment.GetEnvironmentVariable("CODEX_HOME");
        var info=new System.Diagnostics.ProcessStartInfo("Vantage.exe"){UseShellExecute=false};
        CodexPaths.ConfigureOtherAccount(info);
        Assert.Equal(home,Environment.GetEnvironmentVariable("CODEX_HOME"));
        Assert.Contains("--account-2",info.ArgumentList);
        Assert.Equal(Path.Combine(CodexPaths.AppDataFor(true),"CodexHome"),info.Environment["CODEX_HOME"]);
        Assert.NotEqual(CodexPaths.Home,info.Environment["CODEX_HOME"]);
    }

    [Fact]
    public async Task OneLocalRecipientRequiresProfileChatThreadAndLiveGrant()
    {
        var name="vantage-fixture-"+Guid.NewGuid().ToString("N");
        var id=Guid.NewGuid().ToString();
        var thread=Guid.NewGuid().ToString();
        var chat=new SharedChat(2,id,thread,Guid.NewGuid(),"Fixture","Hello","Idle");
        var other=chat with { Profile=1 };
        Assert.NotEqual(chat.Key,other.Key);
        Assert.False(chat.Matches(other));
        var entry=new AccountRequest(2,id,thread,chat.Grant,Guid.NewGuid(),"draft");
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var receipts=new HashSet<Guid>();
        var server=AccountBridge.ServeAsync(name,request=>
        {
            if(request.Draft is null)return new([chat]);
            if(!AccountBridge.Allows(chat,request))return new([],"rejected");
            return new([],receipts.Add(request.Request)?"queued":"duplicate");
        },stop.Token);
        try
        {
            Task<AccountReply> Call(AccountRequest request)=>AccountBridge.RequestAsync(name,request,stop.Token);
            Assert.Equal(chat,Assert.Single((await Call(new(2))).Chats));
            foreach(var bad in new[]{entry with {Profile=1},entry with {Chat=thread},entry with {Thread=id},
                entry with {Grant=Guid.NewGuid()},entry with {Request=Guid.Empty},entry with {Draft=" "}})
                Assert.Equal("rejected",(await Call(bad)).Result);
            Assert.Equal("queued",(await Call(entry)).Result);
            Assert.Equal("duplicate",(await Call(entry)).Result);
            Assert.Single(receipts);
        }
        finally
        {
            stop.Cancel();
            try{await server;} catch(OperationCanceledException){}
        }
    }
}
