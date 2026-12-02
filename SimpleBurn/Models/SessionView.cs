using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SimpleBurn.Models;

/// <summary>会话面板里的一个会话（带可展开的文件勾选，文件级导出用）。</summary>
public sealed class SessionView : INotifyPropertyChanged
{
    public required DiscSession Session { get; init; }

    public int Index => Session.Index;
    public string VolumeLabel => Session.VolumeLabel;
    public string Summary => Session.Summary;
    public string FilesPreview => Session.FilesPreview;
    public ObservableCollection<SessionFileItem> Files { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool _expanded;
    public bool IsExpanded
    {
        get => _expanded;
        set { _expanded = value; Raise(); Raise(nameof(ExpandHint)); }
    }

    public string ExpandHint => IsExpanded ? "收起" : "选择文件";

    public void SelectAll(bool on)
    {
        foreach (var f in Files) f.IsSelected = on;
    }
}

/// <summary>会话内单个文件条目（勾选状态由界面双向绑定）。</summary>
public sealed class SessionFileItem : INotifyPropertyChanged
{
    public required string Path { get; init; }
    public string Name => System.IO.Path.GetFileName(Path);

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool _isSelected = true;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }
}
