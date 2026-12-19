using System.Windows.Controls;
using System.Windows.Markup;

namespace AiVisionStudio.Views;

public sealed class StudioGlyphExtension : MarkupExtension
{
    public string Key { get; set; }
    public override object ProvideValue(IServiceProvider serviceProvider) => StudioIcons.For("#" + Key);
}

internal static class ViewGlyph
{
    internal static Image Create(string name) => new()
    {
        Width = 19, Height = 19, Source = StudioIcons.For("#" + name)
    };
}
