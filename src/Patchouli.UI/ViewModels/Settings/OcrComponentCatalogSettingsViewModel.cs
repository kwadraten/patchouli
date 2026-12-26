using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Patchouli.Extensions.Contracts;
using Patchouli.Host.Composition;
using Patchouli.UI.Device;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.Views;
using Patchouli.UI.Views.Settings;

namespace Patchouli.UI.ViewModels.Settings;

public enum OcrComponentStatus
{
    BuiltIn = (int)DeviceOcrComponentStatus.BuiltIn,

    Active = (int)DeviceOcrComponentStatus.Active,

    ActiveSourceChanged = (int)DeviceOcrComponentStatus.ActiveSourceChanged,

    Unactivated = (int)DeviceOcrComponentStatus.Unactivated,

    SourceInvalid = (int)DeviceOcrComponentStatus.SourceInvalid,

    MissingPackage = (int)DeviceOcrComponentStatus.MissingPackage
}

public sealed partial class OcrComponentCatalogSettingsViewModel : SettingsSectionViewModelBase
{
    private readonly MainWindowViewModel _main;
    private readonly DeviceOcrComponentKind _catalogKind;
    private long _loadGeneration;

    public OcrComponentCatalogSettingsViewModel(MainWindowViewModel main, ExtensionKind kind)
    {
        ArgumentNullException.ThrowIfNull(main);
        _catalogKind = kind switch
        {
            ExtensionKind.LayoutRecognition => DeviceOcrComponentKind.LayoutRecognition,
            ExtensionKind.Ocr => DeviceOcrComponentKind.Ocr,
            ExtensionKind.PdfTextLayer => DeviceOcrComponentKind.PdfTextLayer,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind,
                "The component catalog only lists layout models, OCR engines or PDF text-layer providers.")
        };

