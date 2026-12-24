namespace AiVisionStudio.Services;

/// <summary>A loaded input can be previewed while the worker waits at its safe boundary.
/// It is not a completed inspection frame and must not replace an HMI result snapshot.</summary>
public sealed class ImageUpdateEventArgs : EventArgs
{
    public int Slot { get; }
    public bool IsIntermediate => true;
    public bool IsCleared { get; }
    private ImageUpdateEventArgs(int slot, bool cleared = false) => (Slot, IsCleared) = (slot, cleared);
    public static ImageUpdateEventArgs Loaded(int slot) => new(slot);
    internal static ImageUpdateEventArgs Cleared(int slot) => new(slot, true);
}
