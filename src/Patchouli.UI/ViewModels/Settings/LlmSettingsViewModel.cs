using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using ToolkitRelayCommand = CommunityToolkit.Mvvm.Input.RelayCommand;
using Patchouli.Core.Credentials;
using Patchouli.Core.Results;
using Patchouli.Core.Translation;
using Patchouli.Host.Composition;
using Patchouli.Llm;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.ViewModels.Settings;

/// <summary>
/// 「模型与翻译」section. The catalog supplies available provider types; the form displays providers with
/// stored credentials and the provider currently being added. API keys never enter
/// the settings file: each provider key is written through the existing
/// <see cref="ICredentialStore"/> (D2); saved API keys are loaded into masked inputs and tracked separately from edits.
/// Edits stay in memory until the debounced auto-save pipeline (or the unified save command) commits them.
/// </summary>
public sealed partial class LlmSettingsViewModel : SettingsSectionViewModelBase
{
    private readonly MainWindowViewModel? _main;
    private readonly IDeviceAppSettingsOwner _owner;
    private readonly Func<int> _generation;
    private readonly IDeviceLlmCatalog _catalog;
    private long _credentialRefreshEpoch;

    private Func<Task<ICredentialStore>> _credentialStoreFactory;

    // Returns the service plus the per-operation HttpClient it borrows (null when injected); the
    // caller disposes the client once the operation finishes.
    private Func<Task<(ILlmSubscriptionService Service, IDisposable? Owner)>> _subscriptionServiceFactory;

    private Action<Uri> _openSubscriptionBrowser = uri =>
    {
        using Process? browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    };

    private DeviceLlmSettings _current;
    private DeviceLlmSettings _persisted;
    private bool _isConstructing;
    private bool _syncingDraft;
    private bool _isDirty;
    private string? _addingProviderId;

    public LlmSettingsViewModel(MainWindowViewModel main)
        : this(main, () => ResolveCredentialStoreAsync(main))
    {
    }

    internal LlmSettingsViewModel(MainWindowViewModel main, Func<Task<ICredentialStore>> credentialStoreFactory,
        IDeviceLlmCatalog? catalog = null)
        : this(main, (main ?? throw new ArgumentNullException(nameof(main))).DeviceSettingsOwner,
            catalog ?? main.DeviceLlmCatalog, credentialStoreFactory, () => main.LibraryGeneration)
    {
    }

    public LlmSettingsViewModel(IDeviceAppSettingsOwner owner, IDeviceLlmCatalog catalog,
        Func<Task<ICredentialStore>> credentialStoreFactory, Func<int>? generation = null)
        : this(null, owner, catalog, credentialStoreFactory, generation ?? (() => 0))
    {
    }

