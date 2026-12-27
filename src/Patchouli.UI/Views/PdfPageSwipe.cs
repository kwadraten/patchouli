using Avalonia;
using Avalonia.Input;

namespace Patchouli.UI.Views;

internal enum PdfSwipeAction
{
    Scroll,
    Consume,
    Previous,
    Next
}

internal sealed class PdfPageSwipe
{
    private const ulong IdleMilliseconds = 200;
    private const double TurnThreshold = 1.6;
    private ulong _lastTimestamp;
    private double _distance;
    private bool _scrolling;
    private bool _turned;

    public void Reset()
    {
        _distance = 0;
        _scrolling = false;
        _turned = false;
    }

    public PdfSwipeAction Update(ulong timestamp, Vector delta, KeyModifiers modifiers, double offset, double maximum,
        bool discrete = false)
    {
        if (timestamp - _lastTimestamp >= IdleMilliseconds)
        {
            Reset();
        }

        _lastTimestamp = timestamp;
        if (modifiers != KeyModifiers.None || Math.Abs(delta.X) <= 1.5 * Math.Abs(delta.Y))
        {
            _scrolling = true;
        }

        if (_scrolling)
        {
            return PdfSwipeAction.Scroll;
        }

        if (_turned)
        {
            return PdfSwipeAction.Consume;
        }

        bool canPan = delta.X < 0 ? offset < maximum - 0.5 : offset > 0.5;
        if (canPan)
        {
            _scrolling = true;
            return PdfSwipeAction.Scroll;
        }

        _distance = discrete ? delta.X : _distance + delta.X;
        if (!discrete && Math.Abs(_distance) < TurnThreshold)
        {
            return PdfSwipeAction.Consume;
        }

        _turned = true;
        return _distance < 0 ? PdfSwipeAction.Next : PdfSwipeAction.Previous;
    }
}
