namespace Tiler.Core;

public abstract class LayoutNode
{
    public SplitNode? Parent { get; internal set; }

    internal abstract LayoutNode Clone();
}

/// <summary>A tile: one window, or several stacked as tabs with one of them in front.</summary>
public sealed class WindowNode : LayoutNode
{
    readonly List<nint> windows;

    public WindowNode(nint window) : this([window], window)
    {
    }

    WindowNode(List<nint> windows, nint active)
    {
        this.windows = windows;
        Active = active;
    }

    /// <summary>In tab order.</summary>
    public IReadOnlyList<nint> Windows => windows;

    /// <summary>The window in front.</summary>
    public nint Active { get; internal set; }

    public bool IsStack => windows.Count > 1;

    internal bool Contains(nint window) => windows.Contains(window);

    internal void Stack(nint window, bool activate = true)
    {
        windows.Add(window);
        if (activate)
            Active = window;
    }

    /// <summary>Takes a window out of the stack; the tab next to it comes to the front if it was.</summary>
    internal void Unstack(nint window)
    {
        int i = windows.IndexOf(window);
        windows.RemoveAt(i);
        if (Active == window)
            Active = windows[Math.Min(i, windows.Count - 1)];
    }

    internal void Replace(nint window, nint replacement)
    {
        windows[windows.IndexOf(window)] = replacement;
        if (Active == window)
            Active = replacement;
    }

    internal override LayoutNode Clone() => new WindowNode([.. windows], Active);
}

public sealed class SplitNode : LayoutNode
{
    public SplitNode(SplitKind kind, double ratio, LayoutNode first, LayoutNode second)
    {
        Kind = kind;
        Ratio = ratio;
        First = first;
        Second = second;
        first.Parent = this;
        second.Parent = this;
    }

    public SplitKind Kind { get; }

    /// <summary>Share of the area that goes to <see cref="First"/>.</summary>
    public double Ratio { get; internal set; }

    /// <summary>
    /// The two windows of this split are a pair of the same size: resizing one resizes the other.
    /// Counts only while both halves are single windows.
    /// </summary>
    public bool Linked { get; internal set; }

    public LayoutNode First { get; private set; }
    public LayoutNode Second { get; private set; }

    internal override LayoutNode Clone() => new SplitNode(Kind, Ratio, First.Clone(), Second.Clone()) { Linked = Linked };

    internal void ReplaceChild(LayoutNode child, LayoutNode replacement)
    {
        if (First == child)
            First = replacement;
        else if (Second == child)
            Second = replacement;
        else
            throw new InvalidOperationException("Not a child of this split.");
        replacement.Parent = this;
    }
}
