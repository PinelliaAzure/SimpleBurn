using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SimpleBurn.Models;

/// <summary>盘上文件条目（跨会话合并展示，支持勾选与拖拽导出）。</summary>
public sealed class DiscFileView : INotifyPropertyChanged
{
    public required int SessionIndex { get; init; }
    public required int SessionStartLba { get; init; }
    public required string Path { get; init; }

    public string Name => System.IO.Path.GetFileName(Path);
    public string SessionTag => $"会话 {SessionIndex}";

    /// <summary>图标视图里的扩展名徽标。</summary>
    public string Badge
    {
        get
        {
            string ext = System.IO.Path.GetExtension(Name).TrimStart('.').ToUpperInvariant();
            return ext.Length is > 0 and <= 4 ? ext : "文件";
        }
    }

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
