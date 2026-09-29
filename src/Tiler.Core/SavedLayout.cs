using System.Text.Json.Serialization;

namespace Tiler.Core;

/// <summary>A tiling saved to be restored after a restart, with windows identified by what outlives their handles.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(SavedWindow), "window")]
[JsonDerivedType(typeof(SavedSplit), "split")]
public abstract class SavedNode
{
    public IEnumerable<SavedWindow> Windows() => this switch
    {
        SavedWindow window => [window],
        SavedSplit split => split.First.Windows().Concat(split.Second.Windows()),
        _ => [],
    };
}

/// <param name="App">Which program the window belongs to and what kind of window it is.</param>
/// <param name="Title">Tells apart windows of the same app, when it still matches.</param>
/// <param name="Size">The window's free size, when it had one.</param>
public sealed class SavedWindow(string app, string title, FreeSize? size) : SavedNode
{
    public string App { get; } = app;
    public string Title { get; } = title;
    public FreeSize? Size { get; } = size;
}

public sealed class SavedSplit(SplitKind kind, double ratio, SavedNode first, SavedNode second) : SavedNode
{
    public SplitKind Kind { get; } = kind;
    public double Ratio { get; } = ratio;
    public SavedNode First { get; } = first;
    public SavedNode Second { get; } = second;
}
