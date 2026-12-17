using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using AiVisionStudio.Models;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

public partial class ScriptToolEditor : UserControl
{
    private static readonly Dictionary<string, string> LuaExamples = new()
    {
        ["读取与写入全局变量"] = "local value = GetFloatVariable(\"value\")\nSetFloatVariable(\"result\", value + 1)\nprintln(value)",
        ["输入变量判定"] = "if input0 ~= nil then\n    println(input0)\nelse\n    println(\"输入变量未绑定\")\nend",
        ["循环计算"] = "local sum = 0\nfor i = 1, 10 do\n    sum = sum + i\nend\nSetFloatVariable(\"sum\", sum)\nprintln(sum)"
    };
    private static readonly Dictionary<string, string> CSharpExamples = new()
    {
        ["读取绑定的测量值"] = "double height = Input<double>(\"input0\");\nSetOutput(\"value\", height);\nLog($\"高差 {height:F5} mm\");",
        ["输出数值与判定"] = "double height = Input<double>(\"input0\");\ndouble limit = GetGlobal<double>(\"高度上限\");\nSetOutput(\"value\", height);\nSetOutput(\"合格\", height <= limit);",
        ["写入全局变量"] = "double value = Input<double>(\"input0\");\nSetGlobal(\"本轮测量值\", value);\nSetOutput(\"value\", value);"
    };
    private static readonly string[] LuaFunctions = ["println(value)", "print(value)", "GetFloatVariable(name)", "SetFloatVariable(name, value)", "GetIntVariable(name)", "SetIntVariable(name, value)", "GetBoolVariable(name)", "SetBoolVariable(name, value)", "GetStringVariable(name)", "SetStringVariable(name, value)", "GetRecipeSet(index)", "math.abs(value)", "math.sqrt(value)", "string.format(format, value)"];
    private static readonly string[] CSharpFunctions =
    [
        "Input<double>(\"input0\")", "Input<int>(\"input0\")", "Input<bool>(\"input0\")", "Input<string>(\"input0\")",
        "SetOutput(\"value\", value);", "GetGlobal<double>(\"高度上限\")", "SetGlobal(\"本轮测量值\", value);",
        "Log(value.ToString());", "Math.Abs(value)", "Math.Sqrt(value)"
    ];
    private static readonly DependencyProperty CSharpModeProperty = DependencyProperty.Register(
        "CSharpMode", typeof(bool), typeof(ScriptToolEditor), new PropertyMetadata(false,
            (sender, change) => ((ScriptToolEditor)sender).ShowLanguage((bool)change.NewValue)));
    private IReadOnlyDictionary<string, string> _examples = LuaExamples;

    public ScriptToolEditor()
    {
        InitializeComponent();
        OutputList.SizeChanged += ExpressionToolEditor.SizeVariableColumns;
        InitializeCompletion();
        ShowLanguage(false);
        SetBinding(CSharpModeProperty, new Binding(nameof(MainViewModel.IsCSharpScript)));
    }

    private void ShowLanguage(bool csharp)
    {
        DismissCompletion();
        CodeEditor.SetCSharpMode(csharp);
        CodeEditor.ToolTip = csharp ? "输入时自动提示，也可按 Ctrl+空格。↑↓ 选择，Tab 或 Enter 插入，Esc 关闭提示。" : null;
        FunctionList.ItemsSource = csharp ? CSharpFunctions : LuaFunctions;
        _examples = csharp ? CSharpExamples : LuaExamples;
        ExampleList.ItemsSource = _examples.Keys;
        if (!csharp && ReferenceTabs.SelectedItem == OutputNamesTab) ReferenceTabs.SelectedIndex = 0;
    }
    private void OnCodeChanged(object sender, TextChangedEventArgs e)
    {
        if (LineNumbers == null) return;
        var count = Math.Max(1, CodeEditor.Text.Count(c => c == '\n') + 1);
        LineNumbers.Text = string.Join("\n", Enumerable.Range(1, count));
        if (!_insertingCompletion) RequestCompletion(explicitRequest: false);
    }
    private void OnCodeScroll(object sender, ScrollChangedEventArgs e)
    {
        // 行号和代码使用相同的可视高度，否则横向滚动条出现后行号会提前滚到底。
        if (LineScroller != null)
        {
            LineScroller.Height = e.ViewportHeight;
            LineScroller.ScrollToVerticalOffset(e.VerticalOffset);
        }
        if (CompletionPopup?.IsOpen == true && (e.VerticalChange != 0 || e.HorizontalChange != 0)) DismissCompletion();
    }
    private void OnInputBinding(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ParameterNode node && Window.GetWindow(this) is ParamsWindow window) window.OpenParameterBinding(node);
    }
    private void OnInsertFunction(object sender, MouseButtonEventArgs e) { if (FunctionList.SelectedItem is string value) Insert(value); }
    private void OnInsertExample(object sender, MouseButtonEventArgs e) { if (ExampleList.SelectedItem is string name && _examples.TryGetValue(name, out var value)) Insert(value); }
    private void Insert(string text)
    {
        if (CodeEditor.IsReadOnly || !CodeEditor.IsEnabled) return;
        text = text.ReplaceLineEndings(Environment.NewLine);
        int start = CodeEditor.SelectionStart;
        CodeEditor.SelectedText = text;
        CodeEditor.Select(start + text.Length, 0);
        CodeEditor.Focus();
    }
}

