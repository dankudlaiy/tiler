using System.Text.Json;
using Tiler.Core;

namespace Tiler.Core.Tests;

public class StackTests
{
    const nint A = 1, B = 2, C = 3;
    const int Bar = 30;

    static readonly IntRect LeftHalf = IntRect.FromSize(0, 0, 500, 608);
    static readonly IntRect RightHalf = IntRect.FromSize(508, 0, 500, 608);

    /// <summary>A | B, then C stacked onto B.</summary>
    static Workspace Stacked()
    {
        var ws = new Workspace(IntRect.FromSize(0, 0, 1008, 608), 8) { TabBarHeight = Bar };
        ws.Add(A);
        ws.Add(B);
        Assert.True(ws.StackAt(C, new IntPoint(750, 300)));
        return ws;
    }

    static readonly IntRect RightContent = RightHalf with { Top = Bar };

    [Fact]
    public void Tabs_share_the_tile_below_the_bar()
    {
        var rects = Stacked().Arrange();

        Assert.Equal(LeftHalf, rects[A]);
        Assert.Equal(RightContent, rects[B]);
        Assert.Equal(RightContent, rects[C]);
    }

    [Fact]
    public void The_new_tab_is_in_front()
    {
        var stack = Assert.Single(Stacked().Stacks());

        Assert.Equal(RightHalf with { Bottom = Bar }, stack.Bar);
        Assert.Equal([B, C], stack.Windows);
        Assert.Equal(C, stack.Active);
    }

    [Fact]
    public void Front_only_shows_what_one_sees()
    {
        var visible = Stacked().Arrange(frontOnly: true);

        Assert.Equal([A, C], visible.Keys.Order());
    }

    [Fact]
    public void Removing_a_tab_leaves_the_rest_in_the_tile()
    {
        var ws = Stacked();

        ws.Remove(C);

        Assert.Empty(ws.Stacks());
        Assert.Equal(RightHalf, ws.Arrange()[B]);
    }

    [Fact]
    public void Tab_dragged_to_the_edge_of_its_own_stack_leaves_it()
    {
        var ws = Stacked();

        Assert.True(ws.MoveTo(C, new IntPoint(758, 595))); // bottom edge of the stack

        var rects = ws.Arrange();
        Assert.Empty(ws.Stacks());
        Assert.Equal(IntRect.FromSize(508, 0, 500, 300), rects[B]);
        Assert.Equal(IntRect.FromSize(508, 308, 500, 300), rects[C]);
    }

    [Fact]
    public void Tab_dragged_to_another_tile_moves_there_alone()
    {
        var ws = Stacked();

        ws.MoveTo(C, new IntPoint(20, 300));

        var rects = ws.Arrange();
        Assert.Equal(IntRect.FromSize(0, 0, 246, 608), rects[C]);
        Assert.Equal(RightHalf, rects[B]);
    }

    [Fact]
    public void Swap_trades_a_tab_with_a_tile()
    {
        var ws = Stacked();

        Assert.True(ws.Swap(A, C));

        var stack = Assert.Single(ws.Stacks());
        Assert.Equal([B, A], stack.Windows);
        Assert.Equal(LeftHalf, ws.Arrange()[C]);
    }

    [Fact]
    public void Cycle_wraps_around()
    {
        var ws = Stacked();

        Assert.Equal(B, ws.Cycle(C, 1));
        Assert.Equal(C, ws.Cycle(B, 1));
        Assert.Equal(B, ws.Cycle(C, -1));
        Assert.Null(ws.Cycle(A, 1));
    }

    [Fact]
    public void Activate_brings_a_tab_to_the_front()
    {
        var ws = Stacked();

        Assert.True(ws.Activate(B));
        Assert.False(ws.Activate(B));
        Assert.Equal(B, ws.Stacks()[0].Active);
    }

    [Fact]
    public void Resizing_a_tab_moves_the_border_and_keeps_the_bar()
    {
        var ws = Stacked();

        ws.Resize(C, new IntRect(408, Bar, 1008, 608));

        Assert.Equal(new IntRect(408, Bar, 1008, 608), ws.Arrange()[B]);
        Assert.Equal(400, ws.Arrange()[A].Width);
    }

    [Fact]
    public void Stacks_come_back_after_a_restart()
    {
        var original = Stacked();
        var saved = JsonSerializer.Deserialize<SavedNode>(JsonSerializer.Serialize(original.Save(w => ($"app{w}", ""))))!;

        var restored = new Workspace(original.Bounds, 8) { TabBarHeight = Bar };
        var claimed = new Dictionary<SavedWindow, nint>();
        foreach (var window in new[] { C, A, B })
        {
            var place = saved.Windows().First(w => w.App == $"app{window}");
            claimed[place] = window;
            if (!restored.AddLike(window, saved, place, leaf => claimed.TryGetValue(leaf, out var w) ? w : null))
                restored.Add(window);
        }

        Assert.Equal(original.Arrange(), restored.Arrange());
        Assert.Equal(C, restored.Stacks()[0].Active);
    }
}
