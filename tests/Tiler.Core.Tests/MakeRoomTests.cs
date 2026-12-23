using Tiler.Core;

namespace Tiler.Core.Tests;

public class MakeRoomTests
{
    const nint A = 1, B = 2, C = 3, D = 4;

    static Workspace Empty(bool makeRoom = true) => new(IntRect.FromSize(0, 0, 1600, 900), 10) { MakeRoom = makeRoom };

    /// <summary>A on the left half, B over C on the right.</summary>
    static Workspace Three()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B, new IntPoint(1599, 450));
        ws.Add(C, new IntPoint(1200, 899));
        return ws;
    }

    static long Area(IntRect r) => (long)r.Width * r.Height;

    static void AssertClose(int expected, int actual, int tolerance = 2) => Assert.InRange(actual, expected - tolerance, expected + tolerance);

    [Fact]
    public void A_window_joining_a_row_takes_room_from_all_of_it()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B, new IntPoint(1599, 450));
        ws.Add(C, new IntPoint(1599, 450), keepTarget: true);

        foreach (var tile in ws.Arrange().Values)
            AssertClose(526, tile.Width, 6);
    }

    [Fact]
    public void A_window_leaving_a_row_gives_its_room_back_to_all_of_it()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B, new IntPoint(1599, 450));
        ws.Add(C, new IntPoint(1599, 450), keepTarget: true);
        ws.Remove(C);

        AssertClose(795, ws.Arrange()[A].Width);
        AssertClose(795, ws.Arrange()[B].Width);
    }

    [Fact]
    public void Without_it_only_the_target_gives_way()
    {
        var ws = Empty(makeRoom: false);
        ws.Add(A);
        ws.Add(B, new IntPoint(1599, 450));
        ws.Add(C, new IntPoint(1599, 450), keepTarget: true);

        Assert.Equal(795, ws.Arrange()[A].Width);
    }

    [Fact]
    public void Growing_a_window_shrinks_the_others()
    {
        var ws = Three();
        var before = ws.Arrange();
        Assert.True(ws.Grow(B, 1.2));

        var after = ws.Arrange();
        Assert.True(after[B].Width > before[B].Width && after[B].Height > before[B].Height);
        Assert.True(Area(after[A]) < Area(before[A]));
        Assert.True(after[C].Height < before[C].Height);
    }

    [Fact]
    public void Growing_and_shrinking_back_changes_nothing()
    {
        var ws = Three();
        ws.Add(D);
        var before = ws.Arrange();
        for (int i = 0; i < 5; i++)
            ws.Grow(C, 1.12);
        for (int i = 0; i < 5; i++)
            ws.Grow(C, 1 / 1.12);

        foreach (var (window, tile) in ws.Arrange())
        {
            AssertClose(before[window].Left, tile.Left);
            AssertClose(before[window].Top, tile.Top);
            AssertClose(before[window].Width, tile.Width);
            AssertClose(before[window].Height, tile.Height);
        }
    }

    [Fact]
    public void Growing_stops_at_the_minimum_sizes_and_turns_back_at_once()
    {
        var ws = Empty();
        ws.MinSize = _ => new IntSize(400, 200);
        ws.Add(A);
        ws.Add(B, new IntPoint(1599, 450));
        int steps = 0;
        while (ws.Grow(A, 1.12) && steps < 100)
            steps++;

        Assert.InRange(steps, 1, 30);
        Assert.Equal(400, ws.Arrange()[B].Width);
        Assert.True(ws.Grow(A, 1 / 1.12));
        Assert.True(ws.Arrange()[B].Width > 420);
    }

    [Fact]
    public void A_window_alone_cannot_grow()
    {
        var ws = Empty();
        ws.Add(A);

        Assert.False(ws.Grow(A, 1.12));
        Assert.False(ws.Grow(B, 1.12));
    }

    [Fact]
    public void Growing_at_random_never_leaves_holes_or_overlaps()
    {
        var random = new Random(1);
        for (int round = 0; round < 60; round++)
        {
            var ws = Empty();
            ws.MinSize = _ => new IntSize(120, 80);
            int count = random.Next(2, 9);
            for (nint window = 1; window <= count; window++)
                ws.Add(window);
            for (int step = 0; step < 40; step++)
            {
                nint window = random.Next(1, count + 1);
                bool up = random.Next(2) == 0;
                long before = Area(ws.Arrange()[window]);
                bool changed = ws.Grow(window, up ? 1.12 : 1 / 1.12);
                var tiles = ws.Arrange().Values.ToList();
                long after = Area(ws.Arrange()[window]);
                Assert.Equal(changed, before != after);
                Assert.True(!changed || after > before == up);
                Assert.All(tiles, t => Assert.True(t.Width >= 120 && t.Height >= 80));
                for (int i = 0; i < tiles.Count; i++)
                {
                    for (int j = i + 1; j < tiles.Count; j++)
                        Assert.False(tiles[i].Left < tiles[j].Right && tiles[j].Left < tiles[i].Right && tiles[i].Top < tiles[j].Bottom && tiles[j].Top < tiles[i].Bottom);
                }
                // Tiles and the gaps between them cover the workspace.
                long gaps = ws.Borders().Sum(b => Area(b.Gap));
                Assert.Equal(Area(ws.Bounds), tiles.Sum(Area) + gaps);
            }
        }
    }

    [Fact]
    public void Dragging_a_gap_moves_both_sides()
    {
        var ws = Three();
        var border = ws.Borders().Single(b => b.Kind == SplitKind.Columns);
        Assert.Equal(new IntRect(795, 0, 805, 900), border.Gap);
        Assert.True(ws.MoveBorder(border, 1000));

        var tiles = ws.Arrange();
        Assert.Equal(1000, tiles[A].Right);
        Assert.Equal(1010, tiles[B].Left);
        Assert.Equal(1010, tiles[C].Left);
        Assert.Equal(1600, tiles[C].Right);
    }

    [Fact]
    public void A_dragged_gap_settles_at_even_shares()
    {
        var ws = Three();
        var border = ws.Borders().Single(b => b.Kind == SplitKind.Columns);
        ws.MoveBorder(border, 1048, magnet: 20);
        Assert.Equal(1060, ws.Arrange()[A].Right);
        ws.MoveBorder(border, 1030, magnet: 20);
        Assert.Equal(1030, ws.Arrange()[A].Right);
    }

    [Fact]
    public void A_dragged_gap_stops_at_the_minimum_sizes()
    {
        var ws = Three();
        ws.MinSize = _ => new IntSize(400, 200);
        ws.MoveBorder(ws.Borders().Single(b => b.Kind == SplitKind.Columns), 1590);

        Assert.Equal(400, ws.Arrange()[B].Width);
    }

    [Fact]
    public void The_gap_of_a_window_that_is_gone_does_not_move()
    {
        var ws = Three();
        var border = ws.Borders().Single(b => b.Kind == SplitKind.Rows);
        ws.Remove(C);

        Assert.False(ws.MoveBorder(border, 300));
    }

    static Workspace Single()
    {
        var ws = new Workspace(IntRect.FromSize(0, 0, 2000, 1000), 10) { MakeRoom = true, AloneSizes = [] };
        ws.Add(A);
        return ws;
    }

    [Fact]
    public void A_window_on_its_own_gets_narrower_first_then_smaller_as_a_whole()
    {
        var ws = Single();
        Assert.True(ws.Grow(A, 1 / 1.12));
        var narrow = ws.Arrange()[A];
        Assert.Equal(1000, narrow.Height);
        AssertClose(1786, narrow.Width);
        AssertClose(1000, (narrow.Left + narrow.Right) / 2);

        for (int i = 0; i < 6; i++)
            ws.Grow(A, 1 / 1.12);
        var small = ws.Arrange()[A];
        Assert.True(small.Height < 1000);
        Assert.Equal(4 / 3.0, small.Width / (double)small.Height, 0.01);
        AssertClose(500, (small.Top + small.Bottom) / 2);
    }

    [Fact]
    public void A_window_on_its_own_grows_back_the_way_it_shrank()
    {
        var ws = Single();
        var sizes = new List<IntRect>();
        for (int i = 0; i < 8; i++)
        {
            sizes.Add(ws.Arrange()[A]);
            ws.Grow(A, 1 / 1.12);
        }
        sizes.Reverse();
        foreach (var expected in sizes)
        {
            ws.Grow(A, 1.12);
            var actual = ws.Arrange()[A];
            AssertClose(expected.Width, actual.Width, 6);
            AssertClose(expected.Height, actual.Height, 6);
        }
        Assert.Equal(ws.Bounds, ws.Arrange()[A]);
        Assert.False(ws.Grow(A, 1.12));
    }

    [Fact]
    public void A_window_on_its_own_stops_at_its_minimum_size()
    {
        var ws = Single();
        ws.MinSize = _ => new IntSize(900, 700);
        for (int i = 0; i < 40; i++)
            ws.Grow(A, 1 / 1.12);

        Assert.Equal(new IntSize(900, 700), new IntSize(ws.Arrange()[A].Width, ws.Arrange()[A].Height));
        Assert.False(ws.Grow(A, 1 / 1.12));
    }

    [Fact]
    public void Its_own_size_waits_while_others_are_there()
    {
        var ws = Single();
        ws.Grow(A, 1 / 1.12);
        var alone = ws.Arrange()[A];
        ws.Add(B);
        Assert.Equal(995, ws.Arrange()[A].Width);
        Assert.Equal(1000, ws.Arrange()[A].Height);
        ws.Remove(B);

        Assert.Equal(alone, ws.Arrange()[A]);
        ws.Equalize();
        Assert.Equal(ws.Bounds, ws.Arrange()[A]);
    }

    [Fact]
    public void Dragging_the_edge_of_a_window_on_its_own_resizes_it()
    {
        var ws = Single();
        Assert.True(ws.Resize(A, new IntRect(0, 0, 1500, 1000)));

        Assert.Equal(new IntRect(250, 0, 1750, 1000), ws.Arrange()[A]);
    }

    [Fact]
    public void A_window_that_cannot_fill_its_tile_sits_in_the_centre_of_it()
    {
        var ws = Empty();
        ws.MaxSize = w => w == A ? new IntSize(400, int.MaxValue) : new IntSize(int.MaxValue, int.MaxValue);
        ws.Add(A);
        ws.Add(B, new IntPoint(1599, 450));

        var tiles = ws.Arrange();
        Assert.Equal(new IntRect(197, 0, 597, 900), tiles[A]);
        Assert.Equal(new IntRect(805, 0, 1600, 900), tiles[B]);
    }
}
