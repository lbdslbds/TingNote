using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using TingNote.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;

namespace TingNote;

public sealed partial class MainPage
{
    private DataTransferManager? shares;
    private sealed record ShareRequest(Note Note, StorageFile Audio);
    private ShareRequest? pendingShare;

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (!Busy && current is { } note) Actions(note, true).ShowAt(More);
    }

    private async void Notes_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (Busy || Notes.SelectedItem is not NoteItem row || e.KeyStatus.IsMenuKeyDown ||
            (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0) return;
        if (e.Key == VirtualKey.Application || (e.Key == VirtualKey.F10 &&
            (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0))
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) row.Menu.ShowAt(Notes.ContainerFromItem(row) as FrameworkElement ?? Notes);
            return;
        }
        Func<Note, Task>? action = e.Key switch
        {
            VirtualKey.F2 => RenameAsync,
            VirtualKey.Delete => DeleteAsync,
            VirtualKey.S => ShareAsync,
            VirtualKey.O => LocateAsync,
            _ => null
        };
        if (action is null) return;
        e.Handled = true;
        if (!e.KeyStatus.WasKeyDown) await Guard(() => action(row.Value));
    }

    private MenuFlyout Actions(Note note, bool detail)
    {
        MenuFlyout menu = new();
        if (detail) menu.Placement = FlyoutPlacementMode.BottomEdgeAlignedRight;
        void Command(string title, string glyph, string key, Func<Note, Task> action)
        {
            var item = new MenuFlyoutItem
            {
                Text = title, Icon = new FontIcon { Glyph = glyph }, KeyboardAcceleratorTextOverride = key
            };
            item.Click += async (_, _) =>
            {
                if (!Busy && notes.Contains(note)) await Guard(() => action(note));
            };
            menu.Items.Add(item);
        }

        Command("共享", "\uE72D", "S", ShareAsync);
        if (detail) Command("复制音频文件", "\uE8C8", "", CopyAudioAsync);
        Command("重命名", "\uE8AC", "F2", RenameAsync);
        var move = new MenuFlyoutSubItem { Text = "移至分组", Icon = new FontIcon { Glyph = "\uE8DE" } };
        foreach (string name in prefs.Groups.Prepend(""))
        {
            var group = new GroupItem(name, prefs);
            var item = new MenuFlyoutItem
            {
                Text = group.Name,
                Icon = new FontIcon
                {
                    Glyph = name == note.Group ? "\uE73E" : "\uE91F",
                    Foreground = group.Color
                },
                IsEnabled = name != note.Group
            };
            item.Click += (_, _) =>
            {
                if (Busy || !notes.Contains(note)) return;
                try { EditNote(note, note.Title, name); }
                catch (Exception ex) { Warn(ex.Message); }
            };
            move.Items.Add(item);
        }
        move.Items.Add(new MenuFlyoutSeparator());
        var create = new MenuFlyoutItem { Text = "新建分组", Icon = new SymbolIcon(Symbol.Add) };
        create.Click += async (_, _) => await Guard(() => CreateGroupAsync(note));
        move.Items.Add(create);
        menu.Items.Add(move);
        Command("在文件夹中显示", "\uE838", "O", LocateAsync);
        if (detail)
        {
            var convert = new MenuFlyoutItem { Text = "重新转写", Icon = new SymbolIcon(Symbol.Microphone) };
            convert.Click += Transcribe_Click;
            menu.Items.Add(convert);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        Command("删除", "\uE74D", "Delete", DeleteAsync);
        return menu;
    }

    private void EditNote(Note note, string title, string group)
    {
        library.Edit(note, title, group);
        string? filter = Group is null ? null : note.Group;
        changing = true;
        Search.Text = "";
        RefreshGroups(filter, note);
        if (Notes.SelectedItem is NoteItem item) Notes.ScrollIntoView(item);
    }

    private async Task RenameAsync(Note note)
    {
        var box = new TextBox { Header = "录音标题", Text = note.Title, MaxLength = 120 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(box, "RenameTitle");
        var dialog = Dialog("重命名", box, "保存");
        dialog.DefaultButton = ContentDialogButton.Primary;
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(box.Text);
        dialog.Opened += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) EditNote(note, box.Text, note.Group);
    }

    private async Task DeleteAsync(Note note)
    {
        var dialog = Dialog("删除录音？", $"将永久删除「{note.Title}」的音频、文字、提醒和摘要。", "删除");
        dialog.DefaultButton = ContentDialogButton.Close;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (current == note) ResetPlayer();
        library.Delete(note);
        notes.Remove(note);
        RefreshList(current);
    }

    private async Task LocateAsync(Note note)
    {
        var folder = await StorageFolder.GetFolderFromPathAsync(library.Recordings);
        var options = new FolderLauncherOptions();
        options.ItemsToSelect.Add(await StorageFile.GetFileFromPathAsync(library.Audio(note)));
        if (!await Launcher.LaunchFolderAsync(folder, options)) Warn("无法定位录音文件。");
    }

    private async Task ShareAsync(Note note)
    {
        if (pendingShare is not null) return;
        var file = await StorageFile.GetFileFromPathAsync(library.Audio(note));
        if (pendingShare is not null || !notes.Contains(note) || !IsLoaded) return;
        var request = pendingShare = new ShareRequest(note, file);
        try
        {
            var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(App.Shell.AppWindow.Id);
            if (shares is null)
            {
                shares = DataTransferManagerInterop.GetForWindow(hwnd);
                shares.DataRequested += ProvideAudio;
            }
            DataTransferManagerInterop.ShowShareUIForWindow(hwnd);
            // The shell can accept the call without ever requesting the file.
            await Task.Delay(TimeSpan.FromSeconds(6));
        }
        catch (Exception)
        {
            if (ReferenceEquals(pendingShare, request)) pendingShare = null;
            OfferFileCopy(note);
            return;
        }
        if (ReferenceEquals(pendingShare, request))
        {
            pendingShare = null;
            OfferFileCopy(note);
        }
    }

    private void OfferFileCopy(Note note)
    {
        if (!IsLoaded || Busy || !notes.Contains(note)) return;
        Warn($"Windows 共享未响应。可以复制「{note.Title}」的音频文件，再粘贴到目标应用。", true);
        var copy = new Button { Content = "复制音频文件" };
        copy.Click += async (_, _) => await Guard(() => CopyAudioAsync(note));
        Banner.ActionButton = copy;
    }

    private async Task CopyAudioAsync(Note note)
    {
        var file = await StorageFile.GetFileFromPathAsync(library.Audio(note));
        var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        data.SetStorageItems(new IStorageItem[] { file }, true);
        var localOnly = new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false };
        if (!Clipboard.SetContentWithOptions(data, localOnly))
            throw new InvalidOperationException("无法复制音频文件，请稍后重试。");
        Clipboard.Flush();
        Warn($"已复制「{note.Title}」的音频文件。", true);
    }

    private void ProvideAudio(DataTransferManager sender, DataRequestedEventArgs args)
    {
        if (pendingShare is not { } entry) { args.Request.FailWithDisplayText("请重新选择一条录音。"); return; }
        try
        {
            var data = args.Request.Data;
            data.Properties.Title = entry.Note.Title;
            data.SetStorageItems(new IStorageItem[] { entry.Audio }, true);
        }
        catch (Exception) { args.Request.FailWithDisplayText("无法共享，请检查录音文件。"); }
        finally { pendingShare = null; }
    }
}
