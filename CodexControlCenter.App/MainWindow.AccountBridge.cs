using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private static int ThisProfile => CodexPaths.IsSecondaryProfile ? 2 : 1;
    private static int OtherProfile => 3-ThisProfile;
    private static string PipeName(int profile)
    {
        using var process=System.Diagnostics.Process.GetCurrentProcess();
        return $"Vantage.Account.{typeof(MainWindow).Assembly.GetName().Version}.{process.SessionId}.{profile}";
    }
    private static bool IsOtherKey(string? key) => key is not null && key.StartsWith($"account-{OtherProfile}/",StringComparison.Ordinal)
        && Guid.TryParse(key.Split('/',2)[1],out _);
    private readonly Dictionary<string,SharedChat> _otherChats = [];
    private readonly Dictionary<string,TextBox> _otherReaders = [];
    private readonly Dictionary<string,Guid> _shared = [];
    private CancellationTokenSource? _bridge;
    private bool _readingBridge;
    private readonly DispatcherTimer _bridgeTimer=new(){Interval=TimeSpan.FromSeconds(3)};
    private bool _queueOpen;

    private void InitializeAccountBridge()
    {
        _bridgeTimer.Tick+=async (_,_)=>await RefreshBridgeAsync();
        Closed+=(_,_)=>StopBridge();
        _viewModel.PropertyChanged+=(_,e)=>
        {
            if(e.PropertyName==nameof(MainViewModel.AccountRevision)) StopBridge();
            if(e.PropertyName==nameof(MainViewModel.SelectedSession)) UpdateQueueLabel();
        };
    }

    private void StopBridge()
    {
        var active=_bridge;
        _bridge=null; active?.Cancel(); active?.Dispose();
        _bridgeTimer.Stop(); _shared.Clear(); _otherChats.Clear();
        foreach(var reader in _otherReaders.Values) reader.Text="Account disconnected";
        if(IsVisible && active!=null) DrawPanes();
    }

    private async void StartBridge()
    {
        if(_bridge!=null)return;
        var active=_bridge=new();
        _bridgeTimer.Start();
        try
        {
            _=RefreshBridgeAsync();
            await AccountBridge.ServeAsync(PipeName(ThisProfile),HandleBridge,active.Token);
        }
        catch(Exception)
        {
            if(active!=_bridge)return;
            StopBridge();
            _viewModel.ReportStatus("Account connection unavailable. Close other instances of this profile and reconnect.");
        }
    }

    private AccountReply HandleBridge(AccountRequest request)
    {
        if(_bridge is null || request.Profile!=ThisProfile) return new([],"Account unavailable");
        var sessions=_viewModel.Sessions.Where(s=>!s.IsSubagent && _shared.ContainsKey(s.Id)).Take(3);
        var rows=sessions.Select(s=>
        {
            IEnumerable<ActivityEvent> items=s.Id==_viewModel.SelectedSession?.Id ? _viewModel.ChatEvents :
                _paneEvents.TryGetValue(s.Id,out var pane) ? pane : [];
            string excerpt=string.Join("\n\n",items.Where(e=>e.Kind is "UserMessage" or "AgentMessage")
                .TakeLast(8).Select(e=>e.Title+"\n"+Operations.Safe(e.Detail,1800)));
            var alerts=_notices.Count(x=>x.Chat==s.Id);
            return new SharedChat(ThisProfile,s.Id,_viewModel.PhysicalRecipient(s.Id),_shared[s.Id],Operations.Safe(s.Name,120),
                excerpt.Length==0 ? "Open this conversation in its account to show recent messages." : excerpt,
                $"{alerts} alerts · {(_viewModel.ResumeFor(s.Id).Queue?.Length ?? 0)} queued");
        }).ToArray();
        if(request.Draft is null)return new(rows);
        var recipient=rows.FirstOrDefault(row=>AccountBridge.Allows(row,request));
        if(recipient==null || _queueOpen)return new([],"Recipient changed or queue being edited. Review again.");
        var result=_viewModel.QueueText(recipient.Chat,new(request.Request,request.Draft,$"Account {OtherProfile}",DateTimeOffset.Now));
        UpdateQueueLabel();
        if(result=="Queued for review")
        {
            _viewModel.ReportStatus($"Review a new prompt in {recipient.Name} · QUEUE");
            AddNotice(new(recipient.Chat,"Draft",recipient.Name,"Account panes",DateTimeOffset.Now,request.Request.ToString(),null));
        }
        return new([],result);
    }

    private async Task RefreshBridgeAsync()
    {
        if(_bridge is not { } active || _readingBridge)return;
        if(!IsVisible || WindowState==WindowState.Minimized)
        {
            foreach(var reader in _otherReaders.Values) reader.Clear();
            _otherChats.Clear();
            return;
        }
        _readingBridge=true;
        AccountReply reply;
        try { reply=await AccountBridge.RequestAsync(PipeName(OtherProfile),new(OtherProfile),active.Token); }
        catch(Exception) { reply=new([]); }
        finally { _readingBridge=false; }
        if(active!=_bridge)return;
        var before=_otherChats.Values.Select(x=>(x.Key,x.Name,x.Thread,x.Grant)).ToArray();
        _otherChats.Clear();
        foreach(var chat in (reply.Chats ?? []).Take(3))
            if(chat is {Name.Length:<=200,Transcript.Length:<=20000,Status.Length:<=256} && chat.Profile==OtherProfile &&
                Guid.TryParse(chat.Chat,out _) && Guid.TryParse(chat.Thread,out _) && chat.Grant!=Guid.Empty)
                _otherChats[chat.Key]=chat;
        if(!before.SequenceEqual(_otherChats.Values.Select(x=>(x.Key,x.Name,x.Thread,x.Grant))))DrawPanes();
        foreach(var (key,reader) in _otherReaders)
        {
            string value=OtherText(key);
            if(reader.Text!=value){ reader.Text=value; reader.ScrollToEnd(); }
        }
    }

    private string OtherText(string key) => _otherChats.TryGetValue(key,out var chat)
        ? $"{chat.Status}\n\n{chat.Transcript}" : "Disconnected. Connect account panes and share this chat again.";
    private FrameworkElement OtherChatReader(string key)
    {
        var panel=new DockPanel();
        var button=new Button {Content="Queue text for review…", IsEnabled=_otherChats.ContainsKey(key)};
        button.Click+=(_,_)=>{if(_otherChats.TryGetValue(key,out var chat))QueueForOther(chat);};
        DockPanel.SetDock(button,Dock.Bottom);panel.Children.Add(button);
        var reader=_otherReaders[key]=new TextBox {Text=OtherText(key),IsReadOnly=true,TextWrapping=TextWrapping.Wrap,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Padding=new Thickness(8)};
        AutomationProperties.SetName(reader,$"Account {OtherProfile} read-only conversation");
        panel.Children.Add(reader);reader.Loaded+=(_,_)=>reader.ScrollToEnd();
        return panel;
    }

    private void PinOther(int slot,SharedChat peer)
    {
        if(slot==_targetSlot || !_otherChats.ContainsKey(peer.Key))return;
        var prior=Array.IndexOf(_slots,peer.Key);
        if(prior>=0)SwapSlots(prior,slot); else _slots[slot]=peer.Key;
        SavePanes();DrawPanes();
    }

    private async void QueueForOther(SharedChat peer)
    {
        if(_bridge is not { } active)return;
        var input=new TextBox {AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,Height=160,MaxLength=16000,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto, Text=_viewModel.PromptText};
        var description=new TextBlock {TextWrapping=TextWrapping.Wrap,
            Text=$"Account {peer.Profile} / {peer.Name}\nThread {peer.Thread}\nText only. Your current draft stays here. Review in QUEUE on the other account before sending."};
        if(LocalDialog("Review destination","Queue text",new StackPanel {Children={description,input}}).ShowDialog()!=true ||
            active!=_bridge || string.IsNullOrWhiteSpace(input.Text))return;
        if(!_otherChats.TryGetValue(peer.Key,out var current)||!current.Matches(peer))
        { _viewModel.ReportStatus("Recipient changed. Review the current conversation.");return; }
        try
        {
            var reply=await AccountBridge.RequestAsync(PipeName(peer.Profile),
                new(peer.Profile,peer.Chat,peer.Thread,peer.Grant,Guid.NewGuid(),input.Text),active.Token);
            _viewModel.ReportStatus($"Account {peer.Profile} / {peer.Name} · {reply.Result}");
        }
        catch(Exception){_viewModel.ReportStatus("No receipt. Check the other account's queue before retrying.");}
    }

    private void ShowAccountBridge()
    {
        var stack=new StackPanel();
        var dialog=LocalDialog("Connect account panes","Done",stack);
        var note=new TextBlock {TextWrapping=TextWrapping.Wrap,Text=$"Open Account {OtherProfile} and connect both windows. Each account chooses up to three chats to show. Only recent conversation text, titles and alert counts are shared with local processes running as this Windows user. No model requests."};
        stack.Children.Add(note);
        var actions=new WrapPanel();stack.Children.Add(actions);
        var shared=new TextBlock {TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,8)};
        stack.Children.Add(shared);
        var peers=new ComboBox {DisplayMemberPath="Name"};
        stack.Children.Add(peers);
        var slots=new ComboBox();
        stack.Children.Add(slots);
        var pick=new Button {Content="Show in pane"};stack.Children.Add(pick);
        Button Key(string label)
        {
            var b=new Button {Content=label,Margin=new Thickness(0,6,4,0)};
            actions.Children.Add(b);return b;
        }
        Key($"Open Account {OtherProfile}").Click+=(_,_)=>OpenOtherAccount();
        var connect=Key("Connect");var share=Key("Share current chat"); var refresh=Key("Refresh");
        void Update()
        {
            var id=_viewModel.SelectedSession?.Id;
            connect.Content=_bridge==null?"Connect":"Disconnect and revoke all";
            share.Content=id!=null && _shared.ContainsKey(id)?"Unshare current chat":"Share current chat";
            share.IsEnabled=_bridge!=null && Guid.TryParse(id,out _) && (_shared.Count<3 || _shared.ContainsKey(id!));
            shared.Text=$"Sharing from {CodexPaths.ProfileName} · "+string.Join(", ",_viewModel.Sessions.Where(x=>_shared.ContainsKey(x.Id)).Select(x=>x.Name).DefaultIfEmpty("None"))+
                $"\nAccount {OtherProfile} · {_otherChats.Count} available. Refresh after changes.";
            peers.ItemsSource=_otherChats.Values.ToArray();peers.SelectedIndex=0;
            slots.ItemsSource=Enumerable.Range(1,Math.Max(2,_paneCount)).Where(x=>x!=_targetSlot+1).ToArray();slots.SelectedIndex=0;
            pick.IsEnabled=_otherChats.Count>0;
        }
        connect.Click+=(_,_)=>{if(_bridge!=null)StopBridge();else StartBridge();Update();};
        share.Click+=(_,_)=>
        {
            if(_bridge==null || _viewModel.SelectedSession is not {IsSubagent:false} s)return;
            if(!_shared.Remove(s.Id) && _shared.Count<3)_shared[s.Id]=Guid.NewGuid();
            Update();
        };
        refresh.Click+=async (_,_)=>{await RefreshBridgeAsync();Update();};
        pick.Click+=(_,_)=>
        {
            if(peers.SelectedItem is not SharedChat peer || slots.SelectedItem is not int number)return;
            if(_paneCount<2)SetPaneCount(2);
            PinOther(number-1,peer);dialog.Close();ShowTool(ConversationTab);
        };
        Update();dialog.ShowDialog();
    }
}
