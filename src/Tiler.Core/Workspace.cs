namespace Tiler.Core;

/// <summary>
/// The tiling of one monitor: a binary tree of splits filling <see cref="Bounds"/>.
/// Every window gets a tile; where a window goes depends on the point it was dropped at.
/// </summary>
public sealed class Workspace(IntRect bounds, int gap)
{
    public const double DefaultRatio = 0.5;

    /// <summary>Resizing never squeezes a tile below this share of its split.</summary>
    public const double MinRatio = 0.1;

    LayoutNode? root;

    public IntRect Bounds { get; set; } = bounds;
    public int Gap { get; set; } = gap;

    /// <summary>Smallest size each window accepts; tiles don't shrink below it while there is room.</summary>
    public Func<nint, IntSize>? MinSize { get; set; }

    /// <summary>
    /// Sizes of windows that can be smaller than their tiles, centred in them; the rest of the tile stays empty.
    /// A window without an entry fills its tile.
    /// Null: every window fills its tile, and resizing one only moves the borders with its neighbours.
    /// </summary>
    public Dictionary<nint, FreeSize>? FreeSizes { get; set; }

    public IEnumerable<nint> Windows => Leaves().Select(leaf => leaf.Window);
    public int Count => Leaves().Count();

    public bool Contains(nint window) => Find(window) != null;

    public Workspace Clone() => new(Bounds, Gap) { root = root?.Clone(), MinSize = MinSize, FreeSizes = FreeSizes };

    /// <summary>
    /// Adds a window. With a point, the tile nearest to it is split on the side the point is on;
    /// without one, the largest tile is split along its longer side.
    /// When that split can't fit the minimum sizes, the perpendicular split of the same tile is tried,
    /// and unless <paramref name="keepTarget"/> is set, the other tiles too, largest first.
    /// </summary>
    /// <param name="keepTarget">The user dropped the window on this tile: never move it to another one.</param>
    public void Add(nint window, IntPoint? point = null, bool keepTarget = false)
    {
        if (Contains(window))
            return;

        if (root == null)
        {
            root = new WindowNode(window);
            return;
        }

        var tiles = ArrangeLeaves();
        var candidates = new List<(nint Target, DropZone Zone)>();
        if (point is { } p)
        {
            var target = Nearest(tiles, p);
            AddWithRotation(candidates, target.Window, EdgeToward(tiles[target], p));
        }
        if (point == null || !keepTarget)
        {
            foreach (var (tile, rect) in tiles.OrderByDescending(t => (long)t.Value.Width * t.Value.Height))
                AddWithRotation(candidates, tile.Window, rect.Width >= rect.Height ? DropZone.Right : DropZone.Bottom);
        }

        var (targetWindow, zone) = FirstThatFits(candidates, (ws, t, z) => ws.InsertBeside(ws.Find(t)!, new WindowNode(window), z));
        InsertBeside(Find(targetWindow)!, new WindowNode(window), zone);
    }

    /// <summary>
    /// Adds a window where it was in a saved layout: beside the windows that were next to it then,
    /// on the same side and with the same share. False when none of them is here, or the window
    /// wouldn't fit there; <see cref="Add"/> is the fallback.
    /// </summary>
    /// <param name="saved">The saved layout the window is part of.</param>
    /// <param name="place">The window's own leaf in <paramref name="saved"/>.</param>
    /// <param name="resolve">The window that a saved leaf turned out to be, if any.</param>
    public bool AddLike(nint window, SavedNode saved, SavedWindow place, Func<SavedWindow, nint?> resolve)
    {
        if (Contains(window))
            return true;
        if (root == null)
        {
            root = new WindowNode(window);
            return true;
        }

        var path = PathTo(saved, place);
        if (path == null)
            return false;
        // Up from the window's own leaf: the first split whose other half has windows that are here now.
        for (int i = path.Count - 1; i >= 0; i--)
        {
            var split = path[i];
            SavedNode child = i + 1 < path.Count ? path[i + 1] : place;
            bool first = split.First == child;
            var nearby = (first ? split.Second : split.First).Windows()
                .Select(resolve).OfType<nint>().Select(Find).OfType<WindowNode>().ToList();
            if (nearby.Count == 0)
                continue;

            var trial = Clone();
            trial.InsertBeside(trial.CommonAncestor(nearby.Select(n => trial.Find(n.Window)!)), new WindowNode(window), split.Kind, first, split.Ratio);
            if (!trial.Fits())
                return false;
            InsertBeside(CommonAncestor(nearby), new WindowNode(window), split.Kind, first, split.Ratio);
            return true;
        }
        return false;
    }

