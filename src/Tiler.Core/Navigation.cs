namespace Tiler.Core;

public enum Direction
{
    Left,
    Right,
    Up,
    Down,
}

public static class Navigation
{
    /// <summary>
    /// The window next to <paramref name="from"/> in the given direction, among <paramref name="windows"/>
    /// (which may span several monitors). Windows alongside it come first, then the nearest one,
    /// then the one most in line with it.
    /// </summary>
    public static nint? Neighbor(IReadOnlyDictionary<nint, IntRect> windows, IntRect from, Direction direction, nint? except = null)
    {
        var candidates = windows.Where(w => w.Key != except).ToList();
        var ahead = candidates.Where(w => IsBeyondEdge(w.Value, from, direction)).ToList();
        // Overlapping windows (squeezed below their minimum size, say) aren't past the edge; their centres still are.
        if (ahead.Count == 0)
            ahead = candidates.Where(w => IsBeyondCentre(w.Value, from, direction)).ToList();
        if (ahead.Count == 0)
            return null;

        return ahead
            .OrderBy(w => Alongside(w.Value, from, direction) ? 0 : 1)
            .ThenBy(w => Distance(w.Value, from, direction))
            .ThenBy(w => OffLine(w.Value, from, direction))
            .ThenBy(w => w.Value.Top)
            .ThenBy(w => w.Value.Left)
            .First().Key;
    }

    static bool IsBeyondEdge(IntRect r, IntRect from, Direction d) => d switch
    {
        Direction.Left => r.Right <= from.Left,
        Direction.Right => r.Left >= from.Right,
        Direction.Up => r.Bottom <= from.Top,
        _ => r.Top >= from.Bottom,
    };

    static bool IsBeyondCentre(IntRect r, IntRect from, Direction d) => d switch
    {
        Direction.Left => CentreX(r) < CentreX(from),
        Direction.Right => CentreX(r) > CentreX(from),
        Direction.Up => CentreY(r) < CentreY(from),
        _ => CentreY(r) > CentreY(from),
    };

    /// <summary>The two share some of the edge between them.</summary>
    static bool Alongside(IntRect r, IntRect from, Direction d) => d is Direction.Left or Direction.Right
        ? r.Top < from.Bottom && r.Bottom > from.Top
        : r.Left < from.Right && r.Right > from.Left;

    static int Distance(IntRect r, IntRect from, Direction d) => Math.Max(0, d switch
    {
        Direction.Left => from.Left - r.Right,
        Direction.Right => r.Left - from.Right,
        Direction.Up => from.Top - r.Bottom,
        _ => r.Top - from.Bottom,
    });

    static int OffLine(IntRect r, IntRect from, Direction d) => d is Direction.Left or Direction.Right
        ? Math.Abs(CentreY(r) - CentreY(from))
        : Math.Abs(CentreX(r) - CentreX(from));

    static int CentreX(IntRect r) => r.Left + r.Width / 2;
    static int CentreY(IntRect r) => r.Top + r.Height / 2;
}
