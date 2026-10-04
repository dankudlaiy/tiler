using System.Text.Json.Serialization;

namespace Tiler.Core;

/// <summary>A tiling saved to be restored after a restart, with windows identified by what outlives their handles.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(SavedWindow), "window")]
[JsonDerivedType(typeof(SavedSplit), "split")]
[JsonDerivedType(typeof(SavedTabs), "tabs")]
public abstract class SavedNode
{
    public IEnumerable<SavedWindow> Windows() => this switch
    {
        SavedWindow window => [window],
        SavedSplit split => split.First.Windows().Concat(split.Second.Windows()),
        SavedTabs tabs => tabs.Tabs,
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

/// <param name="Linked">The two windows were a pair of the same size.</param>
public sealed class SavedSplit(SplitKind kind, double ratio, SavedNode first, SavedNode second, bool linked = false) : SavedNode
{
    public SplitKind Kind { get; } = kind;
    public double Ratio { get; } = ratio;
    public SavedNode First { get; } = first;
    public SavedNode Second { get; } = second;
    public bool Linked { get; } = linked;
}

/// <summary>Windows stacked in one tile, in tab order.</summary>
/// <param name="Active">Index of the tab that was in front.</param>
public sealed class SavedTabs(List<SavedWindow> tabs, int active) : SavedNode
{
    public List<SavedWindow> Tabs { get; } = tabs;
    public int Active { get; } = active;
}
