using System.ComponentModel;
using System.Runtime.CompilerServices;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed class EditorDocument(EditorFile file) : INotifyPropertyChanged
{
    private bool _isDirty;
    private bool _diskChanged;
    public bool Recovered { get; set; }
    public (long Length, DateTime WriteTime)? CheckedStamp { get; set; }
    public EditorFile? PendingReload { get; set; }
    public bool DiskChanged
    {
        get => _diskChanged;
        set
        {
            if (_diskChanged == value) return;
            _diskChanged = value;
            Changed();
            Changed(nameof(Label));
        }
    }

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public EditorFile File { get; set; } = file;
    public string Path => File.Path;
    public string Name => System.IO.Path.GetFileName(Path);
    public string Label => (IsDirty ? "● " : "") + (DiskChanged ? "! " : "") + Name;
    public bool IsDirty
    {
        get => _isDirty;
        set
        {
            if (_isDirty == value) return;
            _isDirty = value;
            Changed();
            Changed(nameof(Label));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
