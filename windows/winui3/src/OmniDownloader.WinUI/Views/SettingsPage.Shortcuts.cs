using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OmniDownloader.WinUI.Core.Services;
using OmniDownloader.WinUI.Helpers;
using OmniDownloader.WinUI.Services;
using Windows.System;
using Windows.UI.Core;

namespace OmniDownloader.WinUI.Views;

public sealed partial class SettingsPage
{
    private readonly Dictionary<string, (Button BindBtn, TextBlock LabelText, Button ResetBtn)> _shortcutRows = new(StringComparer.OrdinalIgnoreCase);
    private string? _recordingActionId;
    private KeyEventHandler? _shortcutCaptureHandler;

    public bool QuickPasteEnabled
    {
        get => ShortcutBindingsService.ResolveEffectiveBinding(
            AppServices.Current.LocalState.Current.CustomShortcuts, ShortcutActionIds.QuickParse).Length > 0;
        set
        {
            var state = AppServices.Current.LocalState;
            if (value) state.Current.CustomShortcuts.Remove(ShortcutActionIds.QuickParse);
            else state.Current.CustomShortcuts[ShortcutActionIds.QuickParse] = string.Empty;
            state.SaveDeferred();
            RefreshShortcutsEditor();
        }
    }

    private void InitializeShortcutsEditor()
    {
        if (CustomShortcutsListPanel is null) return;
        RefreshShortcutsEditor();
    }

    private void RefreshShortcutsEditor()
    {
        if (CustomShortcutsListPanel is null) return;
        var loc = AppServices.Current.Loc;
        var overrides = AppServices.Current.LocalState.Current.CustomShortcuts;

        if (_shortcutRows.Count == 0)
        {
            CustomShortcutsListPanel.Children.Clear();
            foreach (var spec in ShortcutBindingsService.AllActions)
            {
                if (spec.ActionId == ShortcutActionIds.QuickParse) continue;
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var label = new TextBlock
                {
                    Text = loc.T(spec.LabelKey),
                    FontSize = 12.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                };
                Grid.SetColumn(label, 0);
                row.Children.Add(label);

                var bindBtn = new Button
                {
                    MinWidth = 148,
                    Padding = new Thickness(10, 4, 10, 4),
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    Tag = spec.ActionId
                };
                ToolTipService.SetToolTip(bindBtn, loc.T("点击录制新快捷键"));
                bindBtn.Click += ShortcutBindBtn_Click;
                bindBtn.LostFocus += ShortcutBindBtn_LostFocus;
                Grid.SetColumn(bindBtn, 1);
                row.Children.Add(bindBtn);

                var resetBtn = new Button
                {
                    Padding = new Thickness(8, 4, 8, 4),
                    FontSize = 12,
                    Content = new FontIcon { Glyph = "\uE7A7", FontSize = 12 },
                    Tag = spec.ActionId
                };
                ToolTipService.SetToolTip(resetBtn, loc.T("恢复此项默认快捷键"));
                resetBtn.Click += ShortcutResetBtn_Click;
                Grid.SetColumn(resetBtn, 2);
                row.Children.Add(resetBtn);

                CustomShortcutsListPanel.Children.Add(row);
                _shortcutRows[spec.ActionId] = (bindBtn, label, resetBtn);
            }
        }

        var anyModified = !QuickPasteEnabled;
        foreach (var spec in ShortcutBindingsService.AllActions)
        {
            if (!_shortcutRows.TryGetValue(spec.ActionId, out var entry)) continue;
            entry.LabelText.Text = loc.T(spec.LabelKey);
            var isRecording = string.Equals(_recordingActionId, spec.ActionId, StringComparison.OrdinalIgnoreCase);
            var effective = ShortcutBindingsService.ResolveEffectiveBinding(overrides, spec.ActionId);
            var modified = ShortcutBindingsService.IsModified(overrides, spec.ActionId);
            if (modified) anyModified = true;

            entry.BindBtn.Content = isRecording
                ? loc.T("请按下快捷键...")
                : (string.IsNullOrEmpty(effective) ? loc.T("未绑定") : ShortcutBindingsService.FormatDisplay(effective));
            entry.ResetBtn.IsEnabled = modified && !isRecording;
        }
        if (ResetAllShortcutsBtn is not null) ResetAllShortcutsBtn.IsEnabled = anyModified;
    }

