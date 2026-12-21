using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using OmniDownloader.WinUI.Helpers;
using Windows.System;
using Windows.UI.Core;

namespace OmniDownloader.WinUI.Controls;

internal sealed partial class PlaybackView
{
    static void SetShortcutTip(Button button, string label, string keys)
    {
        var caption = new TextBlock();
        Localized.SetText(caption, label);
        AutomationProperties.SetAcceleratorKey(button, keys);
        ToolTipService.SetToolTip(button, Row(10, caption, new TextBlock { Text = keys, Opacity = .72 }));
    }

    void ConfigurePlaylist()
    {
        if (items.Count < 2) return;
        NativeShellHelper.ConfigureFlyout(playlist);
        playlist.Placement = audio ? FlyoutPlacementMode.Top : FlyoutPlacementMode.Bottom;
        playlist.Opening += (_, _) =>
        {
            if (queueList is null)
            {
                // Build on first use. ListView only creates containers for visible rows.
                var labels = items.Select((item, i) =>
                {
                    var name = string.IsNullOrWhiteSpace(item.Title) ? Path.GetFileName(item.LocalFilePath) : item.Title;
                    return $"{i + 1}    {name}";
                }).ToArray();
                queueList = new ListView
                {
                    ItemsSource = labels,
                    MaxHeight = 320,
                    IsItemClickEnabled = true,
                    SelectionMode = ListViewSelectionMode.Single
                };
                Identify(queueList, "MediaQueueList");
                Localized.SetName(queueList, "播放队列");
                queueList.ItemClick += (_, args) =>
                {
                    var next = Array.IndexOf(labels, args.ClickedItem as string);
                    playlist.Hide();
                    if (next < 0 || next == index || disposed || transitionClosing) return;
                    pendingStepDirection = Math.Sign(next - index);
                    Load(next);
                };
                playlist.Content = queueList;
            }
            queueList.Width = Math.Clamp(ActualWidth - 64, 160, 360);
            queueList.SelectedIndex = index;
        };
        playlist.Opened += (_, _) =>
        {
            if (queueList?.SelectedItem is { } selected) queueList.ScrollIntoView(selected);
        };
    }

    void RequestSeek(double target)
    {
        if (disposed || transitionClosing || !timeline.Seek(target)) return;
        SyncTimeline();
        // The thumb and clock update immediately, even if decoding cannot keep up.
        if (!seekTimer.IsRunning) seekTimer.Start();
    }

    void CommitSeek()
    {
        seekTimer.Stop();
        if (!disposed && !transitionClosing && timeline.TryCommit(Environment.TickCount64, out var target))
            engine.Set("time-pos", target);
    }

    void EndDrag(object sender, PointerRoutedEventArgs args)
    {
        if (!timeline.Dragging) return;
        timeline.Dragging = false;
        CommitSeek();
        revealControls?.Invoke();
    }

    void HandlePlaybackKey(object sender, KeyRoutedEventArgs e)
    {
        if (disposed || transitionClosing || e.Handled) return;
        var key = e.Key;
        if (e.KeyStatus.WasKeyDown && key is VirtualKey.Space or VirtualKey.K or VirtualKey.M or
            VirtualKey.F or VirtualKey.I or VirtualKey.Escape or VirtualKey.PageUp or VirtualKey.PageDown)
        {
            e.Handled = true;
            return;
        }

        var ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;
        if (key is VirtualKey.PageUp or VirtualKey.PageDown || (ctrl && key is VirtualKey.Left or VirtualKey.Right))
        {
            if (items.Count > 1 && !e.KeyStatus.WasKeyDown) Step(key is VirtualKey.PageUp or VirtualKey.Left ? -1 : 1);
        }
        else if (ctrl) return;
        else if (key == VirtualKey.Escape) HandleWindowEscape();
        else if (key is VirtualKey.Space or VirtualKey.K)
        {
            canvasClickTimer?.Stop();
            Toggle();
            if (!audio) ShowCenterPlayBadge(paused);
        }
        else if (key is VirtualKey.Up or VirtualKey.Down or VirtualKey.M)
        {
            if (key == VirtualKey.M) ToggleMute();
            else volume.Value = Math.Clamp(volume.Value + (key == VirtualKey.Up ? 5 : -5), 0, 150);
            if (audio) audioVolumeIcon?.PulseVolumeChange();
            else ShowVolumeHudBanner();
        }
        else
        {
            var target = key switch
            {
                VirtualKey.Left => position - 5,
                VirtualKey.Right => position + 5,
                VirtualKey.J => position - 10,
                VirtualKey.L => position + 10,
                VirtualKey.Home => 0,
                >= VirtualKey.Number0 and <= VirtualKey.Number9 => duration * (key - VirtualKey.Number0) / 10,
                _ => double.NaN
            };
            if (double.IsNaN(target) || duration <= 0) return;
            RequestSeek(target);
            if (audio) AnimateVisualPulse(audioPosText, 1.08f, 160);
            else
            {
                AnimateVisualPulse(clock, 1.05f, 160);
                ShowTopToast($"{Time(position)} / {Time(duration)}", 1000);
            }
        }
        e.Handled = true;
        revealControls?.Invoke();
    }
}