    /// <summary>This layout, with each window's key from <paramref name="describe"/>; null when it's empty.</summary>
    public SavedNode? Save(Func<nint, (string App, string Title)> describe) => root == null ? null : Save(root, describe);

    SavedNode Save(LayoutNode node, Func<nint, (string App, string Title)> describe)
    {
        if (node is SplitNode split)
            return new SavedSplit(split.Kind, split.Ratio, Save(split.First, describe), Save(split.Second, describe));
        var window = ((WindowNode)node).Window;
        var (app, title) = describe(window);
        FreeSize? size = FreeSizes != null && FreeSizes.TryGetValue(window, out var s) ? s : null;
        return new SavedWindow(app, title, size);
    }

    /// <summary>The splits from the root of <paramref name="node"/> down to <paramref name="leaf"/>; null when it isn't there.</summary>
    static List<SavedSplit>? PathTo(SavedNode node, SavedWindow leaf)
    {
        if (node == leaf)
            return [];
        if (node is not SavedSplit split)
            return null;
        var path = PathTo(split.First, leaf) ?? PathTo(split.Second, leaf);
        path?.Insert(0, split);
        return path;
    }

    /// <summary>The smallest subtree holding all the given leaves.</summary>
    LayoutNode CommonAncestor(IEnumerable<WindowNode> leaves)
    {
        LayoutNode? common = null;
        foreach (var leaf in leaves)
        {
            if (common == null)
            {
                common = leaf;
                continue;
            }
            var above = new HashSet<LayoutNode>();
            for (LayoutNode? n = leaf; n != null; n = n.Parent)
                above.Add(n);
            while (!above.Contains(common))
                common = common.Parent!;
        }
        return common!;
    }

    /// <summary>
    /// Moves a tiled window to where it was dropped: over the centre of another tile the two swap,
    /// near its edge the window moves to that side of it. Dropping on its own tile changes nothing.
    /// </summary>
    public bool MoveTo(nint window, IntPoint point)
    {
        var leaf = Find(window);
        if (leaf == null)
            return false;

        var tiles = ArrangeLeaves();
        var target = Nearest(tiles, point);
        if (target == leaf)
            return false;

        var zone = DropZones.Hit(tiles[target], Clamp(point, tiles[target]));
        if (zone == DropZone.Center)
        {
            (leaf.Window, target.Window) = (target.Window, leaf.Window);
            return true;
        }

        var candidates = new List<(nint Target, DropZone Zone)>();
        AddWithRotation(candidates, target.Window, zone);
        (_, zone) = FirstThatFits(candidates, (ws, t, z) =>
        {
            var moved = ws.Find(window)!;
            ws.RemoveLeaf(moved);
            ws.InsertBeside(ws.Find(t)!, moved, z);
        });

        RemoveLeaf(leaf);
        InsertBeside(target, leaf, zone);
        return true;
    }

    /// <summary>True when every window gets at least its minimum size.</summary>
    public bool Fits()
    {
        if (root == null)
            return true;
        var min = MinSizeOf(root, []);
        return min.Width <= Bounds.Width && min.Height <= Bounds.Height;
    }

    /// <summary>The split as asked, then the perpendicular one on the same side (left becomes top, right becomes bottom).</summary>
    static void AddWithRotation(List<(nint, DropZone)> candidates, nint target, DropZone zone)
    {
        candidates.Add((target, zone));
        candidates.Add((target, zone switch
        {
            DropZone.Left => DropZone.Top,
            DropZone.Top => DropZone.Left,
            DropZone.Right => DropZone.Bottom,
            _ => DropZone.Right,
        }));
    }

