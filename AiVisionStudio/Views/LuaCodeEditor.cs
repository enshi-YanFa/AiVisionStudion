using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace AiVisionStudio.Views;

/// <summary>Source editor shared by Lua expressions and script tools. Token colors follow the active language.</summary>
public sealed class LuaCodeEditor : TextBox
{
    private LuaSyntaxViewport _syntax;
    private ScrollViewer _scrollHost;
    internal bool IsCSharp { get; private set; }

    internal void SetCSharpMode(bool enabled)
    {
        IsCSharp = enabled;
        _syntax?.InvalidateVisual();
    }

    public LuaCodeEditor()
    {
        var template = new ControlTemplate(typeof(LuaCodeEditor));
        var grid = new FrameworkElementFactory(typeof(Grid));
        grid.SetBinding(Panel.BackgroundProperty, new Binding(nameof(Background)) { RelativeSource = RelativeSource.TemplatedParent });
        var scroller = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        scroller.SetValue(Control.BackgroundProperty, Brushes.Transparent);
        scroller.SetResourceReference(TemplateProperty, "EditorScrollViewerTemplate");
        grid.AppendChild(scroller);
        var syntax = new FrameworkElementFactory(typeof(LuaSyntaxViewport), "Syntax");
        syntax.SetValue(IsHitTestVisibleProperty, false);
        grid.AppendChild(syntax);
        template.VisualTree = grid; Template = template;
        TextChanged += (_, _) => RefreshHighlightAfterLayout();
        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => RefreshHighlightAfterLayout()));
        SizeChanged += (_, _) => RefreshHighlightAfterLayout();
        SelectionChanged += (_, _) => { if (_syntax != null && (SelectionLength > 0 || _syntax.ShowingSelection)) _syntax.InvalidateVisual(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Handled || e.Key != Key.Enter || IsReadOnly || !IsEnabled) return;
            var line = GetLineIndexFromCharacterIndex(CaretIndex);
            if (line < 0) return;
            var start = GetCharacterIndexFromLineIndex(line);
            if (start < 0) return;
            var text = Text[start..Math.Min(CaretIndex, Text.Length)];
            var indent = new string(text.TakeWhile(c => c is ' ' or '\t').ToArray());
            bool indentBlock = IsCSharp ? text.TrimEnd().EndsWith('{') : Regex.IsMatch(text.TrimEnd(), @"\b(then|do|function)\b[^\r\n]*$");
            if (indentBlock) indent += "    ";
            var position = SelectionStart;
            SelectedText = Environment.NewLine + indent;
            CaretIndex = position + Environment.NewLine.Length + indent.Length;
            // 自定义换行绕过了 TextBox 的默认按键处理，需让新行完整进入可视区。
            var caretLine = GetLineIndexFromCharacterIndex(CaretIndex);
            if (caretLine >= 0) ScrollToLine(caretLine);
            e.Handled = true;
        };
    }
    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _scrollHost = GetTemplateChild("PART_ContentHost") as ScrollViewer;
        _syntax = GetTemplateChild("Syntax") as LuaSyntaxViewport;
        if (_syntax != null) _syntax.Owner = this;
        SetCurrentValue(CaretBrushProperty, Brushes.White);
        RefreshHighlightAfterLayout();
    }

    internal FrameworkElement TextView => _scrollHost?.Content as FrameworkElement;

    private bool _layoutPending;
    private void RefreshHighlightAfterLayout()
    {
        if (_syntax == null || _layoutPending) return;
        _layoutPending = true;
        Dispatcher.InvokeAsync(() =>
        {
            _layoutPending = false;
            _syntax?.InvalidateVisual();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }
}

public sealed class LuaSyntaxViewport : FrameworkElement
{
    internal LuaCodeEditor Owner { get; set; }
    internal bool ShowingSelection { get; private set; }
    private static readonly Regex LuaTokens = new(@"(?<comment>--[^\r\n]*)|(?<str>""(?:\\.|[^""\\\r\n])*""|'(?:\\.|[^'\\\r\n])*')|(?<keyword>\b(?:and|break|do|else|elseif|end|for|function|goto|if|in|local|not|or|repeat|return|then|until|while)\b)|(?<constant>\b(?:true|false|nil)\b)|(?<number>\b\d+(?:\.\d+)?(?:[eE][+-]?\d+)?\b)", RegexOptions.Compiled);
    private static readonly Regex CSharpTokens = new(
        """(?<comment>//[^\r\n]*|/\*[\s\S]*?(?:\*/|\z))|(?<str>\$?@"(?:""|[^"])*"|@?\$?"(?:\\.|[^"\\\r\n])*"|'(?:\\.|[^'\\\r\n])*')|(?<keyword>\b(?:var|void|bool|byte|short|int|long|float|double|decimal|string|char|object|dynamic|new|if|else|for|foreach|while|do|in|of|switch|case|default|break|continue|return|throw|try|catch|finally|is|as|out|ref|using|typeof|nameof|checked|unchecked|static|const|async|await|yield)\b)|(?<constant>\b(?:true|false|null)\b)|(?<number>\b(?:0[xX][\da-fA-F_]+|\d[\d_]*(?:\.\d[\d_]*)?(?:[eE][+-]?\d+)?)[fFdDmMuUlL]*\b)""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Brush Comment = Color("#969896"), Literal = Color("#B5BD68"), Keyword = Color("#B294BB"), Number = Color("#DE935F");
    private string _previousText;
    private Regex _previousLanguage;
    private Match[] _tokens = [];

    protected override void OnRender(DrawingContext drawing)
    {
        var editor = Owner;
        ShowingSelection = editor?.SelectionLength > 0;
        if (editor?.TextView is not { IsArrangeValid: true } view || ShowingSelection ||
            string.IsNullOrEmpty(editor.Text) || view.ActualWidth <= 0 || view.ActualHeight <= 0) return;
        int firstLine = editor.GetFirstVisibleLineIndex(), lastLine = editor.GetLastVisibleLineIndex();
        if (firstLine < 0 || lastLine < firstLine) return;
        var source = editor.Text;
        var language = editor.IsCSharp ? CSharpTokens : LuaTokens;
        if (!ReferenceEquals(source, _previousText) || language != _previousLanguage)
        {
            _tokens = language.Matches(source).ToArray();
            _previousText = source;
            _previousLanguage = language;
        }
        // Use the actual TextBox glyphs as an alpha mask. The underlying native text
        // remains visible even while typing, during IME composition and before layout.
        var viewport = view.TransformToVisual(this).TransformBounds(new Rect(view.RenderSize));
        // A VisualBrush captures the source visual with its parent-relative offset.
        // TextBoxView has an internal caret margin, independent of the editor padding.
        var viewbox = new Rect((Point)VisualTreeHelper.GetOffset(view), view.RenderSize);
        drawing.PushClip(new RectangleGeometry(viewport));
        drawing.PushOpacityMask(new VisualBrush(view)
        {
            AutoLayoutContent = false, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = viewbox,
            ViewportUnits = BrushMappingMode.Absolute, Viewport = viewport, TileMode = TileMode.None
        });
        int start = editor.GetCharacterIndexFromLineIndex(firstLine);
        int tokenIndex = Array.FindIndex(_tokens, m => m.Index + m.Length > start);
        for (int line = firstLine; tokenIndex >= 0 && tokenIndex < _tokens.Length && line <= lastLine; line++)
        {
            start = editor.GetCharacterIndexFromLineIndex(line);
            if (start < 0) break;
            int end = Math.Min(source.Length, start + editor.GetLineLength(line));
            while (end > start && source[end - 1] is '\r' or '\n') end--;
            for (int i = tokenIndex; i < _tokens.Length && _tokens[i].Index < end; i++)
            {
                var token = _tokens[i];
                int from = Math.Max(start, token.Index), until = Math.Min(end, token.Index + token.Length);
                if (until <= from) continue;
                var first = editor.GetRectFromCharacterIndex(from, false);
                var last = editor.GetRectFromCharacterIndex(until - 1, true);
                if (first.IsEmpty || last.IsEmpty) continue;
                var color = token.Groups["comment"].Success ? Comment : token.Groups["str"].Success ? Literal : token.Groups["keyword"].Success ? Keyword : Number;
                drawing.DrawRectangle(color, null, new Rect(first.TopLeft, last.BottomRight));
            }
            while (tokenIndex < _tokens.Length && _tokens[tokenIndex].Index + _tokens[tokenIndex].Length <= end) tokenIndex++;
        }
        drawing.Pop();
        drawing.Pop();
    }
    private static Brush Color(string hex)
    {
        var brush = (Brush)new BrushConverter().ConvertFromString(hex);
        brush.Freeze();
        return brush;
    }
}
