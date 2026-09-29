using Tiler.Core;

namespace Tiler.Core.Tests;

public class NavigationTests
{
    const nint A = 1, B = 2, C = 3, D = 4;

    // A | (B / C), and D on a second monitor to the right.
    static readonly Dictionary<nint, IntRect> Windows = new()
    {
        [A] = IntRect.FromSize(0, 0, 500, 608),
        [B] = IntRect.FromSize(508, 0, 500, 300),
        [C] = IntRect.FromSize(508, 308, 500, 300),
        [D] = IntRect.FromSize(1100, 100, 400, 400),
    };

    static nint? From(nint window, Direction direction) => Navigation.Neighbor(Windows, Windows[window], direction, window);

    [Fact]
    public void Moves_between_neighbours()
    {
        Assert.Equal(B, From(C, Direction.Up));
        Assert.Equal(C, From(B, Direction.Down));
        Assert.Equal(A, From(C, Direction.Left));
    }

    [Fact]
    public void Tie_goes_to_the_upper_one()
    {
        Assert.Equal(B, From(A, Direction.Right));
    }

    [Fact]
    public void Crosses_to_the_next_monitor()
    {
        Assert.Equal(D, From(B, Direction.Right));
        Assert.Equal(D, From(C, Direction.Right));
    }

    [Fact]
    public void Nothing_past_the_edge()
    {
        Assert.Null(From(A, Direction.Left));
        Assert.Null(From(B, Direction.Up));
    }

    [Fact]
    public void Prefers_windows_alongside_over_nearer_ones_off_to_the_side()
    {
        var windows = new Dictionary<nint, IntRect>
        {
            [A] = IntRect.FromSize(0, 0, 100, 100),
            [B] = IntRect.FromSize(110, 500, 100, 100), // nearer horizontally, but far below
            [C] = IntRect.FromSize(300, 20, 100, 100),
        };

        Assert.Equal(C, Navigation.Neighbor(windows, windows[A], Direction.Right, A));
    }

    static Workspace Three()
    {
        var ws = new Workspace(IntRect.FromSize(0, 0, 1008, 608), 8);
        ws.Add(A);
        ws.Add(B);
        ws.Add(C, new IntPoint(1000, 300));
        return ws;
    }

    [Fact]
    public void Equalize_gives_three_columns_a_third_each()
    {
        var ws = Three();
        ws.Resize(A, IntRect.FromSize(0, 0, 700, 608));

        ws.Equalize();

        var widths = ws.Arrange().Values.Select(r => r.Width).ToList();
        Assert.All(widths, w => Assert.InRange(w, 330, 331));
    }

    [Fact]
    public void Swap_trades_tiles()
    {
        var ws = Three();
        var before = ws.Arrange();

        Assert.True(ws.Swap(A, C));

        var after = ws.Arrange();
        Assert.Equal(before[A], after[C]);
        Assert.Equal(before[C], after[A]);
    }

    [Fact]
    public void Replace_puts_another_window_in_the_tile()
    {
        var ws = Three();
        var tile = ws.Arrange()[B];

        Assert.True(ws.Replace(B, D));

        Assert.False(ws.Contains(B));
        Assert.Equal(tile, ws.Arrange()[D]);
    }
}