    /// <summary>Tries each placement on a copy and returns the first that fits; the first one if none does.</summary>
    (nint Target, DropZone Zone) FirstThatFits(List<(nint Target, DropZone Zone)> candidates, Action<Workspace, nint, DropZone> place)
    {
        if (MinSize == null)
            return candidates[0];
        foreach (var candidate in candidates)
        {
            var trial = Clone();
            place(trial, candidate.Target, candidate.Zone);
            if (trial.Fits())
                return candidate;
        }
        return candidates[0];
    }

    /// <summary>Swaps two windows of this layout: each takes the other's tile.</summary>
    public bool Swap(nint a, nint b)
    {
        if (a == b || Find(a) is not { } first || Find(b) is not { } second)
            return false;
        (first.Window, second.Window) = (second.Window, first.Window);
        return true;
    }

    /// <summary>Puts another window into this window's tile.</summary>
    public bool Replace(nint window, nint replacement)
    {
        if (Contains(replacement) || Find(window) is not { } leaf)
            return false;
        leaf.Window = replacement;
        return true;
    }

    /// <summary>
    /// Gives every window in a row or column the same share: three side by side get a third each,
    /// even though they are two nested splits.
    /// </summary>
    public void Equalize()
    {
        if (root != null)
            Equalize(root, Bounds);
    }

    void Equalize(LayoutNode node, IntRect area)
    {
        if (node is not SplitNode split)
            return;
        int first = Parts(split.First, split.Kind), second = Parts(split.Second, split.Kind);
        int total = split.Kind == SplitKind.Columns ? area.Width : area.Height;
        // Equal parts once all the gaps between them are taken out; the first half keeps its inner gaps.
        double part = (total - (first + second - 1) * Gap) / (double)(first + second);
        double firstSize = first * part + (first - 1) * Gap;
        if (total > Gap)
            split.Ratio = Math.Clamp(firstSize / (total - Gap), MinRatio, 1 - MinRatio);
        var (a, b) = LayoutMath.SplitArea(area, split.Kind, split.Ratio, Gap);
        Equalize(split.First, a);
        Equalize(split.Second, b);
    }

    /// <summary>How many equal parts the node takes along <paramref name="kind"/>: splits of the same kind add up.</summary>
    static int Parts(LayoutNode node, SplitKind kind) =>
        node is SplitNode split && split.Kind == kind ? Parts(split.First, kind) + Parts(split.Second, kind) : 1;

    public bool Remove(nint window)
    {
        if (Find(window) is not { } leaf)
            return false;
        RemoveLeaf(leaf);
        return true;
    }

    /// <summary>
    /// The user dragged the window's border to <paramref name="newRect"/>: moves the split lines
    /// that run along its edges, so that the neighbours follow.
    /// With <see cref="FreeSizes"/>, only an edge pulled out past the tile moves a split line;
    /// inside the tile the window just keeps the size it was given.
    /// </summary>
    public bool Resize(nint window, IntRect newRect)
    {
        var leaf = Find(window);
        if (leaf == null)
            return false;

        var rects = ArrangeNodes();
        var tile = rects[leaf];
        if (FreeSizes == null)
            return MoveSplits(leaf, rects, newRect);

        var (left, right) = Reach(tile.Left, tile.Right, newRect.Left, newRect.Right);
        var (top, bottom) = Reach(tile.Top, tile.Bottom, newRect.Top, newRect.Bottom);
        var reach = new IntRect(left, top, right, bottom);
        bool changed = MoveSplits(leaf, rects, reach);
        var size = FreeSize.Of(newRect, reach);
        // Kept even when it fills the tile, so that a window that comes back later still fills it.
        changed |= !FreeSizes.TryGetValue(window, out var old) || old != size;
        FreeSizes[window] = size;
        return changed;
    }