    private LlmSettingsViewModel(MainWindowViewModel? main, IDeviceAppSettingsOwner owner, IDeviceLlmCatalog catalog,
        Func<Task<ICredentialStore>> credentialStoreFactory, Func<int> generation)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(credentialStoreFactory);
        _isConstructing = true;
        _main = main;
        _owner = owner;
        _generation = generation;
        _catalog = catalog;
        _credentialStoreFactory = credentialStoreFactory;
        _subscriptionServiceFactory = CreateSubscriptionServiceAsync;
        _current = owner.PresentedSettings.Llm;
        _persisted = _current;
        AddProviderCommand =
            new ToolkitRelayCommand(AddProvider, () => SelectedProviderToAdd is not null && !HasPendingProvider);
        CancelAddProviderCommand = new ToolkitRelayCommand(CancelAddProvider, () => HasPendingProvider);
        ConfigureTranslationEngineCommand = new AsyncCommand(ConfigureTranslationEngineAsync);
        RefreshTranslationEnginesCommand = new AsyncCommand(RefreshTranslationEnginesAsync);
        BuildProviders();
        SyncFromPersisted();
        _isConstructing = false;
    }

    /// <summary>Backing drafts in catalog order; only VisibleProviders are rendered by the view.</summary>
    [ExcludeFromDerivedGeneration]
    public ObservableCollection<LlmProviderSettingsRowViewModel> Providers { get; } = [];

    [ExcludeFromDerivedGeneration]
    public ObservableCollection<LlmProviderSettingsRowViewModel> VisibleProviders { get; } = [];

    [ExcludeFromDerivedGeneration]
    public ObservableCollection<LlmSelectionOption> AvailableProviderOptions { get; } = [];

    [ObservableProperty] public partial LlmSelectionOption? SelectedProviderToAdd { get; set; }

    partial void OnSelectedProviderToAddChanged(LlmSelectionOption? value)
    {
        AddProviderCommand.NotifyCanExecuteChanged();
    }

    [ExcludeFromDerivedGeneration] public bool HasPendingProvider => _addingProviderId is not null;

    [ExcludeFromDerivedGeneration] public bool HasNoProviders => VisibleProviders.Count == 0;

    public ToolkitRelayCommand AddProviderCommand { get; }
    public ToolkitRelayCommand CancelAddProviderCommand { get; }

    [ExcludeFromDerivedGeneration] public ObservableCollection<LlmSelectionOption> ChatProviderOptions { get; } = [];

    [ExcludeFromDerivedGeneration] public ObservableCollection<string> ChatModelOptions { get; } = [];

    [ExcludeFromDerivedGeneration] public ObservableCollection<LlmSelectionOption> OcrProviderOptions { get; } = [];

    [ExcludeFromDerivedGeneration] public ObservableCollection<string> OcrModelOptions { get; } = [];

    /// <summary>
    /// Translation provider choices: the blank entry follows the default model and every other entry is a
    /// configured provider. The translation model picker is only enabled for an explicit provider.
    /// </summary>
    [ExcludeFromDerivedGeneration]
    public ObservableCollection<LlmSelectionOption> TranslationProviderOptions { get; } = [];

    [ExcludeFromDerivedGeneration] public ObservableCollection<string> TranslationModelOptions { get; } = [];

    [ExcludeFromDerivedGeneration]
    public LlmSelectionOption? SelectedChatProvider
    {
        get => ChatProviderOptions.FirstOrDefault(option => option.ProviderId == ChatProviderId);
        set
        {
            if (value is not null && !IsWaitingForDraftSync())
            {
                ChatProviderId = value.ProviderId;
            }
        }
    }

    [ExcludeFromDerivedGeneration]
    public LlmSelectionOption? SelectedOcrProvider
    {
        get => OcrProviderOptions.FirstOrDefault(option => option.ProviderId == OcrProviderId);
        set
        {
            if (value is not null && !IsWaitingForDraftSync())
            {
                OcrProviderId = value.ProviderId;
            }
        }
    }

    [ExcludeFromDerivedGeneration] public string ChatProviderPlaceholder => DescribeUnavailableProvider(ChatProviderId);

    [ExcludeFromDerivedGeneration] public string OcrProviderPlaceholder => DescribeUnavailableProvider(OcrProviderId);

    private string DescribeUnavailableProvider(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return "未选择 Provider";
        }

        string name = Providers.FirstOrDefault(row => row.ProviderId == providerId)?.DisplayName ??
                      _catalog.Find(providerId)?.DisplayName ?? providerId;
        return $"{name}（未就绪）";
    }

    public ObservableCollection<TranslationLanguageOption> TranslationLanguageOptions { get; } =
        new(CultureInfo.GetCultures(CultureTypes.NeutralCultures | CultureTypes.SpecificCultures)
            .Where(culture => !string.IsNullOrEmpty(culture.Name))
            .OrderBy(culture => culture.NativeName, StringComparer.Ordinal)
            .Select(culture => new TranslationLanguageOption(culture.Name, culture.NativeName)));

    [ExcludeFromDerivedGeneration]
    public TranslationLanguageOption SelectedTranslationLanguage
    {
        get => TranslationLanguageOptions.First(language =>
            string.Equals(language.Code, TranslationTargetLanguage, StringComparison.OrdinalIgnoreCase));
        set
        {
            if (value is not null)
            {
                TranslationTargetLanguage = value.Code;
            }
        }
    }

    // ---- Direct translation (issue #20, settings subsection of 「模型与翻译」) ----
    // Numeric inputs are kept as text so an out-of-range or non-numeric draft can show a field-level
    // error next to the input instead of being silently clamped. Only a valid draft reaches _current,
    // and SaveAsync refuses to persist while an error is present.

    [ObservableProperty]
    public partial string TranslationTargetLanguage { get; set; } = TranslationSettings.DefaultTargetLanguage;

    [ObservableProperty]
    public partial string TranslationBatchSizeText { get; set; } =
        TranslationSettings.DefaultBatchSize.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    public partial string TranslationMaxBatchCharactersText { get; set; } =
        TranslationSettings.DefaultMaxBatchCharacters.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty] public partial string TranslationMaxBatchTokensText { get; set; } = "";

    [ObservableProperty]
    public partial string TranslationConcurrencyText { get; set; } =
        TranslationSettings.DefaultConcurrency.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    public partial string TranslationRequestIntervalSecondsText { get; set; } =
        "";

    [ObservableProperty]
    public partial string TranslationRequestTimeoutSecondsText { get; set; } =
        "";

    [ObservableProperty]
    public partial string TranslationMaxRetriesText { get; set; } =
        TranslationSettings.DefaultMaxRetries.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    public partial string TranslationWindowRadiusText { get; set; } =
        TranslationSettings.DefaultWindowRadius.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    public partial bool TranslationBackfillPreviousWindowTranslation { get; set; } =
        false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedTranslationProvider))]
    public partial string TranslationProviderId { get; set; } = "";

    [ObservableProperty] public partial string TranslationModel { get; set; } = "";

    [ObservableProperty] public partial string? TranslationTargetLanguageError { get; private set; }

    [ObservableProperty] public partial string? TranslationBatchSizeError { get; private set; }

    [ObservableProperty] public partial string? TranslationMaxBatchCharactersError { get; private set; }

    [ObservableProperty] public partial string? TranslationMaxBatchTokensError { get; private set; }

    [ObservableProperty] public partial string? TranslationConcurrencyError { get; private set; }

    [ObservableProperty] public partial string? TranslationRequestIntervalSecondsError { get; private set; }

    [ObservableProperty] public partial string? TranslationRequestTimeoutSecondsError { get; private set; }

    [ObservableProperty] public partial string? TranslationMaxRetriesError { get; private set; }

    [ObservableProperty] public partial string? TranslationWindowRadiusError { get; private set; }

    /// <summary>Aggregate of the translation field errors, shown at the bottom of the translation card.</summary>
    [ObservableProperty]
    public partial string? TranslationErrorMessage { get; private set; }

    /// <summary>Provider picker selection; the blank option explicitly means "follow the default model".</summary>
    [ExcludeFromDerivedGeneration]
    public LlmSelectionOption? SelectedTranslationProvider
    {
        get => TranslationProviderOptions.FirstOrDefault(option => option.ProviderId == TranslationProviderId);
        set
        {
            if (value is not null && !IsWaitingForDraftSync())
            {
                TranslationProviderId = value.ProviderId;
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChatProviderPlaceholder))]
    public partial string ChatProviderId { get; set; } = "";

    partial void OnChatProviderIdChanged(string value)
    {
        string providerId = value ?? "";
        if (!IsWaitingForDraftSync())
        {
            _current = _current with { ChatProviderId = providerId };
        }

        RebuildChatModelOptions();
        RebuildTranslationModelOptions();
        Raise(nameof(SelectedChatProvider));
        if (!IsWaitingForDraftSync())
        {
            MarkDirty("有未保存的更改");
        }
    }

    [ObservableProperty] public partial string ChatModel { get; set; } = "";

    [ExcludeFromDerivedGeneration]
    public string? SelectedChatModel
    {
        get => ChatModelOptions.Contains(ChatModel) ? ChatModel : null;
        set
        {
            if (!string.IsNullOrWhiteSpace(value) && !IsWaitingForDraftSync() &&
                !string.Equals(value, ChatModel, StringComparison.Ordinal))
            {
                ChatModel = value;
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OcrProviderPlaceholder))]
    public partial string OcrProviderId { get; set; } = "";

    partial void OnOcrProviderIdChanged(string value)
    {
        string providerId = value ?? "";
        if (!IsWaitingForDraftSync())
        {
            _current = _current with { OcrProviderId = providerId };
        }

        RebuildOcrModelOptions();
        Raise(nameof(SelectedOcrProvider));
        if (!IsWaitingForDraftSync())
        {
            MarkDirty("有未保存的更改");
        }
    }

    [ObservableProperty] public partial string OcrModel { get; set; } = "";


    [ExcludeFromDerivedGeneration]
    public IReadOnlyList<OcrLayoutModelOption> OcrLayoutModelOptions { get; } =
    [
        new(OcrLayoutModelIds.PpDocLayoutV3, "PP-DocLayoutV3"),
        new(OcrLayoutModelIds.DocLayoutYolo, "DocLayout-YOLO")
    ];

    [ObservableProperty] public partial bool OcrUseLocalLayout { get; set; } = true;

    [ObservableProperty] public partial int OcrConcurrency { get; set; } = OcrPerformanceSettings.DefaultConcurrency;

    partial void OnOcrConcurrencyChanged(int value)
    {
        if (!IsWaitingForDraftSync())
        {
            _current = _current with { OcrConcurrency = Math.Clamp(value, 1, OcrPerformanceSettings.MaxConcurrency) };
            MarkDirty("有未保存的更改");
        }
    }

    [ExcludeFromDerivedGeneration]
    public IReadOnlyList<OcrLayoutModelOption> OcrReasoningOptions { get; } =
    [
        new("default", "跟随服务商"), new("none", "关闭（默认）"), new("low", "低"),
        new("medium", "中"), new("high", "高"), new("max", "最大")
    ];

    [ExcludeFromDerivedGeneration]
    public OcrLayoutModelOption? SelectedOcrReasoning
    {
        get => OcrReasoningOptions.FirstOrDefault(option => option.ModelId == _current.OcrReasoningEffort);
        set
        {
            if (value is null || IsWaitingForDraftSync() || value.ModelId == _current.OcrReasoningEffort)
            {
                return;
            }

            _current = _current with { OcrReasoningEffort = value.ModelId };
            Raise(nameof(SelectedOcrReasoning));
            MarkDirty("有未保存的更改");
        }
    }

    partial void OnOcrUseLocalLayoutChanged(bool value)
    {
        if (!IsWaitingForDraftSync())
        {
            _current = _current with { OcrUseLocalLayout = value };
            MarkDirty("有未保存的更改");
        }

        Raise(nameof(OcrLayoutStatus));
    }

    [ExcludeFromDerivedGeneration]
    public OcrLayoutModelOption? SelectedOcrLayoutModel
    {
        get => OcrLayoutModelOptions.FirstOrDefault(option => option.ModelId == _current.OcrLayoutModel);
        set
        {
            if (value is null || IsWaitingForDraftSync() || value.ModelId == _current.OcrLayoutModel)
            {
                return;
            }

            _current = _current with { OcrLayoutModel = value.ModelId };
            Raise(nameof(SelectedOcrLayoutModel));
            Raise(nameof(OcrLayoutStatus));
            MarkDirty("有未保存的更改");
        }
    }

    [ExcludeFromDerivedGeneration]
    public string OcrLayoutStatus => !OcrUseLocalLayout
        ? "直接识别：由多模态 LLM 输出边界框和文本，无需本地版面权重。"
        : "请在「本地文件」页管理版面模型。阅读顺序由多模态 LLM 决定，文字按检测区域分块识别；手动画框的区域直接识别。";

    public override bool SupportsEditing => true;

    [ExcludeFromDerivedGeneration] public override bool IsDirty => _isDirty;

    [ExcludeFromDerivedGeneration] public override bool CanSave => _isDirty && !IsSaving;

    public override async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!IsDirty)
        {
            SyncFromPersisted();
        }

        await RefreshProviderCredentialsAsync(cancellationToken);
        foreach (LlmProviderSettingsRowViewModel row in Providers.Where(row => row.IsSubscription && row.HasCredential))
        {
            await OnSubscriptionActionAsync(row, "refresh", cancellationToken);
        }

        string? problem = DescribeDraftProblem();
        ValidationState = problem is null ? SettingsValidationState.Valid : SettingsValidationState.Invalid;
        LastError = problem;
        if (problem is not null)
        {
            Status = $"已保存，仍需补全：{problem}";
        }
    }

    public override async Task SaveAsync()
    {
        if (!CanSave)
        {
            return;
        }

        RefreshTranslationValidationState();
        string? translationProblem = DescribeTranslationProblem();
        if (translationProblem is not null)
        {
            LastError = translationProblem;
            ValidationState = SettingsValidationState.Invalid;
            SaveState = SettingsSaveState.Failed;
            Status = "翻译设置校验失败，修改未保存";
            Raise(nameof(IsDirty));
            Raise(nameof(CanSave));
            return;
        }

        SaveState = SettingsSaveState.Saving;
        Status = "正在保存...";

        foreach (LlmProviderSettingsRowViewModel row in Providers)
        {
            if (!await StoreProviderSecretAsync(row))
            {
                return;
            }
        }

        DeviceLlmSettings draft = _owner.NormalizeLlm(_current);
        SettingsSaveResult saved = SettingsEqual(draft, _persisted)
            ? SettingsSaveResult.Success
            : await _owner.SaveLlmAsync(draft);
        if (!saved.IsSuccess)
        {
            LastError = saved.ErrorMessage ?? "无法保存模型与翻译设置。";
            SaveState = SettingsSaveState.Failed;
            Status = "保存失败";
            Raise(nameof(IsDirty));
            Raise(nameof(CanSave));
            return;
        }

        _persisted = draft;
        SaveState = SettingsSaveState.Saved;
        _addingProviderId = null;
        RefreshDirtyState();
        await RefreshProviderCredentialsAsync(CancellationToken.None);
        string? validationError = DescribeDraftProblem();
        ValidationState = validationError is null ? SettingsValidationState.Valid : SettingsValidationState.Invalid;
        LastError = validationError;
        Status = validationError is null ? "已保存" : $"已保存，仍需补全：{validationError}";
    }

    public override Task DiscardAsync()
    {
        _isDirty = false;
        SyncFromPersisted();
        LastError = null;
        SaveState = SettingsSaveState.Clean;
        ValidationState = SettingsValidationState.Unknown;
        Status = "已放弃更改";
        return Task.CompletedTask;
    }

    private static async Task<ICredentialStore> ResolveCredentialStoreAsync(MainWindowViewModel main)
    {
        HostServices services = await main.ServicesAsync();
        return services.Credentials;
    }

    /// <summary>Redirects credential reads/writes at a supplied store (test seam).</summary>
    internal void UseCredentialStore(ICredentialStore credentialStore)
    {
        ArgumentNullException.ThrowIfNull(credentialStore);
        _credentialStoreFactory = () => Task.FromResult(credentialStore);
    }

    /// <summary>
    /// Default subscription service: credentials from the configured store, transport from the
    /// Library host's proxy-aware Subscription client (redirects stay disabled by the host).
    /// </summary>
    private MainWindowViewModel RequireLegacyContext()
    {
        return _main ?? throw new NotSupportedException(
            "Subscription transport, extension-source discovery and navigation require the existing device UI context.");
    }

    private async Task<(ILlmSubscriptionService Service, IDisposable? Owner)> CreateSubscriptionServiceAsync()
    {
        ICredentialStore store = await _credentialStoreFactory();
        HostServices services = await RequireLegacyContext().ServicesAsync();
        HttpClient client = services.CreateHttpClient(HostHttpPurpose.Subscription);
        return (new LlmSubscriptionService(store, client), client);
    }

    internal void UseSubscriptionService(ILlmSubscriptionService service, Action<Uri> openBrowser)
    {
        _subscriptionServiceFactory = () => Task.FromResult<(ILlmSubscriptionService, IDisposable?)>((service, null));
        _openSubscriptionBrowser = openBrowser;
    }

    private bool IsWaitingForDraftSync()
    {
        return _isConstructing || _syncingDraft;
    }

    private void BuildProviders()
    {
        Providers.Clear();
        foreach (DeviceLlmProviderSettings record in _current.Providers)
        {
            if (!_owner.IsLlmProviderImplicitlyEmpty(record))
            {
                Providers.Add(CreateRow(record));
            }
        }
    }

    private DeviceLlmProviderSettings DefaultProviderSettings(DeviceLlmProvider entry)
    {
        return _owner.DefaultLlmProvider(entry);
    }

    private DeviceLlmProviderReadiness EvaluateProvider(DeviceLlmProvider entry, DeviceLlmProviderSettings settings,
        bool hasCredential)
    {
        return _owner.EvaluateLlmProvider(entry, settings, hasCredential);
    }

    private LlmProviderSettingsRowViewModel CreateRow(DeviceLlmProviderSettings settings)
    {
        DeviceLlmProvider entry = _catalog.Describe(settings.ProviderId.Trim(),
            string.IsNullOrWhiteSpace(settings.DisplayName) ? settings.ProviderId.Trim() : settings.DisplayName.Trim());
        LlmProviderSettingsRowViewModel row = new(entry, OnProviderRowChanged, OnRemoveApiKeyAsync,
            OnSubscriptionActionAsync);
        row.RemoveConnectionCommand = new AsyncCommand(() => RemoveConnectionAsync(row));
        row.SyncFromSettings(settings);
        return row;
    }

    private LlmProviderSettingsRowViewModel GetOrCreateRow(DeviceLlmProviderSettings settings)
    {
        return Providers.FirstOrDefault(row =>
                   string.Equals(row.ProviderId, settings.ProviderId, StringComparison.OrdinalIgnoreCase)) ??
               InsertRowOrdered(CreateRow(settings));
    }

    private LlmProviderSettingsRowViewModel InsertRowOrdered(LlmProviderSettingsRowViewModel row)
    {
        int order = _catalog.CatalogOrder(row.ProviderId);
        int index = Providers.Count;
        for (int current = 0; current < Providers.Count; current++)
        {
            if (_catalog.CatalogOrder(Providers[current].ProviderId) > order)
            {
                index = current;
                break;
            }
        }

        Providers.Insert(index, row);
        return row;
    }

    private async Task RemoveConnectionAsync(LlmProviderSettingsRowViewModel row)
    {
        if (row.HasCredential)
        {
            if (row.IsSubscription)
            {
                await OnSubscriptionActionAsync(row, "logout", CancellationToken.None);
            }
            else
            {
                await OnRemoveApiKeyAsync(row);
            }

            if (row.HasCredential)
            {
                return;
            }
        }

        _current = _owner.WithoutLlmProvider(_current, row.ProviderId);
        if (_addingProviderId == row.ProviderId)
        {
            _addingProviderId = null;
        }

        Providers.Remove(row);
        RefreshProviderLists();
        MarkDirty("已移除连接，等待自动保存");
    }

    private void AddProvider()
    {
        if (HasPendingProvider || SelectedProviderToAdd is null ||
            _catalog.Find(SelectedProviderToAdd.ProviderId) is not { } entry)
        {
            return;
        }

        _addingProviderId = entry.ProviderId;
        DeviceLlmProviderSettings settings = DefaultProviderSettings(entry) with { IsAdded = true };
        _current = _owner.WithLlmProvider(_current, settings);
        GetOrCreateRow(settings);
        RefreshProviderLists();
        MarkDirty("已添加连接，等待自动保存");
    }

    private void CancelAddProvider()
    {
        string? pendingProviderId = _addingProviderId;
        _addingProviderId = null;
        LlmProviderSettingsRowViewModel? row = Providers.FirstOrDefault(item =>
            string.Equals(item.ProviderId, pendingProviderId, StringComparison.OrdinalIgnoreCase));
        DeviceLlmProviderSettings? persisted = _owner.FindLlmProvider(_persisted, pendingProviderId);
        _current = persisted is null
            ? _owner.WithoutLlmProvider(_current, pendingProviderId ?? "")
            : _owner.WithLlmProvider(_current, persisted);
        if (persisted is not null)
        {
            row?.SyncFromSettings(persisted);
        }
        else if (row is not null && !row.HasCredential)
        {
            Providers.Remove(row);
        }
        else if (row is not null)
        {
            row.SyncFromSettings(DefaultProviderSettings(row.Entry));
        }

        RefreshProviderLists();
        RefreshDirtyState();
    }

    private void RefreshProviderLists()
    {
        SynchronizeCollection(VisibleProviders, Providers);
        Dictionary<string, LlmSelectionOption> existing =
            AvailableProviderOptions.ToDictionary(option => option.ProviderId);
        string? selectedId = SelectedProviderToAdd?.ProviderId;
        SynchronizeCollection(AvailableProviderOptions,
            _catalog.Providers
                .Where(entry => Providers.All(row =>
                    !string.Equals(row.ProviderId, entry.ProviderId, StringComparison.OrdinalIgnoreCase)))
                .Select(entry => existing.GetValueOrDefault(entry.ProviderId) ??
                                 new LlmSelectionOption(entry.ProviderId, entry.DisplayName)));
        SelectedProviderToAdd = AvailableProviderOptions.FirstOrDefault(option => option.ProviderId == selectedId) ??
                                AvailableProviderOptions.FirstOrDefault();
        Raise(nameof(HasPendingProvider));
        Raise(nameof(HasNoProviders));
        AddProviderCommand.NotifyCanExecuteChanged();
        CancelAddProviderCommand.NotifyCanExecuteChanged();
        BuildSelectionOptions();
    }

    private static void SynchronizeCollection<T>(ObservableCollection<T> collection, IEnumerable<T> desired)
    {
        T[] items = desired.ToArray();
        for (int index = collection.Count - 1; index >= 0; index--)
        {
            if (!items.Contains(collection[index]))
            {
                collection.RemoveAt(index);
            }
        }

        for (int index = 0; index < items.Length; index++)
        {
            int existingIndex = collection.IndexOf(items[index]);
            if (existingIndex < 0)
            {
                collection.Insert(index, items[index]);
            }
            else if (existingIndex != index)
            {
                collection.Move(existingIndex, index);
            }
        }
    }

    /// <summary>Merges one row draft into the pending settings and marks the section dirty.</summary>
    private void OnProviderRowChanged(LlmProviderSettingsRowViewModel row)
    {
        if (IsWaitingForDraftSync())
        {
            return;
        }

        if (_owner.FindLlmProvider(_current, row.ProviderId)?.AuthenticationMode != row.AuthenticationMode)
        {
            _addingProviderId ??= row.ProviderId;
        }

        DeviceLlmProviderSettings draft = row.ToSettings();
        _current = draft == DefaultProviderSettings(row.Entry) &&
                   _owner.FindLlmProvider(_persisted, row.ProviderId) is null
            ? _owner.WithoutLlmProvider(_current, row.ProviderId)
            : _owner.WithLlmProvider(_current, draft);
        row.ApplyReadiness(EvaluateProvider(row.Entry, row.ToSettings(), row.HasCredential));
        BuildSelectionOptions();
        MarkDirty("有未保存的更改");
    }

    private async Task OnSubscriptionActionAsync(LlmProviderSettingsRowViewModel row, string action,
        CancellationToken cancellationToken)
    {
        if (!row.IsSubscription)
        {
            return;
        }

        int generation = _generation();
        string providerId = row.ProviderId;
        Action<Uri> openBrowser = _openSubscriptionBrowser;
        IDisposable? serviceOwner = null;
        try
        {
            (ILlmSubscriptionService service, serviceOwner) = await _subscriptionServiceFactory();
            row.SubscriptionStatusText = action == "login" ? "请在浏览器中完成订阅登录…" : "正在读取订阅状态…";
            if (action == "login")
            {
                await Task.Run(() => service.LoginAsync(providerId, openBrowser, cancellationToken), cancellationToken);
                if (_generation() != generation)
                {
                    return;
                }

                _owner.NotifyLlmCredentialsChanged();
            }
            else if (action == "logout")
            {
                await Task.Run(() => service.LogoutAsync(providerId, cancellationToken), cancellationToken);
                if (_generation() != generation)
                {
                    return;
                }

                _owner.NotifyLlmCredentialsChanged();
                row.SubscriptionModels.Clear();
                row.SubscriptionStatusText = "已退出订阅登录";
                row.MarkCredentialRemoved();
                OnProviderRowChanged(row);
                _addingProviderId = row.ProviderId;
                RefreshProviderLists();
                return;
            }

            LlmSubscriptionAccount? account =
                await Task.Run(() => service.GetAccountAsync(providerId, cancellationToken), cancellationToken);
            if (_generation() != generation)
            {
                return;
            }

            if (account is null)
            {
                row.SubscriptionStatusText = "尚未登录订阅";
                return;
            }

            IReadOnlyList<LlmSubscriptionModel> models =
                await Task.Run(() => service.ListModelsAsync(providerId, cancellationToken), cancellationToken);
            if (_generation() != generation)
            {
                return;
            }

            SynchronizeCollection(row.SubscriptionModels, models.Select(model => model.Id));
            if (!models.Any(model => model.Id == row.Model))
            {
                row.Model = models.FirstOrDefault(model => model.IsDefault)?.Id ?? models.FirstOrDefault()?.Id ?? "";
            }

            row.SubscriptionStatusText = $"{account.Email} · {account.Plan} · {models.Count} 个可用模型";
            if (ChatProviderId == row.ProviderId && !models.Any(model => model.Id == ChatModel))
            {
                ChatModel = row.Model;
            }

            RebuildChatModelOptions();

            await RefreshProviderCredentialsAsync(cancellationToken);
            OnProviderRowChanged(row);
        }
        catch (OperationCanceledException)
        {
            row.SubscriptionStatusText = "已取消订阅操作";
        }
        catch (Exception)
        {
            row.SubscriptionStatusText = "订阅操作失败，请检查网络、重新登录或刷新模型。";
        }
        finally
        {
            serviceOwner?.Dispose();
        }
    }

    private async Task OnRemoveApiKeyAsync(LlmProviderSettingsRowViewModel row)
    {
        string providerId = row.ProviderId;
        int generation = _generation();
        try
        {
            ICredentialStore store = await _credentialStoreFactory();
            Result removed = await Task.Run(() => store.RemoveAsync(providerId, CancellationToken.None));
            if (_generation() != generation)
            {
                return;
            }

            if (removed.IsFailure)
            {
                LastError = removed.ErrorMessage ?? $"无法移除 {row.DisplayName} 的 API key。";
                Status = "移除凭据失败";
                SaveState = SettingsSaveState.Failed;
                return;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LastError = $"无法移除 {row.DisplayName} 的 API key：{exception.Message}";
            Status = "移除凭据失败";
            SaveState = SettingsSaveState.Failed;
            return;
        }

        row.MarkCredentialRemoved();
        _owner.NotifyLlmCredentialsChanged();
        OnProviderRowChanged(row);
        RefreshProviderLists();
        Status = $"{row.DisplayName} 的 API key 已移除。";
    }

    private async Task<bool> StoreProviderSecretAsync(LlmProviderSettingsRowViewModel row)
    {
        if (row.IsSubscription)
        {
            return true;
        }

        string secret = row.ApiKeyInput.Trim();
        string providerId = row.ProviderId;
        string displayName = row.DisplayName;
        int generation = _generation();
        if (!row.HasPendingApiKey)
        {
            return true;
        }

        try
        {
            ICredentialStore store = await _credentialStoreFactory();
            Result<ProviderCredentialMetadata> saved = await Task.Run(() => store.SaveAsync(providerId, displayName,
                secret,
                CancellationToken.None));
            if (_generation() != generation)
            {
                return false;
            }

            if (saved.IsFailure)
            {
                LastError = saved.ErrorMessage ?? $"无法保存 {row.DisplayName} 的 API key。";
                SaveState = SettingsSaveState.Failed;
                Status = "保存失败";
                Raise(nameof(IsDirty));
                Raise(nameof(CanSave));
                return false;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LastError = $"无法保存 {row.DisplayName} 的 API key：{exception.Message}";
            SaveState = SettingsSaveState.Failed;
            Status = "保存失败";
            Raise(nameof(IsDirty));
            Raise(nameof(CanSave));
            return false;
        }

        row.AcceptStoredSecret(secret);
        _owner.NotifyLlmCredentialsChanged();
        return true;
    }

    /// <summary>Refreshes readiness and loads saved API keys into their masked inputs.</summary>
    private async Task RefreshProviderCredentialsAsync(CancellationToken cancellationToken)
    {
        int generation = _generation();
        long epoch = ++_credentialRefreshEpoch;
        DeviceLlmSettings settings = _current;
        IReadOnlyList<DeviceLlmProviderReadiness> readiness;
        ICredentialStore store;
        try
        {
            store = await _credentialStoreFactory();
            readiness = await Task.Run(() => _owner.InspectLlmAsync(settings, store, cancellationToken),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            Status = $"读取凭据状态失败：{exception.Message}";
            return;
        }

        if (cancellationToken.IsCancellationRequested || generation != _generation() ||
            epoch != _credentialRefreshEpoch)
        {
            return;
        }

        foreach (DeviceLlmProviderReadiness item in readiness)
        {
            LlmProviderSettingsRowViewModel? row = Providers.FirstOrDefault(existing =>
                string.Equals(existing.ProviderId, item.ProviderId, StringComparison.OrdinalIgnoreCase));
            if (row is null && item.HasCredential)
            {
                DeviceLlmProviderSettings record = _owner.FindLlmProvider(_current, item.ProviderId) ??
                                                   DefaultProviderSettings(
                                                       _catalog.Describe(item.ProviderId, item.DisplayName));
                row = InsertRowOrdered(CreateRow(record));
            }

            row?.ApplyReadiness(item);
        }

        foreach (LlmProviderSettingsRowViewModel row in Providers.ToArray())
        {
            if (!row.IsSubscription)
            {
                string providerId = row.ProviderId;
                Result<string> savedSecret = row.HasCredential
                    ? await Task.Run(() => store.GetActiveSecretForProviderAsync(providerId, cancellationToken),
                        cancellationToken)
                    : Result<string>.Success("");
                if (generation != _generation() || epoch != _credentialRefreshEpoch)
                {
                    return;
                }

                row.LoadStoredSecret(savedSecret.IsSuccess ? savedSecret.Value : "");
            }
        }

        foreach (LlmProviderSettingsRowViewModel row in Providers.ToArray())
        {
            DeviceLlmProviderSettings? record = _owner.FindLlmProvider(_current, row.ProviderId);
            if ((record is null || _owner.IsLlmProviderImplicitlyEmpty(record)) && !row.HasCredential &&
                !string.Equals(row.ProviderId, _addingProviderId, StringComparison.OrdinalIgnoreCase))
            {
                Providers.Remove(row);
            }
        }

        if (Providers.Any(row => row.ProviderId == _addingProviderId && row.Readiness?.IsConfigured == true))
        {
            _addingProviderId = null;
        }

        RefreshProviderLists();
    }

    private void SyncFromPersisted()
    {
        _addingProviderId = null;
        _syncingDraft = true;
        try
        {
            _current = _persisted;

            foreach (DeviceLlmProviderSettings record in _persisted.Providers)
            {
                if (!_owner.IsLlmProviderImplicitlyEmpty(record))
                {
                    GetOrCreateRow(record).SyncFromSettings(record);
                }
            }

            foreach (LlmProviderSettingsRowViewModel row in Providers.ToArray())
            {
                DeviceLlmProviderSettings? record = _owner.FindLlmProvider(_persisted, row.ProviderId);
                if (record is not null && !_owner.IsLlmProviderImplicitlyEmpty(record))
                {
                    continue;
                }

                if (row.HasCredential)
                {
                    row.SyncFromSettings(record ?? DefaultProviderSettings(row.Entry));
                }
                else
                {
                    Providers.Remove(row);
                }
            }

            RefreshProviderLists();
            (string chatProviderId, string chatModel) = _owner.LlmChatSelection(_persisted);
            (string ocrProviderId, string ocrModel) = _owner.LlmOcrSelection(_persisted);
            ChatProviderId = chatProviderId;
            ChatModel = chatModel;
            OcrProviderId = ocrProviderId;
            OcrModel = ocrModel;
            OcrUseLocalLayout = _persisted.OcrUseLocalLayout;
            OcrConcurrency = _persisted.OcrConcurrency;
            Raise(nameof(SelectedOcrReasoning));
            Raise(nameof(SelectedOcrLayoutModel));
            Raise(nameof(OcrLayoutStatus));
            SyncTranslationFromSettings(_persisted.Translation);
            RebuildChatModelOptions();
            RebuildOcrModelOptions();
            _isDirty = false;
            Raise(nameof(IsDirty));
            Raise(nameof(CanSave));
        }
        finally
        {
            _syncingDraft = false;
        }
    }

    private void BuildSelectionOptions()
    {
        bool wasSyncing = _syncingDraft;
        string chatId = ChatProviderId;
        string chatModel = ChatModel;
        string ocrId = OcrProviderId;
        string ocrModel = OcrModel;
        string translationProviderId = TranslationProviderId;
        string translationModel = TranslationModel;
        _syncingDraft = true;
        try
        {
            FillOptions(ChatProviderOptions);
            FillOptions(OcrProviderOptions, true);
            FillTranslationProviderOptions();
            ChatProviderId = chatId;
            ChatModel = chatModel;
            OcrProviderId = ocrId;
            OcrModel = ocrModel;
            TranslationProviderId = translationProviderId;
            TranslationModel = translationModel;
        }
        finally
        {
            _syncingDraft = wasSyncing;
        }

        Raise(nameof(SelectedChatProvider));
        Raise(nameof(SelectedOcrProvider));
        Raise(nameof(SelectedTranslationProvider));
        RebuildTranslationModelOptions();
    }

    private void FillOptions(ObservableCollection<LlmSelectionOption> options, bool requireVision = false)
    {
        Dictionary<string, LlmSelectionOption> existing = options.ToDictionary(option => option.ProviderId);
        SynchronizeCollection(options, Providers.Where(row => row.Readiness?.IsConfigured == true &&
                                                              (!requireVision || row.Readiness.SupportsVision))
            .Select(row => existing.GetValueOrDefault(row.ProviderId) ??
                           new LlmSelectionOption(row.ProviderId, row.DisplayName)));
    }

    private void RebuildChatModelOptions()
    {
        FillModelOptions(ChatModelOptions, ChatProviderId, ChatModel);
        Raise(nameof(SelectedChatModel));
    }

    private void RebuildOcrModelOptions()
    {
        FillModelOptions(OcrModelOptions, OcrProviderId, OcrModel);
    }

    /// <summary>The blank translation provider means "follow the default selection"; see
    /// <see cref="DeviceTranslationSettings"/>.</summary>
    private void FillTranslationProviderOptions()
    {
        Dictionary<string, LlmSelectionOption> existing =
            TranslationProviderOptions.ToDictionary(option => option.ProviderId);
        List<LlmSelectionOption> options =
        [
            existing.GetValueOrDefault("") ?? new LlmSelectionOption("", "跟随默认模型")
        ];
        options.AddRange(Providers.Where(row => row.Readiness?.IsConfigured == true)
            .Select(row => existing.GetValueOrDefault(row.ProviderId) ??
                           new LlmSelectionOption(row.ProviderId, row.DisplayName)));
        SynchronizeCollection(TranslationProviderOptions, options);
    }

    private void RebuildTranslationModelOptions()
    {
        if (!string.IsNullOrWhiteSpace(TranslationProviderId))
        {
            FillModelOptions(TranslationModelOptions, TranslationProviderId, TranslationModel);
            return;
        }

        // A blank provider follows chat; offering the chat provider's known models lets the user
        // override only the model while still using the chat provider.
        if (!string.IsNullOrWhiteSpace(ChatProviderId))
        {
            FillModelOptions(TranslationModelOptions, ChatProviderId, TranslationModel);
            if (!string.IsNullOrWhiteSpace(ChatModel) && !TranslationModelOptions.Contains(ChatModel))
            {
                TranslationModelOptions.Add(ChatModel);
            }

            return;
        }

        TranslationModelOptions.Clear();
        TranslationModelOptions.Add("");
        if (!string.IsNullOrWhiteSpace(ChatModel))
        {
            TranslationModelOptions.Add(ChatModel);
        }

        if (!string.IsNullOrWhiteSpace(TranslationModel) && !TranslationModelOptions.Contains(TranslationModel))
        {
            TranslationModelOptions.Add(TranslationModel);
        }
    }

    private void SyncTranslationFromSettings(DeviceTranslationSettings settings)
    {
        DeviceTranslationSettings translation = _owner.NormalizeTranslation(settings);
        TranslationEngineId = translation.EngineId;
        TranslationTargetLanguage = translation.TargetLanguage;
        TranslationBatchSizeText = FormatTranslationNumber(translation.BatchSize);
        TranslationMaxBatchCharactersText = FormatTranslationNumber(translation.MaxBatchCharacters);
        TranslationMaxBatchTokensText = translation.MaxBatchTokens?.ToString(CultureInfo.InvariantCulture) ?? "";
        TranslationConcurrencyText = FormatTranslationNumber(translation.Concurrency);
        TranslationRequestIntervalSecondsText = FormatTranslationNumber(translation.RequestIntervalSeconds);
        TranslationRequestTimeoutSecondsText = FormatTranslationNumber(translation.RequestTimeoutSeconds);
        TranslationMaxRetriesText = FormatTranslationNumber(translation.MaxRetries);
        TranslationWindowRadiusText = FormatTranslationNumber(translation.WindowRadius);
        TranslationBackfillPreviousWindowTranslation = translation.BackfillPreviousWindowTranslation;
        TranslationProviderId = translation.ProviderId ?? "";
        TranslationModel = translation.Model ?? "";
        RebuildTranslationModelOptions();
        ClearTranslationErrors();
        RefreshTranslationValidationState();
    }

    private static string FormatTranslationNumber(int value)
    {
        return value.ToString(CultureInfo.InvariantCulture);
    }

    private void ClearTranslationErrors()
    {
        TranslationTargetLanguageError = null;
        TranslationBatchSizeError = null;
        TranslationMaxBatchCharactersError = null;
        TranslationMaxBatchTokensError = null;
        TranslationConcurrencyError = null;
        TranslationRequestIntervalSecondsError = null;
        TranslationRequestTimeoutSecondsError = null;
        TranslationMaxRetriesError = null;
        TranslationWindowRadiusError = null;
        TranslationErrorMessage = null;
    }

    /// <summary>Updates one range-checked number; an out-of-range or non-numeric draft leaves the
    /// previously committed value in place and records a field-level error.</summary>
    private void ApplyTranslationNumber(string text, int minimum, int maximum, string errorMessage,
        Action<string?> setError, Action<int> apply)
    {
        if (int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) &&
            value >= minimum && value <= maximum)
        {
            setError(null);
            apply(value);
        }
        else
        {
            setError(errorMessage);
        }
    }

    private static string? DescribeTargetLanguageProblem(string value)
    {
        string language = value.Trim();
        if (language.Length == 0)
        {
            return "目标语言不能为空，请填写语言代码，如 en。";
        }

        if (language.Length > 35)
        {
            return "目标语言代码过长。";
        }

        foreach (char character in language)
        {
            if (!char.IsLetterOrDigit(character) && character is not '-' and not '_')
            {
                return "目标语言只能包含字母、数字、连字符或下划线，如 en、zh-CN。";
            }
        }

        return null;
    }

    private static string? DescribeMaxBatchTokensProblem(string value)
    {
        string text = value.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int tokens) && tokens > 0
            ? null
            : "Token 上限需为正整数，或留空表示不限制。";
    }

    /// <summary>Recomputes every field error and reflects the aggregate on the section state.</summary>
    private void RefreshTranslationValidationState()
    {
        TranslationTargetLanguageError = DescribeTargetLanguageProblem(TranslationTargetLanguage);
        TranslationMaxBatchTokensError = DescribeMaxBatchTokensProblem(TranslationMaxBatchTokensText);
        string? translationProblem = DescribeTranslationProblem();
        TranslationErrorMessage = translationProblem;
        if (translationProblem is not null)
        {
            ValidationState = SettingsValidationState.Invalid;
            LastError = translationProblem;
            Status = "翻译设置中有无效字段，暂未保存";
            return;
        }

        string? providerProblem = DescribeProviderProblem();
        ValidationState = providerProblem is null ? SettingsValidationState.Valid : SettingsValidationState.Invalid;
        LastError = providerProblem;
    }

    private string? DescribeTranslationProblem()
    {
        List<string> problems = [];
        if (TranslationTargetLanguageError is not null)
        {
            problems.Add(TranslationTargetLanguageError);
        }

        if (TranslationBatchSizeError is not null)
        {
            problems.Add(TranslationBatchSizeError);
        }

        if (TranslationMaxBatchCharactersError is not null)
        {
            problems.Add(TranslationMaxBatchCharactersError);
        }

        if (TranslationMaxBatchTokensError is not null)
        {
            problems.Add(TranslationMaxBatchTokensError);
        }

        if (TranslationConcurrencyError is not null)
        {
            problems.Add(TranslationConcurrencyError);
        }

        if (TranslationRequestIntervalSecondsError is not null)
        {
            problems.Add(TranslationRequestIntervalSecondsError);
        }

        if (TranslationRequestTimeoutSecondsError is not null)
        {
            problems.Add(TranslationRequestTimeoutSecondsError);
        }

        if (TranslationMaxRetriesError is not null)
        {
            problems.Add(TranslationMaxRetriesError);
        }

        if (TranslationWindowRadiusError is not null)
        {
            problems.Add(TranslationWindowRadiusError);
        }

        return problems.Count == 0 ? null : string.Join(" ", problems);
    }

    private void OnTranslationEdited()
    {
        MarkDirty("有未保存的更改");
        RefreshTranslationValidationState();
    }

    private void FillModelOptions(ObservableCollection<string> options, string providerId, string selectedModel)
    {
        List<string> desired = [""];
        DeviceLlmProviderSettings? row = _owner.FindLlmProvider(_current, providerId);
        if (row is not null && !string.IsNullOrWhiteSpace(row.Model))
        {
            desired.Add(row.Model.Trim());
        }

        LlmProviderSettingsRowViewModel? providerRow =
            Providers.FirstOrDefault(provider =>
                string.Equals(provider.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
        IEnumerable<string> suggestions = providerRow?.IsSubscription == true
            ? providerRow.SubscriptionModels
            : _catalog.GetModelIds(providerId);
        HashSet<string> known = new(desired, StringComparer.Ordinal);
        foreach (string model in suggestions.Where(model => known.Add(model)))
        {
            desired.Add(model);
        }

        if (!string.IsNullOrWhiteSpace(selectedModel) && known.Add(selectedModel.Trim()))
        {
            desired.Add(selectedModel.Trim());
        }

        bool wasSyncing = _syncingDraft;
        _syncingDraft = true;
        try
        {
            SynchronizeCollection(options, desired);
        }
        finally
        {
            _syncingDraft = wasSyncing;
        }
    }

    private string? DescribeDraftProblem()
    {
        return JoinProblems(DescribeProviderProblem(), DescribeTranslationProblem());
    }

    private static string? JoinProblems(string? first, string? second)
    {
        if (string.IsNullOrEmpty(first))
        {
            return string.IsNullOrEmpty(second) ? null : second;
        }

        return string.IsNullOrEmpty(second) ? first : $"{first} {second}";
    }

    private string? DescribeProviderProblem()
    {
        Dictionary<string, DeviceLlmProviderReadiness> readiness = Providers
            .Where(row => row.Readiness is not null)
            .ToDictionary(row => row.ProviderId, row => row.Readiness!, StringComparer.OrdinalIgnoreCase);
        if (readiness.Count == 0)
        {
            return null;
        }

        List<string> problems = [];
        foreach (LlmProviderSettingsRowViewModel row in VisibleProviders.Where(row =>
                     row.Readiness?.IsConfigured == false))
        {
            problems.Add($"{row.DisplayName}：{row.DiagnosticText}");
        }

        if (!string.IsNullOrWhiteSpace(ChatProviderId) &&
            readiness.TryGetValue(ChatProviderId, out DeviceLlmProviderReadiness? chat)
            && !chat.IsConfigured)
        {
            problems.Add($"默认 provider「{chat.DisplayName}」尚未配置完成：{chat.Diagnostic}");
        }

        if (!string.IsNullOrWhiteSpace(OcrProviderId) &&
            readiness.TryGetValue(OcrProviderId, out DeviceLlmProviderReadiness? ocr) && !ocr.IsConfigured)
        {
            problems.Add($"OCR 默认 provider「{ocr.DisplayName}」尚未配置完成：{ocr.Diagnostic}");
        }

        if (!string.IsNullOrWhiteSpace(TranslationProviderId) &&
            readiness.TryGetValue(TranslationProviderId, out DeviceLlmProviderReadiness? translation) &&
            !translation.IsConfigured)
        {
            problems.Add($"翻译默认 provider「{translation.DisplayName}」尚未配置完成：{translation.Diagnostic}");
        }

        return problems.Count == 0 ? null : string.Join(" ", problems);
    }

    private void MarkDirty(string message)
    {
        RefreshDirtyState();
        if (!_isDirty)
        {
            return;
        }

        LastError = null;
        SaveState = SettingsSaveState.Dirty;
        Status = message;
        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
    }

    private bool SettingsEqual(DeviceLlmSettings first, DeviceLlmSettings second)
    {
        DeviceLlmSettings normalizedFirst = _owner.NormalizeLlm(first);
        DeviceLlmSettings normalizedSecond = _owner.NormalizeLlm(second);
        return normalizedFirst.Providers.SequenceEqual(normalizedSecond.Providers) &&
               normalizedFirst with { Providers = normalizedSecond.Providers } == normalizedSecond;
    }

    private void RefreshDirtyState()
    {
        _isDirty = !SettingsEqual(_current, _persisted) ||
                   Providers.Any(row => row.HasPendingApiKey);
        if (!_isDirty && SaveState is SettingsSaveState.Dirty or SettingsSaveState.Failed)
        {
            LastError = null;
            SaveState = SettingsSaveState.Clean;
            Status = "无未保存的更改";
        }
        else if (_isDirty && SaveState == SettingsSaveState.Saved)
        {
            SaveState = SettingsSaveState.Dirty;
            Status = "有未保存的更改";
        }

        Raise(nameof(IsDirty));
        Raise(nameof(CanSave));
    }

    partial void OnChatModelChanged(string value)
    {
        if (IsWaitingForDraftSync())
        {
            return;
        }

        _current = _current with { ChatModel = value ?? "" };
        MarkDirty("有未保存的更改");
        Raise(nameof(SelectedChatModel));
        RebuildTranslationModelOptions();
    }

    partial void OnOcrModelChanged(string value)
    {
        if (IsWaitingForDraftSync())
        {
            return;
        }

        _current = _current with { OcrModel = value ?? "" };
        MarkDirty("有未保存的更改");
    }

    // ---- Translation change handlers ----

    partial void OnTranslationTargetLanguageChanged(string value)
    {
        if (!TranslationLanguageOptions.Any(language =>
                string.Equals(language.Code, value, StringComparison.OrdinalIgnoreCase)))
        {
            TranslationLanguageOptions.Add(new TranslationLanguageOption(value, value));
        }

        Raise(nameof(SelectedTranslationLanguage));
        if (IsWaitingForDraftSync())
        {
            return;
        }

        TranslationTargetLanguageError = DescribeTargetLanguageProblem(value);
        if (TranslationTargetLanguageError is null)
        {
            _current = _current with
            {
                Translation = _current.Translation with { TargetLanguage = value.Trim() }
            };
        }

        OnTranslationEdited();
    }

    partial void OnTranslationBatchSizeTextChanged(string value)
    {
        if (IsWaitingForDraftSync())
        {
            return;
        }

        ApplyTranslationNumber(value, TranslationSettings.MinBatchSize, TranslationSettings.MaxBatchSize,
            $"批量大小需为 {TranslationSettings.MinBatchSize}–{TranslationSettings.MaxBatchSize} 的整数。",
            error => TranslationBatchSizeError = error,
            parsed => _current = _current with
            {
                Translation = _current.Translation with { BatchSize = parsed }
            });
        OnTranslationEdited();
    }

    partial void OnTranslationMaxBatchCharactersTextChanged(string value)
    {
        if (IsWaitingForDraftSync())
        {
            return;
        }

        ApplyTranslationNumber(value, TranslationSettings.MinMaxBatchCharacters,
            TranslationSettings.MaxMaxBatchCharacters,
            $"单请求最大字符需为 {TranslationSettings.MinMaxBatchCharacters}–" +
            $"{TranslationSettings.MaxMaxBatchCharacters} 的整数。",
            error => TranslationMaxBatchCharactersError = error,
            parsed => _current = _current with
            {
                Translation = _current.Translation with { MaxBatchCharacters = parsed }
            });
        OnTranslationEdited();
    }

    partial void OnTranslationMaxBatchTokensTextChanged(string value)
    {
        if (IsWaitingForDraftSync())
        {
            return;
        }

        TranslationMaxBatchTokensError = DescribeMaxBatchTokensProblem(value);
        if (TranslationMaxBatchTokensError is null)
        {
            int? tokens = value.Trim().Length == 0
                ? null
                : int.Parse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture);
            _current = _current with
            {
                Translation = _current.Translation with { MaxBatchTokens = tokens }
            };
        }

        OnTranslationEdited();
    }

    partial void OnTranslationConcurrencyTextChanged(string value)
    {
        if (IsWaitingForDraftSync())
        {
            return;
        }

        ApplyTranslationNumber(value, TranslationSettings.MinConcurrency, TranslationSettings.MaxConcurrency,
            $"并发数需为 {TranslationSettings.MinConcurrency}–{TranslationSettings.MaxConcurrency} 的整数。",
            error => TranslationConcurrencyError = error,
            parsed => _current = _current with
            {
                Translation = _current.Translation with { Concurrency = parsed }
            });
        OnTranslationEdited();
    }

    partial void OnTranslationRequestIntervalSecondsTextChanged(string value)
    {
        if (IsWaitingForDraftSync())
        {
            return;
        }

        ApplyTranslationNumber(value, _owner.LlmValidationBounds.MinRequestIntervalSeconds,
            _owner.LlmValidationBounds.MaxRequestIntervalSeconds,
            $"请求间隔需为 {_owner.LlmValidationBounds.MinRequestIntervalSeconds}–" +
            $"{_owner.LlmValidationBounds.MaxRequestIntervalSeconds} 秒的整数。",
            error => TranslationRequestIntervalSecondsError = error,
            parsed => _current = _current with
            {
                Translation = _current.Translation with { RequestIntervalSeconds = parsed }
            });
        OnTranslationEdited();
    }

    partial void OnTranslationRequestTimeoutSecondsTextChanged(string value)
    {
        if (IsWaitingForDraftSync())
        {
            return;
        }

        ApplyTranslationNumber(value, _owner.LlmValidationBounds.MinRequestTimeoutSeconds,
            _owner.LlmValidationBounds.MaxRequestTimeoutSeconds,
            $"超时需为 {_owner.LlmValidationBounds.MinRequestTimeoutSeconds}–" +
            $"{_owner.LlmValidationBounds.MaxRequestTimeoutSeconds} 秒的整数。",
            error => TranslationRequestTimeoutSecondsError = error,
            parsed => _current = _current with
            {
                Translation = _current.Translation with { RequestTimeoutSeconds = parsed }
            });
        OnTranslationEdited();
    }

    partial void OnTranslationMaxRetriesTextChanged(string value)
    {
        if (IsWaitingForDraftSync())
        {
            return;
        }

        ApplyTranslationNumber(value, TranslationSettings.MinMaxRetries, TranslationSettings.MaxMaxRetries,
            $"重试次数需为 {TranslationSettings.MinMaxRetries}–{TranslationSettings.MaxMaxRetries} 的整数。",
            error => TranslationMaxRetriesError = error,
            parsed => _current = _current with
            {
                Translation = _current.Translation with { MaxRetries = parsed }
            });
        OnTranslationEdited();
    }

    partial void OnTranslationWindowRadiusTextChanged(string value)
    {
        if (IsWaitingForDraftSync())
        {
            return;
        }

        ApplyTranslationNumber(value, TranslationSettings.MinWindowRadius, TranslationSettings.MaxWindowRadius,
            $"上下文窗口半径需为 {TranslationSettings.MinWindowRadius}–{TranslationSettings.MaxWindowRadius} 的整数。",
            error => TranslationWindowRadiusError = error,
            parsed => _current = _current with
            {
                Translation = _current.Translation with { WindowRadius = parsed }
            });
        OnTranslationEdited();
    }

    partial void OnTranslationBackfillPreviousWindowTranslationChanged(bool value)
    {
        if (IsWaitingForDraftSync())
        {
            return;
        }

        _current = _current with
        {
            Translation = _current.Translation with { BackfillPreviousWindowTranslation = value }
        };
        OnTranslationEdited();
    }

    partial void OnTranslationProviderIdChanged(string value)
    {
        bool isUserEdit = !IsWaitingForDraftSync();
        if (isUserEdit)
        {
            // A model id belongs to the provider it was typed for; switching provider falls back to
            // "follow the default model" instead of silently carrying an unusable id over.
            if (!string.IsNullOrEmpty(TranslationModel))
            {
                TranslationModel = "";
            }

            _current = _current with
            {
                Translation = _current.Translation with
                {
                    ProviderId = string.IsNullOrWhiteSpace(value) ? null : value.Trim()
                }
            };
        }

        RebuildTranslationModelOptions();
        Raise(nameof(SelectedTranslationProvider));
        if (isUserEdit)
        {
            OnTranslationEdited();
        }
    }

    partial void OnTranslationModelChanged(string value)
    {
        if (IsWaitingForDraftSync())
        {
            return;
        }

        _current = _current with
        {
            Translation = _current.Translation with { Model = value ?? "" }
        };
        OnTranslationEdited();
    }
}

/// <summary>One catalog provider row of the LLM form. The shape is identical for every provider; the extra
/// fields are driven by <see cref="DeviceLlmProvider.RequiresSubscription"/> and
/// <see cref="DeviceLlmProvider.RequiresDeployment"/> rather than by a provider id.</summary>
public sealed partial class LlmProviderSettingsRowViewModel : ViewModelBase
{
    private readonly Action<LlmProviderSettingsRowViewModel> _onChanged;
    private readonly Func<LlmProviderSettingsRowViewModel, Task> _onRemoveApiKey;
    private readonly Func<LlmProviderSettingsRowViewModel, string, CancellationToken, Task> _onSubscriptionAction;

    private bool _syncingDraft;
    private bool _hasCredential;
    private string _storedApiKey = "";

    internal LlmProviderSettingsRowViewModel(DeviceLlmProvider entry,
        Action<LlmProviderSettingsRowViewModel> onChanged,
        Func<LlmProviderSettingsRowViewModel, Task> onRemoveApiKey,
        Func<LlmProviderSettingsRowViewModel, string, CancellationToken, Task> onSubscriptionAction)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(onChanged);
        ArgumentNullException.ThrowIfNull(onRemoveApiKey);

        Entry = entry;
        _onChanged = onChanged;
        _onRemoveApiKey = onRemoveApiKey;
        _onSubscriptionAction = onSubscriptionAction;
        RemoveApiKeyCommand = new AsyncCommand(() => _onRemoveApiKey(this));
        LoginSubscriptionCommand = new AsyncCommand(ct => _onSubscriptionAction(this, "login", ct));
        RefreshSubscriptionModelsCommand = new AsyncCommand(ct => _onSubscriptionAction(this, "refresh", ct));
        LogoutSubscriptionCommand = new AsyncCommand(ct => _onSubscriptionAction(this, "logout", ct));
        CancelSubscriptionLoginCommand = new ToolkitRelayCommand(LoginSubscriptionCommand.Cancel);
        LoginSubscriptionCommand.PropertyChanged += (_, _) => Raise(nameof(IsSubscriptionBusy));
        RefreshSubscriptionModelsCommand.PropertyChanged += (_, _) => Raise(nameof(IsSubscriptionBusy));
        LogoutSubscriptionCommand.PropertyChanged += (_, _) => Raise(nameof(IsSubscriptionBusy));
        SubscriptionModels.CollectionChanged += (_, _) => Raise(nameof(SelectedSubscriptionModel));
        if (LlmSubscriptionCatalog.Find(entry.ProviderId) is { } subscription)
        {
            AuthenticationOptions.Add(new LlmSelectionOption(LlmAuthenticationModes.Subscription,
                subscription.DisplayName));
        }
        else
        {
            AuthenticationOptions.Add(new LlmSelectionOption(LlmAuthenticationModes.ApiKey, "API key"));
        }
    }

    public DeviceLlmProvider Entry { get; }

    [ExcludeFromDerivedGeneration] public string ProviderId => Entry.ProviderId;

    [ExcludeFromDerivedGeneration] public string DisplayName => Entry.DisplayName;

    /// <summary>The catalog default endpoint, shown as the field default; empty means the vendor default.</summary>
    [ExcludeFromDerivedGeneration]
    public string DefaultBaseUrl => Entry.DefaultBaseUrl;

    /// <summary>True when the catalog entry cannot be called without an explicit endpoint.</summary>
    [ExcludeFromDerivedGeneration]
    public bool RequiresBaseUrl => Entry.RequiresBaseUrl;

    /// <summary>Azure OpenAI: subscription, deployment and api-version fields are shown for this row only.</summary>
    [ExcludeFromDerivedGeneration]
    public bool IsAzure => Entry.IsAzure;

    [ExcludeFromDerivedGeneration] public bool IsAzureSubscriptionRequired => Entry.RequiresSubscription;

    [ExcludeFromDerivedGeneration] public bool IsAzureDeploymentRequired => Entry.RequiresDeployment;

    [ExcludeFromDerivedGeneration]
    public string ModelWatermark => string.IsNullOrWhiteSpace(Entry.DefaultBaseUrl) ? "模型名称" : "模型名称（可选）";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedSubscriptionModel))]
    public partial string Model { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSubscription))]
    [NotifyPropertyChangedFor(nameof(CredentialStatusText))]
    [NotifyPropertyChangedFor(nameof(SelectedAuthenticationOption))]
    public partial string AuthenticationMode { get; set; } = LlmAuthenticationModes.ApiKey;

    [ExcludeFromDerivedGeneration]
    public LlmSelectionOption? SelectedAuthenticationOption
    {
        get => AuthenticationOptions.FirstOrDefault(option => option.ProviderId == AuthenticationMode);
        set
        {
            if (value is not null && AuthenticationOptions.Contains(value))
            {
                AuthenticationMode = value.ProviderId;
            }
        }
    }

    [ExcludeFromDerivedGeneration]
    public string? SelectedSubscriptionModel
    {
        get => IsSubscription && SubscriptionModels.Contains(Model) ? Model : null;
        set
        {
            if (IsSubscription && value is not null && SubscriptionModels.Contains(value))
            {
                Model = value;
            }
        }
    }

    [ExcludeFromDerivedGeneration]
    public bool SupportsSubscription => LlmSubscriptionCatalog.Find(ProviderId) is not null;

    [ExcludeFromDerivedGeneration]
    public bool IsSubscription => AuthenticationMode == LlmAuthenticationModes.Subscription;

    [ExcludeFromDerivedGeneration]
    public bool IsSubscriptionBusy => LoginSubscriptionCommand.IsRunning ||
                                      RefreshSubscriptionModelsCommand.IsRunning || LogoutSubscriptionCommand.IsRunning;

    [ExcludeFromDerivedGeneration] public ObservableCollection<LlmSelectionOption> AuthenticationOptions { get; } = [];
    [ExcludeFromDerivedGeneration] public ObservableCollection<string> SubscriptionModels { get; } = [];
    [ObservableProperty] public partial string SubscriptionStatusText { get; set; } = "尚未登录订阅";

    public AsyncCommand LoginSubscriptionCommand { get; }
    public AsyncCommand RefreshSubscriptionModelsCommand { get; }
    public AsyncCommand LogoutSubscriptionCommand { get; }
    public ToolkitRelayCommand CancelSubscriptionLoginCommand { get; }

    [ObservableProperty] public partial string BaseUrl { get; set; } = "";

    /// <summary>Masked input containing the saved API key or a replacement draft.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CredentialStatusText))]
    public partial string ApiKeyInput { get; set; } = "";

    [ObservableProperty] public partial string Subscription { get; set; } = "";

    [ObservableProperty] public partial string Deployment { get; set; } = "";

    [ObservableProperty] public partial string ApiVersion { get; set; } = "";

    [ExcludeFromDerivedGeneration] public DeviceLlmProviderReadiness? Readiness { get; private set; }

    /// <summary>True when a credential for this provider exists in the credential store.</summary>
    [ExcludeFromDerivedGeneration]
    public bool HasCredential => _hasCredential;

    [ExcludeFromDerivedGeneration] public string ApiKeyPlaceholder => "输入后保存写入本机凭据存储";

    [ExcludeFromDerivedGeneration]
    internal bool HasPendingApiKey => !IsSubscription && !string.IsNullOrWhiteSpace(ApiKeyInput) &&
                                      !string.Equals(ApiKeyInput.Trim(), _storedApiKey, StringComparison.Ordinal);

    /// <summary>The only credential information the form ever shows: configured or not, never the secret.</summary>
    [ExcludeFromDerivedGeneration]
    public string CredentialStatusText => IsSubscription
        ? _hasCredential ? "已登录订阅" : "尚未登录订阅"
        : HasPendingApiKey
            ? "保存后更新 API key"
            : _hasCredential
                ? "已配置 API key"
                : "未配置 API key";

    [ExcludeFromDerivedGeneration] public string DiagnosticText => Readiness?.Diagnostic ?? "";

    public AsyncCommand RemoveApiKeyCommand { get; }

    public AsyncCommand RemoveConnectionCommand { get; internal set; } = null!;

    internal DeviceLlmProviderSettings ToSettings()
    {
        return new DeviceLlmProviderSettings(ProviderId, DisplayName, BaseUrl.Trim(), Model.Trim(),
            Subscription.Trim(), Deployment.Trim(), ApiVersion.Trim(), AuthenticationMode)
        {
            IsAdded = IsAdded
        };
    }

    internal bool IsAdded { get; set; }

    internal void SyncFromSettings(DeviceLlmProviderSettings settings)
    {
        _syncingDraft = true;
        try
        {
            IsAdded = settings.IsAdded;
            Model = settings.Model;
            BaseUrl = settings.BaseUrl;
            ApiKeyInput = _storedApiKey;
            Subscription = settings.Subscription;
            Deployment = settings.Deployment;
            ApiVersion = settings.ApiVersion;
            AuthenticationMode = settings.AuthenticationMode;
        }
        finally
        {
            _syncingDraft = false;
        }
    }

    internal void ApplyReadiness(DeviceLlmProviderReadiness? readiness)
    {
        Readiness = readiness;
        _hasCredential = readiness?.HasCredential ?? false;
        Raise(nameof(Readiness));
        Raise(nameof(HasCredential));
        Raise(nameof(ApiKeyPlaceholder));
        Raise(nameof(CredentialStatusText));
        Raise(nameof(DiagnosticText));
    }

    internal void LoadStoredSecret(string secret)
    {
        bool hasPendingEdit = HasPendingApiKey;
        _storedApiKey = secret;
        _syncingDraft = true;
        try
        {
            if (!hasPendingEdit)
            {
                ApiKeyInput = secret;
            }
        }
        finally
        {
            _syncingDraft = false;
        }

        Raise(nameof(CredentialStatusText));
    }

    internal void AcceptStoredSecret(string storedSecret)
    {
        _syncingDraft = true;
        try
        {
            _storedApiKey = storedSecret;
            if (ApiKeyInput.Trim() == storedSecret)
            {
                ApiKeyInput = storedSecret;
            }
        }
        finally
        {
            _syncingDraft = false;
        }

        _hasCredential = true;
        Raise(nameof(HasCredential));
        Raise(nameof(ApiKeyPlaceholder));
        Raise(nameof(CredentialStatusText));
    }

    internal void MarkCredentialRemoved()
    {
        _hasCredential = false;
        _storedApiKey = "";
        ApiKeyInput = "";
        Raise(nameof(HasCredential));
        Raise(nameof(ApiKeyPlaceholder));
        Raise(nameof(CredentialStatusText));
    }

    partial void OnModelChanged(string value)
    {
        NotifyDraftChanged();
    }

    partial void OnAuthenticationModeChanged(string value)
    {
        if (_syncingDraft)
        {
            return;
        }

        ApiKeyInput = "";
        Model = "";
        ApplyReadiness(null);
        SubscriptionModels.Clear();
        NotifyDraftChanged();
    }

    partial void OnBaseUrlChanged(string value)
    {
        NotifyDraftChanged();
    }

    partial void OnApiKeyInputChanged(string value)
    {
        NotifyDraftChanged();
    }

    partial void OnSubscriptionChanged(string value)
    {
        NotifyDraftChanged();
    }

    partial void OnDeploymentChanged(string value)
    {
        NotifyDraftChanged();
    }

    partial void OnApiVersionChanged(string value)
    {
        NotifyDraftChanged();
    }

    private void NotifyDraftChanged()
    {
        if (_syncingDraft)
        {
            return;
        }

        _onChanged(this);
    }
}

/// <summary>Provider choice for the chat/OCR default selectors.</summary>
public sealed class LlmSelectionOption
{
    public LlmSelectionOption(string providerId, string displayName)
    {
        ProviderId = providerId;
        DisplayName = displayName;
    }

    public string ProviderId { get; }

    public string DisplayName { get; }
}

public sealed record TranslationLanguageOption(string Code, string DisplayName);
