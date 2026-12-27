using Avalonia.Input;
using FluentAssertions;
using Patchouli.UI.Views;

namespace Patchouli.Tests;

public sealed class PdfPageSwipeTests
{
    private readonly PdfPageSwipe _swipe = new();

    [Fact]
    public void NativeSwipeTurnsImmediatelyAndSharesTheWheelLock()
    {
        _swipe.Update(0, new(-1, 0), KeyModifiers.None, 0, 0, true).Should().Be(PdfSwipeAction.Next);
        _swipe.Update(16, new(-2, 0), KeyModifiers.None, 0, 0).Should().Be(PdfSwipeAction.Consume);
        _swipe.Update(300, new(0, 1), KeyModifiers.None, 0, 0, true).Should().Be(PdfSwipeAction.Scroll);
    }

    [Fact]
    public void HorizontalMotionTurnsOnceUntilMomentumStops()
    {
        _swipe.Update(0, new(-0.8, 0.1), KeyModifiers.None, 0, 0).Should().Be(PdfSwipeAction.Consume);
        _swipe.Update(16, new(-1, 0), KeyModifiers.None, 0, 0).Should().Be(PdfSwipeAction.Next);
        for (ulong time = 32; time <= 640; time += 16)
        {
            _swipe.Update(time, new(-2, 0), KeyModifiers.None, 0, 0).Should().Be(PdfSwipeAction.Consume);
        }

        _swipe.Update(900, new(2, 0), KeyModifiers.None, 0, 0).Should().Be(PdfSwipeAction.Previous);
    }

    [Theory]
    [InlineData(-2, 100)]
    [InlineData(2, 0)]
    public void PanMustEndBeforeTurningAtEdge(double x, double edge)
    {
        PdfSwipeAction turn = edge == 0 ? PdfSwipeAction.Previous : PdfSwipeAction.Next;
        _swipe.Update(0, new(x, 0), KeyModifiers.None, 50, 100).Should().Be(PdfSwipeAction.Scroll);
        _swipe.Update(16, new(x, 0), KeyModifiers.None, edge, 100).Should().Be(PdfSwipeAction.Scroll);
        _swipe.Update(300, new(x, 0), KeyModifiers.None, edge, 100).Should().Be(turn);
    }

    [Theory]
    [InlineData(0, 2, KeyModifiers.None)]
    [InlineData(2, 2, KeyModifiers.None)]
    [InlineData(2, 0, KeyModifiers.Control)]
    [InlineData(2, 0, KeyModifiers.Shift)]
    public void ScrollingAndZoomingKeepTheirMomentum(double x, double y, KeyModifiers modifiers)
    {
        _swipe.Update(0, new(x, y), modifiers, 0, 0).Should().Be(PdfSwipeAction.Scroll);
        _swipe.Update(16, new(2, 0), KeyModifiers.None, 0, 0).Should().Be(PdfSwipeAction.Scroll);
    }
}
