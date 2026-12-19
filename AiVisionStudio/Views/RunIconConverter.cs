using System.Globalization;
using System.Windows.Data;
using AiVisionStudio.Models;

namespace AiVisionStudio.Views;

public sealed class RunIconConverter : IValueConverter, IMultiValueConverter
{
    public object Convert(object value, Type type, object parameter, CultureInfo culture)
    {
        var hint = parameter as string == "Hint";
        if (value is ToolNode node)
        {
            if (hint) return node.IsLeaf ? StudioIcons.Hint(node.Driver) : node.Display;
            return StudioIcons.For(node.IsLeaf ? node.Driver : "@" + node.Label);
        }
        var driver = value as string ?? "";
        return hint ? StudioIcons.Hint(driver) : StudioIcons.For(driver);
    }

    public object Convert(object[] values, Type type, object parameter, CultureInfo culture) =>
        StudioIcons.For(values[0] as string, values[1] as string);

    public object ConvertBack(object value, Type type, object parameter, CultureInfo culture) => Binding.DoNothing;
    public object[] ConvertBack(object value, Type[] types, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
