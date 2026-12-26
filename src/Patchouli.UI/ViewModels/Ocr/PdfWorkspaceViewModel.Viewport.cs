using System.ComponentModel;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.UI.Device;

namespace Patchouli.UI.ViewModels;

public enum PdfViewportFitMode
{
    Free,

    FitHeight,

    FitWidth
}

public sealed partial class PdfWorkspaceViewModel
{
    private const double ViewportFitChromeDip = 48;

    private double _viewportWidth;
    private double _viewportHeight;
    private bool _viewportWired;
    private bool _applyingFitZoom;
    private PdfBBoxViewModel? _hoverRevealBox;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FitModeText))]
    public partial PdfViewportFitMode FitMode { get; private set; } = PdfViewportFitMode.FitHeight;

    partial void OnFitModeChanged(PdfViewportFitMode value)
    {
        ApplyFitZoom();
    }

    [ExcludeFromDerivedGeneration]
    public string FitModeText => FitMode switch
    {
        PdfViewportFitMode.FitHeight => UiText.Get("FitHeight"),
        PdfViewportFitMode.FitWidth => UiText.Get("FitWidth"),
        _ => UiText.Get("Free")
    };

    [ObservableProperty] public partial double ViewportRotationAngle { get; private set; }

    private bool IsViewportQuarterTurn => ViewportRotationAngle is 90 or 270;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AreBoundingBoxesVisible))]
    [NotifyPropertyChangedFor(nameof(IsHoverBoxVisible))]
    public partial bool ShowBoundingBoxes { get; set; } = true;

    [ExcludeFromDerivedGeneration] public bool AreBoundingBoxesVisible => HasImage && ShowBoundingBoxes;

    [ExcludeFromDerivedGeneration]
    public bool IsHoverBoxVisible => HasImage && !ShowBoundingBoxes && _hoverRevealBox is not null;

    [ExcludeFromDerivedGeneration]
    public Thickness HoverBoxMargin => new(_hoverRevealBox?.Left ?? 0, _hoverRevealBox?.Top ?? 0, 0, 0);

    [ExcludeFromDerivedGeneration] public double HoverBoxLeft => _hoverRevealBox?.Left ?? 0;

    [ExcludeFromDerivedGeneration] public double HoverBoxTop => _hoverRevealBox?.Top ?? 0;

    [ExcludeFromDerivedGeneration] public double HoverBoxWidth => _hoverRevealBox?.Width ?? 0;

    [ExcludeFromDerivedGeneration] public double HoverBoxHeight => _hoverRevealBox?.Height ?? 0;

    [ExcludeFromDerivedGeneration] public IBrush HoverBoxColor => _hoverRevealBox?.VisualBoxColor ?? Brushes.Gray;

    private RelayCommand? _cycleFitModeCommand;
    private AsyncCommand? _rotatePageCommand;

    private readonly Dictionary<PageId, int> _pendingRotations = [];

    [ExcludeFromDerivedGeneration]
    public RelayCommand CycleFitModeCommand => _cycleFitModeCommand ??= new RelayCommand(_ =>
    {
        EnsureViewportWiring();
        FitMode = FitMode switch
        {
            PdfViewportFitMode.Free => PdfViewportFitMode.FitHeight,
            PdfViewportFitMode.FitHeight => PdfViewportFitMode.FitWidth,
            _ => PdfViewportFitMode.Free
        };
    });

    [ExcludeFromDerivedGeneration]
    public AsyncCommand RotatePageCommand => _rotatePageCommand ??= new AsyncCommand(RotateCurrentPageAsync);

    private async Task RotateCurrentPageAsync()
    {
        EnsureViewportWiring();
        int angle = ((int)ViewportRotationAngle + 90) % 360;
        if (_currentPageId is not { } pageId || PageIndex < 0 || PageIndex >= _pages.Count ||
            _pages[PageIndex].PageId != pageId)
        {
            ViewportRotationAngle = angle;
            ApplyFitZoom();
            return;
        }

        int previous = _pages[PageIndex].UserRotation;
        ApplyUserRotation(pageId, angle);
        _pendingRotations[pageId] = angle;
        try
        {
            IDevicePdfWorkspace device = (await _main.ServicesAsync()).DevicePdfWorkspace;
            Result<int> updated = await device.UpdateUserRotationAsync(pageId, angle, _workspaceCancellation.Token);
            if (updated.IsFailure)
            {
                ApplyUserRotation(pageId, previous);
                Status = UiText.Format("FailedToSavePageRotation", updated.ErrorMessage);
                return;
            }

            ApplyUserRotation(pageId, updated.Value);
        }
        finally
        {
            _pendingRotations.Remove(pageId);
        }
    }

    private void ApplyUserRotation(PageId pageId, int angle)
    {
        _pages = _pages.Select(candidate => candidate.PageId == pageId
            ? candidate with { UserRotation = angle }
            : candidate).ToArray();
        if (_currentPageId == pageId)
        {
            ViewportRotationAngle = angle;
            ApplyFitZoom();
        }
    }

    public void InitializeViewport()
    {
        EnsureViewportWiring();
        ApplyFitZoom();
    }

    public void OnViewportImageChanged()
    {
        EnsureViewportWiring();
        if (_hoverRevealBox is not null && !BoundingBoxes.Contains(_hoverRevealBox))
        {
            _hoverRevealBox = null;
            RaiseHoverBoxChanged();
        }

        Raise(nameof(AreBoundingBoxesVisible));
        Raise(nameof(IsHoverBoxVisible));
        ApplyFitZoom();
    }

    public void OnManualZoomChanging()
    {
        EnsureViewportWiring();
        FitMode = PdfViewportFitMode.Free;
    }

    public void UpdateViewportSize(double width, double height)
    {
        EnsureViewportWiring();
        width = Math.Max(0, width);
        height = Math.Max(0, height);
        if (Math.Abs(width - _viewportWidth) < 0.5 && Math.Abs(height - _viewportHeight) < 0.5)
        {
            return;
        }

        _viewportWidth = width;
        _viewportHeight = height;
        ApplyFitZoom();
    }

    public void SetSidebarHoverBox(PdfBBoxViewModel? box)
    {
        EnsureViewportWiring();
        PdfBBoxViewModel? target = box is not null && BoundingBoxes.Contains(box) ? box : null;
        if (ReferenceEquals(_hoverRevealBox, target))
        {
            return;
        }

        _hoverRevealBox = target;
        RaiseHoverBoxChanged();
    }

    public void SetSidebarHoverBoxId(DocumentBoxId? boxId)
    {
        SetSidebarHoverBox(boxId is { } id
            ? BoundingBoxes.FirstOrDefault(candidate => candidate.BoxId == id)
            : null);
    }

    private void EnsureViewportWiring()
    {
        if (_viewportWired)
        {
            return;
        }

        _viewportWired = true;
        PropertyChanged += OnViewportPropertyChanged;
        BoundingBoxes.CollectionChanged += OnBoundingBoxesCollectionChanged;
        Register(System.Reactive.Disposables.Disposable.Create(() =>
        {
            PropertyChanged -= OnViewportPropertyChanged;
            BoundingBoxes.CollectionChanged -= OnBoundingBoxesCollectionChanged;
        }));
    }

    private void OnViewportPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Image):
            case nameof(WidthPixels):
            case nameof(HeightPixels):
                OnViewportImageChanged();
                break;
            case nameof(Zoom):
                if (!_applyingFitZoom && FitMode != PdfViewportFitMode.Free)
                {
                    FitMode = PdfViewportFitMode.Free;
                }

                break;
        }
    }

    private void OnBoundingBoxesCollectionChanged(object? sender,
        System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_hoverRevealBox is not null && !BoundingBoxes.Contains(_hoverRevealBox))
        {
            _hoverRevealBox = null;
            RaiseHoverBoxChanged();
        }
    }

    private void ApplyFitZoom()
    {
        if (FitMode == PdfViewportFitMode.Free)
        {
            return;
        }

        double contentWidth = IsViewportQuarterTurn ? HeightPixels : WidthPixels;
        double contentHeight = IsViewportQuarterTurn ? WidthPixels : HeightPixels;
        double availableWidth = _viewportWidth - ViewportFitChromeDip;
        double availableHeight = _viewportHeight - ViewportFitChromeDip;
        if (contentWidth <= 0 || contentHeight <= 0 || availableWidth <= 0 || availableHeight <= 0)
        {
            return;
        }

        double fitZoom = FitMode == PdfViewportFitMode.FitWidth
            ? availableWidth / contentWidth
            : availableHeight / contentHeight;
        double zoom = Math.Clamp(fitZoom, MinZoom, MaxZoom);
        if (Math.Abs(zoom - Zoom) < 0.0005)
        {
            return;
        }

        _applyingFitZoom = true;
        try
        {
            Zoom = zoom;
        }
        finally
        {
            _applyingFitZoom = false;
        }
    }

    private void RaiseHoverBoxChanged()
    {
        Raise(nameof(IsHoverBoxVisible));
        Raise(nameof(HoverBoxMargin));
        Raise(nameof(HoverBoxLeft));
        Raise(nameof(HoverBoxTop));
        Raise(nameof(HoverBoxWidth));
        Raise(nameof(HoverBoxHeight));
        Raise(nameof(HoverBoxColor));
    }
}
