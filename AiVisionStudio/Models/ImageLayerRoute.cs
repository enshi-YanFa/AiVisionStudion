using AiVisionStudio.Algorithm;

namespace AiVisionStudio.Models;

/// <summary>运行列表和参数预览共用的 IM 去向。未执行的动态绑定不能显示为 IM0。</summary>
internal readonly record struct ImageLayerRoute(int? Input, int? Output, int? Second = null, int? Third = null)
{
    private const int Bound = -2;

    internal static ImageLayerRoute Read(DriverDef tool, ParamBag p)
    {
        if (tool?.InputLayer == null && tool?.OutputLayer == null) return default;
        if (tool.Driver == "2D Calib Trans" && p.Bool("Full Field") && !p.Bool("Single Board")) return default;
        bool Dynamic(string key) => p.Bindings.ContainsKey(key) || p.Globals.ContainsKey(key);
        int Slot(string key, int fallback)
        {
            if (Dynamic(key) && p.Context == null) return Bound;
            var value = p.Raw(key);
            if (value == null && !Dynamic(key)) return fallback;
            return int.TryParse(value?.ToString(), out var index) ? index : Bound;
        }
        int? Layer(ParamSpec spec)
        {
            if (spec == null) return null;
            return Slot(spec.Name, int.TryParse(spec.Default?.ToString(), out var value) ? value : 0);
        }

        var input = Layer(tool.InputLayer);
        if (tool.Driver == "Basic Channel Split")
        {
            if (p.Context == null && Dynamic("Split Mode")) return new(input, Bound);
            return p.Str("Split Mode", "RGB").StartsWith("HSV", StringComparison.OrdinalIgnoreCase)
                ? new(input, Slot("IM Out H", 1), Slot("IM Out S", 2), Slot("IM Out V", 3))
                : new(input, Slot("IM Out R", 3), Slot("IM Out G", 2), Slot("IM Out B", 1));
        }
        if (tool.Driver == "Basic Blob Detect")
        {
            if (p.Context == null && Dynamic("IM Out Enable")) return new(input, Bound);
            if (!p.Bool("IM Out Enable")) return new(input, input);
        }
        var output = Layer(tool.OutputLayer);
        if (tool.HasOverlayOutput && output == -1) output = input;
        return new(input, output);
    }
    
    private static string Label(int? index) => index is >= 0 ? $"IM{index}" : "绑定";
    internal string Caption => this == default ? "" : Input == null ? $"→ {Label(Output)}" :
        Output == null ? Label(Input) : Second != null ? $"{Label(Input)} → 3 层" : $"{Label(Input)} → {Label(Output)}";
    internal string Hint => Second != null ? $"点击选择输出图层  {Label(Output)} / {Label(Second)} / {Label(Third)}" :
        Output == null ? $"查看输入图层 {Label(Input)}" :
        Output == Bound ? "执行后显示绑定的输出图层" : $"点击查看输出图层 {Label(Output)}";
    
}

public partial class Operation
{
    private ImageLayerRoute _layers;
    internal ImageLayerRoute Layers
    {
        get => _layers;
        set
        {
            if (_layers == value) return;
            _layers = value;
            OnPropertyChanged(nameof(LayerCaption));
            OnPropertyChanged(nameof(LayerHint));
        }
    }
    public string LayerCaption => _layers.Caption;
    public string LayerHint => _layers.Hint;
}
