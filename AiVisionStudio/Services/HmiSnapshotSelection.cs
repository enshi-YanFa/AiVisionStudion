using AiVisionStudio.Models;

namespace AiVisionStudio.Services;

/// <summary>Registers and values consumed by a declarative HMI board. Editors and boards with
/// dynamic data actions can still request a complete snapshot.</summary>
internal sealed class HmiSnapshotSelection
{
    private readonly HashSet<string> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _images = [];
    private readonly HashSet<int> _clouds = [];
    private readonly HashSet<int> _profiles = [];

    public static HmiSnapshotSelection FromDocument(HmiDocument document)
    {
        if (document == null) return null;
        var selection = new HmiSnapshotSelection();
        foreach (var element in document.AllElements)
        {
            if (element.IsGroup || element.Type == "group") continue;
            switch (element.Type)
            {
                case "TwoD": selection._images.Add((int)element.GetNumber("option.sceneIM")); break;
                case "ThreeD": selection._clouds.Add((int)element.GetNumber("option.sceneIM")); break;
                case "OneD": selection._profiles.Add((int)element.GetNumber("option.sceneIM")); break;
                case "TextCommon":
                case "TextStateAssociation":
                case "TimeCommon":
                case "NGStatistics":
                case "NGStatisticsSearch":
                case "SquareButton":
                    break;
                default:
                    // A component may retrieve additional references at runtime, e.g. a recipe or MES mapping.
                    return null;
            }
            if (element.Actions.Any(action => action.Event is not ("cycleOperation" or "cycle" or "suspend" or "stop")))
                return null;
            foreach (var binding in element.Bindings)
            {
                if (binding.Kind is not (HmiBindingKind.GlobalVariable or HmiBindingKind.OperatorOutput)) continue;
                // The bridge checks literal dotted keys first, then resolves record/array members on the root.
                string reference = binding.Reference;
                selection._values.Add(reference);
                int member = reference.IndexOfAny(['.', '[']);
                if (member > 0) selection._values.Add(reference[..member]);
            }
        }
        return selection;
    }

    public bool IncludesValue(string reference) => _values.Contains(reference);
    public bool IncludesImage(int index) => _images.Contains(index);
    public bool IncludesCloud(int index) => _clouds.Contains(index);
    public bool IncludesProfile(int index) => _profiles.Contains(index);
    public bool IncludesOverlays(int index) => index < 0
        ? _images.Count + _clouds.Count + _profiles.Count > 0
        : IncludesImage(index) || IncludesCloud(index) || IncludesProfile(index);
}