        _main = main;
        Kind = kind;
        Title = kind == ExtensionKind.LayoutRecognition ? UiText.Get("LayoutRecognitionModel") :
            kind == ExtensionKind.Ocr ? UiText.Get("OCREngine") : UiText.Get("TextLayerExtraction");
        Description = kind == ExtensionKind.LayoutRecognition
            ? ""
            : kind == ExtensionKind.Ocr
                ? UiText.Get("PresetsUseTheImageOCREnginesListed")
                : UiText.Get("PdfTextLayerProviderHint");
        RefreshCommand = new AsyncCommand(() => LoadAsync());
    }

    public ExtensionKind Kind { get; }
    public string Title { get; }

    public string CardAnchorId => Kind switch
    {
        ExtensionKind.LayoutRecognition => "ocr_components_layout",
        ExtensionKind.PdfTextLayer => "ocr_components_textlayer",
        _ => "ocr_components_engines"
    };

    public string Description { get; }
    public ObservableCollection<OcrComponentRowViewModel> Components { get; } = [];
    public AsyncCommand RefreshCommand { get; }

    public async Task AddAsync(Window owner)
    {
        await ExtensionCreationDialog.ShowAsync(owner, new ExtensionCreationViewModel(_main, Kind), _main.Settings);
        await LoadAsync();
    }

    internal Func<MinerUConfigurationDialogViewModel, Task>? MinerUDialogShower { get; set; }

    internal Func<ExtensionSettingsViewModel, Task>? ComponentEditorShower { get; set; }

    internal Func<Window?>? OwnerWindowResolver { get; set; }

    public override bool SupportsEditing => false;
    public override bool IsDirty => false;
    public override bool CanSave => false;

    public override async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        long generation = Interlocked.Increment(ref _loadGeneration);
        Status = UiText.Format("ReadingFormat", Title);
        try
        {
            HostServices services = await _main.ServicesAsync();
            int libraryGeneration = _main.LibraryGeneration;
            IDeviceOcrSettings settings = services.DeviceOcrSettings;
            IReadOnlyList<DeviceOcrComponent> rows =
                await Task.Run(() => settings.ReadComponentCatalogAsync(_catalogKind, cancellationToken),
                    cancellationToken);
            if (generation != Volatile.Read(ref _loadGeneration) ||
                !_main.IsCurrentLibraryContext(services, libraryGeneration))
            {
                return;
            }

            Components.Clear();
            foreach (DeviceOcrComponent row in rows)
            {
                Components.Add(BuildRow(row));
            }

            LastError = null;
            Status = UiText.Format("LoadedEntries", Title, Components.Count);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, "ocr-component-catalog", nameof(LoadAsync));
            LastError = exception.Message;
            Status = UiText.Format("FailedToLoad", Title, exception.Message);
        }
    }

    public override Task SaveAsync()
    {
        return Task.CompletedTask;
    }

    public override Task DiscardAsync()
    {
        return LoadAsync();
    }

    internal Task ConfigureAsync(OcrComponentRowViewModel row)
    {
        if (row.IsBuiltIn)
        {
            return OpenMinerUDialogAsync();
        }

        if (row.ExtensionId is { } extensionId)
        {
            return OpenComponentEditorAsync(extensionId, false);
        }

        Status = UiText.Format("NoExtensionPackageForSettingsUnavailable", row.Name);
        return Task.CompletedTask;
    }

    internal Task ShowSourceAsync(OcrComponentRowViewModel row)
    {
        if (row.ExtensionId is { } extensionId)
        {
            return OpenComponentEditorAsync(extensionId, true);
        }

        Status = UiText.Format("NoExtensionSourceFor", row.Name);
        return Task.CompletedTask;
    }

    private async Task OpenMinerUDialogAsync()
    {
        MinerUConfigurationDialogViewModel dialog = new(_main);
        await dialog.LoadAsync();
        if (MinerUDialogShower is { } shower)
        {
            await shower(dialog);
            return;
        }

        Window? owner = OwnerWindowResolver?.Invoke() ?? ResolveOwnerWindow();
        if (owner is null)
        {
            Status = UiText.Get("NoWindowAvailableToOpenMinerUSettings");
            return;
        }

        MinerUConfigurationDialog window = new(dialog);
        await window.ShowDialog(owner);
    }

    private async Task OpenComponentEditorAsync(string extensionId, bool openSource)
    {
        ExtensionSettingsViewModel editor = _main.Settings.CreateExtensionEditor();
        await editor.OpenAsync(extensionId, openSource);
        if (ComponentEditorShower is { } shower)
        {
            try
            {
                await shower(editor);
            }
            finally
            {
                editor.Dispose();
            }

            return;
        }

        Window? owner = OwnerWindowResolver?.Invoke() ?? ResolveOwnerWindow();
        if (owner is null)
        {
            Status = UiText.Get("NoWindowAvailableForExtensionSettings");
            editor.Dispose();
            return;
        }

        try
        {
            ExtensionConfigurationDialog dialog = new(editor);
            await dialog.ShowDialog(owner);
        }
        finally
        {
            editor.Dispose();
        }
    }

    private static Window? ResolveOwnerWindow()
    {
        return Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.MainWindow
            : null;
    }

    private OcrComponentRowViewModel BuildRow(DeviceOcrComponent component)
    {
        OcrComponentStatus status = (OcrComponentStatus)component.Status;
        string statusText = status switch
        {
            OcrComponentStatus.BuiltIn => component.HasCredential
                ? UiText.Get("BuiltInCredentialsConfigured")
                : UiText.Get("BuiltInNoCredentials"),
            OcrComponentStatus.Active => UiText.Get("Activated"),
            OcrComponentStatus.ActiveSourceChanged => UiText.Get("ActiveSourceDiffers"),
            OcrComponentStatus.Unactivated => UiText.Get("Inactive"),
            OcrComponentStatus.MissingPackage => UiText.Get("NoExtensionPackage"),
            _ => UiText.Get("InvalidSource")
        };
        if (component.IsCustom && component.SourceReadError is null)
        {
            statusText += UiText.Get("CustomPackage");
        }

        string summary = component.SourceReadError is { } error
            ? UiText.Format("FailedToReadSource", error)
            : component.Summary;
        return new OcrComponentRowViewModel(this, component.Id, component.Name, summary,
            component.Version is { } version ? $"v{version}" : "", statusText, status == OcrComponentStatus.BuiltIn,
            component.ExtensionId is not null, component.ExtensionId, status, component.IsCustom);
    }
}

public sealed class OcrComponentRowViewModel
{
    internal OcrComponentRowViewModel(OcrComponentCatalogSettingsViewModel owner, string id, string name,
        string summary, string versionText, string statusText, bool isBuiltIn, bool canShowSource,
        string? extensionId, OcrComponentStatus status, bool isCustom)
    {
        Id = id;
        Name = name;
        Summary = summary;
        VersionText = versionText;
        StatusText = statusText;
        IsBuiltIn = isBuiltIn;
        CanShowSource = canShowSource;
        ExtensionId = extensionId;
        Status = status;
        IsCustom = isCustom;
        ConfigureCommand = new AsyncCommand(() => owner.ConfigureAsync(this));
        ShowSourceCommand = new AsyncCommand(() => owner.ShowSourceAsync(this));
    }

    public string Id { get; }
    public string Name { get; }
    public string Summary { get; }
    public string VersionText { get; }
    public string StatusText { get; }
    public bool IsBuiltIn { get; }
    public bool CanShowSource { get; }
    public string? ExtensionId { get; }
    public OcrComponentStatus Status { get; }
    public bool IsCustom { get; }
    public AsyncCommand ConfigureCommand { get; }
    public AsyncCommand ShowSourceCommand { get; }
}
