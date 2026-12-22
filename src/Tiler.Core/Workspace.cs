namespace Tiler.Core;

/// <summary>The tab bar over a stacked tile.</summary>
public sealed record Tabs(IntRect Bar, IReadOnlyList<nint> Windows, nint Active);

/// <summary>
/// The tiling of one monitor: a binary tree of splits filling <see cref="Bounds"/>.
/// Every window gets a tile, or shares one with others as a tab; where a window goes depends on the point it was dropped at.
/// </summary>
public sealed class Workspace(IntRect bounds, int gap)
{
    public const double DefaultRatio = 0.5;

    /// <summary>Resizing never squeezes a tile below this share of its split.</summary>
    public const double MinRatio = 0.1;

    /// <summary>
    /// A window that comes by itself doesn't split a tile into halves narrower or lower than this share
    /// of the workspace while there's a roomier tile.
    /// </summary>
    const double RoomyShare = 1 / 6.0;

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

    /// <summary>Room taken from the top of a stacked tile for its tab bar.</summary>
    public int TabBarHeight { get; set; }

    /// <summary>
    /// Windows that keep their place in the tree but take no room for now: they're out of sight, under
    /// a maximized window, say. Their neighbours spread over their tiles until they're shown again,
    /// and they aren't arranged meanwhile. A stack hides only when all its tabs do.
    /// </summary>
    public HashSet<nint> Hidden { get; private set; } = [];

    public IEnumerable<nint> Windows => Leaves().SelectMany(leaf => leaf.Windows);
    public int Count => Leaves().Count();

    public bool Contains(nint window) => Find(window) != null;

    public Workspace Clone() => new(Bounds, Gap)
    {
        root = root?.Clone(),
        MinSize = MinSize,
        FreeSizes = FreeSizes,
        TabBarHeight = TabBarHeight,
        Hidden = [.. Hidden],
    };

    /// <summary>
    /// Adds a window. With a point, the tile nearest to it is split on the side the point is on;
    /// without one, the largest tile is split along its longer side.
    /// When that split can't fit the minimum sizes, the perpendicular split of the same tile is tried,
    /// and unless <paramref name="keepTarget"/> is set, the other tiles too, largest first;
    /// then a split that leaves only a strip gives way to a roomier one as well.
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

        // With every window hidden there's nothing to see; it goes where it would go among them.
        var tiles = ArrangeLeaves() is { Count: > 0 } visible ? visible : ArrangeLeaves(includeHidden: true);
        var nearest = new List<(nint Target, DropZone Zone)>();
        var largest = new List<(nint Target, DropZone Zone)>();
        if (point is { } p)
        {
            var target = Nearest(tiles, p);
            AddWithRotation(nearest, target.Active, EdgeToward(tiles[target], p));
        }
        if (point == null || !keepTarget)
        {
            foreach (var (tile, rect) in tiles.OrderByDescending(t => (long)t.Value.Width * t.Value.Height))
                AddWithRotation(largest, tile.Active, rect.Width >= rect.Height ? DropZone.Right : DropZone.Bottom);
        }

