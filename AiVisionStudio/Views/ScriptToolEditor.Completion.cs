using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AiVisionStudio.Models;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

public partial class ScriptToolEditor
{
    private sealed record CompletionTarget(MainViewModel Model, Operation Operation, string Source, int Caret);
    private readonly DispatcherTimer _completionDelay = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private CancellationTokenSource _activeAnalysis;
    private CompletionTarget _completionTarget;
    private ScriptCompletionResult _completion;
    private bool _insertingCompletion;
    private bool _composing;
    private Window _completionWindow;

    private void InitializeCompletion()
    {
        _completionDelay.Tick += (_, _) =>
        {
            _completionDelay.Stop();
            QueueCompletion(explicitRequest: false);
        };
        PreviewKeyDown += OnCompletionKeyDown;
        CodeEditor.PreviewMouseDown += (_, _) => DismissCompletion();
        CodeEditor.LostKeyboardFocus += (_, _) => { _composing = false; DismissCompletion(); };
        CodeEditor.SelectionChanged += (_, _) =>
        {
            if (_completionTarget != null && !MatchesCompletion()) DismissCompletion();
        };
        CodeEditor.IsEnabledChanged += (_, _) => { if (!CodeEditor.IsEnabled) DismissCompletion(); };
        TextCompositionManager.AddPreviewTextInputStartHandler(CodeEditor, (_, e) =>
        {
            if (e.TextComposition.AutoComplete == TextCompositionAutoComplete.Off)
            {
                _composing = true;
                DismissCompletion();
            }
        });
        TextCompositionManager.AddPreviewTextInputHandler(CodeEditor, (_, _) => _composing = false);
        Loaded += (_, _) =>
        {
            _completionWindow = Window.GetWindow(this);
            if (_completionWindow != null) _completionWindow.Deactivated += OnCompletionWindowDeactivated;
        };
        Unloaded += (_, _) =>
        {
            DismissCompletion();
            if (_completionWindow != null) _completionWindow.Deactivated -= OnCompletionWindowDeactivated;
            _completionWindow = null;
        };
    }

    private void OnCompletionWindowDeactivated(object sender, EventArgs e) => DismissCompletion();

    // A closed window, a different script or a moved caret invalidates the pending replacement span.
    internal bool DismissCompletion()
    {
        bool active = _completionDelay.IsEnabled || _completionTarget != null;
        _completionDelay.Stop();
        _activeAnalysis?.Cancel();
        _completionTarget = null;
        _completion = null;
        if (CompletionPopup != null) CompletionPopup.IsOpen = false;
        return active;
    }

    private bool IsEditingCode => CodeEditor is { IsCSharp: true, IsKeyboardFocusWithin: true, IsEnabled: true, IsReadOnly: false }
        && !_composing;
    private bool CanComplete => IsEditingCode && CodeEditor.SelectionLength == 0;

    private bool MatchesCompletion() => _completionTarget is { } target && CanComplete
        && ReferenceEquals(DataContext, target.Model) && ReferenceEquals(target.Model.SelectedOperation, target.Operation)
        && CodeEditor.CaretIndex == target.Caret && CodeEditor.Text == target.Source;

    private void RequestCompletion(bool explicitRequest)
    {
        DismissCompletion();
        if (!IsEditingCode) return;
        if (explicitRequest) QueueCompletion(explicitRequest: true);
        else _completionDelay.Start();
    }

    // 自动提示等 WPF 更新完光标后取快照。已有分析运行时，只保留最后一个快照。
    private async void QueueCompletion(bool explicitRequest)
    {
        if (!CanComplete || DataContext is not MainViewModel model) return;
        var source = CodeEditor.Text;
        var caret = CodeEditor.CaretIndex;
        if (!explicitRequest && (caret <= 0 || !IsTrigger(source[caret - 1]))) return;
        _completionTarget = new(model, model.SelectedOperation, source, caret);
        if (_activeAnalysis != null) return;

        while (_completionTarget is { } target)
        {
            using var analysis = new CancellationTokenSource();
            _activeAnalysis = analysis;
            try
            {
                var inputs = target.Model.ScriptInputs.Select(n => n.Value).ToArray();
                var outputs = target.Model.ScriptDeclaredOutputs.Select(n => n.Value).ToArray();
                var globals = target.Model.Programs.SelectMany(p => p.Variables).Select(v => v.Name)
                    .Concat(target.Model.GlobalVars.Select(v => v.Name)).Distinct(StringComparer.Ordinal).ToArray();
                var result = await Task.Run(() => CSharpScriptCompletion.Get(target.Source, target.Caret, inputs, outputs, globals, analysis.Token));
                if (ReferenceEquals(_completionTarget, target) && MatchesCompletion() && result?.Items.Count > 0)
                    ShowCompletion(target.Caret, result);
            }
            catch (Exception error)
            {
                Trace.TraceWarning("C# 编辑器补全失败：{0}", error);
            }
            finally { _activeAnalysis = null; }
            if (ReferenceEquals(_completionTarget, target))
            {
                if (_completion == null) _completionTarget = null;
                break;
            }
        }
    }

    private void ShowCompletion(int caret, ScriptCompletionResult result)
    {
        var anchor = CodeEditor.GetRectFromCharacterIndex(caret);
        if (anchor.IsEmpty || anchor.Bottom < 0 || anchor.Top >= CodeEditor.ActualHeight ||
            anchor.Right < 0 || anchor.Left >= CodeEditor.ActualWidth) return;
        _completion = result;
        CompletionList.ItemsSource = result.Items;
        CompletionList.SelectedIndex = 0;
        CompletionList.ScrollIntoView(CompletionList.SelectedItem);
        CompletionPopup.PlacementRectangle = anchor;
        CompletionPopup.IsOpen = true;
    }

    private static bool IsTrigger(char c) => char.IsLetterOrDigit(c) || c is '_' or '.' or '"';

    private void OnCompletionKeyDown(object sender, KeyEventArgs e)
    {
        if (!CodeEditor.IsKeyboardFocusWithin || !CodeEditor.IsCSharp || _composing) return;
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.Control && CanComplete)
        {
            RequestCompletion(explicitRequest: true);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && DismissCompletion()) { e.Handled = true; return; }
        if (_completionDelay.IsEnabled && e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.Up or Key.Down or Key.PageUp or Key.PageDown)
            DismissCompletion();
        if (_completion == null || Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key)
        {
            case Key.Up:
            case Key.Down:
                CompletionList.SelectedIndex = Math.Clamp(CompletionList.SelectedIndex + (e.Key == Key.Up ? -1 : 1),
                    0, CompletionList.Items.Count - 1);
                CompletionList.ScrollIntoView(CompletionList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Tab:
            case Key.Enter:
                e.Handled = InsertCompletion(CompletionList.SelectedItem as ScriptCompletionItem);
                break;
        }
    }

    private void OnCompletionClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject target &&
            ItemsControl.ContainerFromElement(CompletionList, target) is ListBoxItem { Content: ScriptCompletionItem item })
            e.Handled = InsertCompletion(item);
    }

    private bool InsertCompletion(ScriptCompletionItem item)
    {
        if (_completion == null || item == null || !MatchesCompletion()) return false;
        var span = _completion;
        DismissCompletion();
        _insertingCompletion = true;
        try
        {
            CodeEditor.Select(span.Start, span.Length);
            CodeEditor.SelectedText = item.Text;
            CodeEditor.Select(span.Start + item.Text.Length, 0);
        }
        finally { _insertingCompletion = false; }
        return true;
    }
}
