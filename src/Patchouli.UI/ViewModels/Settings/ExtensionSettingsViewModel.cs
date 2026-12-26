using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Credentials;
using Patchouli.Core.Results;
using Patchouli.Extensions.Contracts;
using Patchouli.Host.Composition;
using Patchouli.Host.Extensions;
using Patchouli.Llm;

namespace Patchouli.UI.ViewModels.Settings;

public sealed partial class ExtensionSettingsViewModel : SettingsSectionViewModelBase
{
    private readonly MainWindowViewModel _main;
    private IExtensionManager? _manager;
    private ExtensionSettingsAccess? _access;
    private ExtensionPackageSnapshot? _source;
    private Task _selectionLoadTask = Task.CompletedTask;
    private bool _settingSelection;
    private long _selectionVersion;
    private long _loadGeneration;
    private long _configRevision;
    private IReadOnlyList<string> _credentialReferences = [];
    private Dictionary<string, string> _draftSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, string>> _pendingSources = new(StringComparer.Ordinal);
    private bool _loadingSource;
    private CancellationTokenSource? _loadCancellation;

    private sealed record ExtensionSettingsAccess(
        TranslationExtensionCatalog Catalog,
        ExtensionManagedFileService Files,
        ICredentialStore Credentials,
        IAsyncDisposable? Lifetime,
        Func<bool> IsCurrent);

    public ExtensionSettingsViewModel(MainWindowViewModel main)
    {
        _main = main;
        Diagnostics.CollectionChanged += (_, _) => Raise(nameof(RequiresSdk));
        RefreshCommand = EditorCommand(() => LoadAsync());
        SaveConfigurationCommand = EditorCommand(SaveConfigurationAsync);
        SaveSourceCommand = EditorCommand(SaveSourceAsync, true);
        CheckCommand = EditorCommand(CheckAsync, true);
        ActivateCommand = EditorCommand(ActivateAsync, true);
        CopyCommand = EditorCommand(CopyAsync);
        TestCommand = EditorCommand(TestAsync);
        PromoteCommand = EditorCommand(PromoteAsync);
        RollbackCommand = EditorCommand(RollbackAsync);
        ResetCommand = new RelayCommand(_ => ResetConfiguration());
        ApplyStableParametersCommand = new RelayCommand(_ => ApplyStableTranslationParameters());
        ClearCacheCommand = EditorCommand(ClearCacheAsync);
        TestDraftCommand = EditorCommand(TestDraftAsync, true);
        CheckAndSaveSourceCommand = EditorCommand(CheckAndSaveSourceAsync, true);
    }

    public ObservableCollection<ExtensionListItem> Extensions { get; } = [];
    public ObservableCollection<ExtensionConfigFieldViewModel> Fields { get; } = [];
    public ObservableCollection<ExtensionDiagnostic> Diagnostics { get; } = [];
    public ObservableCollection<string> SourceFiles { get; } = [];
    [ObservableProperty] public partial string? SelectedSourceFile { get; set; }
    [ObservableProperty] public partial ExtensionListItem? SelectedExtension { get; set; }
    [ObservableProperty] public partial string SourceText { get; set; } = "";
    [ObservableProperty] public partial string CopyId { get; set; } = "";
    [ObservableProperty] public partial string SampleText { get; set; } = "Hello, world.";
    [ObservableProperty] public partial string SampleResult { get; set; } = "";
    [ObservableProperty] public partial bool IsEditorBusy { get; set; }
    [ObservableProperty] public partial bool IsEditorLoading { get; set; }
    [ObservableProperty] public partial string SchemaSourceText { get; set; } = "";
    [ObservableProperty] public partial string ActiveFingerprintText { get; set; } = "";
    [ObservableProperty] public partial string ConfigurationRevisionText { get; set; } = "";
    [ObservableProperty] public partial bool IsConfigurationSchemaAvailable { get; set; }
    [ObservableProperty] public partial bool IsSourceReadOnly { get; set; } = true;

    public bool CanEditSource => CanEdit && !IsSourceReadOnly;

    [ExcludeFromDerivedGeneration]
    public bool RequiresSdk => Diagnostics.Any(item => item.Code is "EXT0033" or "EXT0034" or "EXT0035" or "EXT0037");

    public bool CanEdit => !IsEditorBusy && !IsEditorLoading;
    public bool CanSaveConfiguration => IsConfigurationSchemaAvailable && !IsEditorBusy && !IsEditorLoading;
    public bool IsTranslation => SelectedExtension?.Kind == ExtensionKind.Translation;

    public bool IsStableTraditionalTranslation => SelectedExtension?.Id is "translation.google-free" or
        "translation.deepl-free" or "translation.microsoft-free" or "translation.tencent-free";

    public string EditorTitle => (SelectedExtension?.Name ?? UiText.Get("ExtensionsLabel")) + UiText.Get("Configure");
    public AsyncCommand CheckAndSaveSourceCommand { get; }
    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand SaveConfigurationCommand { get; }
    public AsyncCommand SaveSourceCommand { get; }
    public AsyncCommand CheckCommand { get; }
    public AsyncCommand ActivateCommand { get; }
    public AsyncCommand CopyCommand { get; }
    public AsyncCommand TestCommand { get; }
    public AsyncCommand PromoteCommand { get; }
    public AsyncCommand RollbackCommand { get; }
    public RelayCommand ResetCommand { get; }
    public RelayCommand ApplyStableParametersCommand { get; }
    public AsyncCommand ClearCacheCommand { get; }
    public AsyncCommand TestDraftCommand { get; }
    public override bool SupportsEditing => false;
    public override bool IsDirty => false;
    public override bool CanSave => false;

