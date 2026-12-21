using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using System.Collections;
using System.Globalization;
using AiVisionStudio.Algorithm;

namespace AiVisionStudio.Models;

/// <summary>全局变量一行（名称/类型/值）。</summary>
public class VarRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler PropertyChanged;
    public string Name { get; set; } = "";
    private string _outputDriver;
    private string _displayName;
    public string DisplayName => _displayName ?? Name;
    public string NameHint => DisplayName == Name ? Name : $"{DisplayName}\n原始字段  {Name}";

    internal VarRow ForOutput(string driver, bool member = false)
    {
        _outputDriver = driver;
        _displayName = DriverCatalog.OutputLabel(driver, Name, member);
        return this;
    }
    public string Type { get; set; } = "";
    public string Value { get; set; } = "";
    public bool IsFail => Value != null && (Value.Contains("NG") || Value.Contains("False"));
    public ObservableCollection<VarRow> Children { get; } = new();
    private JsonElement? _native;
    private bool _loaded;
    private object _owned;
    private bool _hasOwned;
    internal object OwnedValue => _hasOwned ? _owned : null;

    // 固定查看同一算子时复用行和已展开的子树，避免刷新值时重置滚动、选中和展开状态。
    internal static void UpdateRows(ObservableCollection<VarRow> rows, IEnumerable<VarRow> values)
    {
        int index = 0;
        foreach (var next in values)
        {
            if (index == rows.Count) rows.Add(next);
            else if (rows[index].Name != next.Name || rows[index].Type != next.Type) rows[index] = next;
            else rows[index].UpdateFrom(next);
            index++;
        }
        while (rows.Count > index) rows.RemoveAt(rows.Count - 1);
    }

    private void UpdateFrom(VarRow next)
    {
        if (_loaded && next.Children.Count > 0) next.Expand();
        _outputDriver = next._outputDriver;
        if (_displayName != next._displayName)
        {
            _displayName = next._displayName;
            PropertyChanged?.Invoke(this, new(nameof(DisplayName)));
            PropertyChanged?.Invoke(this, new(nameof(NameHint)));
        }
        _native = next._native;
        _owned = next._owned;
        _hasOwned = next._hasOwned;
        _loaded = next._loaded;
        if (Value != next.Value)
        {
            Value = next.Value;
            PropertyChanged?.Invoke(this, new(nameof(Value)));
            PropertyChanged?.Invoke(this, new(nameof(IsFail)));
        }
        if (Children.Count != 0 || next.Children.Count != 0) UpdateRows(Children, next.Children);
    }

    public static VarRow FromOwned(string name, object value) => FromOwned(name, value, false);

    internal static VarRow FromOwned(string name, object value, bool signedHeight)
    {
        if (value is OpenCvSharp.Mat image)
            return new VarRow { Name = name, Type = "image", Value = image.IsDisposed ? "已释放" : $"{image.Width} × {image.Height}", _owned = image, _hasOwned = true };
        if (value is PointCloud cloud)
            return new VarRow { Name = name, Type = "pointcloud", Value = $"{cloud.Count:N0} 点", _owned = cloud, _hasOwned = true };
        string type;
        if(value is PointSet3D points)
        {
            type="pointset";
            value=new Dictionary<string,object>{{"Point Count",points.Count}};
        }
        else if(value?.GetType().Name=="PlaneObj")
        {
            type="plane";
            value=new Dictionary<string,object>{{"Position",value.GetType().GetProperty("Position")?.GetValue(value)},
                {"Normal",value.GetType().GetProperty("Normal")?.GetValue(value)}};
        }
        else type=value switch
        {
            null=>"nil",bool=>"bool",byte or short or int or long or uint or ulong=>"int",
            float or double or decimal=>"float",IDictionary=>"group",IEnumerable when value is not string=>"array",_=>"string"
        };
        var count=value is ICollection collection?collection.Count:0;
        var row=new VarRow{Name=name,Type=type,Value=type is "group" or "plane" or "pointset"?"":type=="array"?$"[{count}]":value==null?"nil":Convert.ToString(value,CultureInfo.InvariantCulture),_owned=value,_hasOwned=true};
        if (value is float or double or decimal)
        {
            int digits = AiVisionStudio.Services.StudioSettings.Current.DecimalPlaces;
            if (name == "高差绝对值 (mm)") digits = Math.Max(5, digits);
            if (name is "毫米每像素" or "相对最低层比例" or "高度补偿系数") digits = Math.Max(9, digits);
            if (name is "补偿前长度mm" or "板面至物料高差mm" or "原始层验证最大误差mm") digits = Math.Max(6, digits);
            if (name is "实际面积mm²" or "面积补偿量mm²" or "最低层参考面积mm²" or "补偿前面积mm²") digits = Math.Max(6, digits);
            if (name is "长度补偿量mm" or "最低层参考长度mm" or "被测面高度mm" or "图案面高度mm"
                or "相邻层验证最大误差mm" or "相邻层最大间距误差mm") digits = Math.Max(6, digits);
            if (name is "拟合RMSmm" or "留点最大误差mm" or "最大间距误差mm" or "实际长度mm" or "分区验证最大误差mm" or "补偿前最大误差mm"
                or "验证最大偏差mm" or "验证平均绝对偏差mm" or "两端间距差mm" or "起点间距mm" or "终点间距mm")
                digits = Math.Max(6, digits);
            string format = "F" + digits;
            if (signedHeight)
            {
                string number = "0." + new string('0', Math.Max(5, digits));
                format = "+" + number + ";-" + number + ";" + number;
            }
            row.Value = Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString(format, CultureInfo.InvariantCulture);
        }
        if(type is "group" or "plane" or "pointset" || type=="array"&&count>0)row.Children.Add(new(){Name="…"});
        return row;
    }

    public static VarRow FromNative(JsonElement field, string name = null, string type = null, string groupType = null)
    {
        bool descriptor = field.ValueKind == JsonValueKind.Object && field.TryGetProperty("type", out _);
        var value = descriptor && field.TryGetProperty("value", out var data) ? data : field;
        type ??= descriptor ? field.GetProperty("type").GetString() : value.ValueKind switch
        { JsonValueKind.Array => "array", JsonValueKind.Object => "group", JsonValueKind.Number => "float", JsonValueKind.True or JsonValueKind.False => "bool", _ => "string" };
        groupType ??= descriptor && field.TryGetProperty("group_type", out var gt) ? gt.GetString() : null;
        var row = new VarRow
        {
            Name = name ?? (descriptor && field.TryGetProperty("name", out var n) ? n.GetString() : ""),
            Type = type == "group" && !string.IsNullOrEmpty(groupType) ? groupType : type,
            Value = value.ValueKind switch
            {
                JsonValueKind.Array => type == "array" ? $"[{value.GetArrayLength()}]" : "",
                JsonValueKind.Object => "", JsonValueKind.String => value.GetString(),
                JsonValueKind.Null => "nil", _ => value.GetRawText()
            },
            _native = descriptor ? field.Clone() : JsonSerializer.SerializeToElement(new { type, group_type = groupType, value })
        };
        if (value.ValueKind is JsonValueKind.Array && value.GetArrayLength() > 0 || value.ValueKind == JsonValueKind.Object)
            row.Children.Add(new VarRow { Name = "…" });
        return row;
    }

    public void Expand()
    {
        if (_loaded) return;
        LoadChildren();
        if (_outputDriver != null)
            foreach (var child in Children) child.ForOutput(_outputDriver, member: true);
    }

    private void LoadChildren()
    {
        if(_hasOwned)
        {
            _loaded=true;Children.Clear();
            if(_owned is IDictionary map)
                foreach(DictionaryEntry item in map)Children.Add(FromOwned(item.Key.ToString(),item.Value));
            else if(_owned is IEnumerable items&&_owned is not string)
            {int index=0;foreach(var item in items)Children.Add(FromOwned($"[{index++}]",item));}
            return;
        }
        if (!_native.HasValue) return;
        _loaded = true;
        Children.Clear();
        var field = _native.Value;
        var value = field.GetProperty("value");
        var type = field.GetProperty("type").GetString();
        var elementType = field.TryGetProperty("array_type", out var at) ? at.GetString() : null;
        var groupType = field.TryGetProperty("group_type", out var gt) ? gt.GetString() : null;
        if (value.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (var item in value.EnumerateArray())
                Children.Add(type == "array" ? FromNative(item, $"[{index++}]", elementType, groupType) : FromNative(item));
        }
        else if (value.ValueKind == JsonValueKind.Object)
            foreach (var item in value.EnumerateObject()) Children.Add(FromNative(item.Value, item.Name));
    }
}
