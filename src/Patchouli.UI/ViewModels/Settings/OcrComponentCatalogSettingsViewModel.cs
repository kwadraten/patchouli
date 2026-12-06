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

/// <summary>How a listed engine/provider row maps to an extension generation and package source.</summary>
public enum OcrComponentStatus
{
    /// <summary>Built-in component (MinerU): no extension package, own configuration dialog.</summary>
    BuiltIn = (int)DeviceOcrComponentStatus.BuiltIn,

    /// <summary>An active generation exists and its fingerprint matches the displayed source.</summary>
    Active = (int)DeviceOcrComponentStatus.Active,

    /// <summary>An active generation exists but the working/display source fingerprint differs.</summary>
    ActiveSourceChanged = (int)DeviceOcrComponentStatus.ActiveSourceChanged,

    /// <summary>The package exists (bundled, working or custom) but was never activated.</summary>
    Unactivated = (int)DeviceOcrComponentStatus.Unactivated,

    /// <summary>The package source cannot be read or its entry metadata is invalid.</summary>
    SourceInvalid = (int)DeviceOcrComponentStatus.SourceInvalid,

    /// <summary>The registry definition has no extension package bound (non-MinerU).</summary>
    MissingPackage = (int)DeviceOcrComponentStatus.MissingPackage
}

/// <summary>
/// Device catalog for layout recognition models, image OCR engines, and PDF text-layer providers.
/// </summary>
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
        Title = kind == ExtensionKind.LayoutRecognition ? "版面识别模型" : kind == ExtensionKind.Ocr ? "OCR 引擎" : "文本层提取算法";
        Description = kind == ExtensionKind.LayoutRecognition
            ? ""
            : kind == ExtensionKind.Ocr
                ? "预设编排从这里选择图像 OCR 引擎；齿轮打开引擎扩展的配置与源码，MinerU 为内置引擎。"
                : "独立的 PDF 文本层提取提供器，与图像 OCR 引擎解耦；齿轮打开提供器扩展的配置与源码。";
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

    /// <summary>Test seam: invoked instead of showing the real MinerU dialog window.</summary>
    internal Func<MinerUConfigurationDialogViewModel, Task>? MinerUDialogShower { get; set; }

    /// <summary>Test seam: invoked instead of showing the real generic editor window.</summary>
    internal Func<ExtensionSettingsViewModel, Task>? ComponentEditorShower { get; set; }

    /// <summary>Test seam: resolves the owner window for the generic editor dialog.</summary>
    internal Func<Window?>? OwnerWindowResolver { get; set; }

    public override bool SupportsEditing => false;
    public override bool IsDirty => false;
    public override bool CanSave => false;

    public override async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        long generation = Interlocked.Increment(ref _loadGeneration);
        Status = $"正在读取{Title}…";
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
            Status = $"{Title}已加载（{Components.Count} 项）。";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, "ocr-component-catalog", nameof(LoadAsync));
            LastError = exception.Message;
            Status = $"{Title}加载失败：{exception.Message}";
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

        Status = $"{row.Name} 没有关联的扩展包，无法打开配置。";
        return Task.CompletedTask;
    }

    internal Task ShowSourceAsync(OcrComponentRowViewModel row)
    {
        if (row.ExtensionId is { } extensionId)
        {
            return OpenComponentEditorAsync(extensionId, true);
        }

        Status = $"{row.Name} 没有扩展源码。";
        return Task.CompletedTask;
    }

    /// <summary>
    /// Shows the real MinerU dialog as an owned window (the same pattern the generic editor
    /// uses — it needs no <see cref="Services.IDialogService"/> registration, which belongs to
    /// root composition).
    /// </summary>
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
            Status = "找不到可用的窗口来打开 MinerU 配置。";
            return;
        }

        MinerUConfigurationDialog window = new(dialog);
        await window.ShowDialog(owner);
    }

    /// <summary>
    /// Routes every non-MinerU component — activated, never-activated, custom or invalid-source —
    /// to the shared attributed-FSX configuration editor. The editor itself decides between a
    /// trusted form and a source-only view; no component has a code-only dead end here.
    /// </summary>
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
            Status = "找不到可用的窗口来打开扩展配置。";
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
            OcrComponentStatus.BuiltIn => component.HasCredential ? "内置引擎 · 凭据已配置" : "内置引擎 · 凭据未配置",
            OcrComponentStatus.Active => "已激活",
            OcrComponentStatus.ActiveSourceChanged => "已激活 · 工作源码不同",
            OcrComponentStatus.Unactivated => "未激活",
            OcrComponentStatus.MissingPackage => "无扩展包",
            _ => "源码无效"
        };
        if (component.IsCustom && component.SourceReadError is null)
        {
            statusText += " · 自定义包";
        }

        string summary = component.SourceReadError is { } error ? $"源码读取失败：{error}" : component.Summary;
        return new OcrComponentRowViewModel(this, component.Id, component.Name, summary,
            component.Version is { } version ? $"v{version}" : "", statusText, status == OcrComponentStatus.BuiltIn,
            component.ExtensionId is not null, component.ExtensionId, status, component.IsCustom);
    }
}

/// <summary>
/// One catalog row. <see cref="ConfigureCommand"/> routes to the MinerU-specific dialog for the
/// built-in engine and to the shared attributed-FSX configuration editor for every other
/// component; <see cref="ShowSourceCommand"/> opens the same editor with the source pane expanded.
/// </summary>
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