    public bool OpenWithSourceExpanded { get; set; }

    public async Task OpenAsync(string id, bool openSource = false)
    {
        OpenWithSourceExpanded = openSource;
        SelectedExtension = new ExtensionListItem(id, id, "");
        await Task.CompletedTask;
    }

    public void CancelPendingLoad()
    {
        Interlocked.Increment(ref _selectionVersion);
        Interlocked.Increment(ref _loadGeneration);
        _loadCancellation?.Cancel();
    }

    private AsyncCommand EditorCommand(Func<Task> operation, bool sourceMutation = false)
    {
        return new AsyncCommand(() => RunEditorOperationAsync(async () =>
        {
            if (sourceMutation && IsSourceReadOnly)
            {
                LastError = UiText.Get("BuiltInSourceIsReadOnlyAdd");
                Status = LastError;
                return;
            }

            await operation();
        }));
    }

    public Task<bool> SaveDialogAsync()
    {
        return RunEditorOperationAsync(async () =>
        {
            if (_source is null || Draft().Fingerprint != _source.Fingerprint)
            {
                LastError = UiText.Get("SelectCheckAndSaveOrDiscardPending");
                Status = LastError;
                return;
            }

            await SaveConfigurationAsync();
        });
    }

    private async Task<bool> RunEditorOperationAsync(Func<Task> operation)
    {
        if (IsEditorBusy)
        {
            return false;
        }

        IsEditorBusy = true;
        LastError = null;
        try
        {
            await operation();
            return LastError is null;
        }
        catch (Exception exception)
        {
            UnexpectedExceptions.Sink.Report(exception, "extension-editor", nameof(ExtensionSettingsViewModel));
            LastError = exception.Message;
            Status = UiText.Get("OperationFailedPrefix") + exception.Message;
            return false;
        }
        finally
        {
            IsEditorBusy = false;
        }
    }

    partial void OnSourceTextChanged(string value)
    {
        if (!_loadingSource && !IsSourceReadOnly && SelectedSourceFile is { } file)
        {
            _draftSources[file] = value;
        }
    }

    partial void OnIsEditorLoadingChanged(bool value)
    {
        Raise(nameof(CanEdit));
        Raise(nameof(CanSaveConfiguration));
    }

    partial void OnIsEditorBusyChanged(bool value)
    {
        Raise(nameof(CanSaveConfiguration));
    }

    partial void OnIsConfigurationSchemaAvailableChanged(bool value)
    {
        Raise(nameof(CanSaveConfiguration));
    }

    partial void OnSelectedSourceFileChanged(string? value)
    {
        if (value is not null)
        {
            _loadingSource = true;
            SourceText = _draftSources.GetValueOrDefault(value, "");
            _loadingSource = false;
        }
    }

    partial void OnSelectedExtensionChanged(ExtensionListItem? value)
    {
        IsSourceReadOnly = value is null || _access is null || _access.Catalog.IsBuiltIn(value.Id);
        Raise(nameof(EditorTitle));
        Raise(nameof(IsTranslation));
        Raise(nameof(IsStableTraditionalTranslation));
        if (_source is { } previous)
        {
            bool changed = _draftSources.Count != previous.Sources.Count || _draftSources.Any(pair =>
                !previous.Sources.TryGetValue(pair.Key, out string? original) || original != pair.Value);
            if (changed)
            {
                _pendingSources[previous.Id] = new Dictionary<string, string>(_draftSources, StringComparer.Ordinal);
            }
            else
            {
                _pendingSources.Remove(previous.Id);
            }
        }

        if (_settingSelection)
        {
            return;
        }

        long version = Interlocked.Increment(ref _selectionVersion);
        Interlocked.Increment(ref _loadGeneration);
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = new CancellationTokenSource();
        IsEditorLoading = true;
        Status = UiText.Get("ReadingSelectedExtensionSchema");

        IExtensionManager? manager = _manager;
        ExtensionSettingsAccess? access = _access;
        _selectionLoadTask = manager is null || access is null
            ? Task.CompletedTask
            : LoadSelectedAsync(value, version, manager, access, _loadCancellation.Token);
        _selectionLoadTask.Observe(nameof(ExtensionSettingsViewModel), "load-extension");
    }

