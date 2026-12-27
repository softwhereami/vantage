using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private void Queue_Click(object sender,RoutedEventArgs e) => ShowPromptQueue();
    private void UpdateQueueLabel()
    {
        var count=_viewModel.SelectedSession is { } chat ? _viewModel.ResumeFor(chat.Id).Queue?.Length ?? 0 : 0;
        QueueButton.Content=count>0 ? $"QUEUE {count}" : "QUEUE";
    }
    private void ShowPromptQueue()
    {
        if(_viewModel.SelectedSession is not {IsSubagent:false} chat || !Guid.TryParse(chat.Id,out _))
        {_viewModel.ReportStatus("Open a saved conversation to use its prompt queue.");return;}
        var revision=_viewModel.AccountRevision;
        var items=(_viewModel.ResumeFor(chat.Id).Queue ?? []).ToList();
        var list=new ListBox {Height=114};
        var text=new TextBox {Height=135,AcceptsReturn=true,MaxLength=16000,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        var status=new TextBlock {TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,6)};
        AutomationProperties.SetName(text,"Editable queued prompt");
        AutomationProperties.SetName(list,"Prompts waiting for review");
        var actions=new WrapPanel();
        var recipes=new ComboBox {ItemsSource=new[]{"Start with a recipe…","Review this diff","Reproduce a crash","Verify a fix","Compare attempts"},SelectedIndex=0};
        recipes.SelectionChanged+=(_,_)=>
        {
            if(recipes.SelectedIndex<=0)return;
            var body=recipes.SelectedIndex switch
            {
                1=>"Review [files or diff] for regressions. Prioritize [risk]. Cite file and line references and suggest focused tests.",
                2=>"Reproduce [failure] using [steps] in [environment]. Expected [result]. Diagnose the cause before editing.",
                3=>"Verify [change] against [acceptance criteria]. Run [tests] and report any unverified behavior.",
                _=>"Compare [attempt A] and [attempt B] using their diffs, failing tests and generated outputs. Recommend what to keep."
            };
            list.SelectedIndex=-1; text.Text=body;recipes.SelectedIndex=0;
        };
        var panel=new StackPanel {Children={
            new TextBlock {Text=$"{CodexPaths.ProfileName} / {chat.Name}\nText only. Move a prompt to the draft for review. Nothing sends automatically. Attachments stay with the draft.",TextWrapping=TextWrapping.Wrap},
            list,recipes,text,actions,status}};
        var dialog=LocalDialog("Prompt queue","Done",panel);
        bool Current()=>_viewModel.SelectedSession?.Id==chat.Id && revision==_viewModel.AccountRevision;
        void Load(int index)
        {
            list.ItemsSource=items.ToArray(); list.SelectedIndex=index;
            if(index<0)text.Clear();
            status.Text=$"{items.Count}/20 waiting · {(_viewModel.HasTurnToStop?"Turn active. Send will steer it.":"Ready for a new turn.")}";
            UpdateQueueLabel();
        }
        void Key(string name,Action run)
        {
            var button=new Button {Content=name,Margin=new Thickness(2,4,2,0)};
            button.Click+=(_,_)=>
            {
                if(!Current()){status.Text="Account or chat changed. Reopen this queue.";return;}
                run();
            };
            actions.Children.Add(button);
        }
        list.SelectionChanged+=(_,_)=>{if(list.SelectedItem is MainViewModel.QueuedPrompt row)text.Text=row.Text;};
        void Save(List<MainViewModel.QueuedPrompt> next,int index,string? draft=null)
        {
            var state=_viewModel.ResumeFor(chat.Id);
            if(!_viewModel.SaveQueue(chat.Id,state with {Queue=next.ToArray(),Draft=draft ?? state.Draft}))
            {status.Text="Queue could not be saved. Your draft is unchanged.";return;}
            if(draft!=null)_viewModel.PromptText=draft;
            items=next;Load(index);
        }
        void Move(int delta)
        {
            int i=list.SelectedIndex,j=i+delta;
            if(i<0||j<0||j>=items.Count)return;
            var next=items.ToList();(next[i],next[j])=(next[j],next[i]);Save(next,j);
        }
        Key("New",()=>{list.SelectedIndex=-1;text.Clear();text.Focus();});
        Key("Copy draft",()=>{list.SelectedIndex=-1;text.Text=_viewModel.PromptText;});
        Key("Save",()=>
        {
            int i=list.SelectedIndex;
            if(string.IsNullOrWhiteSpace(text.Text)||text.Text.Length>16000){status.Text="Enter 1–16,000 characters.";return;}
            if(i<0 && items.Count>=20){status.Text="Queue full.";return;}
            var next=items.ToList();
            if(i<0)next.Add(new(Guid.NewGuid(),text.Text,"Local",DateTimeOffset.Now));
            else next[i]=next[i] with {Text=text.Text};
            Save(next,i<0?next.Count-1:i);
        });
        Key("Up",()=>Move(-1)); Key("Down",()=>Move(1));
        Key("Remove",()=>
        {
            if(list.SelectedIndex<0)return;
            var next=items.ToList();next.RemoveAt(list.SelectedIndex);Save(next,-1);
        });
        Key("Append to draft",()=>
        {
            if(string.IsNullOrWhiteSpace(text.Text)||text.Text.Length>16000)return;
            var next=items.ToList();
            if(list.SelectedIndex>=0)next.RemoveAt(list.SelectedIndex);
            string draft=_viewModel.PromptText;
            Save(next,-1,draft+(draft.Length>0?"\n\n":"")+text.Text);
        });
        Load(items.Count==0?-1:0);
        _queueOpen=true;
        try{dialog.ShowDialog();}finally{_queueOpen=false;}
    }
}
