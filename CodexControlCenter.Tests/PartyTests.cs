using System.Net;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;
public class PartyTests
{
    [Fact]
    public async Task PrivatePairExchangesTextAcknowledgmentsAndRevokesWithoutFileAccess()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = stop.Token;
        string code = "";
        var waiting = PartyLink.HostAsync(IPAddress.Loopback,"fixture",x=>code=x,token);
        var joining = PartyLink.JoinAsync(code,"fixture",token);
        await Task.WhenAll(waiting,joining);
        using var guest = await joining;
        using var host = await waiting;
        Assert.Equal(1,await guest.SendAsync("chat","Hi",token));
        Assert.Equal(new PartyMessage(1,"chat","Hi"),await host.ReceiveAsync(token));
        await host.SendAsync("ack","1",token);
        Assert.Equal("ack",(await guest.ReceiveAsync(token)).Kind);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>host.SendAsync("share","Rejected",token));
        await guest.SendAsync("allow","",token);
        Assert.Equal("allow",(await host.ReceiveAsync(token)).Kind);
        var grant=host.ReadingGrant;
        await host.SendAsync("share","Reviewed text",token,grant);
        Assert.Equal("Reviewed text",(await guest.ReceiveAsync(token)).Text);
        await host.SendAsync("clear","",token);
        Assert.Equal("clear",(await guest.ReceiveAsync(token)).Kind);
        await guest.SendAsync("deny","",token);
        Assert.Equal("deny",(await host.ReceiveAsync(token)).Kind);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>host.SendAsync("share","Revoked",token,grant));
        await guest.SendAsync("allow","",token);
        await host.ReceiveAsync(token);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>host.SendAsync("share","Stale review",token,grant));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>guest.SendAsync("share","Reverse without consent",token,grant));
        await host.SendAsync("allow","",token);
        await guest.ReceiveAsync(token);
        await guest.SendAsync("share","Review from guest",token,guest.ReadingGrant);
        Assert.Equal("Review from guest",(await host.ReceiveAsync(token)).Text);
        await Assert.ThrowsAsync<InvalidDataException>(()=>guest.SendAsync("command","anything",token));
        await Assert.ThrowsAsync<InvalidDataException>(()=>guest.SendAsync("chat",new string('x',4001),token));
        Assert.False(PartyInvite.Private(IPAddress.Any));
        Assert.False(PartyInvite.Private(IPAddress.Parse("203.0.113.1")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task RejectsRepeatedOrSkippedMessages(long second)
    {
        using var data=new MemoryStream();
        foreach(var sequence in new[]{1L,second})
        {
            var frame=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new PartyMessage(sequence,"chat","test"));
            data.Write(BitConverter.GetBytes(frame.Length));
            data.Write(frame);
        }
        data.Position=0;
        using var link=new PartyLink(data);
        Assert.Equal(1,(await link.ReceiveAsync(default)).Sequence);
        await Assert.ThrowsAsync<InvalidDataException>(()=>link.ReceiveAsync(default));
    }

    [Theory]
    [InlineData("build")]
    [InlineData("ticket")]
    [InlineData("cert")]
    public async Task RejectsInvalidPeers(string mismatch)
    {
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        string code="";
        var waiting=PartyLink.HostAsync(IPAddress.Loopback,"fixture",x=>code=x,stop.Token);
        var invite=PartyInvite.Parse(code);
        if(mismatch=="ticket") code=(invite with {Ticket=new string('0',64)}).Encode();
        if(mismatch=="cert") code=(invite with {Certificate=new string('0',64)}).Encode();
        var attempt=PartyLink.JoinAsync(code,mismatch=="build"?"other":"fixture",stop.Token);
        await Assert.ThrowsAnyAsync<Exception>(()=>attempt);
        await Assert.ThrowsAnyAsync<Exception>(()=>waiting);
        Assert.False(stop.IsCancellationRequested);
    }
}
