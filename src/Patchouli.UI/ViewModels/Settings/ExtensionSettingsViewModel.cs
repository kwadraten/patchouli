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

/// <summary>Configuration and source are independent drafts; saving never executes a translation.</summary>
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

    // CollectionChanged explicitly invalidates this projection.
    [ExcludeFromDerivedGeneration]
    public bool RequiresSdk => Diagnostics.Any(item => item.Code is "EXT0033" or "EXT0034" or "EXT0035" or "EXT0037");

    public bool CanEdit => !IsEditorBusy && !IsEditorLoading;
    public bool CanSaveConfiguration => IsConfigurationSchemaAvailable && !IsEditorBusy && !IsEditorLoading;
    public bool IsTranslation => SelectedExtension?.Kind == ExtensionKind.Translation;

    public bool IsStableTraditionalTranslation => SelectedExtension?.Id is "translation.google-free" or
        "translation.deepl-free" or "translation.microsoft-free" or "translation.tencent-free";

    public string EditorTitle => (SelectedExtension?.Name ?? "扩展") + "配置";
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

    /// <summary>When set, the configuration dialog expands its FSX source pane on open.</summary>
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
                LastError = "内置扩展源码为只读，请从扩展列表添加独立的自定义扩展。";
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
                LastError = "源码还有未保存的修改，请先点击“检查并保存”，或放弃本次修改。";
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
            Status = "操作失败：" + exception.Message;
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
        Status = "正在读取所选扩展描述…";

        IExtensionManager? manager = _manager;
        ExtensionSettingsAccess? access = _access;
        _selectionLoadTask = manager is null || access is null
            ? Task.CompletedTask
            : LoadSelectedAsync(value, version, manager, access, _loadCancellation.Token);
        _selectionLoadTask.Observe(nameof(ExtensionSettingsViewModel), "load-extension");
    }

    /// <summary>
    /// Lists display descriptors only: active generations from <see cref="IExtensionManager.List"/>,
    /// working and bundled package metadata — never a check, activation or run. Check, activate,
    /// test and save stay on their explicit commands through the real catalog path; listed items are
    /// not validated runtime descriptors.
    /// </summary>
    public override async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        long loadGeneration = Interlocked.Increment(ref _loadGeneration);
        IsEditorLoading = true;
        Status = "正在读取扩展描述…";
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

                // Bundled packages that were never activated are still listed so their configuration and
                // source can be inspected and repaired (a failed activation persists the editable source).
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
                                        : new ExtensionListItem(selected, selected + "（不可用）", "", null, false));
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
                Status = "配置描述读取失败；仍可查看源码并显式检查。";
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

        throw new InvalidOperationException("请重新加载扩展设置。");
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
            // Selection changes and dialog close cancel stale description reads.
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (version == Volatile.Read(ref _selectionVersion))
            {
                UnexpectedExceptions.Sink.Report(exception, "extension-description",
                    nameof(ExtensionSettingsViewModel));
                LastError = exception.Message;
                Status = "配置描述读取失败；仍可查看源码并显式检查。";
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
                // Resolve declared path defaults without touching the network or overriding custom paths.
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
              (description.SchemaMatchesSource ? "" : " · 与当前工作源码不同")
            : "未检查 / schema 不可用";
        ActiveFingerprintText = manager.List().FirstOrDefault(info => info.Id == item.Id && info.IsActive)?.Fingerprint
                                ?? "无 Active generation";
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
            ? "配置描述尚未检查；源码可查看。点击“检查”以生成可信配置表单。"
            : description.SchemaMatchesSource
                ? "已读取同指纹配置描述；未执行检查或启动扩展。"
                : "表单属于 Active generation；工作源码 fingerprint 不同，请先检查源码以更新表单。";
        CopyId = item.Id + ".custom";
    }

    private static ExtensionListItem CreateListItem(ExtensionPackageSnapshot package, string fingerprint, bool active)
    {
        try
        {
            ExtensionEntryMetadata metadata = ExtensionEntryMetadata.Parse(package);
            string suffix = active
                ? package.Fingerprint == fingerprint ? "" : "（工作源码不同）"
                : "（未激活）";
            return new ExtensionListItem(metadata.Id, metadata.Name + suffix, fingerprint,
                metadata.Kind, active, metadata.Summary);
        }
        catch (ExtensionMetadataException error)
        {
            return new ExtensionListItem(package.Id, package.Id + "（元数据无效" + (active ? "）" : " / 未激活）"),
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
                   ?? throw new DirectoryNotFoundException($"找不到扩展源码：{id}", exception);
        }

        // A new package (or one with only saved config) has no working source yet.
        // Non-empty broken drafts must remain visible instead of being replaced by bundled code.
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
            LastError = "扩展尚未加载。";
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
            LastError = "检查期间源码已修改，请重新检查并保存。";
            Status = LastError;
            return;
        }

        ShowDiagnostics(check);
        if (!check.Succeeded)
        {
            LastError = "检查未通过，已通过的配置表单和运行版本均已保留。";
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
        SchemaSourceText = $"已检查工作副本 · schema {draft.Fingerprint} · source {draft.Fingerprint}";
        ApplyFields(check.ConfigFields, Fields.ToDictionary(field => field.Descriptor.Key, field => field.Value), true);
        Status = "检查通过，源码草稿已保存，表单已更新。点击“应用源码”后对后续任务生效。";
    }

    private ExtensionPackageSnapshot Draft()
    {
        if (_source is null)
        {
            throw new InvalidOperationException("请先选择扩展。");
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
                SchemaSourceText = $"已检查工作副本 · schema {fingerprint} · source {fingerprint}";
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
        Status = "源码已保存；当前运行版本未切换。";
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
            Status = "已激活；已开始的任务继续使用原版本，LKG 未提升。";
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
            LastError = "没有与当前或 Active fingerprint 匹配的可信配置描述；请显式检查源码后再保存配置。";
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
        Status = "配置已保存，对之后启动的任务生效。";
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
            Status = "请填写未使用的扩展 ID（字母、数字、点、横线或下划线）。";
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
            LastError = "无法安全复制扩展入口元数据：" + exception.Message;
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
        Status = "样例请求已完成；未写入书库。";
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

        Status = cleared ? "派生缓存已清空；已提交译文保留。" : "此扩展没有可清理的派生缓存。";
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
        Status = "草稿样例契约测试完成；当前 Active、LKG 和书库内容均未变更。";
    }

    private async Task PromoteAsync()
    {
        if (_manager is not null && SelectedExtension is { } selected)
        {
            IExtensionManager manager = LoadedCatalog().Manager;
            await Task.Run(() => manager.PromoteLastKnownGoodAsync(selected.Id));
            Status = "已将当前运行版本确认为可用恢复版本。";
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

            Status = restored ? "运行版本已回滚；工作源码与书库内容保留。" : "没有兼容的可用恢复版本。";
        }
    }

    private void ResetConfiguration()
    {
        foreach (ExtensionConfigFieldViewModel field in Fields)
        {
            field.Value = field.Descriptor.DefaultValue ?? "";
        }

        Status = "已填入默认值，保存配置后生效。";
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
            Status = "当前可信配置描述未包含并发/间隔字段；请显式检查源码后再应用稳定参数。";
            return;
        }

        concurrency.Value = "1";
        interval.Value = "1";
        Status = "已将并发设为 1、请求间隔设为 1 秒；点击保存后对后续任务生效。";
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
        Status = result.Succeeded ? "静态检查通过，未执行翻译。" : "检查未通过，当前运行版本保留。";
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
        "translation.llm" => "使用已配置的大语言模型翻译文献，支持上下文与术语配置。",
        "translation.google-free" => "使用 Google 翻译免费接口，无需 API 密钥。",
        "translation.deepl-free" => "使用 DeepL 网页翻译免费接口，无需 API 密钥。",
        "translation.microsoft-free" => "使用 Microsoft Edge 网页翻译接口；非官方接口，服务可用性未保证。",
        "translation.tencent-free" => "使用腾讯翻译君网页接口；非官方接口，服务可用性未保证。",
        "translation.deeplx" => "连接自定义 DeepLX 翻译服务，可配置服务地址与凭据。",
        _ => string.IsNullOrWhiteSpace(Description) ? "自定义扩展，可配置参数并编辑源码。" : Description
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
            return $"{Descriptor.Label}为必填项。";
        }

        if (Descriptor.Kind is ConfigValueKind.Integer or ConfigValueKind.Decimal)
        {
            if (!decimal.TryParse(Value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number) ||
                (Descriptor.Kind == ConfigValueKind.Integer && decimal.Truncate(number) != number) ||
                (Descriptor.Minimum is { } minimum && number < minimum) ||
                (Descriptor.Maximum is { } maximum && number > maximum))
            {
                return $"{Descriptor.Label}的数值或范围无效。";
            }
        }

        try
        {
            ExtensionConfiguration.Resolve([Descriptor], new ExtensionConfigSnapshot(
                new Dictionary<string, string> { [Descriptor.Key] = Value }, 0));
        }
        catch (ArgumentException)
        {
            return $"{Descriptor.Label}的配置值无效。";
        }

        return null;
    }
}