        void Place(Workspace ws, nint t, DropZone z) => ws.InsertBeside(ws.Find(t)!, new WindowNode(window), z);
        // Cramped everywhere: rather the largest tile than the nearest, or windows opened one after another
        // in the same spot would halve the same tile until nothing is left of it.
        var (targetWindow, zone) = largest.Count == 0
            ? FirstThatFits(nearest, Place)
            : FirstRoomy([.. nearest, .. largest], window, Place) ?? FirstThatFits(largest, Place);
        Place(this, targetWindow, zone);
    }

    /// <summary>
    /// Adds a window where it was in a saved layout: beside the windows that were next to it then,
    /// on the same side and with the same share. False when none of them is here, or the window
    /// wouldn't fit there; <see cref="Add"/> is the fallback.
    /// </summary>
    /// <param name="saved">The saved layout the window is part of.</param>
    /// <param name="place">The window's own entry in <paramref name="saved"/>.</param>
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

        if (PathTo(saved, place) is not var (path, holder))
            return false;

        // A tab goes back into its stack when any of the other tabs is here.
        if (holder is SavedTabs tabs)
        {
            var stack = tabs.Tabs.Where(t => t != place).Select(resolve).OfType<nint>().Select(Find).OfType<WindowNode>().FirstOrDefault();
            if (stack != null)
            {
                stack.Stack(window, activate: tabs.Tabs.IndexOf(place) == tabs.Active);
                return true;
            }
        }

        // Up from the window's own leaf: the first split whose other half has windows that are here now.
        for (int i = path.Count - 1; i >= 0; i--)
        {
            var split = path[i];
            SavedNode child = i + 1 < path.Count ? path[i + 1] : holder;
            bool first = split.First == child;
            var nearby = (first ? split.Second : split.First).Windows()
                .Select(resolve).OfType<nint>().Select(Find).OfType<WindowNode>().ToList();
            if (nearby.Count == 0)
                continue;

            var trial = Clone();
            trial.InsertBeside(trial.CommonAncestor(nearby.Select(n => trial.Find(n.Active)!)), new WindowNode(window), split.Kind, first, split.Ratio);
            if (!trial.Fits())
                return false;
            var target = CommonAncestor(nearby);
            InsertBeside(target, new WindowNode(window), split.Kind, first, split.Ratio);
            if (split.Linked && target is WindowNode { IsStack: false } && Find(window)!.Parent is { } inserted)
                inserted.Linked = true;
            return true;
        }
        return false;
    }

    /// <summary>This layout, with each window's key from <paramref name="describe"/>; null when it's empty.</summary>
    public SavedNode? Save(Func<nint, (string App, string Title)> describe) => root == null ? null : Save(root, describe);

    SavedNode Save(LayoutNode node, Func<nint, (string App, string Title)> describe)
    {
        if (node is SplitNode split)
            return new SavedSplit(split.Kind, split.Ratio, Save(split.First, describe), Save(split.Second, describe), PairOf(split) != null);
        var leaf = (WindowNode)node;
        if (leaf.IsStack)
            return new SavedTabs(leaf.Windows.Select(w => SaveWindow(w, describe)).ToList(), leaf.Windows.ToList().IndexOf(leaf.Active));
        return SaveWindow(leaf.Active, describe);
    }

    SavedWindow SaveWindow(nint window, Func<nint, (string App, string Title)> describe)
    {
        var (app, title) = describe(window);
        FreeSize? size = FreeSizes != null && FreeSizes.TryGetValue(window, out var s) ? s : null;
        return new SavedWindow(app, title, size);
    }

    /// <summary>
    /// The splits from the root of <paramref name="node"/> down to <paramref name="leaf"/>, and the node that holds it
    /// there: the leaf itself, or the stack it's a tab of. Null when it isn't there.
    /// </summary>
    static (List<SavedSplit> Path, SavedNode Holder)? PathTo(SavedNode node, SavedWindow leaf)
    {
        if (node == leaf || node is SavedTabs tabs && tabs.Tabs.Contains(leaf))
            return ([], node);
        if (node is not SavedSplit split)
            return null;
        var found = PathTo(split.First, leaf) ?? PathTo(split.Second, leaf);
        found?.Path.Insert(0, split);
        return found;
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
    /// near its edge the window moves to that side of it. Dropping on its own tile changes nothing,
    /// unless it's a tab: near an edge of its stack it leaves the stack for that side.
    /// </summary>
    public bool MoveTo(nint window, IntPoint point)
    {
        var leaf = Find(window);
        if (leaf == null)
            return false;

        var tiles = ArrangeLeaves();
        var target = Nearest(tiles, point);
        var zone = DropZones.Hit(tiles[target], Clamp(point, tiles[target]));
        if (target == leaf && (!leaf.IsStack || zone == DropZone.Center))
            return false;
        if (target != leaf && zone == DropZone.Center)
            return Swap(window, target.Active);

        var candidates = new List<(nint Target, DropZone Zone)>();
        AddWithRotation(candidates, target == leaf ? leaf.Windows.First(w => w != window) : target.Active, zone);
        (var targetWindow, zone) = FirstThatFits(candidates, (ws, t, z) => ws.InsertBeside(ws.Find(t)!, ws.Detach(window), z));

        var moved = Detach(window);
        InsertBeside(Find(targetWindow)!, moved, zone);
        return true;
    }

    /// <summary>
    /// Puts a window into the tile nearest to the point as a tab in front, taking it out of wherever it was.
    /// False when it's already there.
    /// </summary>
    public bool StackAt(nint window, IntPoint point)
    {
        if (root == null)
        {
            root = new WindowNode(window);
            return true;
        }
        var target = Nearest(ArrangeLeaves(), point);
        if (target.Contains(window))
            return false;
        if (Contains(window))
            Detach(window);
        target.Stack(window);
        return true;
    }

    /// <summary>The bars of the stacked tiles.</summary>
    public List<Tabs> Stacks() => ArrangeLeaves()
        .Where(tile => tile.Key.IsStack)
        .Select(tile => new Tabs(tile.Value with { Bottom = tile.Value.Top + TabBarHeight }, tile.Key.Windows, tile.Key.Active))
        .ToList();

    /// <summary>Brings a tab to the front of its stack. False when it was already there or isn't a tab.</summary>
    public bool Activate(nint window)
    {
        if (Find(window) is not { IsStack: true } leaf || leaf.Active == window)
            return false;
        leaf.Active = window;
        return true;
    }

    /// <summary>The tab <paramref name="step"/> places on from the window, wrapping around, now in front; null outside a stack.</summary>
    public nint? Cycle(nint window, int step)
    {
        if (Find(window) is not { IsStack: true } leaf)
            return null;
        int count = leaf.Windows.Count;
        int i = leaf.Windows.ToList().IndexOf(window);
        leaf.Active = leaf.Windows[((i + step) % count + count) % count];
        return leaf.Active;
    }

    /// <summary>Takes the window out of the tree as a leaf of its own: out of its stack, or its whole tile.</summary>
    WindowNode Detach(nint window)
    {
        var leaf = Find(window)!;
        if (!leaf.IsStack)
        {
            RemoveLeaf(leaf);
            return leaf;
        }
        leaf.Unstack(window);
        return new WindowNode(window);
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

    /// <summary>The first placement that fits and leaves neither the window nor the tile it split a mere strip; null when none does.</summary>
    (nint Target, DropZone Zone)? FirstRoomy(List<(nint Target, DropZone Zone)> candidates, nint window, Action<Workspace, nint, DropZone> place)
    {
        foreach (var candidate in candidates)
        {
            var trial = Clone();
            place(trial, candidate.Target, candidate.Zone);
            bool roomy = trial.ArrangeLeaves()
                .Where(tile => tile.Key.Contains(window) || tile.Key.Contains(candidate.Target))
                .All(tile => tile.Value.Width >= Bounds.Width * RoomyShare && tile.Value.Height >= Bounds.Height * RoomyShare);
            if (roomy && trial.Fits())
                return candidate;
        }
        return null;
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

    /// <summary>Swaps two windows of this layout: each takes the other's tile, or place in its stack.</summary>
    public bool Swap(nint a, nint b)
    {
        if (a == b || Find(a) is not { } first || Find(b) is not { } second || first == second)
            return false;
        first.Replace(a, b);
        second.Replace(b, a);
        return true;
    }

    /// <summary>Puts another window into this window's tile.</summary>
    public bool Replace(nint window, nint replacement)
    {
        if (Contains(replacement) || Find(window) is not { } leaf)
            return false;
        leaf.Replace(window, replacement);
        return true;
    }

    /// <summary>The window whose tile this window's tile was split from, when that's a single window.</summary>
    public nint? Neighbour(nint window)
    {
        if (Find(window) is not { IsStack: false, Parent: { } split } leaf)
            return null;
        return (split.First == leaf ? split.Second : split.First) is WindowNode { IsStack: false } other ? other.Active : null;
    }

    /// <summary>The other window of the window's pair of the same size, if it's in one.</summary>
    public nint? Partner(nint window) =>
        Find(window) is { Parent: { } split } && PairOf(split) is var (a, b) ? (a.Active == window ? b.Active : a.Active) : null;

    /// <summary>Makes the window and its <see cref="Neighbour"/> a pair of the same size, or no longer one.</summary>
    public bool Link(nint window, bool linked = true)
    {
        if (Neighbour(window) == null || Find(window)!.Parent is not { } split || split.Linked == linked)
            return false;
        split.Linked = linked;
        return true;
    }

    /// <summary>The two single windows of a linked split; null when it isn't linked or a half has become more.</summary>
    static (WindowNode, WindowNode)? PairOf(SplitNode split) =>
        split.Linked && split.First is WindowNode { IsStack: false } a && split.Second is WindowNode { IsStack: false } b ? (a, b) : null;

    /// <summary>
    /// Gives every window in a row or column the same share: three side by side get a third each,
    /// even though they are two nested splits. With <see cref="FreeSizes"/>, side-by-side windows also
    /// become pairs of the same size, taking the size of <paramref name="reference"/> when it's one of them.
    /// </summary>
    public void Equalize(nint? reference = null)
    {
        if (root == null)
            return;
        Equalize(root, Bounds);
        if (FreeSizes == null)
            return;
        foreach (var split in Splits(root))
        {
            if (split.First is not WindowNode { IsStack: false } a || split.Second is not WindowNode { IsStack: false } b)
                continue;
            var (from, to) = b.Active == reference ? (b, a) : (a, b);
            FreeSizes[to.Active] = FreeSizes.GetValueOrDefault(from.Active);
            split.Linked = true;
        }
    }

    static IEnumerable<SplitNode> Splits(LayoutNode node) => node is SplitNode split
        ? Splits(split.First).Concat(Splits(split.Second)).Append(split)
        : [];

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
        if (Find(window) is null)
            return false;
        Detach(window);
        return true;
    }

    /// <summary>
    /// The user dragged the window's border to <paramref name="newRect"/>: moves the split lines
    /// that run along its edges, so that the neighbours follow.
    /// With <see cref="FreeSizes"/>, only an edge pulled out past the tile moves a split line;
    /// inside the tile the window just keeps the size it was given.
    /// </summary>
    /// <param name="independent">Resize a window of a pair on its own, which ends the pair.</param>
    public bool Resize(nint window, IntRect newRect, bool independent = false)
    {
        var leaf = Find(window);
        if (leaf == null)
            return false;

        var rects = ArrangeNodes();
        if (!rects.TryGetValue(leaf, out var tile))
            return false;
        if (FreeSizes != null && leaf.Parent is { } parent && PairOf(parent) is var (a, b))
        {
            if (independent)
            {
                parent.Linked = false;
            }
            else
            {
                // The pair keeps the border between them in the middle: both windows change alike within their tiles.
                var shared = FreeSize.Of(newRect, tile);
                bool same = FreeSizes.TryGetValue(a.Active, out var sa) && sa == shared && FreeSizes.TryGetValue(b.Active, out var sb) && sb == shared;
                FreeSizes[a.Active] = shared;
                FreeSizes[b.Active] = shared;
                return !same;
            }
        }
        // Tabs fill their tile below the bar; the bar moves with the window's top edge.
        if (leaf.IsStack)
            return MoveSplits(leaf, rects, newRect with { Top = newRect.Top - TabBarHeight });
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
            // With the other half hidden, this split's line isn't on screen.
            if (IsHidden(first ? split.Second : split.First))
                continue;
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

    /// <summary>Visual rectangle of every window; the tabs of a stack share it below the bar.</summary>
    /// <param name="frontOnly">Only the tab in front of each stack: the windows one can see.</param>
    /// <param name="includeHidden">Where the <see cref="Hidden"/> windows would be if they were shown.</param>
    public Dictionary<nint, IntRect> Arrange(bool frontOnly = false, bool includeHidden = false)
    {
        var result = new Dictionary<nint, IntRect>();
        foreach (var (leaf, tile) in ArrangeLeaves(includeHidden))
        {
            if (!leaf.IsStack)
            {
                result[leaf.Active] = Place(leaf.Active, tile);
                continue;
            }
            var content = tile with { Top = Math.Min(tile.Bottom, tile.Top + TabBarHeight) };
            foreach (var window in frontOnly ? [leaf.Active] : leaf.Windows)
                result[window] = content;
        }
        return result;
    }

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

    Dictionary<WindowNode, IntRect> ArrangeLeaves(bool includeHidden = false)
    {
        var result = new Dictionary<WindowNode, IntRect>();
        foreach (var (node, rect) in ArrangeNodes(includeHidden))
        {
            if (node is WindowNode leaf)
                result[leaf] = rect;
        }
        return result;
    }

    /// <summary>The rectangle of every node one can see; hidden ones are left out unless asked for.</summary>
    Dictionary<LayoutNode, IntRect> ArrangeNodes(bool includeHidden = false)
    {
        var result = new Dictionary<LayoutNode, IntRect>();
        var hidden = Hidden;
        if (includeHidden)
            Hidden = [];
        try
        {
            if (root != null && !IsHidden(root))
            {
                var mins = new Dictionary<LayoutNode, IntSize>();
                MinSizeOf(root, mins);
                Arrange(root, Bounds, result, mins);
            }
        }
        finally
        {
            Hidden = hidden;
        }
        return result;
    }

    bool IsHidden(LayoutNode node) => Hidden.Count > 0 && node switch
    {
        WindowNode leaf => leaf.Windows.All(Hidden.Contains),
        SplitNode split => IsHidden(split.First) && IsHidden(split.Second),
        _ => false,
    };

    void Arrange(LayoutNode node, IntRect area, Dictionary<LayoutNode, IntRect> result, Dictionary<LayoutNode, IntSize> mins)
    {
        result[node] = area;
        if (node is SplitNode split)
        {
            // A half that's hidden gives the other half the whole area.
            if (IsHidden(split.First) || IsHidden(split.Second))
            {
                Arrange(IsHidden(split.First) ? split.Second : split.First, area, result, mins);
                return;
            }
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
            if (IsHidden(split.First))
                size = b;
            else if (IsHidden(split.Second))
                size = a;
            else
                size = split.Kind == SplitKind.Columns
                    ? new IntSize(a.Width + Gap + b.Width, Math.Max(a.Height, b.Height))
                    : new IntSize(Math.Max(a.Width, b.Width), a.Height + Gap + b.Height);
        }
        else
        {
            var leaf = (WindowNode)node;
            var own = leaf.Windows.Select(w => MinSize?.Invoke(w) ?? default).ToList();
            size = new IntSize(own.Max(m => m.Width), own.Max(m => m.Height) + (leaf.IsStack ? TabBarHeight : 0));
        }
        mins[node] = size;
        return size;
    }

    WindowNode? Find(nint window) => Leaves().FirstOrDefault(leaf => leaf.Contains(window));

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
