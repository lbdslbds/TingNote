using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using TingNote.Core;

namespace TingNote;

public sealed partial class MainPage
{
    private async void ManageGroups_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (Busy) return;
        if (prefs.Groups.Count == 0)
        {
            if (await Dialog("管理分组", "尚未创建分组。创建后可以更改标签颜色，或移除不再使用的分组。", "新建分组")
                .ShowAsync() == ContentDialogResult.Primary) await CreateGroupAsync(null);
            return;
        }
        var colors = new Dictionary<string, uint>(prefs.GroupColors);
        var removed = new HashSet<string>();
        var rows = new StackPanel { Spacing = 5 };
        var content = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = "点击色块更改标签颜色。选择已用的颜色会交换两个分组的颜色。", TextWrapping = TextWrapping.Wrap },
                new ScrollViewer { Content = rows, MaxHeight = 300, HorizontalScrollMode = ScrollMode.Disabled },
                new TextBlock { Text = "删除分组后，录音会移到“未分组”，转写、提醒和摘要都会保留。", Style = (Style)Application.Current.Resources["Hint"] }
            }
        };
        var dialog = Dialog("管理分组", content, "保存");
        void Redraw()
        {
            rows.Children.Clear();
            int count = removed.Count;
            dialog.PrimaryButtonText = count == 0 ? "保存" : $"保存并删除 {count} 个分组";
            foreach (string name in prefs.Groups)
            {
                bool undo = removed.Contains(name);
                int total = notes.Count(n => n.Group == name);
                var dot = new Ellipse { Width = 19, Height = 19, Fill = GroupItem.Brush(colors[name]) };
                var change = new Button { Content = dot, Width = 38, Height = 38, Padding = new(0), IsEnabled = !undo };
                AutomationProperties.SetName(change, $"更改{name}的颜色");
                AutomationProperties.SetAutomationId(change, $"ChangeColor_{rows.Children.Count}");
                ToolTipService.SetToolTip(change, "更改标签颜色");
                change.Click += (_, _) => ShowPalette(change, name, colors, Redraw);
                var labels = new StackPanel
                {
                    Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = $"{total} 条录音" + (undo ? "  ·  待删除分组" : ""), Style = (Style)Application.Current.Resources["Hint"] }
                    }
                };
                ToolTipService.SetToolTip(labels, name);
                var remove = new Button
                {
                    Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                    Content = undo ? "撤销" : new FontIcon { Glyph = "\uE74D", FontSize = 16 }
                };
                AutomationProperties.SetName(remove, (undo ? "撤销删除" : "删除分组") + name);
                AutomationProperties.SetAutomationId(remove, $"RemoveGroup_{rows.Children.Count}");
                ToolTipService.SetToolTip(remove, undo ? "撤销删除" : "删除分组");
                remove.Click += (_, _) =>
                {
                    if (undo) removed.Remove(name); else removed.Add(name);
                    Redraw();
                };
                var row = new Grid { ColumnSpacing = 12, Padding = new(2, 6, 8, 6) };
                row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                Grid.SetColumn(labels, 1);
                Grid.SetColumn(remove, 2);
                row.Children.Add(change);
                row.Children.Add(labels);
                row.Children.Add(remove);
                rows.Children.Add(row);
            }
        }
        Redraw();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        string? select = Group;
        if (select is not null && removed.Contains(select)) select = "";
        var next = GroupTags.Normalize(prefs with
        {
            Groups = prefs.Groups.Where(g => !removed.Contains(g)).ToList(), GroupColors = colors
        }, []);
        try { library.SaveGroups(next, notes); prefs = next; }
        finally { RefreshGroups(select, current); }
    });

    private static void ShowPalette(Button target, string name, Dictionary<string, uint> colors, Action redraw)
    {
        var palette = new StackPanel { Spacing = 6 };
        var flyout = new Flyout { Content = palette };
        foreach (var line in GroupTags.Palette.Chunk(4))
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var (color, label) in line)
            {
                var swatch = new Grid { Width = 26, Height = 26, CornerRadius = new(13), Background = GroupItem.Brush(color) };
                if (colors[name] == color)
                    swatch.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 13, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) });
                var button = new Button
                {
                    Padding = new(5), Content = swatch,
                    Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
                };
                var owner = colors.FirstOrDefault(x => x.Value == color).Key;
                var tip = owner is null || owner == name ? label : $"{label} · 与「{owner}」交换";
                AutomationProperties.SetName(button, label);
                AutomationProperties.SetAutomationId(button, $"Color_{color:X6}");
                ToolTipService.SetToolTip(button, tip);
                button.Click += (_, _) =>
                {
                    flyout.Hide();
                    GroupTags.Choose(colors, name, color);
                    redraw();
                };
                row.Children.Add(button);
            }
            palette.Children.Add(row);
        }
        flyout.ShowAt(target);
    }
}
