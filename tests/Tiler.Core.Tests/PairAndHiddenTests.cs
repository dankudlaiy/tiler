using System.Text.Json;
using Tiler.Core;

namespace Tiler.Core.Tests;

public class PairAndHiddenTests
{
    const nint A = 1, B = 2, C = 3;

    static readonly IntRect LeftHalf = IntRect.FromSize(0, 0, 500, 608);
    static readonly IntRect RightHalf = IntRect.FromSize(508, 0, 500, 608);

    /// <summary>A | B in free-size mode, B given A's size of 400x400 and linked to it.</summary>
    static Workspace Pair()
    {
        var ws = new Workspace(IntRect.FromSize(0, 0, 1008, 608), 8) { FreeSizes = [] };
        ws.Add(A);
        ws.Add(B);
        ws.FreeSizes[A] = new FreeSize(400, 400);
        Assert.Equal(A, ws.Neighbour(B));
        ws.FreeSizes[B] = ws.FreeSizes[A];
        Assert.True(ws.Link(B));
        return ws;
    }

    [Fact]
    public void Pair_windows_are_the_same_size_side_by_side()
    {
        var rects = Pair().Arrange();

        Assert.Equal(IntRect.FromSize(50, 104, 400, 400), rects[A]);
        Assert.Equal(IntRect.FromSize(558, 104, 400, 400), rects[B]);
    }

    [Fact]
    public void Resizing_one_of_a_pair_resizes_both_and_keeps_the_border()
    {
        var ws = Pair();

        // B's right edge pulled out past its tile: only as far as the tile goes, and the middle stays put.
        Assert.True(ws.Resize(B, new IntRect(558, 104, 1100, 504)));

        var rects = ws.Arrange();
        Assert.Equal(new FreeSize(null, 400), ws.FreeSizes![A]);
        Assert.Equal(LeftHalf with { Top = 104, Bottom = 504 }, rects[A]);
        Assert.Equal(RightHalf with { Top = 104, Bottom = 504 }, rects[B]);
    }

    [Fact]
    public void Resizing_with_alt_ends_the_pair()
    {
        var ws = Pair();

        ws.Resize(A, IntRect.FromSize(50, 104, 300, 300), independent: true);

        Assert.Null(ws.Partner(A));
        Assert.Equal(new FreeSize(400, 400), ws.FreeSizes![B]);
        Assert.Equal(300, ws.Arrange()[A].Width);
    }

    [Fact]
    public void Pair_ends_when_a_third_window_joins_one_half()
    {
        var ws = Pair();

        ws.Add(C, new IntPoint(750, 590));

        Assert.Null(ws.Partner(A));
        Assert.Equal(B, ws.Neighbour(C));
    }

    [Fact]
    public void Equalize_makes_pairs_from_the_active_window()
    {
        var ws = Pair();
        ws.Resize(A, IntRect.FromSize(50, 104, 300, 300), independent: true);

        ws.Equalize(reference: A);

        Assert.Equal(B, ws.Partner(A));
        Assert.Equal(new FreeSize(300, 300), ws.FreeSizes![B]);
    }

    [Fact]
    public void Pairs_are_saved()
    {
        var saved = JsonSerializer.Deserialize<SavedNode>(JsonSerializer.Serialize(Pair().Save(w => ($"app{w}", ""))))!;

        var restored = new Workspace(IntRect.FromSize(0, 0, 1008, 608), 8) { FreeSizes = [] };
        var claimed = new Dictionary<SavedWindow, nint>();
        foreach (var window in new[] { B, A })
        {
            var place = saved.Windows().First(w => w.App == $"app{window}");
            claimed[place] = window;
            if (!restored.AddLike(window, saved, place, leaf => claimed.TryGetValue(leaf, out var w) ? w : null))
                restored.Add(window);
        }

        Assert.Equal(B, restored.Partner(A));
    }

    /// <summary>A | (B / C), no free sizes.</summary>
    static Workspace Three()
    {
        var ws = new Workspace(IntRect.FromSize(0, 0, 1008, 608), 8);
        ws.Add(A);
        ws.Add(B);
        ws.Add(C, new IntPoint(750, 590));
        return ws;
    }

    [Fact]
    public void Hidden_window_gives_up_its_room_and_isnt_arranged()
    {
        var ws = Three();

        ws.Hidden.UnionWith([A, B]);

        var rects = ws.Arrange();
        Assert.Equal([C], rects.Keys);
        Assert.Equal(ws.Bounds, rects[C]);
    }

    [Fact]
    public void Shown_again_everything_is_back_in_place()
    {
        var ws = Three();
        var before = ws.Arrange();
        ws.Hidden.UnionWith([A, C]);
        ws.Resize(B, IntRect.FromSize(0, 0, 900, 608)); // no border to move while alone

        ws.Hidden.Clear();

        Assert.Equal(before, ws.Arrange());
    }

    [Fact]
    public void New_window_with_everything_hidden_still_finds_a_place()
    {
        var ws = Three();
        ws.Hidden.UnionWith([A, B, C]);

        ws.Add(4, new IntPoint(100, 100));

        Assert.Equal(ws.Bounds, ws.Arrange()[4]);
        ws.Hidden.Clear();
        Assert.Equal(4, ws.Arrange().Count);
    }

    [Fact]
    public void Hidden_neighbour_takes_no_border_when_resizing()
    {
        var ws = Three();
        ws.Hidden.Add(A);

        ws.Resize(B, new IntRect(200, 0, 1008, 300));

        ws.Hidden.Clear();
        Assert.Equal(LeftHalf, ws.Arrange()[A]);
    }
}
