using System.Text.Json;
using Tiler.Core;

namespace Tiler.Core.Tests;

public class SavedLayoutTests
{
    const nint A = 1, B = 2, C = 3, D = 4;

    static Workspace Empty() => new(IntRect.FromSize(0, 0, 1008, 608), 8);

    static (string, string) Describe(nint window) => ($"app{window}", "");

    /// <summary>A | (B / C), with the left column a bit wider and B shorter than C.</summary>
    static Workspace Original()
    {
        var ws = Empty();
        ws.Add(A);
        ws.Add(B);
        ws.Add(C, new IntPoint(750, 590));
        ws.Resize(A, IntRect.FromSize(0, 0, 600, 608));
        ws.Resize(B, new IntRect(608, 0, 1008, 200));
        return ws;
    }

    /// <summary>Adds the windows to a fresh workspace in the given order, as if they reappeared one by one.</summary>
    static Workspace Restore(SavedNode saved, params nint[] order)
    {
        var ws = Empty();
        var leaves = saved.Windows().ToDictionary(w => w.App);
        var claimed = new Dictionary<SavedWindow, nint>();
        foreach (var window in order)
        {
            var place = leaves[Describe(window).Item1];
            claimed[place] = window;
            if (!ws.AddLike(window, saved, place, leaf => claimed.TryGetValue(leaf, out var w) ? w : null))
                ws.Add(window);
        }
        return ws;
    }

    [Theory]
    [InlineData(new long[] { A, B, C })]
    [InlineData(new long[] { C, B, A })]
    [InlineData(new long[] { B, A, C })]
    [InlineData(new long[] { C, A, B })]
    public void Windows_come_back_to_their_tiles_in_any_order(long[] order)
    {
        var original = Original();
        var saved = original.Save(Describe)!;

        var restored = Restore(saved, order.Select(w => (nint)w).ToArray());

        Assert.Equal(original.Arrange(), restored.Arrange());
    }

    [Fact]
    public void Missing_window_leaves_no_hole()
    {
        var saved = Original().Save(Describe)!;

        var restored = Restore(saved, A, C);

        var rects = restored.Arrange();
        Assert.Equal(IntRect.FromSize(0, 0, 600, 608), rects[A]);
        Assert.Equal(new IntRect(608, 0, 1008, 608), rects[C]);
    }

    [Fact]
    public void Window_without_saved_neighbours_is_not_placed()
    {
        var saved = Original().Save(Describe)!;
        var ws = Empty();
        ws.Add(D);

        var place = saved.Windows().First(w => w.App == "app1");
        Assert.False(ws.AddLike(A, saved, place, _ => null));
    }

    [Fact]
    public void Free_sizes_are_saved()
    {
        var ws = Empty();
        ws.FreeSizes = [];
        ws.Add(A);
        ws.Add(B);
        ws.Resize(A, IntRect.FromSize(0, 0, 300, 400));

        var windows = ws.Save(Describe)!.Windows().ToList();

        Assert.Equal(new FreeSize(300, 400), windows[0].Size);
        Assert.Null(windows[1].Size);
    }

    [Fact]
    public void Survives_json()
    {
        var saved = Original().Save(Describe)!;

        var json = JsonSerializer.Serialize(saved);
        var back = JsonSerializer.Deserialize<SavedNode>(json)!;

        Assert.Equal(Original().Arrange(), Restore(back, B, C, A).Arrange());
    }
}