    public override async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        long loadGeneration = Interlocked.Increment(ref _loadGeneration);
        IsEditorLoading = true;
        Status = UiText.Get("ReadingExtensionSchema");
        try
        {
            _loadCancellation?.Cancel();
            _loadCancellation?.Dispose();
            _loadCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            CancellationToken token = _loadCancellation.Token;
            ExtensionSettingsAccess access = GetSettingsAccess();

            if (loadGeneration != Volatile.Read(ref _loadGeneration) || token.IsCancellationRequested ||
                !access.IsCurrent())
            {
                return;
            }

            TranslationExtensionCatalog catalog = access.Catalog;
            IExtensionManager manager = catalog.Manager;
            _manager = manager;
            Result<IReadOnlyList<ProviderCredentialMetadata>> credentials =
                await Task.Run(() => access.Credentials.ListAsync(token), token);
            if (loadGeneration != Volatile.Read(ref _loadGeneration) || token.IsCancellationRequested)
            {
                return;
            }

            _credentialReferences = credentials.IsSuccess
                ? credentials.Value.Where(item => item.Status == ProviderCredentialStatus.Active)
                    .Select(item => item.ProviderId).ToArray()
                : [];
            string? selected = SelectedExtension?.Id;
            List<ExtensionListItem> loadedExtensions = await Task.Run(async () =>
            {
                List<ExtensionListItem> discovered = [];
                foreach (ExtensionGenerationInfo generation in manager.List().Where(item => item.IsActive))
                {
                    ExtensionPackageSnapshot activeSource = await ReadDisplaySourceAsync(manager,
                        catalog.BundledPackageSnapshots, generation.Id, token);
                    token.ThrowIfCancellationRequested();

                    discovered.Add(CreateListItem(activeSource, generation.Fingerprint, true));
                }

                HashSet<string> listed = discovered.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
                foreach (string id in catalog.ListWorkingPackages()
                             .Where(id => !listed.Contains(id)))
                {
                    ExtensionPackageSnapshot working = await ReadDisplaySourceAsync(manager,
                        catalog.BundledPackageSnapshots, id, token);
                    token.ThrowIfCancellationRequested();

                    discovered.Add(CreateListItem(working, working.Fingerprint, false));
                }

                foreach (ExtensionPackageSnapshot bundled in catalog.BundledPackageSnapshots)
                {
                    if (listed.Contains(bundled.Id) || discovered.Any(item => item.Id == bundled.Id))
                    {
                        continue;
                    }

                    discovered.Add(CreateListItem(bundled, bundled.Fingerprint, false));
                }

                return discovered;
            }, token);

            if (loadGeneration != Volatile.Read(ref _loadGeneration) || token.IsCancellationRequested ||
                !access.IsCurrent())
            {
                return;
            }

            Extensions.Clear();
            foreach (ExtensionListItem item in loadedExtensions)
            {
                Extensions.Add(item);
            }

            _settingSelection = true;
            try
            {
                SelectedExtension = Extensions.FirstOrDefault(item => item.Id == selected) ??
                                    (selected is null
                                        ? Extensions.FirstOrDefault()
                                        : new ExtensionListItem(selected,
                                            selected + UiText.Get("UnavailablePlaceholder"), "", null, false));
            }
            finally
            {
                _settingSelection = false;
            }

            long selectionVersion = Interlocked.Increment(ref _selectionVersion);
            _selectionLoadTask = LoadSelectedAsync(SelectedExtension, selectionVersion, manager, access, token);
            _selectionLoadTask.Observe(nameof(ExtensionSettingsViewModel), "load-extension");
            await _selectionLoadTask;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (loadGeneration == Volatile.Read(ref _loadGeneration))
            {
                UnexpectedExceptions.Sink.Report(exception, "extension-description",
                    nameof(ExtensionSettingsViewModel));
                LastError = exception.Message;
                Status = UiText.Get("FailedToReadSchemaYouCanStill");
                ValidationState = SettingsValidationState.Unknown;
            }
        }
        finally
        {
            if (loadGeneration == Volatile.Read(ref _loadGeneration))
            {
                IsEditorLoading = false;
            }
        }
    }

    private ExtensionSettingsAccess GetSettingsAccess()
    {
        if (_access is { } existing && existing.IsCurrent())
        {
            return existing;
        }

        ((TranslationExtensionCatalog Catalog, ExtensionManagedFileService Files, ICredentialStore Credentials, IAsyncDisposable? Lifetime) settings,
            Func<bool> isCurrent) = _main.GetDevicePluginSettings(HostServices.CreateDeviceExtensionSettings);
        _access = new ExtensionSettingsAccess(settings.Catalog, settings.Files, settings.Credentials,
            settings.Lifetime, isCurrent);
        return _access;
    }

    private TranslationExtensionCatalog LoadedCatalog()
    {
        if (_access is { } access && access.IsCurrent())
        {
            return access.Catalog;
        }

        throw new InvalidOperationException(UiText.Get("ReloadExtensionSettings"));
    }

    private async Task LoadSelectedAsync(ExtensionListItem? item, long version,
        IExtensionManager manager, ExtensionSettingsAccess access, CancellationToken cancellationToken = default)
    {
        try
        {
            await LoadSelectedCoreAsync(item, version, manager, access, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (version == Volatile.Read(ref _selectionVersion))
            {
                UnexpectedExceptions.Sink.Report(exception, "extension-description",
                    nameof(ExtensionSettingsViewModel));
                LastError = exception.Message;
                Status = UiText.Get("FailedToReadSchemaYouCanStill");
            }
        }
        finally
        {
            if (version == Volatile.Read(ref _selectionVersion))
            {
                IsEditorLoading = false;
            }
        }
    }

    private async Task LoadSelectedCoreAsync(ExtensionListItem? item, long version,
        IExtensionManager manager, ExtensionSettingsAccess access, CancellationToken cancellationToken)
    {
        if (item is null || !access.IsCurrent())
        {
            return;
        }

        Device.DeviceLlmSettings legacyOcrSettings = _main.DeviceSettingsOwner.PresentedSettings.Llm;
        (ExtensionPackageSnapshot source, ExtensionConfigSnapshot config,
                ExtensionConfigurationDescription description, IReadOnlyDictionary<string, string> fieldValues) =
            await Task.Run(async () =>
            {
                ExtensionPackageSnapshot loaded = await ReadDisplaySourceAsync(manager,
                    access.Catalog.BundledPackageSnapshots, item.Id, cancellationToken);
                ExtensionConfigSnapshot configured = await manager.ReadConfigAsync(item.Id, cancellationToken);
                configured = await OcrMultimodalLegacySeed.EnsureSeededAsync(manager, item.Id, configured,
                    legacyOcrSettings, () => _main.DeviceSettingsOwner.LlmOcrSelection(legacyOcrSettings),
                    cancellationToken);
                ExtensionConfigurationDescription described =
                    await access.Catalog.GetConfigurationDescriptionAsync(item.Id, cancellationToken);
                IReadOnlyDictionary<string, string> values = described.HasTrustedSchema && described.Fields.Count > 0
                    ? access.Files.ResolveDefaults(item.Id, described.Fields, configured).Values
                    : configured.Values;
                return (loaded, configured, described, values);
            }, cancellationToken);
        if (version != Volatile.Read(ref _selectionVersion)
            || !ReferenceEquals(access, _access) || !ReferenceEquals(manager, _manager)
            || !access.IsCurrent())
        {
            return;
        }

        _source = source;
        _configRevision = config.Revision;
        _draftSources = new Dictionary<string, string>(
            _pendingSources.GetValueOrDefault(source.Id) ?? source.Sources, StringComparer.Ordinal);
        SourceFiles.Clear();
        foreach (string file in source.Sources.Keys.OrderBy(file => file, StringComparer.Ordinal))
        {
            SourceFiles.Add(file);
        }

        SelectedSourceFile = null;
        SelectedSourceFile = SourceFiles.Contains("main.fsx") ? "main.fsx" : SourceFiles.FirstOrDefault();
        IReadOnlyList<ConfigFieldDescriptor> descriptors = description.HasTrustedSchema ? description.Fields : [];
        IsConfigurationSchemaAvailable = description.HasTrustedSchema;
        string toolchainId = description.ToolchainIdentity is { Length: > 0 } identity
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..12]
            : "runtime";
        SchemaSourceText = description.HasTrustedSchema
            ? $"{description.Source} · API {description.SchemaHostApi ?? "unknown"} · toolchain {toolchainId} · schema {description.SchemaFingerprint} · source {description.SourceFingerprint}" +
              (description.SchemaMatchesSource ? "" : UiText.Get("DiffersFromWorkingSource"))
            : UiText.Get("UncheckedSchemaUnavailable");
        ActiveFingerprintText = manager.List().FirstOrDefault(info => info.Id == item.Id && info.IsActive)?.Fingerprint
                                ?? UiText.Get("NoActiveGeneration");
        ConfigurationRevisionText = config.Revision.ToString(CultureInfo.InvariantCulture);

        ApplyFields(descriptors, fieldValues);

        Diagnostics.Clear();
        foreach (ExtensionDiagnostic diagnostic in description.Diagnostics)
        {
            Diagnostics.Add(diagnostic);
        }

        ValidationState =
            description.Diagnostics.Any(diagnostic => diagnostic.Severity == ExtensionDiagnosticSeverity.Error)
                ? SettingsValidationState.Invalid
                : description.HasTrustedSchema
                    ? SettingsValidationState.Valid
                    : SettingsValidationState.Unknown;
        Status = !description.HasTrustedSchema
            ? UiText.Get("SchemaUncheckedViewTheSourceOrSelect")
            : description.SchemaMatchesSource
                ? UiText.Get("LoadedMatchingSchemaWithoutCheckingOrStarting")
                : UiText.Get("ActiveGenerationHint");
        CopyId = item.Id + ".custom";
    }

    private static ExtensionListItem CreateListItem(ExtensionPackageSnapshot package, string fingerprint, bool active)
    {
        try
        {
            ExtensionEntryMetadata metadata = ExtensionEntryMetadata.Parse(package);
            string suffix = active
                ? package.Fingerprint == fingerprint ? "" : UiText.Get("WorkingSourceDiffers")
                : UiText.Get("InactivePlaceholder");
            return new ExtensionListItem(metadata.Id, metadata.Name + suffix, fingerprint,
                metadata.Kind, active, metadata.Summary);
        }
        catch (ExtensionMetadataException error)
        {
            return new ExtensionListItem(package.Id,
                package.Id + (active ? UiText.Get("InvalidMetadata") : UiText.Get("InactiveInvalidMetadata")),
                fingerprint, null, active, error.Message);
        }
    }

    internal static async Task<ExtensionPackageSnapshot> ReadDisplaySourceAsync(IExtensionManager manager,
        IReadOnlyList<ExtensionPackageSnapshot> bundled, string id, CancellationToken cancellationToken)
    {
        ExtensionPackageSnapshot source;
        try
        {
            source = await manager.ReadSourceAsync(id, cancellationToken);
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or FileNotFoundException)
        {
            return bundled.FirstOrDefault(package => package.Id == id)
                   ?? throw new DirectoryNotFoundException(UiText.Format("ExtensionSourceMissing", id), exception);
        }

        return source.Sources.Count == 0 && source.BinaryFiles.Count == 0
            ? bundled.FirstOrDefault(package => package.Id == id) ?? source
            : source;
    }

    private void ApplyFields(IReadOnlyList<ConfigFieldDescriptor> descriptors,
        IReadOnlyDictionary<string, string> values, bool keepOnlyValidValues = false)
    {
        Device.DeviceLlmSettings llm = _main.DeviceSettingsOwner.PresentedSettings.Llm;
        string[] providerIds = llm.Providers.Select(provider => provider.ProviderId).ToArray();
        Dictionary<string, IReadOnlyList<string>> providerModels = llm.Providers
            .GroupBy(provider => provider.ProviderId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => (IReadOnlyList<string>)group.Select(provider => provider.Model)
                    .Where(model => !string.IsNullOrWhiteSpace(model)).Distinct(StringComparer.Ordinal)
                    .ToArray(),
                StringComparer.Ordinal);
        Fields.Clear();
        foreach (ConfigFieldDescriptor field in descriptors)
        {
            if (field.Hidden)
            {
                continue;
            }

            string value = values.GetValueOrDefault(field.Key) ?? field.DefaultValue ?? "";
            if (keepOnlyValidValues && !IsValidValue(field, value))
            {
                value = field.DefaultValue ?? "";
            }

            Fields.Add(new ExtensionConfigFieldViewModel(field, value, providerIds, _credentialReferences,
                providerModels));
        }
    }

    private static bool IsValidValue(ConfigFieldDescriptor field, string value)
    {
        try
        {
            ExtensionConfiguration.Resolve([field], new ExtensionConfigSnapshot(
                new Dictionary<string, string> { [field.Key] = value }, 0));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private async Task CheckAndSaveSourceAsync()
    {
        if (_manager is null || _source is null || _access is null)
        {
            LastError = UiText.Get("ExtensionNotLoadedYet");
            return;
        }

        long version = Volatile.Read(ref _selectionVersion);
        ExtensionPackageSnapshot draft = Draft();
        IExtensionManager manager = _manager;
        TranslationExtensionCatalog catalog = LoadedCatalog();
        ExtensionCheckResult check = await Task.Run(() => manager.CheckAsync(draft));
        if (version != Volatile.Read(ref _selectionVersion))
        {
            return;
        }

        if (Draft().Fingerprint != draft.Fingerprint)
        {
            LastError = UiText.Get("SourceChangedDuringValidationCheckAndSave");
            Status = LastError;
            return;
        }

        ShowDiagnostics(check);
        if (!check.Succeeded)
        {
            LastError = UiText.Get("CheckFailedPreviousValidatedFormAndRunning");
            Status = LastError;
            return;
        }

        await Task.Run(() => catalog.SaveDraftAsync(draft));
        if (version != Volatile.Read(ref _selectionVersion))
        {
            return;
        }

        _source = draft;
        _pendingSources.Remove(draft.Id);
        IsConfigurationSchemaAvailable = true;
        SchemaSourceText = UiText.Format("WorkingCopyCheckedSchemaSource", draft.Fingerprint, draft.Fingerprint);
        ApplyFields(check.ConfigFields, Fields.ToDictionary(field => field.Descriptor.Key, field => field.Value), true);
        Status = UiText.Get("CheckPassedDraftSavedAndFormUpdated");
    }

    private ExtensionPackageSnapshot Draft()
    {
        if (_source is null)
        {
            throw new InvalidOperationException(UiText.Get("SelectAnExtensionFirst"));
        }

        return new ExtensionPackageSnapshot(_source.Id, _draftSources, _source.BinaryFiles);
    }

    private async Task CheckAsync()
    {
        if (_manager is not null && _source is not null)
        {
            long version = Volatile.Read(ref _selectionVersion);
            IExtensionManager manager = LoadedCatalog().Manager;
            ExtensionPackageSnapshot draft = Draft();
            ExtensionCheckResult check = await Task.Run(() => manager.CheckAsync(draft));
            if (version != Volatile.Read(ref _selectionVersion))
            {
                return;
            }

            ShowDiagnostics(check);
            if (check.Succeeded)
            {
                IsConfigurationSchemaAvailable = true;
                string fingerprint = Draft().Fingerprint;
                SchemaSourceText = UiText.Format("WorkingCopyCheckedSchemaSource", fingerprint, fingerprint);
                ApplyFields(check.ConfigFields,
                    Fields.ToDictionary(field => field.Descriptor.Key, field => field.Value));
            }
        }
    }

    private async Task SaveSourceAsync()
    {
        if (_manager is null || _source is null)
        {
            return;
        }

        long version = Volatile.Read(ref _selectionVersion);
        ExtensionPackageSnapshot draft = Draft();
        TranslationExtensionCatalog catalog = LoadedCatalog();
        await Task.Run(() => catalog.SaveDraftAsync(draft));
        if (version != Volatile.Read(ref _selectionVersion))
        {
            return;
        }

        _source = draft;
        _pendingSources.Remove(draft.Id);
        Status = UiText.Get("SourceSavedRunningVersionUnchanged");
    }

    private async Task ActivateAsync()
    {
        if (_manager is null || _source is null)
        {
            return;
        }

        long version = Volatile.Read(ref _selectionVersion);
        ExtensionPackageSnapshot draft = Draft();
        TranslationExtensionCatalog catalog = LoadedCatalog();
        IExtensionManager manager = catalog.Manager;
        ExtensionCheckResult result = await Task.Run(() => catalog.ActivateAsync(draft));
        if (result.Succeeded)
        {
            await Task.Run(() => manager.SavePackageAsync(draft));
        }

        if (version != Volatile.Read(ref _selectionVersion))
        {
            return;
        }

        ShowDiagnostics(result);
        if (result.Succeeded)
        {
            _source = draft;
            _pendingSources.Remove(draft.Id);
            ApplyFields(result.ConfigFields, Fields.ToDictionary(field => field.Descriptor.Key, field => field.Value));
            Status = UiText.Get("ActivatedExistingTasksKeepTheirOriginalVersion");
        }
    }

    private async Task SaveConfigurationAsync()
    {
        if (_manager is null || _source is null)
        {
            return;
        }

        if (!IsConfigurationSchemaAvailable)
        {
            LastError = UiText.Get("TrustedSchemaMismatch");
            Status = LastError;
            return;
        }

        string? error = Fields.Select(field => field.Validate()).FirstOrDefault(value => value is not null);
        if (error is not null)
        {
            LastError = error;
            Status = error;
            return;
        }

        IExtensionManager manager = LoadedCatalog().Manager;
        string sourceId = _source.Id;
        long selectionVersion = _selectionVersion;
        long baselineRevision = _configRevision;
        Dictionary<string, string> edited = Fields.ToDictionary(field => field.Descriptor.Key, field => field.Value);
        long revision = await Task.Run(async () =>
        {
            ExtensionConfigSnapshot current = await manager.ReadConfigAsync(sourceId);
            Dictionary<string, string> values = new(current.Values, StringComparer.Ordinal);
            foreach ((string key, string value) in edited)
            {
                values[key] = value;
            }

            long next = Math.Max(baselineRevision, current.Revision) + 1;
            await manager.SaveConfigAsync(sourceId, new ExtensionConfigSnapshot(values, next));
            return next;
        });
        if (selectionVersion != _selectionVersion)
        {
            return;
        }

        _configRevision = revision;
        ConfigurationRevisionText = revision.ToString(CultureInfo.InvariantCulture);
        LastError = null;
        Status = UiText.Get("SettingsSavedForFutureTasks");
    }

    private async Task CopyAsync()
    {
        if (_manager is null || _source is null)
        {
            return;
        }

        string id = CopyId.Trim();
        if (id.Length == 0 || id.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '_')) ||
            _manager.List().Any(item => item.Id == id) ||
            Extensions.Any(item => item.Id == id))
        {
            Status = UiText.Get("EnterAnUnusedExtensionIDWithLetters");
            return;
        }

        ExtensionPackageSnapshot copy;
        TranslationExtensionCatalog catalog = LoadedCatalog();
        IExtensionManager manager = catalog.Manager;
        string sourceId = _source.Id;
        ExtensionPackageSnapshot draft = Draft();
        long selectionVersion = _selectionVersion;
        Dictionary<string, string> edited = Fields.ToDictionary(field => field.Descriptor.Key, field => field.Value);
        try
        {
            copy = await Task.Run(() => ExtensionEntryMetadata.RewriteId(draft, id));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                                              or ExtensionMetadataException)
        {
            LastError = UiText.Get("CannotSafelyCopyExtensionEntryMetadata") + exception.Message;
            Status = LastError;
            return;
        }

        await Task.Run(async () =>
        {
            await manager.SavePackageAsync(copy);
            ExtensionConfigSnapshot original = await manager.ReadConfigAsync(sourceId);
            Dictionary<string, string> copiedValues = new(original.Values, StringComparer.Ordinal);
            foreach ((string key, string value) in edited)
            {
                copiedValues[key] = value;
            }

            await manager.SaveConfigAsync(id, new ExtensionConfigSnapshot(copiedValues, 1));
        });
        if (selectionVersion != _selectionVersion)
        {
            return;
        }

        ExtensionCheckResult activated = await Task.Run(() => catalog.ActivateAsync(copy));
        if (selectionVersion != _selectionVersion)
        {
            return;
        }

        ShowDiagnostics(activated);
        await LoadAsync();
        SelectedExtension = Extensions.FirstOrDefault(item => item.Id == id);
        await _selectionLoadTask;
    }

    private async Task TestAsync()
    {
        if (SelectedExtension is null)
        {
            return;
        }

        TranslationExtensionCatalog catalog = LoadedCatalog();
        string id = SelectedExtension.Id;
        string text = SampleText;
        string language = _main.DeviceSettingsOwner.PresentedSettings.Llm.Translation.TargetLanguage;
        long selectionVersion = _selectionVersion;
        TranslationPageResult result = await Task.Run(() => catalog.TestAsync(id, text, language));
        if (selectionVersion != _selectionVersion)
        {
            return;
        }

        SampleResult = string.Join("\n", result.Outcomes.Select(item =>
            item.GetTranslatedText() ?? item.ErrorMessage ?? item.Kind.ToString()));
        Status = UiText.Get("SampleRequestCompleteLibraryUnchanged");
    }

    private async Task ClearCacheAsync()
    {
        if (SelectedExtension is not { } selected)
        {
            return;
        }

        TranslationExtensionCatalog catalog = LoadedCatalog();
        long selectionVersion = _selectionVersion;
        bool cleared = await Task.Run(() => catalog.ClearDerivedStateAsync(selected.Id));
        if (selectionVersion != _selectionVersion)
        {
            return;
        }

        Status = cleared
            ? UiText.Get("DerivedCacheClearedCommittedTranslationsRetained")
            : UiText.Get("NoDerivedCacheToClearForThis");
    }

    private async Task TestDraftAsync()
    {
        if (_source is null)
        {
            return;
        }

        TranslationExtensionCatalog catalog = LoadedCatalog();
        ExtensionConfigSnapshot config = new(Fields.ToDictionary(field => field.Descriptor.Key, field => field.Value),
            _configRevision);
        ExtensionPackageSnapshot draft = Draft();
        string text = SampleText;
        string language = _main.DeviceSettingsOwner.PresentedSettings.Llm.Translation.TargetLanguage;
        long selectionVersion = _selectionVersion;
        TranslationPageResult result = await Task.Run(() => catalog.TestDraftAsync(draft, config, text, language));
        if (selectionVersion != _selectionVersion)
        {
            return;
        }

        SampleResult = string.Join("\n",
            result.Outcomes.Select(item => item.GetTranslatedText() ?? item.ErrorMessage ?? item.Kind.ToString()));
        Status = UiText.Get("DraftSampleContractTestCompleteActiveVersion");
    }

    private async Task PromoteAsync()
    {
        if (_manager is not null && SelectedExtension is { } selected)
        {
            IExtensionManager manager = LoadedCatalog().Manager;
            await Task.Run(() => manager.PromoteLastKnownGoodAsync(selected.Id));
            Status = UiText.Get("CurrentRunningVersionMarkedAsARecovery");
        }
    }

    private async Task RollbackAsync()
    {
        if (_manager is not null && SelectedExtension is { } selected)
        {
            TranslationExtensionCatalog catalog = LoadedCatalog();
            long selectionVersion = _selectionVersion;
            bool restored = await Task.Run(() => catalog.RollbackAsync(selected.Id));
            if (selectionVersion != _selectionVersion)
            {
                return;
            }

            Status = restored
                ? UiText.Get("RunningVersionRolledBack")
                : UiText.Get("NoCompatibleRecoveryVersionAvailable");
        }
    }

    private void ResetConfiguration()
    {
        foreach (ExtensionConfigFieldViewModel field in Fields)
        {
            field.Value = field.Descriptor.DefaultValue ?? "";
        }

        Status = UiText.Get("DefaultsFilledSaveToApply");
    }

    private void ApplyStableTranslationParameters()
    {
        if (SelectedExtension?.Id is not ("translation.google-free" or "translation.deepl-free" or
            "translation.microsoft-free" or "translation.tencent-free"))
        {
            return;
        }

        ExtensionConfigFieldViewModel? concurrency =
            Fields.FirstOrDefault(field => field.Descriptor.Key == "concurrency");
        ExtensionConfigFieldViewModel? interval =
            Fields.FirstOrDefault(field => field.Descriptor.Key == "request-interval");
        if (concurrency is null || interval is null)
        {
            Status = UiText.Get("SchemaHasNoConcurrencyOrIntervalFields");
            return;
        }

        concurrency.Value = "1";
        interval.Value = "1";
        Status = UiText.Get("ConservativeSettingsApplied");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Interlocked.Increment(ref _loadGeneration);
            Interlocked.Increment(ref _selectionVersion);
            _loadCancellation?.Cancel();
            _loadCancellation?.Dispose();
            _loadCancellation = null;
            if (_access?.Lifetime is { } lifetime)
            {
                DisposeSettingsAsync(_selectionLoadTask, lifetime).Observe(nameof(ExtensionSettingsViewModel),
                    "dispose-device-extension-settings");
            }

            _access = null;
            _manager = null;
        }

        base.Dispose(disposing);
    }

    private static async Task DisposeSettingsAsync(Task selectionLoad, IAsyncDisposable lifetime)
    {
        try
        {
            await selectionLoad.ConfigureAwait(false);
        }
        finally
        {
            await lifetime.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void ShowDiagnostics(ExtensionCheckResult result)
    {
        Diagnostics.Clear();
        foreach (ExtensionDiagnostic diagnostic in result.Diagnostics)
        {
            Diagnostics.Add(diagnostic);
        }

        ValidationState = result.Succeeded ? SettingsValidationState.Valid : SettingsValidationState.Invalid;
        Status = result.Succeeded
            ? UiText.Get("StaticCheckPassedTranslationSkipped")
            : UiText.Get("CheckFailedRunningVersionRetained");
    }

    public override Task SaveAsync()
    {
        return SaveConfigurationAsync();
    }

    public override Task DiscardAsync()
    {
        return LoadAsync();
    }
}

public sealed record ExtensionListItem(
    string Id,
    string Name,
    string Fingerprint,
    ExtensionKind? Kind = ExtensionKind.Translation,
    bool IsActive = true,
    string Description = "")
{
    public string Summary => Id switch
    {
        "translation.llm" => UiText.Get("LlmDocumentTranslationHint"),
        "translation.google-free" => UiText.Get("UseGoogleTranslateSFreeInterfaceWithout"),
        "translation.deepl-free" => UiText.Get("UseDeepLSFreeWebInterfaceWithout"),
        "translation.microsoft-free" => UiText.Get("UseTheUnofficialMicrosoftEdgeWebTranslation"),
        "translation.tencent-free" => UiText.Get("UseTheUnofficialTencentTranslateWebInterface"),
        "translation.deeplx" => UiText.Get("DeepLXServiceHint"),
        _ => string.IsNullOrWhiteSpace(Description)
            ? UiText.Get("CustomExtensionWithEditableSettingsAndSource")
            : Description
    };

    public override string ToString()
    {
        return Name;
    }
}

public sealed partial class ExtensionConfigFieldViewModel : ViewModelBase
{
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _models;

    public ExtensionConfigFieldViewModel(ConfigFieldDescriptor descriptor, string value,
        IReadOnlyList<string> providers,
        IReadOnlyList<string>? credentialReferences = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? models = null)
    {
        _models = models ?? new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        Descriptor = descriptor;
        Value = value;
        Providers = new[] { "" }.Concat(providers).ToArray();
        CredentialReferences = new[] { "" }.Concat(credentialReferences ?? []).ToArray();
        Choices = descriptor.Choices ?? [];
        IsModel = descriptor.Kind == ConfigValueKind.Model;
        IsBoolean = descriptor.Kind == ConfigValueKind.Boolean;
        IsChoice = descriptor.Kind == ConfigValueKind.Choice;
        IsCredential = descriptor.Kind == ConfigValueKind.CredentialReference;
        IsFilePath = descriptor.Kind == ConfigValueKind.FilePath;
        IsDirectoryPath = descriptor.Kind == ConfigValueKind.DirectoryPath;
        ManagedFiles = descriptor.ManagedFiles ?? [];
    }

    public ConfigFieldDescriptor Descriptor { get; }
    public IReadOnlyList<string> Providers { get; }
    public IReadOnlyList<string> CredentialReferences { get; }
    public IReadOnlyList<string> Choices { get; }
    public bool IsModel { get; }
    public bool IsBoolean { get; }
    public bool IsChoice { get; }
    public bool IsCredential { get; }
    public bool IsFilePath { get; }
    public bool IsDirectoryPath { get; }
    public bool IsPath => IsFilePath || IsDirectoryPath;
    public IReadOnlyList<ExtensionManagedFile> ManagedFiles { get; }
    public bool HasManagedFiles => ManagedFiles.Count > 0;
    public bool IsText => !IsModel && !IsBoolean && !IsChoice && !IsCredential && !IsPath;
    [ObservableProperty] public partial string Value { get; set; } = "";

    public bool BooleanValue
    {
        get => bool.TryParse(Value, out bool value) && value;
        set => Value = value ? "true" : "false";
    }

    public string ModelProvider
    {
        get => ReadModelPart("providerId");
        set => WriteModel(value, ModelName);
    }

    public string ModelName
    {
        get => ReadModelPart("model");
        set => WriteModel(ModelProvider, value);
    }

    [ExcludeFromDerivedGeneration]
    public IReadOnlyList<string> ModelSuggestions => _models.GetValueOrDefault(ModelProvider) ?? [];

    partial void OnValueChanged(string value)
    {
        Raise(nameof(BooleanValue));
        Raise(nameof(ModelProvider));
        Raise(nameof(ModelName));
        Raise(nameof(ModelSuggestions));
    }

    private string ReadModelPart(string name)
    {
        if (string.IsNullOrWhiteSpace(Value))
        {
            return "";
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(Value);
            return document.RootElement.TryGetProperty(name, out JsonElement part) ? part.GetString() ?? "" : "";
        }
        catch (JsonException)
        {
            return name == "model" ? Value : "";
        }
    }

    private void WriteModel(string provider, string model)
    {
        Value = string.IsNullOrWhiteSpace(provider) && string.IsNullOrWhiteSpace(model)
            ? ""
            : JsonSerializer.Serialize(new { providerId = provider, model });
    }

    public string? Validate()
    {
        if (Descriptor.Required && string.IsNullOrWhiteSpace(Value))
        {
            return UiText.Format("IsRequired", Descriptor.Label);
        }

        if (Descriptor.Kind is ConfigValueKind.Integer or ConfigValueKind.Decimal)
        {
            if (!decimal.TryParse(Value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number) ||
                (Descriptor.Kind == ConfigValueKind.Integer && decimal.Truncate(number) != number) ||
                (Descriptor.Minimum is { } minimum && number < minimum) ||
                (Descriptor.Maximum is { } maximum && number > maximum))
            {
                return UiText.Format("InvalidNumberOrRangeFor", Descriptor.Label);
            }
        }

        try
        {
            ExtensionConfiguration.Resolve([Descriptor], new ExtensionConfigSnapshot(
                new Dictionary<string, string> { [Descriptor.Key] = Value }, 0));
        }
        catch (ArgumentException)
        {
            return UiText.Format("InvalidConfigurationValueFor", Descriptor.Label);
        }

        return null;
    }
}
