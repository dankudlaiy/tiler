using Tiler.Core;

namespace Tiler.Core.Tests;

public class WorkspaceTests
{
    const nint A = 1, B = 2, C = 3;

    // 1008 = 500 + 8 + 500, 608 = 300 + 8 + 300: halves come out even.
    static Workspace Empty() => new(IntRect.FromSize(0, 0, 1008, 608), 8);

    static readonly IntRect LeftHalf = IntRect.FromSize(0, 0, 500, 608);
    static readonly IntRect RightHalf = IntRect.FromSize(508, 0, 500, 608);

    [Fact]
    public void First_window_fills_the_workspace()
    {
        var ws = Empty();
        ws.Add(A);

        Assert.Equal(ws.Bounds, ws.Arrange()[A]);
    }

    [Fact]
    public void Without_a_point_the_largest_tile_splits_along_its_longer_side()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B);

        var tiles = ws.Arrange();
        Assert.Equal(LeftHalf, tiles[A]);
        Assert.Equal(RightHalf, tiles[B]);
    }

    [Fact]
    public void Drop_point_picks_the_side()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B, new IntPoint(20, 300));

        var tiles = ws.Arrange();
        Assert.Equal(LeftHalf, tiles[B]);
        Assert.Equal(RightHalf, tiles[A]);
    }

    [Fact]
    public void Drop_in_the_middle_of_a_new_tile_splits_toward_the_point()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B, new IntPoint(480, 300));

        Assert.Equal(LeftHalf, ws.Arrange()[B]);
    }

    [Fact]
    public void Third_window_splits_only_the_tile_under_it()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B);
        ws.Add(C, new IntPoint(750, 590));

        var tiles = ws.Arrange();
        Assert.Equal(LeftHalf, tiles[A]);
        Assert.Equal(IntRect.FromSize(508, 0, 500, 300), tiles[B]);
        Assert.Equal(IntRect.FromSize(508, 308, 500, 300), tiles[C]);
    }

    [Fact]
    public void A_window_that_comes_by_itself_leaves_a_cramped_tile_for_the_largest_one()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B, new IntPoint(1000, 300));
        ws.Resize(B, IntRect.FromSize(848, 0, 160, 608)); // B is a strip now
        var strip = ws.Arrange()[B];
        ws.Add(C, new IntPoint(1000, 300));

        var tiles = ws.Arrange();
        Assert.Equal(strip, tiles[B]);
        Assert.True(tiles[C].Width > 300);
    }

    [Fact]
    public void A_window_that_comes_by_itself_splits_a_narrow_tile_the_other_way()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B, new IntPoint(1000, 300));
        ws.Resize(B, IntRect.FromSize(758, 0, 250, 608));
        ws.Add(C, new IntPoint(1000, 300)); // the right side of B: halves of it would be 121 px wide

        var tiles = ws.Arrange();
        Assert.Equal(IntRect.FromSize(758, 0, 250, 300), tiles[B]);
        Assert.Equal(IntRect.FromSize(758, 308, 250, 300), tiles[C]);
    }

    [Fact]
    public void A_window_dropped_on_a_cramped_tile_still_goes_there()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B, new IntPoint(1000, 300));
        ws.Resize(B, IntRect.FromSize(758, 0, 250, 608));
        ws.Add(C, new IntPoint(1000, 300), keepTarget: true);

        Assert.Equal(IntRect.FromSize(887, 0, 121, 608), ws.Arrange()[C]);
    }

    [Fact]
    public void When_every_tile_is_cramped_the_largest_one_is_split()
    {
        var ws = Empty();
        for (nint window = 1; window <= 60; window++)
            ws.Add(window, new IntPoint(1000, 600));

        var tiles = ws.Arrange();
        Assert.Equal(60, tiles.Count);
        Assert.All(tiles.Values, tile => Assert.False(tile.IsEmpty));
    }

    [Fact]
    public void Point_in_a_gap_uses_the_nearest_tile()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B);
        ws.Add(C, new IntPoint(504, 20)); // in the gap, 4 px from B and 5 px from A

        var tiles = ws.Arrange();
        Assert.Equal(LeftHalf, tiles[A]);
        Assert.Equal(IntRect.FromSize(508, 0, 246, 608), tiles[C]);
    }

    [Fact]
    public void Moving_to_the_centre_of_another_tile_swaps()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B);

        Assert.True(ws.MoveTo(A, new IntPoint(758, 304)));

        var tiles = ws.Arrange();
        Assert.Equal(RightHalf, tiles[A]);
        Assert.Equal(LeftHalf, tiles[B]);
    }

    [Fact]
    public void Moving_to_an_edge_of_another_tile_restructures()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B);

        Assert.True(ws.MoveTo(A, new IntPoint(758, 600)));

        var tiles = ws.Arrange();
        Assert.Equal(IntRect.FromSize(0, 0, 1008, 300), tiles[B]);
        Assert.Equal(IntRect.FromSize(0, 308, 1008, 300), tiles[A]);
    }

    [Fact]
    public void Dropping_on_own_tile_changes_nothing()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B);

        Assert.False(ws.MoveTo(A, new IntPoint(100, 100)));
        Assert.Equal(LeftHalf, ws.Arrange()[A]);
    }

    [Fact]
    public void Removing_closes_the_gap()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B);
        ws.Add(C, new IntPoint(750, 590));

        ws.Remove(B);

        var tiles = ws.Arrange();
        Assert.Equal(LeftHalf, tiles[A]);
        Assert.Equal(RightHalf, tiles[C]);
        Assert.False(ws.Contains(B));
    }

    [Fact]
    public void Removing_the_last_window_empties_the_workspace()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Remove(A);

        Assert.Equal(0, ws.Count);
        ws.Add(B);
        Assert.Equal(ws.Bounds, ws.Arrange()[B]);
    }

    [Fact]
    public void Resizing_moves_the_shared_border()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B);

        Assert.True(ws.Resize(A, IntRect.FromSize(0, 0, 600, 608)));

        var tiles = ws.Arrange();
        Assert.Equal(IntRect.FromSize(0, 0, 600, 608), tiles[A]);
        Assert.Equal(IntRect.FromSize(608, 0, 400, 608), tiles[B]);
    }

    [Fact]
    public void Resizing_a_nested_tile_moves_the_right_splits()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B);
        ws.Add(C, new IntPoint(750, 590));

        // B's left edge belongs to the root split, its bottom edge to the split with C.
        Assert.True(ws.Resize(B, new IntRect(408, 0, 1008, 400)));

        var tiles = ws.Arrange();
        Assert.Equal(IntRect.FromSize(0, 0, 400, 608), tiles[A]);
        Assert.Equal(new IntRect(408, 0, 1008, 400), tiles[B]);
        Assert.Equal(new IntRect(408, 408, 1008, 608), tiles[C]);
    }

    [Fact]
    public void Resizing_is_clamped()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B);

        ws.Resize(A, IntRect.FromSize(0, 0, 5, 608));

        Assert.Equal(100, ws.Arrange()[A].Width);
    }

    static Workspace FreeHalves()
    {
        var ws = Empty();
        ws.FreeSizes = [];
        ws.Add(A);
        ws.Add(B);
        return ws;
    }

    [Fact]
    public void Free_size_shrinks_the_window_and_leaves_the_neighbour_alone()
    {
        var ws = FreeHalves();

        Assert.True(ws.Resize(A, IntRect.FromSize(0, 0, 300, 400)));

        var rects = ws.Arrange();
        Assert.Equal(IntRect.FromSize(100, 104, 300, 400), rects[A]);
        Assert.Equal(RightHalf, rects[B]);
    }

    [Fact]
    public void Small_window_alone_is_centred_on_the_screen()
    {
        var ws = FreeHalves();

        ws.Resize(B, new IntRect(708, 208, 1008, 608));
        ws.Remove(A);

        Assert.Equal(IntRect.FromSize(354, 104, 300, 400), ws.Arrange()[B]);
    }

    [Fact]
    public void Free_size_past_the_tile_moves_the_border()
    {
        var ws = FreeHalves();
        ws.Resize(A, IntRect.FromSize(0, 0, 300, 608));

        ws.Resize(A, IntRect.FromSize(0, 0, 600, 608));

        var rects = ws.Arrange();
        Assert.Equal(IntRect.FromSize(0, 0, 600, 608), rects[A]);
        Assert.Equal(IntRect.FromSize(608, 0, 400, 608), rects[B]);
        Assert.Equal(default, ws.FreeSizes![A]);
    }

    [Fact]
    public void Free_size_pulled_past_the_tile_stays_where_it_was_let_go()
    {
        var ws = FreeHalves();
        ws.Resize(A, IntRect.FromSize(0, 0, 300, 608));

        // Centred in 0..500 at 100..400; the right edge is pulled out to 550.
        ws.Resize(A, new IntRect(100, 0, 550, 608));

        var rects = ws.Arrange();
        Assert.Equal(new IntRect(100, 0, 550, 608), rects[A]);
        Assert.Equal(new IntRect(658, 0, 1008, 608), rects[B]);
    }

    [Fact]
    public void Free_size_is_clamped_to_a_smaller_tile()
    {
        var ws = FreeHalves();
        ws.Resize(A, IntRect.FromSize(0, 0, 400, 608));

        ws.Add(C, new IntPoint(20, 300));

        Assert.Equal(new IntRect(254, 0, 500, 608), ws.Arrange()[A]);
    }

    [Fact]
    public void Free_size_given_on_join_is_centred_in_the_tile()
    {
        var ws = Empty();
        ws.FreeSizes = new() { [B] = new FreeSize(300, 400) };
        ws.Add(A);
        ws.Add(B);

        var rects = ws.Arrange();
        Assert.Equal(LeftHalf, rects[A]);
        Assert.Equal(IntRect.FromSize(608, 104, 300, 400), rects[B]);
    }

    [Fact]
    public void Free_size_larger_than_the_tile_fills_it()
    {
        var ws = Empty();
        ws.FreeSizes = new() { [B] = new FreeSize(900, 900) };
        ws.Add(A);
        ws.Add(B);

        Assert.Equal(RightHalf, ws.Arrange()[B]);
    }

    [Fact]
    public void Free_size_never_goes_below_the_minimum()
    {
        var ws = FreeHalves();
        ws.MinSize = Mins((A, 350, 0));

        ws.Resize(A, IntRect.FromSize(0, 0, 200, 608));

        Assert.Equal(350, ws.Arrange()[A].Width);
    }

    static Func<nint, IntSize> Mins(params (nint Window, int Width, int Height)[] mins) =>
        w => mins.FirstOrDefault(m => m.Window == w) is { Window: not 0 } m ? new IntSize(m.Width, m.Height) : default;

    [Fact]
    public void Split_gives_way_to_a_minimum_width()
    {
        var ws = Empty();
        ws.MinSize = Mins((A, 700, 0));
        ws.Add(A);
        ws.Add(B);

        var tiles = ws.Arrange();
        Assert.Equal(700, tiles[A].Width);
        Assert.Equal(IntRect.FromSize(708, 0, 300, 608), tiles[B]);
    }

    [Fact]
    public void Nested_minimum_widens_the_outer_split()
    {
        var ws = Empty();
        ws.MinSize = Mins((C, 600, 0));
        ws.Add(A);
        ws.Add(B);
        ws.Add(C, new IntPoint(750, 590));

        var tiles = ws.Arrange();
        Assert.Equal(400, tiles[A].Width);
        Assert.Equal(600, tiles[B].Width);
        Assert.Equal(600, tiles[C].Width);
    }

    [Fact]
    public void Shortfall_is_shared_in_proportion_to_the_minimums()
    {
        var ws = Empty();
        // Too wide side by side and too tall stacked: some overlap is unavoidable.
        ws.MinSize = Mins((A, 900, 400), (B, 300, 400));
        ws.Add(A);
        ws.Add(B);

        var tiles = ws.Arrange();
        Assert.Equal(750, tiles[A].Width);
        Assert.Equal(250, tiles[B].Width);
    }

    [Fact]
    public void Resizing_stops_at_the_neighbours_minimum()
    {
        var ws = Empty();
        ws.MinSize = Mins((B, 400, 0));
        ws.Add(A);
        ws.Add(B);

        ws.Resize(A, IntRect.FromSize(0, 0, 900, 608));

        Assert.Equal(600, ws.Arrange()[A].Width);
    }

    [Fact]
    public void Clone_is_independent()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B);

        var preview = ws.Clone();
        preview.MoveTo(A, new IntPoint(758, 304));
        preview.Add(C);

        Assert.Equal(LeftHalf, ws.Arrange()[A]);
        Assert.Equal(2, ws.Count);
        Assert.Equal(3, preview.Count);
    }

    [Fact]
    public void Drop_that_cannot_fit_side_by_side_stacks_instead()
    {
        var ws = Empty();
        ws.MinSize = Mins((A, 700, 0), (B, 400, 0));
        ws.Add(A);

        ws.Add(B, new IntPoint(20, 300), keepTarget: true);

        var tiles = ws.Arrange();
        Assert.Equal(IntRect.FromSize(0, 0, 1008, 300), tiles[B]);
        Assert.Equal(IntRect.FromSize(0, 308, 1008, 300), tiles[A]);
        Assert.True(ws.Fits());
    }

    [Fact]
    public void New_window_goes_to_another_tile_when_its_spot_is_too_tight()
    {
        var ws = Empty();
        ws.MinSize = Mins((A, 600, 500), (B, 200, 0), (C, 300, 300));
        ws.Add(A);
        ws.Add(B);

        // Near A, but neither split of A leaves room; below B does.
        ws.Add(C, new IntPoint(100, 300));

        var tiles = ws.Arrange();
        Assert.Equal(tiles[B].Left, tiles[C].Left);
        Assert.True(tiles[C].Top > tiles[B].Top);
        Assert.True(ws.Fits());
    }

    [Fact]
    public void Dropped_window_stays_on_its_tile_even_if_nothing_fits()
    {
        var ws = Empty();
        ws.MinSize = Mins((A, 600, 500), (B, 200, 0), (C, 300, 300));
        ws.Add(A);
        ws.Add(B);

        ws.Add(C, new IntPoint(100, 300), keepTarget: true);

        var tiles = ws.Arrange();
        Assert.True(tiles[C].Right <= tiles[B].Left);
        Assert.False(ws.Fits());
    }

    [Fact]
    public void Moving_rotates_the_split_when_side_by_side_is_too_tight()
    {
        var ws = Empty();
        ws.MinSize = Mins((A, 700, 0), (B, 0, 0), (C, 400, 0));
        ws.Add(A);
        ws.Add(B);
        // Near B, but only the column under A is wide enough for C.
        ws.Add(C, new IntPoint(1000, 590));
        Assert.True(ws.Arrange()[C].Top > ws.Arrange()[A].Top);

        // Left edge of A: side by side would need 700 + 8 + 400 in the left column, so C goes on top instead.
        ws.MoveTo(C, new IntPoint(20, 150));

        var tiles = ws.Arrange();
        Assert.True(ws.Fits());
        Assert.True(tiles[C].Bottom <= tiles[A].Top);
    }

    [Fact]
    public void Clone_keeps_minimum_sizes()
    {
        var ws = Empty();
        ws.MinSize = Mins((A, 700, 0));
        ws.Add(A);
        ws.Add(B);

        Assert.Equal(700, ws.Clone().Arrange()[A].Width);
    }
}