    private void ShortcutBindBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string actionId } btn) return;
        if (string.Equals(_recordingActionId, actionId, StringComparison.OrdinalIgnoreCase))
        {
            CancelShortcutRecording();
            return;
        }
        BeginShortcutRecording(actionId, btn);
    }

    private void ShortcutBindBtn_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string actionId }
            && string.Equals(_recordingActionId, actionId, StringComparison.OrdinalIgnoreCase))
        {
            CancelShortcutRecording();
        }
    }

    private void BeginShortcutRecording(string actionId, Button btn)
    {
        CancelShortcutRecording();
        _recordingActionId = actionId;
        ShortcutKeyHelper.IsRecordingShortcut = true;
        if (ShortcutConflictBar is not null) ShortcutConflictBar.IsOpen = false;

        _shortcutCaptureHandler ??= OnShortcutPreviewKeyDown;
        RemoveHandler(UIElement.PreviewKeyDownEvent, _shortcutCaptureHandler);
        AddHandler(UIElement.PreviewKeyDownEvent, _shortcutCaptureHandler, true);

        RefreshShortcutsEditor();
        btn.Focus(FocusState.Programmatic);
    }

    private void CancelShortcutRecording()
    {
        var wasRecording = _recordingActionId is not null || ShortcutKeyHelper.IsRecordingShortcut;
        _recordingActionId = null;
        ShortcutKeyHelper.IsRecordingShortcut = false;
        if (_shortcutCaptureHandler is not null)
        {
            RemoveHandler(UIElement.PreviewKeyDownEvent, _shortcutCaptureHandler);
        }
        if (wasRecording) RefreshShortcutsEditor();
    }

    private void OnShortcutPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_recordingActionId is not { } actionId) return;

        var key = e.Key;
        if (ShortcutKeyHelper.IsModifierKey(key)) return;

        e.Handled = true;
        var loc = AppServices.Current.Loc;
        var state = AppServices.Current.LocalState;
        var overrides = state.Current.CustomShortcuts;

        if (key == VirtualKey.Escape)
        {
            CancelShortcutRecording();
            return;
        }

        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);

        // 无修饰键按 Backspace / Delete 显式禁用该动作快捷键
        if (!ctrl && !alt && !shift && key is VirtualKey.Back or VirtualKey.Delete)
        {
            overrides[actionId] = string.Empty;
            state.SaveDeferred();
            if (ShortcutConflictBar is not null) ShortcutConflictBar.IsOpen = false;
            CancelShortcutRecording();
            RefreshShortcutsEditor();
            return;
        }

        var keyName = ShortcutKeyHelper.ToKeyName(key);
        if (keyName is null)
        {
            ShowShortcutError(loc.T("暂不支持该按键"), actionId);
            return;
        }

        var parsed = new ParsedShortcut(ctrl, alt, shift, keyName);
        if (ShortcutBindingsService.IsReservedSystemOrTextShortcut(parsed))
        {
            ShowShortcutError(loc.T("该组合与系统或文本编辑冲突，请添加 Ctrl/Alt 或改用其他键"), actionId);
            return;
        }

        var normalized = ShortcutBindingsService.FormatNormalized(parsed);
        var conflictId = ShortcutBindingsService.FindConflictActionId(overrides, actionId, normalized);
        if (conflictId is not null)
        {
            var conflictLabel = loc.T(ShortcutBindingsService.GetSpec(conflictId)?.LabelKey ?? conflictId);
            ShowShortcutError(loc.T("与「%s」冲突，请更换其他组合键", conflictLabel), actionId);
            return;
        }

        var spec = ShortcutBindingsService.GetSpec(actionId);
        if (spec is not null && string.Equals(normalized, spec.DefaultBinding, StringComparison.OrdinalIgnoreCase))
        {
            overrides.Remove(actionId);
        }
        else
        {
            overrides[actionId] = normalized;
        }
        state.SaveDeferred();
        if (ShortcutConflictBar is not null) ShortcutConflictBar.IsOpen = false;
        CancelShortcutRecording();
        RefreshShortcutsEditor();
    }

    private void ShowShortcutError(string message, string actionId)
    {
        if (ShortcutConflictBar is not null)
        {
            ShortcutConflictBar.Message = message;
            ShortcutConflictBar.IsOpen = true;
        }
        if (_shortcutRows.TryGetValue(actionId, out var entry))
        {
            Motion.PlayValidationShake(entry.BindBtn);
        }
    }

    private void ShortcutResetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string actionId }) return;
        CancelShortcutRecording();
        AppServices.Current.LocalState.Current.CustomShortcuts.Remove(actionId);
        AppServices.Current.LocalState.SaveDeferred();
        if (ShortcutConflictBar is not null) ShortcutConflictBar.IsOpen = false;
        RefreshShortcutsEditor();
    }

    private void ResetAllShortcutsBtn_Click(object sender, RoutedEventArgs e)
    {
        CancelShortcutRecording();
        AppServices.Current.LocalState.Current.CustomShortcuts.Clear();
        QuickPasteToggle.IsOn = true;
        AppServices.Current.LocalState.SaveDeferred();
        if (ShortcutConflictBar is not null) ShortcutConflictBar.IsOpen = false;
        RefreshShortcutsEditor();
    }
}
