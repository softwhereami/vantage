using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private Window? _partyWindow;
    private void ShowParty()
    {
        if (_partyWindow is { } open) { open.Activate(); return; }
        var dialog = _partyWindow = new Window { Owner=this,Title="Party · private connection",Width=640,Height=705,
            MinWidth=420,MinHeight=440,WindowStartupLocation=WindowStartupLocation.CenterOwner };
        var panel = new DockPanel { Margin=new Thickness(14) };
        var top = new StackPanel();
        DockPanel.SetDock(top,Dock.Top); panel.Children.Add(top);
        var bottom = new StackPanel();
        DockPanel.SetDock(bottom,Dock.Bottom); panel.Children.Add(bottom);
        var text = new TextBox { MaxLength=4000,TextWrapping=TextWrapping.Wrap,AcceptsReturn=true,Height=64,VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
        var code = new TextBox { MaxLength=1024,Margin=new Thickness(0,6,0,6) };
        var address = new ComboBox { Width=152,IsEditable=true,Text="127.0.0.1" };
        try { address.ItemsSource = Dns.GetHostAddresses(Dns.GetHostName()).Where(PartyInvite.Private).Select(x=>x.ToString()).Append("127.0.0.1").Distinct().ToArray(); }
        catch (System.Net.Sockets.SocketException) { }
        AutomationProperties.SetName(address,"Private IPv4 address to host on");
        AutomationProperties.SetName(code,"One-use invite code");
        AutomationProperties.SetName(text,"Party message");
        var state = new TextBlock { Text="Offline. Select your LAN or VPN address to host, or paste a private invite to join.",
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,6) };
        state.SetResourceReference(TextBlock.ForegroundProperty,"Accent");
        top.Children.Add(new TextBlock { Text="One guest. Use the same Vantage build. The invite holder can join. Send the code privately. Each side chooses which text to share. No file access or remote commands.",TextWrapping=TextWrapping.Wrap });
        var connectionBar = new WrapPanel { Margin=new Thickness(0,8,0,0) };
        top.Children.Add(connectionBar); connectionBar.Children.Add(address);
        Button Key(Panel bar,string label)
        {
            var b = new Button {Content=label,Margin=new Thickness(3,1,0,1)};
            bar.Children.Add(b); return b;
        }
        var host = Key(connectionBar,"Host on this PC");
        var join = Key(connectionBar,"Join");
        var copy = Key(connectionBar,"Copy invite");
        var leave = Key(connectionBar,"Leave");
        top.Children.Add(code); top.Children.Add(state);
        var log = new TextBox { IsReadOnly=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
        var reading = new TextBox { IsReadOnly=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
        var readTab = new TabItem { Header="Shared reading",Content=reading };
        var tabs = new TabControl { Items={new TabItem { Header="Chat",Content=log },readTab} };
        panel.Children.Add(tabs);
        bottom.Children.Add(text);
        var bar = new WrapPanel {Margin=new Thickness(0,6,0,0)};
        bottom.Children.Add(bar);
        var send = Key(bar,"Send to peer");
        var share = Key(bar,"Review & share text…");
        var revoke = Key(bar,"Revoke reading");
        var consent = new CheckBox { Content="Accept shared reading",Margin=new Thickness(8,4,0,0) };
        bar.Children.Add(consent);
        CancellationTokenSource? lifetime = null;
        PartyLink? link = null;
        var history = new Queue<string>();
        void Log(string entry)
        {
            while(history.Count>=100) history.Dequeue();
            history.Enqueue($"{DateTime.Now:T}  {entry}");
            log.Text=string.Join("\n\n",history); log.ScrollToEnd();
        }
        void Update()
        {
            host.IsEnabled=join.IsEnabled=address.IsEnabled=lifetime is null;
            code.IsReadOnly=leave.IsEnabled=lifetime is not null;
            copy.IsEnabled=lifetime is not null && code.Text.Length>0 && link is null;
            share.IsEnabled=link?.MayShare==true;
            consent.IsEnabled=send.IsEnabled=revoke.IsEnabled=link is not null;
        }
        void ClearReading() { reading.Clear(); readTab.Header="Shared reading"; }
        consent.Checked += async (_,_)=>await Send("allow","");
        consent.Unchecked += async (_,_)=>{ ClearReading();await Send("deny",""); };
        void Disconnect(string message)
        {
            var prior=lifetime; lifetime=null;
            prior?.Cancel(); link?.Dispose(); link=null; prior?.Dispose();
            ClearReading(); code.Clear(); consent.IsChecked=false;
            state.Text=message; Update();
        }
        async Task Connect(bool hosting)
        {
            if(lifetime is not null) return;
            if(!WorkbenchDialogChrome.Confirm(dialog,"Private Party",hosting ? "Host one encrypted Party session on the selected private address? Anyone with the code can join for five minutes. Both clients report their build. This preview does not verify publisher identity." :
                "Connect to the private PC identified by this invite? Only use invites received from a trusted person. The build check does not verify publisher identity.",hosting ? "Host" : "Join")) return;
            if (!dialog.IsVisible || lifetime is not null) return;
            var run=lifetime=new();
            var token=run.Token;
            var input=code.Text.Trim(); code.Clear(); Update();
            history.Clear(); log.Clear(); text.Clear(); ClearReading();
            state.Text="Connecting…";
            try
            {
                var version=typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
                string Digest(Type type) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(type.Assembly.Location)));
                var build=$"{version}/{Digest(typeof(MainWindow))}/{Digest(typeof(PartyLink))}";
                var peer = hosting ? await PartyLink.HostAsync(IPAddress.Parse(address.Text.Trim()),build,invite=>
                {
                    code.Text=invite;
                    state.Text="Waiting for one guest · invitation expires in five minutes. Copy and share the code privately.";
                    Update();
                },token) : await PartyLink.JoinAsync(input,build,token);
                if(run!=lifetime){peer.Dispose();return;}
                link=peer; code.Clear(); Update();
                state.Text=$"Connected · {version} · matching reported build · reading off until accepted";
                Log("Connected. Peer messages are untrusted text.");
                long window=Environment.TickCount64; int count=0;
                while(run==lifetime)
                {
                    var row=await peer.ReceiveAsync(token);
                    if(run!=lifetime) return;
                    if(Environment.TickCount64-window>10000){window=Environment.TickCount64;count=0;}
                    if(++count>80) throw new InvalidDataException();
                    switch(row.Kind)
                    {
                        case "allow": Update(); Log("Peer enabled reading. You can share a reviewed copy."); break;
                        case "deny": Update(); Log("Peer disabled reading."); break;
                        case "chat": Log($"Peer · {row.Text}"); break;
                        case "share":
                            if(consent.IsChecked!=true){Log("Reading declined. Enable reading and ask the peer to share again.");continue;}
                            reading.Text=row.Text; readTab.Header="Shared reading •"; Log("New read-only text available."); break;
                        case "clear": ClearReading(); Log("Peer revoked reading."); break;
                        case "ack": state.Text=$"Connected · peer acknowledged item {row.Text}";continue;
                    }
                    await peer.SendAsync("ack",row.Sequence.ToString(),token);
                }
            }
            catch(Exception) { if(run==lifetime) Disconnect("Disconnected. Check the invitation, private network and matching build. Unacknowledged items may have arrived."); }
        }
        async Task Send(string kind,string value,long grant=0)
        {
            if(link is not { } peer || lifetime is null) return;
            try
            {
                long id=await peer.SendAsync(kind,value,lifetime.Token,grant);
                if(peer!=link) return;
                var label=kind switch { "chat"=>value,"share"=>"Shared reviewed text","allow"=>"Accepting shared reading",
                    "deny"=>"Stopped accepting shared reading",_=>"Revoked reading" };
                Log($"You · #{id} · {label}");
                if(kind=="chat" && value==text.Text) text.Clear();
            }
            catch(InvalidOperationException) when(kind=="share" && grant!=peer.ReadingGrant)
            { if(link==peer) state.Text="Reading permission changed. Review the text again."; }
            catch(Exception) { if(link==peer) Disconnect("Connection lost. Delivery uncertain. Nothing will be resent."); }
        }
        host.Click+=async (_,_)=>await Connect(true);
        join.Click+=async (_,_)=>await Connect(false);
        copy.Click+=(_,_)=>{try{Clipboard.SetText(code.Text);}catch{state.Text="Copy the invite manually."; }};
        leave.Click+=(_,_)=>Disconnect("Disconnected. Previously viewed text cannot be recalled.");
        send.Click+=async (_,_)=>{ if(!string.IsNullOrWhiteSpace(text.Text)) await Send("chat",text.Text); };
        share.Click+=async (_,_)=>
        {
            var peer=link;
            if(peer?.MayShare!=true || _viewModel.SelectedSession is not { } chat) {state.Text="Choose a local chat first.";return;}
            var grant=peer.ReadingGrant;
            var lines=_viewModel.ChatEvents.Where(x=>x.Kind is "UserMessage" or "AgentMessage").TakeLast(6)
                .Select(x=>x.Title+"\n"+Operations.Safe(x.Detail,2800));
            var preview=new TextBox {Text=string.Join("\n\n",lines),AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,
                Height=270,MaxLength=20000,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
            var review=LocalDialog("Share from "+chat.Name,"Share this text",new StackPanel {Children={
                new TextBlock {Text="Remove sensitive text. This is a one-time copy. Revoking clears the peer's reading tab but cannot undo copies.",TextWrapping=TextWrapping.Wrap},preview}});
            review.Owner=dialog;
            if(review.ShowDialog()==true && peer==link && peer.MayShare && chat.Id==_viewModel.SelectedSession?.Id && !string.IsNullOrWhiteSpace(preview.Text))
                await Send("share",preview.Text,grant);
        };
        revoke.Click+=async (_,_)=>await Send("clear","");
        void Changed(object? sender,System.ComponentModel.PropertyChangedEventArgs e)
        {
            if(e.PropertyName!=nameof(MainViewModel.AccountRevision))return;
            Disconnect("Account changed. Reconnect explicitly."); history.Clear(); log.Clear(); text.Clear();
        }
        _viewModel.PropertyChanged+=Changed;
        dialog.Closed+=(_,_)=>{_viewModel.PropertyChanged-=Changed;Disconnect("Closed");_partyWindow=null;};
        Update();
        WorkbenchDialogChrome.SetContent(dialog,panel);
        dialog.Show();
    }
}