    /// <summary>
    /// The tile a free-size window needs along one axis: its own tile, or, when an edge was pulled out past it,
    /// one reaching that far and as far again on the other side as the window left free there,
    /// so the window stays centred right where the user let go of it.
    /// </summary>
    static (int Start, int End) Reach(int tileStart, int tileEnd, int start, int end)
    {
        bool pastStart = start < tileStart, pastEnd = end > tileEnd;
        if (pastStart && pastEnd)
            return (start, end);
        if (pastStart)
            return (start - Math.Max(0, tileEnd - end), tileEnd);
        if (pastEnd)
            return (tileStart, end + Math.Max(0, start - tileStart));
        return (tileStart, tileEnd);
    }

    /// <summary>Moves the split lines along the edges of the leaf's tile that differ from <paramref name="newRect"/>.</summary>
    bool MoveSplits(WindowNode leaf, Dictionary<LayoutNode, IntRect> rects, IntRect newRect)
    {
        var old = rects[leaf];
        bool changed = false;
        LayoutNode child = leaf;
        for (var split = leaf.Parent; split != null; child = split, split = split.Parent)
        {
            var area = rects[split];
            var childRect = rects[child];
            bool first = child == split.First;
            if (split.Kind == SplitKind.Columns)
            {
                if (first && old.Right == childRect.Right && newRect.Right != old.Right)
                    changed |= SetRatio(split, newRect.Right - area.Left, area.Width);
                else if (!first && old.Left == childRect.Left && newRect.Left != old.Left)
                    changed |= SetRatio(split, newRect.Left - Gap - area.Left, area.Width);
            }
            else
            {
                if (first && old.Bottom == childRect.Bottom && newRect.Bottom != old.Bottom)
                    changed |= SetRatio(split, newRect.Bottom - area.Top, area.Height);
                else if (!first && old.Top == childRect.Top && newRect.Top != old.Top)
                    changed |= SetRatio(split, newRect.Top - Gap - area.Top, area.Height);
            }
        }
        return changed;
    }

    /// <summary>Visual rectangle of every window.</summary>
    public Dictionary<nint, IntRect> Arrange() =>
        ArrangeLeaves().ToDictionary(tile => tile.Key.Window, tile => Place(tile.Key.Window, tile.Value));

    /// <summary>The window's rectangle in its tile: all of it, or the size the user gave it.</summary>
    IntRect Place(nint window, IntRect tile)
    {
        if (FreeSizes == null || !FreeSizes.TryGetValue(window, out var size))
            return tile;
        return size.Place(tile, MinSize?.Invoke(window) ?? default);
    }

    bool SetRatio(SplitNode split, int firstSize, int totalSize)
    {
        int available = totalSize - Gap;
        if (available <= 0)
            return false;
        split.Ratio = Math.Clamp(firstSize / (double)available, MinRatio, 1 - MinRatio);
        return true;
    }

    void InsertBeside(WindowNode target, WindowNode leaf, DropZone zone)
    {
        var (kind, leafFirst) = DropZones.Describe(zone);
        InsertBeside(target, leaf, kind, leafFirst, DefaultRatio);
    }

    /// <param name="ratio">Share of the first half of the new split.</param>
    void InsertBeside(LayoutNode target, WindowNode leaf, SplitKind kind, bool leafFirst, double ratio)
    {
        var parent = target.Parent;
        var split = leafFirst
            ? new SplitNode(kind, ratio, leaf, target)
            : new SplitNode(kind, ratio, target, leaf);

        if (parent == null)
        {
            root = split;
            split.Parent = null;
        }
        else
        {
            parent.ReplaceChild(target, split);
        }
    }

    /// <summary>The sibling of the removed leaf takes over its parent's space.</summary>
    void RemoveLeaf(WindowNode leaf)
    {
        var parent = leaf.Parent;
        leaf.Parent = null;
        if (parent == null)
        {
            root = null;
            return;
        }

        var sibling = parent.First == leaf ? parent.Second : parent.First;
        if (parent.Parent is { } grandparent)
        {
            grandparent.ReplaceChild(parent, sibling);
        }
        else
        {
            root = sibling;
            sibling.Parent = null;
        }
    }

