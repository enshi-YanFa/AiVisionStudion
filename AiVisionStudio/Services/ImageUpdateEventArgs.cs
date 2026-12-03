namespace AiVisionStudio.Services;

/// <summary>A loaded input can be previewed while the worker waits at its safe boundary.
/// It is not a completed inspection frame and must not replace an HMI result snapshot.</summary>
public sealed class ImageUpdateEventArgs : EventArgs
{
    public int Slot { get; }
    public bool IsIntermediate => true;
    private ImageUpdateEventArgs(int slot) => Slot = slot;
    public static ImageUpdateEventArgs Loaded(int slot) => new(slot);
}
