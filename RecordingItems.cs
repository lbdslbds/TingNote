using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.ComponentModel;
using TingNote.Core;

namespace TingNote;

public sealed partial class GroupItem(string? value, Preferences prefs)
{
    public string? Value { get; } = value;
    public string Name => Value switch { null => "全部录音", "" => "未分组", _ => Value };
    public Visibility Dot => Value is null ? Visibility.Collapsed : Visibility.Visible;
    public SolidColorBrush Color { get; } = Brush(prefs.GroupColors.GetValueOrDefault(value ?? "", GroupTags.Ungrouped));
    public override string ToString() => Name;

    internal static SolidColorBrush Brush(uint rgb, byte alpha = 255) =>
        new(Windows.UI.Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
}

public sealed partial class NoteItem(Note value, Preferences prefs, string length, Func<Note, MenuFlyout> commands) : INotifyPropertyChanged
{
    public Note Value { get; } = value;
    // Create a native context flyout only when the virtualized row is realized.
    public MenuFlyout Menu => commands(Value);
    public string Name => Value.Title;
    public string Date => Value.Started.ToString("yyyy/M/d HH:mm");
    public string Group => Value.Group;
    public Visibility HasGroup => Group.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public SolidColorBrush Accent { get; } = GroupItem.Brush(prefs.GroupColors.GetValueOrDefault(value.Group, GroupTags.Ungrouped));
    public SolidColorBrush Tint { get; } = GroupItem.Brush(prefs.GroupColors.GetValueOrDefault(value.Group), 32);
    public string Length { get; private set; } = length;
    public Visibility Selection { get; private set; } = Visibility.Collapsed;
    public event PropertyChangedEventHandler? PropertyChanged;
    public override string ToString() => Name;

    public void Mark(bool selected)
    {
        Selection = selected ? Visibility.Visible : Visibility.Collapsed;
        PropertyChanged?.Invoke(this, new(nameof(Selection)));
    }

    public void SetStatus(string status)
    {
        Length = status;
        PropertyChanged?.Invoke(this, new(nameof(Length)));
    }
}

public sealed partial class MainPage
{
    private void RefreshLiveLabel()
    {
        if (Notes.SelectedItem is NoteItem row) row.SetStatus(capture?.Paused == true ? "已暂停" : "录音中");
    }
}