    /// <summary>The side of <paramref name="tile"/> facing the point; the centre falls back to the longer axis.</summary>
    static DropZone EdgeToward(IntRect tile, IntPoint point)
    {
        var p = Clamp(point, tile);
        var zone = DropZones.Hit(tile, p);
        if (zone != DropZone.Center)
            return zone;
        if (tile.Width >= tile.Height)
            return p.X < tile.Left + tile.Width / 2 ? DropZone.Left : DropZone.Right;
        return p.Y < tile.Top + tile.Height / 2 ? DropZone.Top : DropZone.Bottom;
    }

    /// <summary>The tile under the point, or the closest one when the point is in a gap or off the tiles.</summary>
    static WindowNode Nearest(Dictionary<WindowNode, IntRect> tiles, IntPoint p) =>
        tiles.MinBy(tile => DistanceSquared(tile.Value, p)).Key;

    static long DistanceSquared(IntRect r, IntPoint p)
    {
        long dx = Math.Max(Math.Max(r.Left - p.X, 0), p.X - (r.Right - 1));
        long dy = Math.Max(Math.Max(r.Top - p.Y, 0), p.Y - (r.Bottom - 1));
        return dx * dx + dy * dy;
    }

    static IntPoint Clamp(IntPoint p, IntRect r) =>
        new(Math.Clamp(p.X, r.Left, Math.Max(r.Left, r.Right - 1)), Math.Clamp(p.Y, r.Top, Math.Max(r.Top, r.Bottom - 1)));

    Dictionary<WindowNode, IntRect> ArrangeLeaves()
    {
        var result = new Dictionary<WindowNode, IntRect>();
        foreach (var (node, rect) in ArrangeNodes())
        {
            if (node is WindowNode leaf)
                result[leaf] = rect;
        }
        return result;
    }

    Dictionary<LayoutNode, IntRect> ArrangeNodes()
    {
        var result = new Dictionary<LayoutNode, IntRect>();
        if (root != null)
        {
            var mins = new Dictionary<LayoutNode, IntSize>();
            MinSizeOf(root, mins);
            Arrange(root, Bounds, result, mins);
        }
        return result;
    }

    void Arrange(LayoutNode node, IntRect area, Dictionary<LayoutNode, IntRect> result, Dictionary<LayoutNode, IntSize> mins)
    {
        result[node] = area;
        if (node is SplitNode split)
        {
            var (firstMin, secondMin) = (mins[split.First], mins[split.Second]);
            var (first, second) = split.Kind == SplitKind.Columns
                ? LayoutMath.SplitArea(area, split.Kind, split.Ratio, Gap, firstMin.Width, secondMin.Width)
                : LayoutMath.SplitArea(area, split.Kind, split.Ratio, Gap, firstMin.Height, secondMin.Height);
            Arrange(split.First, first, result, mins);
            Arrange(split.Second, second, result, mins);
        }
    }

    /// <summary>
    /// A split needs both minimums plus the gap along its axis and the larger of them across it,
    /// so an outer split leaves enough room for everything nested inside.
    /// </summary>
    IntSize MinSizeOf(LayoutNode node, Dictionary<LayoutNode, IntSize> mins)
    {
        IntSize size;
        if (node is SplitNode split)
        {
            var a = MinSizeOf(split.First, mins);
            var b = MinSizeOf(split.Second, mins);
            size = split.Kind == SplitKind.Columns
                ? new IntSize(a.Width + Gap + b.Width, Math.Max(a.Height, b.Height))
                : new IntSize(Math.Max(a.Width, b.Width), a.Height + Gap + b.Height);
        }
        else
        {
            size = MinSize?.Invoke(((WindowNode)node).Window) ?? default;
        }
        mins[node] = size;
        return size;
    }

    WindowNode? Find(nint window) => Leaves().FirstOrDefault(leaf => leaf.Window == window);

    IEnumerable<WindowNode> Leaves() => root == null ? [] : Leaves(root);

    static IEnumerable<WindowNode> Leaves(LayoutNode node)
    {
        if (node is WindowNode leaf)
        {
            yield return leaf;
        }
        else if (node is SplitNode split)
        {
            foreach (var l in Leaves(split.First))
                yield return l;
            foreach (var l in Leaves(split.Second))
                yield return l;
        }
    }
}
