using System.Collections.ObjectModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Bibliography.MetadataLookup;
using Patchouli.Core.Csl;
using Patchouli.Core.Documents;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Core.Translation;
using System.Collections.Specialized;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Host.Composition;
using Patchouli.UI;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Core;
using Patchouli.UI.ViewModels.Dialogs;
using Patchouli.UseCases;
using Patchouli.UseCases.ItemRead;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.UI.ViewModels.Editor;

public sealed record CreatorRoleOption(string Key, string Label);

public sealed partial class CreatorItemViewModel : ViewModelBase
{
    [ObservableProperty] private string _role = ItemCreatorRoles.Author;

    [ObservableProperty] private string _family = "";

    [ObservableProperty] private string _given = "";

    [ObservableProperty] private string _literal = "";

    [ObservableProperty] private string _suffix = "";

    [ObservableProperty] private string _particles = "";

    [ObservableProperty] private string _name = "";

    [ObservableProperty] private bool _isLiteral;

    [ObservableProperty] private bool _isExpanded;

    private bool _isApplyingName;

    partial void OnRoleChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedRole));
    }

    partial void OnLiteralChanged(string value)
    {
        if (_isApplyingName)
        {
            return;
        }

        bool isLit = !string.IsNullOrWhiteSpace(value);
        if (isLit)
        {
            _isApplyingName = true;
            try
            {
                IsLiteral = true;
                Name = value;
                Family = "";
                Given = "";
            }
            finally
            {
                _isApplyingName = false;
            }
        }
        else
        {
            IsLiteral = false;
        }
    }

    partial void OnNameChanged(string value)
    {
        if (_isApplyingName)
        {
            return;
        }

        ApplyNameParts();
    }

    partial void OnIsLiteralChanged(bool value)
    {
        OnPropertyChanged(nameof(IsPersonalName));
        if (_isApplyingName)
        {
            return;
        }

        ApplyNameParts();
    }

    public bool IsPersonalName => !IsLiteral;

    [ObservableProperty] private IReadOnlyList<CreatorRoleOption> _availableRoles = DefaultRoleOptions();

    partial void OnAvailableRolesChanged(IReadOnlyList<CreatorRoleOption> value)
    {
        OnPropertyChanged(nameof(SelectedRole));
    }

    /// <summary>ComboBox selection wrapper around the English <see cref="Role" /> key.</summary>
    public CreatorRoleOption SelectedRole
    {
        get => AvailableRoles.FirstOrDefault(option => option.Key == Role)
               ?? new CreatorRoleOption(Role, ItemCreatorRoles.DisplayLabelFor(Role));
        set
        {
            if (value is not null)
            {
                Role = value.Key;
            }
        }
    }

    public static IReadOnlyList<CreatorRoleOption> DefaultRoleOptions()
    {
        return ItemCreatorRoles.DisplayLabels
            .Select(pair => new CreatorRoleOption(pair.Key, pair.Value))
            .ToArray();
    }

    public AsyncCommand RemoveCommand { get; }
    public RelayCommand ToggleDetailsCommand { get; }

    public CreatorItemViewModel(Action<CreatorItemViewModel> onRemove)
    {
        RemoveCommand = new AsyncCommand(() =>
        {
            onRemove(this);
            return Task.CompletedTask;
        });
        ToggleDetailsCommand = new RelayCommand(_ => IsExpanded = !IsExpanded);
    }

    public void LoadFrom(ItemCreator creator)
    {
        _isApplyingName = true;
        try
        {
            Role = creator.Role;
            Family = creator.Family ?? "";
            Given = creator.Given ?? "";
            Literal = creator.Literal ?? "";
            Suffix = creator.Suffix ?? "";
            Particles = creator.Particles ?? "";
            IsLiteral = !string.IsNullOrWhiteSpace(Literal);
            Name = creator.DisplayName;
        }
        finally
        {
            _isApplyingName = false;
        }
    }

    private void ApplyNameParts()
    {
        ItemCreatorNameParts parts = ItemCreatorNameParser.Parse(
            Name,
            IsLiteral ? ItemCreatorNameMode.Literal : ItemCreatorNameMode.Personal);
        _isApplyingName = true;
        try
        {
            Family = parts.Family ?? "";
            Given = parts.Given ?? "";
            Literal = parts.Literal ?? "";
            Suffix = parts.Suffix ?? "";
            Particles = parts.Particles ?? "";
        }
        finally
        {
            _isApplyingName = false;
        }
    }
}

public sealed class LinkedDocumentInstanceItemViewModel : ViewModelBase
{
    public LinkedDocumentInstanceItemViewModel(
        DocumentInstance document,
        string displayName,
        Func<DocumentInstanceId, Task> setPrimary,
        Func<DocumentInstanceId, Task> remove,
        bool isPrimaryStaged = false)
    {
        DocumentInstanceId = document.DocumentInstanceId;
        DisplayName = displayName;
        InstanceType = document.InstanceType;
        IsPrimaryStaged = isPrimaryStaged;
        Status = isPrimaryStaged ? "将设为主要文件（保存题录后生效）" : document.Status;
        IsPrimary = document.IsPrimary;
        SetPrimaryCommand = new AsyncCommand(() => setPrimary(DocumentInstanceId));
        RemoveCommand = new AsyncCommand(() => remove(DocumentInstanceId));
        // The button deletes the document instance payload on save, not just the link.
        RemoveLabel = "删除文档";
    }

    /// <summary>A staged file registration shown in the linked-files card until the item is saved.</summary>
    private LinkedDocumentInstanceItemViewModel(string pendingPath, Func<string, Task> cancelPending)
    {
        DisplayName = Path.GetFileName(pendingPath);
        InstanceType = "";
        Status = "保存题录时注册";
        IsPendingRegistration = true;
        SetPrimaryCommand = new AsyncCommand(() => Task.CompletedTask);
        RemoveCommand = new AsyncCommand(() => cancelPending(pendingPath));
        RemoveLabel = "取消";
    }

    public static LinkedDocumentInstanceItemViewModel PendingRegistration(string path, Func<string, Task> cancelPending)
    {
        return new LinkedDocumentInstanceItemViewModel(path, cancelPending);
    }

    public DocumentInstanceId DocumentInstanceId { get; }
    public string DisplayName { get; }
    public string InstanceType { get; }
    public string Status { get; }
    public bool IsPrimary { get; }
    public bool IsPrimaryStaged { get; }
    public bool IsPendingRegistration { get; }
    public bool CanSetPrimary => !IsPrimary && !IsPrimaryStaged && !IsPendingRegistration;
    public AsyncCommand SetPrimaryCommand { get; }
    public AsyncCommand RemoveCommand { get; }
    public string RemoveLabel { get; }
}

public sealed partial class IdentifierItemViewModel : ViewModelBase
{
    private readonly string _pendingScheme = "";

    [ObservableProperty] private bool _isBusy;

    [ObservableProperty] private string _status = "";

    public IdentifierItemViewModel(
        ItemIdentifier identifier,
        bool canLookup,
        Func<IdentifierItemViewModel, Task> lookup,
        Func<IdentifierItemViewModel, Task> remove)
    {
        ItemIdentifier = identifier;
        DisplayText = Format(identifier.Scheme, identifier.Value, identifier.Note);
        CanLookup = canLookup;
        LookupCommand = new AsyncCommand(() => lookup(this));
        RemoveCommand = new AsyncCommand(() => remove(this));
    }

    public IdentifierItemViewModel(ItemIdentifierInput identifier)
    {
        _pendingScheme = identifier.Scheme;
        DisplayText = $"{Format(identifier.Scheme, identifier.Value, identifier.Note)}（保存题录时写入）";
        CanLookup = false;
        LookupCommand = new AsyncCommand(() => Task.CompletedTask);
        RemoveCommand = new AsyncCommand(() => Task.CompletedTask);
    }

    public ItemIdentifier? ItemIdentifier { get; }
    public string DisplayText { get; }

    [ExcludeFromDerivedGeneration] public string Scheme => ItemIdentifier?.Scheme ?? _pendingScheme;

    [ExcludeFromDerivedGeneration] public bool IsPending => ItemIdentifier is null;

    public bool CanLookup { get; }
    public bool ShowLookup => CanLookup && !IsBusy;
    public bool ShowRemove => ItemIdentifier is not null && !IsBusy;

    public bool HasStatus => Status.Length > 0;
    public AsyncCommand LookupCommand { get; }
    public AsyncCommand RemoveCommand { get; }

    private static string Format(string scheme, string value, string? note)
    {
        return string.IsNullOrWhiteSpace(note)
            ? $"{scheme}: {value}"
            : $"{scheme}: {value} ({note})";
    }
}

public sealed class IdentifierSchemeShortcutViewModel
{
    public IdentifierSchemeShortcutViewModel(string scheme, string displayName, Action<string> select)
    {
        Scheme = scheme;
        DisplayName = displayName;
        SelectCommand = new RelayCommand(_ => select(scheme));
    }

    public string Scheme { get; }
    public string DisplayName { get; }
    public RelayCommand SelectCommand { get; }
}

public sealed record ExtraCslVariableOption(string Key, string Label, bool IsMultiline);

public sealed record ItemTypeOption(string Key, string DisplayName);

public sealed class EditorTagViewModel
{
    public EditorTagViewModel(string name, Action<EditorTagViewModel> remove)
    {
        Name = name;
        RemoveCommand = new RelayCommand(_ => remove(this));
    }

    public string Name { get; }
    public RelayCommand RemoveCommand { get; }
}

public enum ItemEditorSection
{
    BasicInformation,
    ExtendedInformation,
    Identifiers,
    Files,
    BibliographyAndNotes
}

/// <summary>Low-frequency standard CSL variables offered by the structured extra-CSL editor. All values
/// are plain text; variables with dedicated storage (URL, call-number, DOI/ISBN/ISSN, title, …) are excluded.</summary>
public static class ExtraCslVariableCatalog
{
    public static readonly IReadOnlyList<ExtraCslVariableOption> Options =
    [
        new("archive", "档案馆", false),
        new("archive_location", "档案位置", false),
        new("archive-place", "档案地点", false),
        new("archive_collection", "档案集合", false),
        new("authority", "发布机构", false),
        new("jurisdiction", "司法辖区", false),
        new("division", "部门/分部", false),
        new("event-title", "会议名称", false),
        new("event-place", "会议地点", false),
        new("medium", "介质", false),
        new("dimensions", "尺寸", false),
        new("scale", "比例尺", false),
        new("license", "许可", false),
        new("section", "章节", false),
        new("number-of-volumes", "卷数", false),
        new("references", "参考文献", true),
        new("reviewed-title", "被评作品标题", false),
        new("reviewed-genre", "被评作品体裁", false),
        new("number-of-pages", "总页数", false),
        new("original-title", "原题名", false),
        new("original-publisher", "原出版社", false),
        new("original-publisher-place", "原出版地", false),
        new("howpublished", "出版方式", false),
        new("eprint", "预印本编号", false),
        new("eprinttype", "预印本平台", false),
        new("eprintclass", "预印本分类", false)
    ];

    public static ExtraCslVariableOption? Find(string key)
    {
        return Options.FirstOrDefault(option => string.Equals(option.Key, key, StringComparison.Ordinal));
    }
}

public sealed partial class ExtraCslRowViewModel : ViewModelBase
{
    [ObservableProperty] private string _value = "";

    [ObservableProperty] private bool _isProjection;

    public ExtraCslRowViewModel(string key, string label, bool isMultiline, Action<ExtraCslRowViewModel> remove)
    {
        Key = key;
        Label = label;
        IsMultiline = isMultiline;
        RemoveCommand = new AsyncCommand(() =>
        {
            remove(this);
            return Task.CompletedTask;
        });
    }

    /// <summary>The raw CSL variable name; unknown keys loaded from existing data keep their raw name as label.</summary>
    public string Key { get; }

    public string Label { get; }
    public bool IsMultiline { get; }
    public bool CanRemove => !IsProjection;

    /// <summary>Invoked after <see cref="Value" /> changes; syncs extra-CSL-backed form fields.</summary>
    public Action<ExtraCslRowViewModel>? ValueChanged { get; set; }

    partial void OnValueChanged(string value)
    {
        ValueChanged?.Invoke(this);
    }

    public AsyncCommand RemoveCommand { get; }
}

public sealed partial class ItemEditorViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly MainWindowViewModel _main;
    private readonly ILibraryItemWriteUseCases? _itemWriter;
    private bool _isConstructing = true;
    private bool _isLoading;
    private ItemId? _itemId;
    private ItemMetadata? _loadedItem;
    private IReadOnlyList<ItemIdentifier> _persistedIdentifiers = [];
    private readonly List<ItemIdentifierInput> _pendingIdentifiers = new();
    private readonly List<ItemIdentifier> _pendingIdentifierRemovals = new();
    private readonly List<string> _pendingFileRegistrations = new();
    private readonly List<DocumentInstanceId> _pendingDocumentRemovals = new();
    private DocumentInstanceId? _pendingPrimaryDocumentId;
    private readonly Dictionary<string, ItemIdentifierInput?> _projectionStaged = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _fieldValueCache = new(StringComparer.Ordinal);
    private readonly List<CreatorItemViewModel> _creatorCache = new();
    private readonly ObservableCollection<CreatorItemViewModel> _emptyCreators = new();
    private IReadOnlyList<CreatorRoleOption> _creatorRoleOptions = CreatorItemViewModel.DefaultRoleOptions();
    private bool _suppressProjectionSync;
    private bool _availableItemTypesLoaded;
    private bool _hasUnsavedChanges;
    private bool _collectionsDirty;
    private CompositeDisposable _fieldSubscriptions = new();
    private readonly Subject<Unit> _itemTypeRequests = new();
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private int _cslPreviewGeneration;
    private long _editGeneration;
    private long _identifierInputRevision;
    private AsyncOperationLifetime _operations = new();
    private HostServices? _boundServices;
    private ILibraryUseCases? _boundUseCases;
    private int _boundLibraryGeneration;
    private bool _editorDisposed;
    private bool _requiresReloadAfterSave;

    [ExcludeFromDerivedGeneration]
    private bool IsBoundLibraryCurrent => !_editorDisposed && (_boundUseCases is { } useCases
        ? _main.IsCurrentSnapshotUseCases(useCases, _boundLibraryGeneration)
        : _boundServices is null || _main.IsCurrentLibraryContext(_boundServices, _boundLibraryGeneration));

    private int _buildFieldsGeneration;

    /// <summary>Test seam over <see cref="MetadataLookupUiBridge" />; production code never overrides it.</summary>
    internal Func<HostServices, ItemId, ItemIdentifier, CancellationToken, Task<MetadataLookupOutcome>> LookupRunner =
        MetadataLookupUiBridge.LookupAsync;

    public ItemEditorViewModel(MainWindowViewModel main)
        : this(main, null, null)
    {
    }

    internal ItemEditorViewModel(
        MainWindowViewModel main,
        IScheduler? uiScheduler,
        IScheduler? timingScheduler,
        ILibraryItemWriteUseCases? itemWriter = null)
    {
        _isConstructing = true;
        _main = main;
        _itemWriter = itemWriter;
        NewCommand = new AsyncCommand(NewAsync);
        SaveCommand = new AsyncCommand(SaveAsync);
        DiscardCommand = new AsyncCommand(DiscardAsync);
        AddCreatorCommand = new AsyncCommand(AddCreatorAsync);
        AddIdentifierCommand = new AsyncCommand(AddIdentifierAsync);
        RegisterFileCommand = new AsyncCommand(RegisterFileAsync);
        ImportBiblatexFromClipboardCommand = new AsyncCommand(ImportBiblatexFromClipboardAsync);
        ImportBiblatexFromFileCommand = new AsyncCommand(ImportBiblatexFromFileAsync);
        AddExtraCslRowCommand = new AsyncCommand(AddExtraCslRow);
        AddTagCommand = new RelayCommand(_ => AddTag());
        ToggleTagEditorCommand = new RelayCommand(_ => IsTagEditorOpen = !IsTagEditorOpen);
        Register(Observable.FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                handler => Tags.CollectionChanged += handler,
                handler => Tags.CollectionChanged -= handler)
            .Subscribe(_ =>
            {
                Raise(nameof(HasNoTags));
                if (!_isLoading && !_isConstructing)
                {
                    MarkUnsaved();
                }
            }));

        ActiveNavSection = NavSections[0];
        RefreshExtraCslVariableChoices();
        BuildFields(null);

        IScheduler actualUiScheduler = uiScheduler ?? (SynchronizationContext.Current is { } syncContext
            ? new SynchronizationContextScheduler(syncContext)
            : ImmediateScheduler.Instance);
        IScheduler actualTimingScheduler = timingScheduler ?? TaskPoolScheduler.Default;

        Register(ReactiveUiFlow.SubscribeLatest(
            _itemTypeRequests,
            TimeSpan.Zero,
            actualTimingScheduler,
            actualUiScheduler,
            token => BuildFieldsAsync(token),
            ex => UnexpectedExceptions.Sink.Report(ex, "item-editor-build-fields")));

        Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => MoreFields.CollectionChanged += h,
                h => MoreFields.CollectionChanged -= h)
            .Select(_ => MoreFields.Any(field => !field.IsNoteLineEditor))
            .BindOutput(this, has => HasMoreFields = has, ImmediateScheduler.Instance, null, true,
                MoreFields.Any(field => !field.IsNoteLineEditor));

        Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => IdentifierSchemeShortcuts.CollectionChanged += h,
                h => IdentifierSchemeShortcuts.CollectionChanged -= h)
            .Select(_ => IdentifierSchemeShortcuts.Count > 0)
            .BindOutput(this, has => HasIdentifierSchemeShortcuts = has, ImmediateScheduler.Instance, null, true,
                IdentifierSchemeShortcuts.Count > 0);

        Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => DocumentCommits.CollectionChanged += h,
                h => DocumentCommits.CollectionChanged -= h)
            .Select(_ => DocumentCommits.Count > 0)
            .BindOutput(this, has => HasDocumentCommits = has, ImmediateScheduler.Instance, null, true,
                DocumentCommits.Count > 0);

        IObservable<Unit> collectionsChanged = Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => Collections.CollectionChanged += h,
                h => Collections.CollectionChanged -= h)
            .Select(_ => Unit.Default);

        collectionsChanged
            .Select(_ => Collections.Count > 0)
            .BindOutput(this, has => HasCollections = has, ImmediateScheduler.Instance, null, true,
                Collections.Count > 0);

        collectionsChanged
            .Select(_ => Collections.Count == 0)
            .BindOutput(this, no => NoCollections = no, ImmediateScheduler.Instance, null, true,
                Collections.Count == 0);

        _isConstructing = false;
    }

    /// <summary>Left-navigation sections; the page keeps a single view model so saving stays atomic.</summary>
    public ObservableCollection<NavCategoryViewModel> NavSections { get; } =
    [
        new("基本信息", "Pencil", ItemEditorSection.BasicInformation),
        new("扩展信息", "List", ItemEditorSection.ExtendedInformation),
        new("题录与笔记", "BookOpen", ItemEditorSection.BibliographyAndNotes),
        new("标签、集合与标识符", "Database", ItemEditorSection.Identifiers),
        new("文件关联", "FolderOpen", ItemEditorSection.Files)
    ];

    [ObservableProperty] public partial NavCategoryViewModel ActiveNavSection { get; set; } = null!;

    public bool IsBasicSectionActive => ActiveNavSection?.Content is ItemEditorSection.BasicInformation;
    public bool IsExtendedSectionActive => ActiveNavSection?.Content is ItemEditorSection.ExtendedInformation;
    public bool IsNotesSectionActive => ActiveNavSection?.Content is ItemEditorSection.BibliographyAndNotes;
    public bool IsIdentifiersSectionActive => ActiveNavSection?.Content is ItemEditorSection.Identifiers;
    public bool IsFilesSectionActive => ActiveNavSection?.Content is ItemEditorSection.Files;

    [ObservableProperty] public partial string ItemIdText { get; private set; } = "";

    public string Header => HasItem ? "编辑题录" : "新建题录";
    public bool HasItem => ItemIdText.Length > 0;

    [ObservableProperty] public partial bool IsSaving { get; private set; }

    internal long LoadedRevision { get; private set; }

    internal void SetLoadedRevisionForTesting(long revision)
    {
        LoadedRevision = revision;
    }

    /// <summary>
    /// Indicates whether the editor has unsaved changes. Used by the merge service guard to refuse
    /// merging items that are currently being edited.
    /// </summary>
    [ExcludeFromDerivedGeneration]
    public bool HasUnsavedChanges => _hasUnsavedChanges || HasPendingOperations();

    /// <summary>
    /// True when the loaded item has been merged into another item. In this state editing is disabled
    /// and a banner points to the target item. The three merged-state properties are hand-written
    /// mutable state notified through <see cref="RaiseAll"/> on every load/new path.
    /// </summary>
    public bool IsMergedSource { get; private set; }

    public string MergedIntoItemIdText { get; private set; } = "";
    public string MergedBannerText { get; private set; } = "";

    [ObservableProperty] public partial string ItemType { get; set; } = "book";

    partial void OnItemTypeChanged(string value)
    {
        SelectedItemTypeOption = AvailableItemTypes.FirstOrDefault(option => option.Key == value);
        Raise(nameof(IsExtendedSectionEmpty));
        if (!_editorDisposed && !_isConstructing && !_isLoading)
        {
            _itemTypeRequests.OnNext(Unit.Default);
            UpdateUnsavedCslPreviewState();
        }
    }

    public bool IsGeneralTypeWarningVisible => ItemType == "general";

    /// <summary>The structured extra-CSL editor is only offered for concrete (non-general) types.</summary>
    public bool IsExtraCslCardVisible => ItemType != "general";

    /// <summary>The 扩展信息 section has no content for the general type.</summary>
    [ExcludeFromDerivedGeneration]
    public bool IsExtendedSectionEmpty => !HasMoreFields && !IsExtraCslCardVisible;

    public ObservableCollection<ItemTypeOption> AvailableItemTypes { get; } = new();

    /// <summary>ComboBox selection wrapper; <see cref="ItemType" /> stays the English CSL key everywhere else.</summary>
    [ObservableProperty]
    public partial ItemTypeOption? SelectedItemTypeOption { get; set; }

    partial void OnSelectedItemTypeOptionChanged(ItemTypeOption? value)
    {
        if (value is not null && value.Key != ItemType)
        {
            ItemType = value.Key;
        }
    }

    public ObservableCollection<ItemFieldDescriptor> Fields { get; } = new();

    /// <summary>Additional fields shared by the extended-information and notes sections.</summary>
    public ObservableCollection<ItemFieldDescriptor> MoreFields { get; } = new();

    [ExcludeFromDerivedGeneration]
    public IReadOnlyList<ItemFieldDescriptor> ExtendedFields =>
        MoreFields.Where(descriptor => !descriptor.IsNoteLineEditor).ToArray();

    [ExcludeFromDerivedGeneration]
    public IReadOnlyList<ItemFieldDescriptor> NoteFields =>
        MoreFields.Where(descriptor => descriptor.IsNoteLineEditor).ToArray();

    [ObservableProperty] public partial bool HasMoreFields { get; private set; }

    partial void OnHasMoreFieldsChanged(bool value)
    {
        Raise(nameof(IsExtendedSectionEmpty));
    }

    public ObservableCollection<ExtraCslRowViewModel> ExtraCslRows { get; } = new();
    public ObservableCollection<ExtraCslVariableOption> AvailableExtraCslVariables { get; } = new();

    [ObservableProperty] public partial ExtraCslVariableOption? SelectedExtraCslVariable { get; set; }

    public bool CanAddExtraCslRow => SelectedExtraCslVariable is not null;
    public AsyncCommand AddExtraCslRowCommand { get; }

    public string Title
    {
        get => GetFieldValue("Title");
        set => SetFieldValue("Title", value);
    }

    public string PublicationTitle
    {
        get => GetFieldValue("PublicationTitle");
        set => SetFieldValue("PublicationTitle", value);
    }

    public string IssuedDate
    {
        get => GetFieldValue("IssuedDate");
        set => SetFieldValue("IssuedDate", value);
    }

    [ExcludeFromDerivedGeneration]
    public ObservableCollection<CreatorItemViewModel> Creators => GetCreatorField()?.Creators ?? _emptyCreators;

    [ObservableProperty] public partial string CslPreviewText { get; private set; } = "保存题录后可使用默认 CSL 样式预览。";

    [ObservableProperty] public partial bool HasCslPreviewWarning { get; private set; }

    private void BuildFields(CslItemTypeProfile? itemTypeProfile, bool preserveIdentifierInput = false)
    {
        _fieldSubscriptions.Dispose();
        _fieldSubscriptions = new CompositeDisposable();

        CacheCurrentFields();
        UpdateCreatorRoles(itemTypeProfile);

        Fields.Clear();
        MoreFields.Clear();
        UpdateIdentifierSchemeShortcuts(itemTypeProfile, preserveIdentifierInput);
        ItemEditorFieldSet profile = CslItemTypeProfileService.GetProfile(itemTypeProfile);

        foreach (ItemFieldDefinition def in profile.VisibleFields)
        {
            Fields.Add(CreateField(def));
        }

        foreach (ItemFieldDefinition def in profile.MoreFields)
        {
            MoreFields.Add(CreateField(def));
        }

        SynchronizeExtraCslProjectionRows();
        SyncProjectionFields();
        Raise(nameof(ExtendedFields));
        Raise(nameof(NoteFields));
        Raise(nameof(IsExtendedSectionEmpty));
        RaiseEditorFieldProxies();
    }

    private ItemFieldDescriptor CreateField(ItemFieldDefinition def)
    {
        ItemFieldDescriptor field = new(def.Key, def.Label, def.Type, def.IdentifierScheme, def.ExtraCslVariable);
        if (field.IsIdentifierBacked)
        {
            // The value of an identifier-backed projection field lives in the Identifiers
            // collection, not in the field-value cache; SyncProjectionFields populates it.
            field.ValueChanged = OnProjectionFieldValueChanged;
            field.LookupFromUrlCommand = new AsyncCommand(FetchMetadataFromUrlAsync);
            return field;
        }

        if (field.IsExtraCslBacked)
        {
            // The value of an extra-CSL-backed projection field lives in the ExtraCslRows
            // collection, not in the field-value cache; SyncProjectionFields populates it.
            field.ValueChanged = OnExtraCslFieldValueChanged;
            return field;
        }

        field.ValueChanged = (_, _) => MarkUnsaved();

        if (_fieldValueCache.TryGetValue(def.Key, out string? val))
        {
            field.Value = val;
        }

        if (def.Type == "CreatorList")
        {
            if (_creatorCache.Count > 0)
            {
                foreach (CreatorItemViewModel c in _creatorCache)
                {
                    field.Creators.Add(c);
                }
            }
            else if (field.Creators.Count == 0)
            {
                field.Creators.Add(CreateCreatorItem());
            }

            IDisposable creatorSub = Observable
                .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                    h => field.Creators.CollectionChanged += h,
                    h => field.Creators.CollectionChanged -= h)
                .Subscribe(_ => MarkUnsaved());
            _fieldSubscriptions.Add(creatorSub);

            field.AddCreatorCommand = new AsyncCommand(() =>
            {
                field.Creators.Add(CreateCreatorItem());
                return Task.CompletedTask;
            });
        }

        return field;
    }

    private async Task BuildFieldsAsync(CancellationToken cancellationToken = default)
    {
        using IDisposable? operation = _operations.TryEnter();
        if (operation is null || !IsBoundLibraryCurrent)
        {
            return;
        }

        int generation = Interlocked.Increment(ref _buildFieldsGeneration);
        string currentType = ItemType;
        long identifierRevision = _identifierInputRevision;

        await EnsureAvailableItemTypesAsync();
        if (cancellationToken.IsCancellationRequested || generation != Volatile.Read(ref _buildFieldsGeneration))
        {
            return;
        }

        CslItemTypeProfile? profile;
        if (_main.IsRemoteSession)
        {
            profile = RemoteItemTypeProfile(currentType);
        }
        else
        {
            HostServices profileServices = await _main.ServicesAsync();
            Result<CslItemTypeProfile> profileResult =
                await Task.Run(() => profileServices.ItemTypeProfiles.GetProfileAsync(currentType));
            profile = profileResult.IsSuccess ? profileResult.Value : null;
        }

        if (cancellationToken.IsCancellationRequested || generation != Volatile.Read(ref _buildFieldsGeneration))
        {
            return;
        }

        BuildFields(profile, identifierRevision != _identifierInputRevision);
    }

    private void UpdateIdentifierSchemeShortcuts(CslItemTypeProfile? profile, bool preserveIdentifierInput)
    {
        IdentifierSchemeShortcuts.Clear();
        foreach (string scheme in profile?.IdentifierSchemes
                                      .Where(static scheme => !string.IsNullOrWhiteSpace(scheme))
                                      .Select(static scheme => scheme.Trim().ToLowerInvariant())
                                      .Distinct(StringComparer.Ordinal)
                                  ?? [])
        {
            IdentifierSchemeShortcuts.Add(new IdentifierSchemeShortcutViewModel(
                scheme,
                CslItemTypeProfileService.GetIdentifierSchemeLabel(profile, scheme),
                SelectIdentifierScheme));
        }

        if (!preserveIdentifierInput && IdentifierSchemeShortcuts.Count > 0)
        {
            IdentifierScheme = IdentifierSchemeShortcuts[0].Scheme;
        }
    }

    private void SelectIdentifierScheme(string scheme)
    {
        IdentifierScheme = scheme;
    }

    private void CacheCurrentFields()
    {
        foreach (ItemFieldDescriptor field in Fields.Concat(MoreFields))
        {
            if (field.IsIdentifierBacked || field.IsExtraCslBacked)
            {
                continue;
            }

            _fieldValueCache[field.Key] = field.Value;
            if (field.Type == "CreatorList")
            {
                _creatorCache.Clear();
                _creatorCache.AddRange(field.Creators);
            }
        }
    }

    private bool HasPendingOperations()
    {
        return _pendingIdentifiers.Count > 0 ||
               _pendingIdentifierRemovals.Count > 0 ||
               _pendingFileRegistrations.Count > 0 ||
               _pendingDocumentRemovals.Count > 0 ||
               _projectionStaged.Count > 0 ||
               _pendingPrimaryDocumentId is not null;
    }

    private static async Task<string?> TryGetMergedIntoAsync(HostServices services, ItemId itemId)
    {
        Result<ItemLifecycleInfo> lifecycle = await Task.Run(() => services.Items.GetItemLifecycleAsync(itemId));
        return lifecycle.IsSuccess && lifecycle.Value.DeletedAt is null
            ? lifecycle.Value.MergedIntoItemId?.ToString()
            : null;
    }

    private void MarkUnsaved()
    {
        _editGeneration++;
        if (_hasUnsavedChanges)
        {
            return;
        }

        _hasUnsavedChanges = true;
        Raise(nameof(HasUnsavedChanges));
    }

    private void ResetUnsavedState()
    {
        _hasUnsavedChanges = false;
        _collectionsDirty = false;
        Raise(nameof(HasUnsavedChanges));
    }

    [ObservableProperty] public partial string Status { get; private set; } = "就绪";

    partial void OnStatusChanged(string value)
    {
        if (_isConstructing)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(value))
        {
            if (value.Contains("失败", StringComparison.Ordinal) || value.Contains("不能", StringComparison.Ordinal) ||
                value.Contains("无法", StringComparison.Ordinal))
            {
                _main.ReportError(value);
            }
            else
            {
                _main.Report(value);
            }
        }
    }

    public ObservableCollection<IdentifierItemViewModel> Identifiers { get; } = new();
    public ObservableCollection<IdentifierSchemeShortcutViewModel> IdentifierSchemeShortcuts { get; } = new();
    public ObservableCollection<LinkedDocumentInstanceItemViewModel> LinkedFiles { get; } = new();
    public ObservableCollection<DocumentCommitViewModel> DocumentCommits { get; } = new();
    public ObservableCollection<CollectionSelectionItemViewModel> Collections { get; } = new();
    public ObservableCollection<EditorTagViewModel> Tags { get; } = new();
    public bool HasNoTags => Tags.Count == 0;
    [ObservableProperty] public partial string NewTagName { get; set; } = "";
    [ObservableProperty] public partial bool IsTagEditorOpen { get; private set; }
    public RelayCommand AddTagCommand { get; }
    public RelayCommand ToggleTagEditorCommand { get; }

    private void AddTag()
    {
        string? name = TagNormalizer.Normalize(NewTagName);
        if (IsMergedSource || name is null)
        {
            return;
        }

        if (!Tags.Any(tag => string.Equals(tag.Name, name, StringComparison.Ordinal)))
        {
            Tags.Add(new EditorTagViewModel(name, RemoveTag));
        }

        NewTagName = "";
    }

    private void RemoveTag(EditorTagViewModel tag)
    {
        if (!IsMergedSource)
        {
            Tags.Remove(tag);
        }
    }

    [ObservableProperty] public partial bool HasIdentifierSchemeShortcuts { get; private set; }

    [ObservableProperty] public partial bool HasDocumentCommits { get; private set; }

    [ObservableProperty] public partial bool HasCollections { get; private set; }

    [ObservableProperty] public partial bool NoCollections { get; private set; } = true;

    [ObservableProperty] public partial LinkedDocumentInstanceItemViewModel? SelectedHistoryDocument { get; set; }

    partial void OnSelectedHistoryDocumentChanged(LinkedDocumentInstanceItemViewModel? value)
    {
        LoadDocumentCommitsAsync().Observe(nameof(ItemEditorViewModel), nameof(LoadDocumentCommitsAsync));
    }

    public AsyncCommand NewCommand { get; }
    public AsyncCommand SaveCommand { get; }
    public AsyncCommand DiscardCommand { get; }
    public AsyncCommand AddCreatorCommand { get; }
    public AsyncCommand AddIdentifierCommand { get; }
    public AsyncCommand RegisterFileCommand { get; }
    public AsyncCommand ImportBiblatexFromClipboardCommand { get; }
    public AsyncCommand ImportBiblatexFromFileCommand { get; }

    [ObservableProperty] public partial string FilePath { get; set; } = "";

    // Identifier specific bindings
    [ObservableProperty] public partial string IdentifierScheme { get; set; } = BuiltInIdentifierSchemes.DOI;

    partial void OnIdentifierSchemeChanged(string value)
    {
        _identifierInputRevision++;
    }

    partial void OnIdentifierValueChanged(string value)
    {
        _identifierInputRevision++;
    }

    [ObservableProperty] public partial string IdentifierValue { get; set; } = "";

    [ObservableProperty] public partial string IdentifierNote { get; set; } = "";

    public async Task NewAsync()
    {
        using IDisposable? operation = _operations.TryEnter();
        if (operation is null || _editorDisposed)
        {
            return;
        }

        if (_main.IsRemoteSession)
        {
            Status = "远程书库不能新建题录。";
            return;
        }

        await EnsureAvailableItemTypesAsync();
        _isLoading = true;
        long identifierRevision = _identifierInputRevision;
        Interlocked.Increment(ref _buildFieldsGeneration);
        try
        {
            LoadedRevision = 0;
            _itemId = null;
            ItemIdText = "";
            _loadedItem = null;
            _persistedIdentifiers = [];
            _requiresReloadAfterSave = false;
            _boundUseCases = null;
            IsMergedSource = false;
            MergedIntoItemIdText = "";
            MergedBannerText = "";
            _fieldValueCache.Clear();
            _creatorCache.Clear();
            _projectionStaged.Clear();
            Tags.Clear();
            NewTagName = "";
            IsTagEditorOpen = false;
            ItemType = "general";

            HostServices services = await _main.ServicesAsync();
            _boundServices = services;
            _boundLibraryGeneration = _main.LibraryGeneration;
            string itemType = ItemType;
            Result<CslItemTypeProfile> profileResult =
                await Task.Run(() => services.ItemTypeProfiles.GetProfileAsync(itemType));
            BuildFields(profileResult.IsSuccess ? profileResult.Value : null,
                identifierRevision != _identifierInputRevision);

            foreach (ItemFieldDescriptor f in Fields.Concat(MoreFields))
            {
                f.Value = "";
                if (f.Type == "CreatorList")
                {
                    f.Creators.Clear();
                    f.Creators.Add(CreateCreatorItem());
                }
            }

            Status = "就绪";
            Identifiers.Clear();
            _pendingIdentifiers.Clear();
            _pendingIdentifierRemovals.Clear();
            _pendingFileRegistrations.Clear();
            _pendingDocumentRemovals.Clear();
            _pendingPrimaryDocumentId = null;
            LinkedFiles.Clear();
            DocumentCommits.Clear();
            SelectedHistoryDocument = null;
            ExtraCslRows.Clear();
            RefreshExtraCslVariableChoices();
            UpdateUnsavedCslPreviewState();
            await RefreshCollectionsAsync(await _main.ServicesAsync());
            ResetUnsavedState();
            RaiseAll();
        }
        finally
        {
            _isLoading = false;
        }
    }

    private async Task DiscardAsync()
    {
        if (_itemId is null)
        {
            await NewAsync();
        }
        else
        {
            await LoadAsync(_itemId.Value.ToString());
        }

        Status = "已放弃未保存的更改";
    }

    public async Task LoadAsync(string itemId)
    {
        using IDisposable? operation = _operations.TryEnter();
        if (operation is null || _editorDisposed)
        {
            return;
        }

        // 串行化重入：库修订事件（线程池线程）与用户显式加载可能并发触发 LoadAsync，
        // 并发执行会在 ExtraCslRows 的 Clear 与枚举之间产生竞态。
        await _loadGate.WaitAsync();
        _isLoading = true;
        long identifierRevision = _identifierInputRevision;
        Interlocked.Increment(ref _buildFieldsGeneration);
        try
        {
            await EnsureAvailableItemTypesAsync();
            ItemId parsed = ItemId.Parse(itemId);
            if (_main.IsRemoteSession)
            {
                await LoadRemoteItemAsync(parsed, identifierRevision);
                return;
            }

            HostServices services = await _main.ServicesAsync();
            int libraryGeneration = _main.LibraryGeneration;
            _boundServices = services;
            _boundLibraryGeneration = libraryGeneration;
            _boundUseCases = null;
            (Result<long> currentRevision, Result<ItemMetadata> item) = await Task.Run(async () =>
                (await services.LibraryRevisions.GetCurrentRevisionAsync(), await services.Items.GetItemAsync(parsed)));
            if (_editorDisposed || !_main.IsCurrentLibraryContext(services, libraryGeneration))
            {
                return;
            }

            if (item.IsFailure)
            {
                string? mergedInto = await TryGetMergedIntoAsync(services, parsed);
                if (!_main.IsCurrentLibraryContext(services, libraryGeneration))
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(mergedInto))
                {
                    _itemId = parsed;
                    ItemIdText = parsed.ToString();
                    _loadedItem = null;
                    IsMergedSource = true;
                    MergedIntoItemIdText = mergedInto;
                    MergedBannerText = $"该题录已合并到 {mergedInto}。";
                    Status = MergedBannerText;
                    RaiseAll();
                    return;
                }

                LoadedRevision = 0;
                Status = item.ErrorMessage ?? "无法加载题录。";
                _main.Report(Status);
                return;
            }

            ApplyLoadedItemFields(item.Value);

            string itemType = ItemType;
            Result<CslItemTypeProfile> profileResult =
                await Task.Run(() => services.ItemTypeProfiles.GetProfileAsync(itemType));
            if (!_main.IsCurrentLibraryContext(services, libraryGeneration) || _itemId != parsed)
            {
                return;
            }

            Fields.Clear();
            MoreFields.Clear();
            BuildFields(profileResult.IsSuccess ? profileResult.Value : null,
                identifierRevision != _identifierInputRevision);

            Status = $"正在编辑：{item.Value.Title}";
            _pendingIdentifiers.Clear();
            _pendingIdentifierRemovals.Clear();
            _pendingFileRegistrations.Clear();
            _pendingDocumentRemovals.Clear();
            _pendingPrimaryDocumentId = null;
            _projectionStaged.Clear();

            await RefreshIdentifiersAsync();
            await RefreshLinkedFilesAsync();
            await RefreshDocumentCommitsAsync();
            await RefreshCslPreviewAsync();
            await RefreshCollectionsAsync(services);
            ResetUnsavedState();
            // Publish the watermark only after every field and related collection reflects it.
            // A concurrent revision refresh must not skip an editor that is still loading.
            LoadedRevision = currentRevision.IsSuccess ? currentRevision.Value : 0;
            RaiseAll();
        }
        finally
        {
            _isLoading = false;
            _loadGate.Release();
        }
    }

    private void ApplyLoadedItemFields(ItemMetadata item)
    {
        IsMergedSource = false;
        MergedIntoItemIdText = "";
        MergedBannerText = "";

        _itemId = item.ItemId;
        ItemIdText = item.ItemId.ToString();
        _loadedItem = item;
        _persistedIdentifiers = item.Identifiers;
        _requiresReloadAfterSave = false;
        ItemType = item.ItemType;
        Raise(nameof(ItemType));
        SelectedItemTypeOption = AvailableItemTypes.FirstOrDefault(option => option.Key == ItemType);

        _fieldValueCache.Clear();
        _creatorCache.Clear();
        _fieldValueCache["Title"] = item.Title;
        _fieldValueCache["Subtitle"] = item.Subtitle ?? "";
        _fieldValueCache["TitleShort"] = item.TitleShort ?? "";
        _fieldValueCache["IssuedDate"] = FormatDate(item.Dates, ItemDateRoles.Issued, item.Date);
        _fieldValueCache["AccessedDate"] = FormatDate(item.Dates, ItemDateRoles.Accessed, null);
        _fieldValueCache["OriginalDate"] = FormatDate(item.Dates, ItemDateRoles.OriginalDate, null);
        _fieldValueCache["EventDate"] = FormatDate(item.Dates, ItemDateRoles.EventDate, null);
        _fieldValueCache["SubmittedDate"] = FormatDate(item.Dates, ItemDateRoles.Submitted, null);
        _fieldValueCache["PublicationTitle"] = item.PublicationTitle ?? "";
        _fieldValueCache["ContainerTitleShort"] = item.ContainerTitleShort ?? "";
        _fieldValueCache["CollectionTitle"] = item.CollectionTitle ?? "";
        _fieldValueCache["Publisher"] = item.Publisher ?? "";
        _fieldValueCache["Place"] = item.Place ?? "";
        _fieldValueCache["Edition"] = item.Edition ?? "";
        _fieldValueCache["Genre"] = item.Genre ?? "";
        _fieldValueCache["Number"] = item.Number ?? "";
        _fieldValueCache["ChapterNumber"] = item.ChapterNumber ?? "";
        _fieldValueCache["Volume"] = item.Volume ?? "";
        _fieldValueCache["Version"] = item.Version ?? "";
        _fieldValueCache["Issue"] = item.Issue ?? "";
        _fieldValueCache["Pages"] = item.Pages ?? "";
        _fieldValueCache["Language"] = item.Language ?? "";
        _fieldValueCache["Status"] = item.Status ?? "";
        _fieldValueCache["Note"] = item.Note ?? "";
        _fieldValueCache["AbstractText"] = item.Abstract ?? "";
        LoadTags(item.TagsJson);
        LoadExtraCslRows(item.CustomFieldsJson);
        foreach (ItemCreator creator in item.Creators)
        {
            CreatorItemViewModel editableCreator = CreateCreatorItem();
            editableCreator.LoadFrom(creator);
            _creatorCache.Add(editableCreator);
        }
    }

    private async Task EnsureAvailableItemTypesAsync()
    {
        if (_availableItemTypesLoaded)
        {
            return;
        }

        if (_main.IsRemoteSession)
        {
            foreach ((string key, string name) in CslItemTypeDisplayNames.Names)
            {
                AvailableItemTypes.Add(new ItemTypeOption(key, name));
            }

            _availableItemTypesLoaded = true;
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result<IReadOnlyList<CslItemTypeProfile>> profiles =
            await Task.Run(() => services.ItemTypeProfiles.ListProfilesAsync());
        if (profiles.IsFailure)
        {
            Status = profiles.ErrorMessage ?? "无法加载文献类型。";
            return;
        }

        AvailableItemTypes.Clear();
        foreach (CslItemTypeProfile profile in profiles.Value
                     .OrderBy(profile => profile.ItemType == "general" ? 0 : 1)
                     .ThenBy(profile => profile.DisplayName, StringComparer.Ordinal))
        {
            AvailableItemTypes.Add(new ItemTypeOption(profile.ItemType, profile.DisplayName));
        }

        _availableItemTypesLoaded = true;
        Raise(nameof(AvailableItemTypes));
        SelectedItemTypeOption = AvailableItemTypes.FirstOrDefault(option => option.Key == ItemType);
    }

    private async Task LoadRemoteItemAsync(ItemId itemId, long identifierRevision)
    {
        int generation = _main.LibraryGeneration;
        ILibraryUseCases useCases = await _main.UseCasesAsync();
        Result<LibraryItemReadResult> read = await useCases.ItemRead.ReadAsync(new LibraryItemReadRequest(itemId));
        if (_editorDisposed || !_main.IsCurrentSnapshotUseCases(useCases, generation))
        {
            return;
        }

        if (read.IsFailure || read.Value.State != LibraryItemReadState.Active ||
            read.Value.Metadata is not { } metadata)
        {
            Status = read.ErrorMessage ?? "无法加载远程题录。";
            return;
        }

        _boundServices = null;
        _boundUseCases = useCases;
        _boundLibraryGeneration = generation;
        ItemMetadata item = RemoteItemMetadata(read.Value.Watermark.LibraryId, metadata);
        ApplyLoadedItemFields(item);
        Fields.Clear();
        MoreFields.Clear();
        _pendingIdentifiers.Clear();
        _pendingIdentifierRemovals.Clear();
        _projectionStaged.Clear();
        _pendingFileRegistrations.Clear();
        _pendingDocumentRemovals.Clear();
        _pendingPrimaryDocumentId = null;
        Collections.Clear();
        LinkedFiles.Clear();
        DocumentCommits.Clear();
        BuildFields(RemoteItemTypeProfile(item.ItemType), identifierRevision != _identifierInputRevision);
        RefreshIdentifierRows(item.Identifiers, null);
        CslPreviewText = "远程题录无法在此编辑器中预览 CSL 引用。";
        Status = $"正在编辑：{item.Title}";
        ResetUnsavedState();
        LoadedRevision = read.Value.Watermark.LibraryRevision;
        RaiseAll();
    }

    private static CslItemTypeProfile RemoteItemTypeProfile(string itemType)
    {
        return new CslItemTypeProfile(itemType, CslItemTypeDisplayNames.Names.GetValueOrDefault(itemType, itemType), "",
            ["container-title", "publisher", "publisher-place", "volume", "issue", "pages", "language"],
            [], [], ItemCreatorRoles.Supported.ToArray(), [], [BuiltInIdentifierSchemes.URL],
            new Dictionary<string, string>(), [], itemType != "general");
    }

    private static ItemMetadata RemoteItemMetadata(LibraryId libraryId, LibraryItemMetadata item)
    {
        return new ItemMetadata(item.ItemId, libraryId, item.ItemType, item.CitationKey, item.Title, item.Subtitle,
            item.TitleShort, item.CreatorsJson,
            item.Creators.Select(creator => new ItemCreator("", item.ItemId, creator.Role, creator.Family,
                creator.Given,
                creator.Literal, creator.Suffix, creator.Particles, creator.SequenceIndex, item.UpdatedAt)).ToArray(),
            item.Date,
            item.Dates.Select(date => new ItemDate("", item.ItemId, date.Role, date.DatePartsJson, date.Circa,
                date.Season, date.Literal, item.UpdatedAt)).ToArray(),
            item.Identifiers.Select(identifier => new ItemIdentifier(default, item.ItemId, identifier.Scheme,
                identifier.Value, identifier.Note, item.UpdatedAt)).ToArray(),
            item.PublicationTitle, item.ContainerTitleShort, item.CollectionTitle, item.Publisher, item.Place,
            item.Edition, item.Genre, item.Number, item.ChapterNumber, item.Volume, item.Version, item.Issue,
            item.Pages,
            item.Language, item.Status, item.Note, item.Abstract, item.TagsJson, item.CollectionsJson,
            item.CustomFieldsJson, item.UpdatedAt, item.UpdatedAt);
    }

    private string GetFieldValue(string key)
    {
        return Fields.Concat(MoreFields).FirstOrDefault(f => f.Key == key)?.Value ?? "";
    }

    private string GetSavedFieldValue(string key)
    {
        CacheCurrentFields();
        return _fieldValueCache.GetValueOrDefault(key, "");
    }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        using IDisposable? operation = _operations.TryEnter();
        if (operation is null || _editorDisposed)
        {
            return;
        }

        if (IsSaving)
        {
            return;
        }

        IsSaving = true;
        try
        {
            await SaveCoreAsync(cancellationToken);
        }
        finally
        {
            IsSaving = false;
        }
    }

    private async Task SaveCoreAsync(CancellationToken cancellationToken)
    {
        if (!IsBoundLibraryCurrent)
        {
            Status = "此编辑器所属的书库已关闭，请在当前书库中重新打开题录。";
            return;
        }

        if (IsMergedSource)
        {
            Status = "已合并的题录无法保存。";
            return;
        }

        if (_requiresReloadAfterSave)
        {
            Status = "无法确认已保存题录的版本，请重新加载后再保存。";
            return;
        }

        CacheCurrentFields();
        string title = GetSavedFieldValue("Title");
        if (string.IsNullOrWhiteSpace(title))
        {
            Status = "标题不能为空。";
            return;
        }

        ItemId? savingItemId = _itemId;
        long editGeneration = _editGeneration;
        bool remote = _main.IsRemoteSession;
        if (remote && (savingItemId is null || _pendingFileRegistrations.Count > 0 ||
                       _pendingDocumentRemovals.Count > 0 || _pendingPrimaryDocumentId is not null))
        {
            Status = "远程书库不能新建题录或更改关联文件。";
            return;
        }

        HostServices? services = remote ? null : _boundServices ?? await _main.ServicesAsync();
        int libraryGeneration = _main.LibraryGeneration;

        bool IsCurrentLibrary()
        {
            return IsBoundLibraryCurrent && libraryGeneration == _main.LibraryGeneration &&
                   (services is null || _main.IsCurrentLibraryContext(services, libraryGeneration));
        }

        ItemFieldDescriptor? creatorField = GetCreatorField();
        List<ItemCreatorInput> creators = creatorField?.Creators
            .Select(c => c.IsLiteral
                ? new ItemCreatorInput(c.Role, Literal: NullIfWhiteSpace(c.Name))
                : new ItemCreatorInput(
                    c.Role,
                    NullIfWhiteSpace(c.Family),
                    NullIfWhiteSpace(c.Given),
                    Suffix: NullIfWhiteSpace(c.Suffix),
                    Particles: NullIfWhiteSpace(c.Particles)))
            .Where(c => c.Family is not null || c.Given is not null || c.Literal is not null)
            .ToList() ?? new List<ItemCreatorInput>();

        IReadOnlyList<ItemDateInput> dates = BuildDates();
        if (!TryBuildCustomFieldsJson(out string customFieldsJson))
        {
            return;
        }

        List<string> stagedOperationFailures = [];
        if (_pendingDocumentRemovals.Count > 0)
        {
            // The marks may have been staged long before this save, so re-confirm immediately
            // before any write: cancelling must not produce a single write, while keeping the
            // documents unstages only the removal marks and saves the rest.
            ConfirmDialogResult? removalChoice = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
                new ConfirmDialogViewModel(
                    "确认删除文档",
                    $"保存题录将永久删除 {_pendingDocumentRemovals.Count} 个已标记移除的文档及其全部页面、OCR 文本、译文、修订与提交历史和检索数据，无法撤销。\n\n原始文件不会被删除。若想把文件转移给其他题录请改用题录合并；若想保留这些文档请选择“保留文档”。",
                    "永久删除",
                    "保留文档",
                    true,
                    false));
            switch (removalChoice)
            {
                case ConfirmDialogResult.Confirm:
                    break;
                case ConfirmDialogResult.Discard:
                    _pendingDocumentRemovals.Clear();
                    break;
                default:
                    Status = "已取消保存，文档删除未执行。";
                    return;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!IsCurrentLibrary() || _itemId != savingItemId)
        {
            return;
        }

        if (savingItemId is null && services is not null)
        {
            CreateItemRequest request = new(
                ItemType,
                title,
                GetOptionalFieldValue("Subtitle"),
                GetOptionalFieldValue("TitleShort"),
                PublicationTitle: NullIfWhiteSpace(GetSavedFieldValue("PublicationTitle")),
                ContainerTitleShort: GetOptionalFieldValue("ContainerTitleShort"),
                CollectionTitle: GetOptionalFieldValue("CollectionTitle"),
                Publisher: NullIfWhiteSpace(GetSavedFieldValue("Publisher")),
                Place: NullIfWhiteSpace(GetSavedFieldValue("Place")),
                Edition: GetOptionalFieldValue("Edition"),
                Genre: GetOptionalFieldValue("Genre"),
                Number: GetOptionalFieldValue("Number"),
                ChapterNumber: GetOptionalFieldValue("ChapterNumber"),
                Volume: NullIfWhiteSpace(GetSavedFieldValue("Volume")),
                Version: GetOptionalFieldValue("Version"),
                Issue: NullIfWhiteSpace(GetSavedFieldValue("Issue")),
                Pages: NullIfWhiteSpace(GetSavedFieldValue("Pages")),
                Language: NullIfWhiteSpace(GetSavedFieldValue("Language")),
                Status: GetOptionalFieldValue("Status"),
                Note: GetOptionalFieldValue("Note"),
                AbstractText: NullIfWhiteSpace(GetSavedFieldValue("AbstractText")),
                TagsJson: SerializeTags(),
                CollectionsJson: "[]",
                CustomFieldsJson: customFieldsJson,
                Creators: creators,
                Dates: dates,
                Identifiers: _pendingIdentifiers.ToArray(),
                Collections: _collectionsDirty ? SelectedCollectionIds() : null);
            Result<ItemMetadata> created = await Task.Run(() => services.Items.CreateItemAsync(request,
                cancellationToken), cancellationToken);
            if (_editorDisposed || !_main.IsCurrentLibraryContext(services, libraryGeneration) ||
                _itemId != savingItemId)
            {
                return;
            }

            if (created.IsFailure)
            {
                Status = created.ErrorMessage ?? "题录创建失败。";
                return;
            }

            _itemId = created.Value.ItemId;
            ItemIdText = created.Value.ItemId.ToString();
            _loadedItem = created.Value;
            _pendingIdentifiers.Clear();
        }
        else if (savingItemId is { } updateItemId)
        {
            if (_loadedItem is not { } loadedItem)
            {
                Status = "无法确认待保存题录的版本，请重新加载题录。";
                return;
            }

            string[] tags = Tags.Select(tag => tag.Name).ToArray();
            string tagsJson = JsonSerializer.Serialize(tags);
            bool tagsChanged = !tags.SequenceEqual(ReadTags(loadedItem.TagsJson), StringComparer.Ordinal);
            UpdateItemRequest request = new(
                ItemType,
                title,
                GetOptionalFieldValue("Subtitle", loadedItem.Subtitle),
                GetOptionalFieldValue("TitleShort", loadedItem.TitleShort),
                PublicationTitle: NullIfWhiteSpace(GetSavedFieldValue("PublicationTitle")),
                ContainerTitleShort: GetOptionalFieldValue("ContainerTitleShort", loadedItem.ContainerTitleShort),
                CollectionTitle: GetOptionalFieldValue("CollectionTitle", loadedItem.CollectionTitle),
                Publisher: NullIfWhiteSpace(GetSavedFieldValue("Publisher")),
                Place: NullIfWhiteSpace(GetSavedFieldValue("Place")),
                Edition: GetOptionalFieldValue("Edition", loadedItem.Edition),
                Genre: GetOptionalFieldValue("Genre", loadedItem.Genre),
                Number: GetOptionalFieldValue("Number", loadedItem.Number),
                ChapterNumber: GetOptionalFieldValue("ChapterNumber", loadedItem.ChapterNumber),
                Volume: NullIfWhiteSpace(GetSavedFieldValue("Volume")),
                Version: GetOptionalFieldValue("Version", loadedItem.Version),
                Issue: NullIfWhiteSpace(GetSavedFieldValue("Issue")),
                Pages: NullIfWhiteSpace(GetSavedFieldValue("Pages")),
                Language: NullIfWhiteSpace(GetSavedFieldValue("Language")),
                Status: GetOptionalFieldValue("Status", loadedItem.Status),
                Note: GetOptionalFieldValue("Note", loadedItem.Note),
                AbstractText: NullIfWhiteSpace(GetSavedFieldValue("AbstractText")),
                TagsJson: tagsJson,
                CustomFieldsJson: customFieldsJson,
                Creators: creators,
                Dates: dates,
                Collections: _collectionsDirty ? SelectedCollectionIds() : null);
            KeyValuePair<string, ItemIdentifierInput?>[] projections = _projectionStaged.ToArray();
            ItemIdentifier[] removals = _pendingIdentifierRemovals.ToArray();
            List<ItemIdentifierInput> added = [];
            IReadOnlyList<ItemIdentifierInput> identifiers = BuildWriteIdentifiers(_persistedIdentifiers, projections,
                removals, added, stagedOperationFailures);

            ILibraryUseCases useCases = await _main.UseCasesAsync();
            if (!IsCurrentLibrary() || !_main.IsCurrentSnapshotUseCases(useCases, libraryGeneration) ||
                _itemId != savingItemId)
            {
                return;
            }

            bool preserveTags = !remote || !tagsChanged;
            string yaml = BuildItemWriteYaml(request, identifiers, preserveTags);
            LibraryItemWriteRequest write = new(updateItemId, loadedItem.UpdatedAt, yaml, preserveTags,
                request.Collections is null);
            cancellationToken.ThrowIfCancellationRequested();
            Result<LibraryItemWriteResult> updated =
                await (_itemWriter ?? useCases.ItemWrite).WriteAsync(write, cancellationToken);
            if (!IsCurrentLibrary() || _itemId != savingItemId)
            {
                return;
            }

            if (updated.IsFailure || updated.Value is not { Committed: true })
            {
                Status = updated.ErrorCode == AppErrorCodes.Conflict
                    ? $"题录保存失败，题录已被其他操作修改，请重新加载后再保存。 {updated.ErrorMessage}"
                    : updated.ErrorMessage is { } error
                        ? $"题录保存失败：{error}"
                        : "题录保存失败。";
                return;
            }

            _requiresReloadAfterSave = true;
            foreach ((string scheme, ItemIdentifierInput? staged) in projections)
            {
                if (_projectionStaged.TryGetValue(scheme, out ItemIdentifierInput? current) && current == staged)
                {
                    _projectionStaged.Remove(scheme);
                }
            }

            foreach (ItemIdentifier removal in removals)
            {
                _pendingIdentifierRemovals.Remove(removal);
            }

            foreach (ItemIdentifierInput addition in added)
            {
                _pendingIdentifiers.Remove(addition);
            }

            if (services is not null && tagsChanged)
            {
                // The YAML write only accepts existing tag names. The editor can also create tags.
                Result savedTags = await Task.Run(() => services.Tags.SetTagsAsync([updateItemId], tags));
                if (!IsCurrentLibrary() || _itemId != savingItemId)
                {
                    return;
                }

                if (savedTags.IsFailure)
                {
                    stagedOperationFailures.Add($"保存标签：{savedTags.ErrorMessage}");
                    MarkUnsaved();
                }
            }

            await RefreshSavedItemAsync(useCases, services, updateItemId, libraryGeneration, title.Trim());
            if (!IsCurrentLibrary() || _itemId != savingItemId)
            {
                return;
            }
        }

        if (services is not null)
        {
            stagedOperationFailures.AddRange(await ApplyStagedFileOpsAsync(services));
        }

        if (!IsCurrentLibrary() || (savingItemId is not null && _itemId != savingItemId))
        {
            return;
        }

        Status = ItemType == "general"
            ? $"题录已保存：{title.Trim()}。当前为通用文献，生成 CSL 前请先指定具体类型。"
            : $"题录已保存：{title.Trim()}";
        if (stagedOperationFailures.Count > 0)
        {
            Status += $"。部分暂存操作失败：{string.Join("；", stagedOperationFailures)}";
        }

        if (_requiresReloadAfterSave)
        {
            Status += "。无法确认保存后的题录版本，请重新加载后再编辑。";
        }

        if (_editGeneration == editGeneration)
        {
            ResetUnsavedState();
        }

        RaiseAll();
        _main.Report(Status);
        if (services is not null)
        {
            if (savingItemId is null)
            {
                await RefreshIdentifiersAsync();
            }

            await RefreshDocumentCommitsAsync();
            await RefreshCslPreviewAsync();
        }

        if (_itemId is not null)
        {
            await _main.Shell.RefreshItemsAsync();
            _main.RefreshItemWorkspaceTabTitles(_itemId.Value.ToString(), title.Trim(), this);
        }
    }

    private IReadOnlyList<ItemIdentifierInput> BuildWriteIdentifiers(
        IReadOnlyList<ItemIdentifier> persisted,
        KeyValuePair<string, ItemIdentifierInput?>[] projections,
        ItemIdentifier[] removals,
        List<ItemIdentifierInput> added,
        List<string> failures)
    {
        List<ItemIdentifierInput> identifiers = persisted
            .Select(identifier => new ItemIdentifierInput(identifier.Scheme, identifier.Value, identifier.Note))
            .ToList();
        foreach ((string scheme, ItemIdentifierInput? projection) in projections)
        {
            if (projection is not null && identifiers.Any(identifier =>
                    identifier.Scheme == scheme && identifier.Value == projection.Value))
            {
                continue;
            }

            identifiers.RemoveAll(identifier => identifier.Scheme == scheme);
            if (projection is not null)
            {
                identifiers.Add(projection);
            }
        }

        foreach (ItemIdentifier removal in removals)
        {
            identifiers.RemoveAll(identifier =>
                identifier.Scheme == removal.Scheme && identifier.Value == removal.Value);
        }

        foreach (ItemIdentifierInput addition in _pendingIdentifiers)
        {
            string scheme = BuiltInIdentifierSchemes.Normalize(addition.Scheme);
            if (identifiers.Any(identifier => identifier.Scheme == scheme && identifier.Value == addition.Value))
            {
                failures.Add($"添加标识符 {scheme}：题录已存在此标识符。");
                continue;
            }

            identifiers.Add(addition with { Scheme = scheme });
            added.Add(addition);
        }

        return identifiers;
    }

    private static readonly JsonSerializerOptions ItemWriteJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static string BuildItemWriteYaml(UpdateItemRequest request, IReadOnlyList<ItemIdentifierInput> identifiers,
        bool preserveTags)
    {
        JsonObject csl = new()
        {
            ["type"] = request.ItemType,
            ["title"] = request.Title,
            ["subtitle"] = request.Subtitle,
            ["title-short"] = request.TitleShort,
            ["container-title"] = request.PublicationTitle,
            ["container-title-short"] = request.ContainerTitleShort,
            ["collection-title"] = request.CollectionTitle,
            ["publisher"] = request.Publisher,
            ["publisher-place"] = request.Place,
            ["edition"] = request.Edition,
            ["genre"] = request.Genre,
            ["number"] = request.Number,
            ["chapter-number"] = request.ChapterNumber,
            ["volume"] = request.Volume,
            ["version"] = request.Version,
            ["issue"] = request.Issue,
            ["page"] = request.Pages,
            ["language"] = request.Language,
            ["status"] = request.Status,
            ["note"] = request.Note,
            ["abstract"] = request.AbstractText
        };
        foreach (IGrouping<string, ItemCreatorInput> role in (request.Creators ?? []).GroupBy(creator => creator.Role))
        {
            csl[role.Key] = new JsonArray(role.Select(creator => (JsonNode)new JsonObject
            {
                ["family"] = creator.Family,
                ["given"] = creator.Given,
                ["literal"] = creator.Literal,
                ["suffix"] = creator.Suffix,
                ["non-dropping-particle"] = creator.Particles
            }).ToArray());
        }

        foreach (ItemDateInput date in request.Dates ?? [])
        {
            csl[date.Role] = new JsonObject
            {
                ["date-parts"] = JsonNode.Parse(date.DatePartsJson),
                ["circa"] = date.Circa,
                ["season"] = date.Season,
                ["literal"] = date.Literal
            };
        }

        JsonObject patchouli = new()
        {
            ["custom_fields"] = JsonNode.Parse(request.CustomFieldsJson ?? "{}"),
            ["identifiers"] = JsonSerializer.SerializeToNode(identifiers, ItemWriteJsonOptions)
        };
        if (!preserveTags)
        {
            patchouli["tags"] = JsonNode.Parse(request.TagsJson ?? "[]");
        }

        if (request.Collections is { } collections)
        {
            patchouli["collections"] = new JsonArray(collections
                .Select(id => (JsonNode?)JsonValue.Create(id.ToString()))
                .ToArray());
        }

        // The item profile accepts JSON flow syntax as YAML 1.2.
        return new JsonObject
        {
            ["profile"] = "patchouli-item-1",
            ["csl"] = csl,
            ["extensions"] = new JsonObject { ["patchouli"] = patchouli }
        }.ToJsonString(ItemWriteJsonOptions);
    }

    private async Task RefreshSavedItemAsync(ILibraryUseCases useCases, HostServices? services, ItemId itemId,
        int generation, string savedTitle)
    {
        ItemMetadata? saved;
        if (services is not null)
        {
            Result<ItemMetadata> read = await Task.Run(() => services.Items.GetItemAsync(itemId));
            saved = read.IsSuccess ? read.Value : null;
        }
        else
        {
            Result<LibraryItemReadResult> read = await useCases.ItemRead.ReadAsync(new LibraryItemReadRequest(itemId));
            saved = read.IsSuccess && read.Value.State == LibraryItemReadState.Active && read.Value.Metadata is { } item
                ? RemoteItemMetadata(read.Value.Watermark.LibraryId, item)
                : null;
        }

        if (saved is null || !IsBoundLibraryCurrent || !_main.IsCurrentSnapshotUseCases(useCases, generation) ||
            _itemId != itemId)
        {
            return;
        }

        _loadedItem = saved;
        _requiresReloadAfterSave = !string.Equals(saved.Title, savedTitle, StringComparison.Ordinal);
        RefreshIdentifierRows(saved.Identifiers, services);
    }

    private Task AddIdentifierAsync()
    {
        if (string.IsNullOrWhiteSpace(IdentifierScheme) || string.IsNullOrWhiteSpace(IdentifierValue))
        {
            Status = "标识符类型和值不能为空。";
            Raise(nameof(Status));
            _main.Report(Status);
            return Task.CompletedTask;
        }

        ItemIdentifierInput input = new(IdentifierScheme.Trim().ToLowerInvariant(), IdentifierValue.Trim(),
            NullIfWhiteSpace(IdentifierNote));
        // Staged for new and loaded items alike; written to the database on save.
        _pendingIdentifiers.Add(input);
        Identifiers.Add(new IdentifierItemViewModel(input));
        Status = "标识符已暂存，保存题录时会一并写入。";
        IdentifierValue = "";
        IdentifierNote = "";
        SyncProjectionFields();
        RaiseAll();
        _main.Report(Status);
        return Task.CompletedTask;
    }

    private async Task ImportBiblatexFromClipboardAsync()
    {
        string? text = await _main.Clipboard.GetTextAsync();
        if (string.IsNullOrWhiteSpace(text))
        {
            Status = "剪贴板没有可导入的 BibLaTeX 文本。";
            Raise(nameof(Status));
            _main.Report(Status);
            return;
        }

        bool applied = await _main.ImportBiblatexTextIntoEditorAsync(text, null, _itemId);
        if (applied && _itemId is not null)
        {
            await LoadAsync(_itemId.Value.ToString());
        }
    }

    private async Task ImportBiblatexFromFileAsync()
    {
        string? path = await _main.FilePicker.OpenFileAsync("导入 BibLaTeX", "BibLaTeX", ["*.bib"]);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        await ImportBiblatexFromPathAsync(path);
    }

    public async Task ImportBiblatexFromPathAsync(string path)
    {
        byte[] bytes = await File.ReadAllBytesAsync(path);
        Result utf8 = Infrastructure.Bibliography.Biblatex.BiblatexImportPlanner.ReadUtf8Strict(
            bytes, out string text);
        if (utf8.IsFailure)
        {
            Status = utf8.ErrorMessage ?? "编码错误";
            Raise(nameof(Status));
            _main.Report(Status);
            return;
        }

        string? directory = Path.GetDirectoryName(path);
        bool applied = await _main.ImportBiblatexTextIntoEditorAsync(text, directory, _itemId);
        if (applied && _itemId is not null)
        {
            await LoadAsync(_itemId.Value.ToString());
        }
    }

    private Task RegisterFileAsync()
    {
        if (_main.IsRemoteSession)
        {
            Status = "远程书库不能注册本机文件。";
            return Task.CompletedTask;
        }

        if (string.IsNullOrWhiteSpace(FilePath))
        {
            Status = "请填写关联文件路径。";
            Raise(nameof(Status));
            _main.Report(Status);
            return Task.CompletedTask;
        }

        // Staged until save: the file is registered and attached when the item itself is saved.
        _pendingFileRegistrations.Add(FilePath.Trim());
        LinkedFiles.Add(LinkedDocumentInstanceItemViewModel.PendingRegistration(
            FilePath.Trim(),
            CancelPendingFileRegistrationAsync));
        FilePath = "";
        Raise(nameof(FilePath));
        Status = "关联文件已暂存，保存题录时会一并注册。";
        Raise(nameof(Status));
        _main.Report(Status);
        return Task.CompletedTask;
    }

    private async Task RefreshCollectionsAsync(HostServices services)
    {
        using IDisposable? operation = _operations.TryEnter();
        if (operation is null || !IsBoundLibraryCurrent)
        {
            return;
        }

        ItemId? itemId = _itemId;
        int generation = _main.LibraryGeneration;
        (Result<IReadOnlyList<Collection>> all, HashSet<CollectionId> selected) = await Task.Run(async () =>
        {
            Result<IReadOnlyList<Collection>> catalog = await services.Collections.ListCollectionsAsync();
            HashSet<CollectionId> membership = [];
            if (itemId is not null)
            {
                Result<IReadOnlyList<CollectionId>> result =
                    await services.Collections.GetItemCollectionIdsAsync(itemId.Value);
                if (result.IsSuccess)
                {
                    membership = result.Value.ToHashSet();
                }
            }

            return (catalog, membership);
        });
        if (!_main.IsCurrentLibraryContext(services, generation) || _itemId != itemId || all.IsFailure)
        {
            return;
        }

        Collections.Clear();
        foreach (Collection collection in all.Value)
        {
            Collections.Add(new CollectionSelectionItemViewModel(
                collection.CollectionId, collection.Name, selected.Contains(collection.CollectionId),
                MarkCollectionsDirty));
        }
    }

    private void MarkCollectionsDirty()
    {
        _collectionsDirty = true;
        MarkUnsaved();
    }

    private CollectionId[] SelectedCollectionIds()
    {
        return Collections.Where(collection => collection.IsSelected)
            .Select(collection => collection.CollectionId)
            .ToArray();
    }

    /// <summary>
    /// Reloads the collection catalog after a committed Collection change while preserving this
    /// editor's staged checkbox state. Unlike <see cref="RefreshCollectionsAsync"/> it never resets
    /// selection to persisted membership, so an open editor with unsaved collection edits keeps
    /// them; dissolved collections are dropped and newly created ones start unchecked.
    /// </summary>
    public async Task RefreshCollectionCatalogAsync()
    {
        using IDisposable? operation = _operations.TryEnter();
        if (operation is null || !IsBoundLibraryCurrent || _main.IsRemoteSession)
        {
            return;
        }

        HostServices services = await _main.ServicesAsync();
        int generation = _main.LibraryGeneration;
        Result<IReadOnlyList<Collection>> all = await Task.Run(() => services.Collections.ListCollectionsAsync());
        if (!_main.IsCurrentLibraryContext(services, generation) || all.IsFailure)
        {
            return;
        }

        Dictionary<CollectionId, bool> staged = Collections
            .ToDictionary(collection => collection.CollectionId, collection => collection.IsSelected);
        Collections.Clear();
        foreach (Collection collection in all.Value)
        {
            bool isSelected = staged.TryGetValue(collection.CollectionId, out bool selected) && selected;
            Collections.Add(new CollectionSelectionItemViewModel(
                collection.CollectionId, collection.Name, isSelected, MarkCollectionsDirty));
        }
    }

    private async Task RefreshIdentifiersAsync()
    {
        using IDisposable? operation = _operations.TryEnter();
        if (operation is null || !IsBoundLibraryCurrent || _main.IsRemoteSession)
        {
            return;
        }

        if (_itemId is not null)
        {
            HostServices services = await _main.ServicesAsync();
            ItemId itemId = _itemId.Value;
            int generation = _main.LibraryGeneration;
            Result<IReadOnlyList<ItemIdentifier>> identifiers =
                await Task.Run(() => services.Items.ListIdentifiersAsync(itemId));
            if (!_main.IsCurrentLibraryContext(services, generation) || _itemId != itemId)
            {
                return;
            }

            RefreshIdentifierRows(identifiers.IsSuccess ? identifiers.Value : _persistedIdentifiers, services);
        }
        else
        {
            RefreshIdentifierRows([], null);
        }
    }

    private void RefreshIdentifierRows(IReadOnlyList<ItemIdentifier> identifiers, HostServices? services)
    {
        _persistedIdentifiers = identifiers;
        Identifiers.Clear();
        foreach (ItemIdentifier identifier in identifiers)
        {
            // A staged projection replaces the visible row, and a staged removal hides it.
            if (_projectionStaged.ContainsKey(identifier.Scheme) || _pendingIdentifierRemovals.Any(removal =>
                    removal.Scheme == identifier.Scheme && removal.Value == identifier.Value))
            {
                continue;
            }

            Identifiers.Add(new IdentifierItemViewModel(identifier,
                services is not null && MetadataLookupUiBridge.CanLookup(services, identifier.Scheme),
                LookupIdentifierAsync, RemoveIdentifierAsync));
        }

        foreach ((string _, ItemIdentifierInput? staged) in _projectionStaged)
        {
            if (staged is not null)
            {
                Identifiers.Add(new IdentifierItemViewModel(staged));
            }
        }

        foreach (ItemIdentifierInput input in _pendingIdentifiers)
        {
            Identifiers.Add(new IdentifierItemViewModel(input));
        }

        SyncProjectionFields();
    }

    private async Task LookupIdentifierAsync(IdentifierItemViewModel row)
    {
        using IDisposable? operation = _operations.TryEnter();
        if (operation is null || !IsBoundLibraryCurrent)
        {
            return;
        }

        if (_itemId is null || row.ItemIdentifier is null || row.IsBusy)
        {
            return;
        }

        ItemId targetItemId = _itemId.Value;
        row.IsBusy = true;
        row.Status = "正在获取元数据...";
        try
        {
            MetadataLookupOutcome outcome = await LookupRunner(
                await _main.ServicesAsync(),
                targetItemId,
                row.ItemIdentifier,
                CancellationToken.None);
            if (!outcome.IsSuccess)
            {
                row.Status = outcome.Message;
                Status = $"元数据获取失败：{outcome.Message}";
                return;
            }

            if (_itemId == targetItemId)
            {
                await LoadAsync(targetItemId.ToString());
            }

            Status = "元数据已获取并应用。";
        }
        catch (OperationCanceledException)
        {
            row.Status = "已取消。";
            Status = "元数据获取已取消。";
        }
        catch (Exception exception)
        {
            row.Status = exception.Message;
            Status = $"元数据获取失败：{exception.Message}";
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    /// <summary>URL field "获取元数据": extracts a DOI/arXiv/PMID/ISBN from the URL projection value,
    /// upserts it as an identifier row, then runs the regular identifier metadata lookup. This is an
    /// explicit fetch action, so on a loaded item the identifier is persisted immediately.</summary>
    private async Task FetchMetadataFromUrlAsync()
    {
        if (_main.IsRemoteSession)
        {
            Status = "远程题录不能在此编辑器中从 URL 获取元数据。";
            return;
        }

        string url = CurrentProjectionValue(BuiltInIdentifierSchemes.URL).Trim();
        if (url.Length == 0)
        {
            Status = "请先填写链接 URL。";
            Raise(nameof(Status));
            _main.Report(Status);
            return;
        }

        NormalizedIdentifier? extracted = UrlIdentifierExtractor.Extract(url);
        if (extracted is null)
        {
            Status = "未能从该 URL 识别出 DOI/arXiv 等标识符，请手动在「唯一标识符」中添加。";
            Raise(nameof(Status));
            _main.Report(Status);
            return;
        }

        if (_itemId is null)
        {
            // No persisted item yet: stage the identifier; lookup becomes available after saving.
            _pendingIdentifiers.RemoveAll(input =>
                string.Equals(input.Scheme, extracted.Scheme, StringComparison.OrdinalIgnoreCase));
            for (int i = Identifiers.Count - 1; i >= 0; i--)
            {
                if (Identifiers[i].IsPending &&
                    string.Equals(Identifiers[i].Scheme, extracted.Scheme, StringComparison.OrdinalIgnoreCase))
                {
                    Identifiers.RemoveAt(i);
                }
            }

            ItemIdentifierInput input = new(extracted.Scheme, extracted.Value, null);
            _pendingIdentifiers.Add(input);
            Identifiers.Add(new IdentifierItemViewModel(input));
            SyncProjectionFields();
            RaiseAll();
            Status = $"已从 URL 识别 {extracted.Scheme} 标识符并暂存，保存题录后可获取元数据。";
            Raise(nameof(Status));
            _main.Report(Status);
            return;
        }

        HostServices services = await _main.ServicesAsync();
        Result applied = await ApplyProjectionIdentifierAsync(
            services,
            extracted.Scheme,
            new ItemIdentifierInput(extracted.Scheme, extracted.Value, null));
        if (applied.IsFailure)
        {
            Status = $"标识符写入失败：{applied.ErrorMessage}";
            Raise(nameof(Status));
            _main.Report(Status);
            return;
        }

        await RefreshIdentifiersAsync();

        IdentifierItemViewModel? row = Identifiers.FirstOrDefault(candidate =>
            !candidate.IsPending &&
            string.Equals(candidate.Scheme, extracted.Scheme, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            Status = $"已添加 {extracted.Scheme} 标识符：{extracted.Value}";
            Raise(nameof(Status));
            _main.Report(Status);
            return;
        }

        if (!MetadataLookupUiBridge.CanLookup(services, extracted.Scheme))
        {
            Status = $"已添加 {extracted.Scheme} 标识符：{extracted.Value}（当前无可用元数据来源）。";
            Raise(nameof(Status));
            _main.Report(Status);
            return;
        }

        await LookupIdentifierAsync(row);
    }

    private Task RemoveIdentifierAsync(IdentifierItemViewModel row)
    {
        if (_itemId is null || row.ItemIdentifier is null || row.IsBusy)
        {
            return Task.CompletedTask;
        }

        // Staged until save: the row disappears immediately and the deletion is applied on save;
        // 放弃更改 reloads and restores it.
        _pendingIdentifierRemovals.Add(row.ItemIdentifier);
        Identifiers.Remove(row);
        SyncProjectionFields();
        Status = "标识符已标记移除，保存题录时生效；放弃更改可恢复。";
        Raise(nameof(Status));
        _main.Report(Status);
        return Task.CompletedTask;
    }

    private async Task RefreshLinkedFilesAsync()
    {
        using IDisposable? operation = _operations.TryEnter();
        if (operation is null || !IsBoundLibraryCurrent)
        {
            return;
        }

        if (_itemId is not null)
        {
            HostServices services = await _main.ServicesAsync();
            ItemId itemId = _itemId.Value;
            int generation = _main.LibraryGeneration;
            (Result<IReadOnlyList<DocumentInstance>> documents, Dictionary<DocumentInstanceId, string> names) =
                await Task.Run(async () =>
                {
                    Result<IReadOnlyList<DocumentInstance>> loaded =
                        await services.Documents.ListDocumentInstancesForItemAsync(itemId);
                    Dictionary<DocumentInstanceId, string> displayNames = [];
                    if (loaded.IsSuccess)
                    {
                        foreach (DocumentInstance document in loaded.Value)
                        {
                            string name = document.Title ?? document.DocumentInstanceId.ToString();
                            if (document.FileAssetId is { } assetId)
                            {
                                Result<FileAsset> asset = await services.Files.GetFileAssetAsync(assetId);
                                if (asset.IsSuccess)
                                {
                                    name = asset.Value.FileName;
                                }
                            }

                            displayNames[document.DocumentInstanceId] = name;
                        }
                    }

                    return (loaded, displayNames);
                });
            if (!_main.IsCurrentLibraryContext(services, generation) || _itemId != itemId)
            {
                return;
            }

            if (documents.IsFailure)
            {
                Status = documents.ErrorMessage ?? "无法加载关联文件。";
                return;
            }

            LinkedFiles.Clear();
            foreach (DocumentInstance document in documents.Value
                         .Where(document => !_pendingDocumentRemovals.Contains(document.DocumentInstanceId))
                         .OrderByDescending(document => document.IsPrimary)
                         .ThenBy(document => document.CreatedAt))
            {
                bool isPrimaryStaged = _pendingPrimaryDocumentId is { } pending &&
                                       pending == document.DocumentInstanceId;
                LinkedFiles.Add(new LinkedDocumentInstanceItemViewModel(
                    document,
                    names[document.DocumentInstanceId],
                    SetPrimaryDocumentAsync,
                    StageDocumentRemovalAsync,
                    isPrimaryStaged));
            }
        }
        else
        {
            LinkedFiles.Clear();
        }

        foreach (string path in _pendingFileRegistrations)
        {
            LinkedFiles.Add(LinkedDocumentInstanceItemViewModel.PendingRegistration(
                path,
                CancelPendingFileRegistrationAsync));
        }
    }

    private async Task StageDocumentRemovalAsync(DocumentInstanceId documentInstanceId)
    {
        if (_itemId is null || _pendingDocumentRemovals.Contains(documentInstanceId))
        {
            return;
        }

        LinkedDocumentInstanceItemViewModel? linked =
            LinkedFiles.FirstOrDefault(file => file.DocumentInstanceId == documentInstanceId);
        string displayName = linked?.DisplayName ?? documentInstanceId.ToString();
        ConfirmDialogResult? choice = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                "标记移除文档",
                $"确定要标记移除“{displayName}”吗？\n\n保存题录时，该文档的全部页面、OCR 文本、译文、修订与提交历史以及检索数据将被永久删除，无法撤销。原始文件不会被删除，可以再次关联（将生成新的文档实例）并重新识别。\n\n如果只想把文件转移给另一个题录，请取消后使用题录合并。",
                "标记移除",
                confirmDanger: true));
        if (choice != ConfirmDialogResult.Confirm)
        {
            return;
        }

        _pendingDocumentRemovals.Add(documentInstanceId);

        if (_pendingPrimaryDocumentId == documentInstanceId)
        {
            _pendingPrimaryDocumentId = null;
        }

        Status = "文档已标记移除，保存题录时永久删除其全部内容；放弃更改可恢复。";
        Raise(nameof(Status));
        _main.Report(Status);
        await RefreshLinkedFilesAsync();
        await RefreshDocumentCommitsAsync();
    }

    private async Task RefreshDocumentCommitsAsync()
    {
        if (LinkedFiles.Count == 0)
        {
            DocumentCommits.Clear();
            SelectedHistoryDocument = null;
            return;
        }

        LinkedDocumentInstanceItemViewModel? primary = LinkedFiles.FirstOrDefault(f => f.IsPrimary)
                                                       ?? LinkedFiles.FirstOrDefault(f => !f.IsPendingRegistration);
        if (primary is not null && !ReferenceEquals(SelectedHistoryDocument, primary))
        {
            SelectedHistoryDocument = primary;
        }
        else
        {
            await LoadDocumentCommitsAsync();
        }
    }

    private async Task LoadDocumentCommitsAsync()
    {
        using IDisposable? operation = _operations.TryEnter();
        if (operation is null || !IsBoundLibraryCurrent)
        {
            return;
        }

        DocumentCommits.Clear();
        if (SelectedHistoryDocument is null || SelectedHistoryDocument.IsPendingRegistration)
        {
            return;
        }

        HostServices services = await _main.ServicesAsync();
        DocumentInstanceId documentInstanceId = SelectedHistoryDocument.DocumentInstanceId;
        int generation = _main.LibraryGeneration;
        (Result<IReadOnlyList<DocumentCommitDetail>> commits, Result<IReadOnlyList<Page>> pages) =
            await Task.Run(async () =>
                (await services.DocumentTrees.ListDocumentCommitsAsync(documentInstanceId),
                    await services.Pages.ListPagesAsync(documentInstanceId)));
        if (!_main.IsCurrentLibraryContext(services, generation) ||
            SelectedHistoryDocument?.DocumentInstanceId != documentInstanceId)
        {
            return;
        }

        if (commits.IsFailure)
        {
            Status = $"无法加载文档版本历史：{commits.ErrorMessage}";
            return;
        }

        IReadOnlyList<Page> pageList = pages.IsSuccess ? pages.Value : Array.Empty<Page>();

        IReadOnlyList<DocumentCommitDetail> details = commits.Value;
        List<DocumentCommitViewModel> rows = details
            .Select(detail => new DocumentCommitViewModel(detail, pageList, RevertCommitPageAsync))
            .ToList();

        // Map every contained page revision to its commit row so revert commits can link
        // back to the row that holds the revision they restored.
        Dictionary<string, int> commitIndexByRevision = new();
        for (int i = 0; i < details.Count; i++)
        {
            foreach (DocumentCommitPage page in details[i].Pages)
            {
                commitIndexByRevision[page.TreeRevisionId.ToString()] = i;
            }
        }

        for (int i = 0; i < rows.Count; i++)
        {
            rows[i].IsNewest = i == 0;
            rows[i].IsOldest = i == rows.Count - 1;
            rows[i].IsCurrent = i == 0;
            // The list is newest-first, so a revert target (an older commit) sits further down.
            if (rows[i].RevertedFromRevisionId is { } target
                && commitIndexByRevision.TryGetValue(target, out int targetIndex)
                && targetIndex > i)
            {
                rows[i].RevertRowOffset = targetIndex - i;
            }
        }

        foreach (DocumentCommitViewModel row in rows)
        {
            DocumentCommits.Add(row);
        }
    }

    private async Task RevertCommitPageAsync(DocumentCommitPageViewModel page)
    {
        using IDisposable? operation = _operations.TryEnter();
        if (operation is null || !IsBoundLibraryCurrent)
        {
            return;
        }

        if (SelectedHistoryDocument is null || SelectedHistoryDocument.IsPendingRegistration)
        {
            return;
        }

        ConfirmDialogResult? choice = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                "恢复页面版本",
                $"确定要将“{page.PageLabel}”恢复到版本 {page.TreeRevisionId} 吗？这将创建一个新的提交。",
                "恢复",
                confirmDanger: true));
        if (choice != ConfirmDialogResult.Confirm)
        {
            return;
        }

        HostServices services = await _main.ServicesAsync();
        int generation = _main.LibraryGeneration;
        DocumentInstanceId documentId = SelectedHistoryDocument.DocumentInstanceId;
        PageId pageId = page.PageId;
        DocumentTreeRevisionId revisionId = page.TreeRevisionId;
        Result<DocumentTreeRevision> result = await Task.Run(() => services.DocumentTrees.RevertToRevisionAsync(
            documentId, pageId, revisionId));
        if (!_main.IsCurrentLibraryContext(services, generation) ||
            SelectedHistoryDocument?.DocumentInstanceId != documentId)
        {
            return;
        }

        if (result.IsFailure)
        {
            Status = $"恢复页面版本失败：{result.ErrorMessage}";
            Raise(nameof(Status));
            _main.Report(Status);
            return;
        }

        await LoadDocumentCommitsAsync();
        Status = $"已恢复“{page.PageLabel}”到版本 {result.Value.TreeRevisionId}。";
        Raise(nameof(Status));
        _main.Report(Status);
    }

    private async Task CancelPendingFileRegistrationAsync(string path)
    {
        _pendingFileRegistrations.Remove(path);
        Status = "已取消关联文件注册。";
        Raise(nameof(Status));
        _main.Report(Status);
        await RefreshLinkedFilesAsync();
    }

    private async Task SetPrimaryDocumentAsync(DocumentInstanceId documentInstanceId)
    {
        if (_itemId is null)
        {
            Status = "请先保存题录，再设置主要文件。";
            return;
        }

        // Staged until save; the linked-files card marks the row right away.
        _pendingPrimaryDocumentId = documentInstanceId;
        Status = "主要文件已暂存，保存题录时生效。";
        Raise(nameof(Status));
        _main.Report(Status);
        await RefreshLinkedFilesAsync();
    }

    private static readonly (string FieldKey, string Role)[] DateFieldRoles =
    [
        ("IssuedDate", ItemDateRoles.Issued),
        ("AccessedDate", ItemDateRoles.Accessed),
        ("OriginalDate", ItemDateRoles.OriginalDate),
        ("EventDate", ItemDateRoles.EventDate),
        ("SubmittedDate", ItemDateRoles.Submitted)
    ];

    private IReadOnlyList<ItemDateInput> BuildDates()
    {
        List<ItemDateInput> dates = _loadedItem?.Dates
            .Select(static date => new ItemDateInput(
                date.Role,
                date.DatePartsJson,
                date.Circa,
                date.Season,
                date.Literal))
            .ToList() ?? [];
        foreach ((string fieldKey, string role) in DateFieldRoles)
        {
            // Every date role with a UI field is replaced from the form; roles without one
            // are preserved from the loaded item.
            if (role == ItemDateRoles.Issued || Fields.Concat(MoreFields).Any(field => field.Key == fieldKey))
            {
                ItemDate? original = _loadedItem?.Dates.FirstOrDefault(date => date.Role == role);
                if (original is not null && GetSavedFieldValue(fieldKey) == ItemDateText.Format(original, null))
                {
                    continue;
                }

                ReplaceDate(dates, role, GetSavedFieldValue(fieldKey));
            }
        }

        return dates;
    }

    private static void ReplaceDate(List<ItemDateInput> dates, string role, string value)
    {
        dates.RemoveAll(date => date.Role == role);
        ItemDateInput? replacement = BuildDate(role, value);
        if (replacement is not null)
        {
            dates.Add(replacement);
        }
    }

    private static ItemDateInput? BuildDate(string role, string value)
    {
        string? trimmed = NullIfWhiteSpace(value);
        if (trimmed is null)
        {
            return null;
        }

        return ItemDateText.Build(role, trimmed);
    }

    private string SerializeTags()
    {
        return JsonSerializer.Serialize(Tags.Select(tag => tag.Name).ToArray());
    }

    private string? GetOptionalFieldValue(string key, string? existingValue = null)
    {
        return Fields.Concat(MoreFields).Any(field => field.Key == key)
            ? NullIfWhiteSpace(GetSavedFieldValue(key))
            : existingValue;
    }

    private bool TryBuildCustomFieldsJson(out string customFieldsJson)
    {
        Dictionary<string, string> fields = new(StringComparer.Ordinal);
        foreach (ExtraCslRowViewModel row in ExtraCslRows)
        {
            string? value = NullIfWhiteSpace(row.Value);
            if (value is null)
            {
                continue;
            }

            if (!fields.TryAdd(row.Key, value))
            {
                Status = $"更多 CSL 字段存在重复的字段名：{row.Key}。";
                customFieldsJson = "{}";
                return false;
            }
        }

        customFieldsJson = JsonSerializer.Serialize(fields);
        return true;
    }

    private static string FormatDate(IEnumerable<ItemDate> dates, string role, string? fallback)
    {
        ItemDate? date = dates.FirstOrDefault(candidate => candidate.Role == role);
        return ItemDateText.Format(date, fallback);
    }

    private static IReadOnlyList<string> ReadTags(string tagsJson)
    {
        try
        {
            return TagNormalizer.NormalizeMany(JsonSerializer.Deserialize<string[]>(tagsJson));
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void LoadTags(string tagsJson)
    {
        Tags.Clear();
        foreach (string name in ReadTags(tagsJson))
        {
            Tags.Add(new EditorTagViewModel(name, RemoveTag));
        }

        NewTagName = "";
        IsTagEditorOpen = false;
    }

    private void LoadExtraCslRows(string customFieldsJson)
    {
        ExtraCslRows.Clear();
        try
        {
            using JsonDocument document = JsonDocument.Parse(customFieldsJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                {
                    string value = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString() ?? ""
                        : property.Value.GetRawText();
                    ExtraCslRows.Add(CreateExtraCslRow(
                        property.Name,
                        ExtraCslVariableCatalog.Find(property.Name),
                        value));
                }
            }
        }
        catch (JsonException)
        {
            // Unparseable legacy JSON simply yields no rows; nothing is overwritten until save.
        }

        RefreshExtraCslVariableChoices();
    }

    private Task AddExtraCslRow()
    {
        if (SelectedExtraCslVariable is not { } option)
        {
            return Task.CompletedTask;
        }

        ExtraCslRows.Add(CreateExtraCslRow(option.Key, option));
        SelectedExtraCslVariable = null;
        RefreshExtraCslVariableChoices();
        return Task.CompletedTask;
    }

    private ExtraCslRowViewModel CreateExtraCslRow(string key, ExtraCslVariableOption? option, string value = "")
    {
        ExtraCslRowViewModel row = new(
            key,
            option?.Label ?? key,
            option?.IsMultiline ?? false,
            RemoveExtraCslRow);
        row.ValueChanged = OnExtraCslRowValueChanged;
        row.Value = value;
        return row;
    }

    private void RemoveExtraCslRow(ExtraCslRowViewModel row)
    {
        if (row.IsProjection)
        {
            row.Value = "";
            return;
        }

        ExtraCslRows.Remove(row);
        RefreshExtraCslVariableChoices();
        SyncExtraCslFieldValues(row.Key, "");
    }

    /// <summary>Form field → extra-CSL row: writes into the shared <see cref="ExtraCslRows" />
    /// collection and keeps projected rows as the single editor for their CSL variable.</summary>
    private void OnExtraCslFieldValueChanged(ItemFieldDescriptor field, string value)
    {
        if (_suppressProjectionSync || field.ExtraCslVariableKey is null)
        {
            return;
        }

        string key = field.ExtraCslVariableKey;
        string? trimmed = NullIfWhiteSpace(value);
        ExtraCslRowViewModel? row = ExtraCslRows.FirstOrDefault(candidate =>
            string.Equals(candidate.Key, key, StringComparison.Ordinal));
        if (trimmed is null)
        {
            if (row is not null)
            {
                if (row.IsProjection)
                {
                    row.Value = "";
                }
                else
                {
                    RemoveExtraCslRow(row);
                }
            }

            return;
        }

        if (row is null)
        {
            row = CreateExtraCslRow(key, ExtraCslVariableCatalog.Find(key), trimmed);
            ExtraCslRows.Add(row);
            RefreshExtraCslVariableChoices();
        }
        else
        {
            row.Value = trimmed;
        }
    }

    /// <summary>Extra-CSL row → form field: row edits, additions and removals are mirrored
    /// onto any extra-CSL-backed projection field for the same variable.</summary>
    private void OnExtraCslRowValueChanged(ExtraCslRowViewModel row)
    {
        if (_suppressProjectionSync)
        {
            return;
        }

        SyncExtraCslFieldValues(row.Key, row.Value);
    }

    private void SyncExtraCslFieldValues(string variableKey, string value)
    {
        _suppressProjectionSync = true;
        try
        {
            foreach (ItemFieldDescriptor field in Fields.Concat(MoreFields))
            {
                if (field.IsExtraCslBacked &&
                    string.Equals(field.ExtraCslVariableKey, variableKey, StringComparison.Ordinal))
                {
                    field.Value = value;
                }
            }
        }
        finally
        {
            _suppressProjectionSync = false;
        }
    }

    private void RefreshExtraCslVariableChoices()
    {
        AvailableExtraCslVariables.Clear();
        foreach (ExtraCslVariableOption option in ExtraCslVariableCatalog.Options)
        {
            if (ExtraCslRows.Any(row =>
                    row is not null && string.Equals(row.Key, option.Key, StringComparison.Ordinal)))
            {
                continue;
            }

            AvailableExtraCslVariables.Add(option);
        }
    }

    private void SynchronizeExtraCslProjectionRows()
    {
        HashSet<string> projectionKeys = Fields
            .Where(field => field.IsExtraCslBacked && field.ExtraCslVariableKey is not null)
            .Select(field => field.ExtraCslVariableKey!)
            .ToHashSet(StringComparer.Ordinal);

        foreach (ExtraCslRowViewModel row in ExtraCslRows.ToArray())
        {
            row.IsProjection = projectionKeys.Contains(row.Key);
            if (!row.IsProjection && string.IsNullOrWhiteSpace(row.Value))
            {
                ExtraCslRows.Remove(row);
            }
        }

        foreach (string key in projectionKeys)
        {
            ExtraCslRowViewModel? row = ExtraCslRows.FirstOrDefault(candidate =>
                string.Equals(candidate.Key, key, StringComparison.Ordinal));
            if (row is null)
            {
                row = CreateExtraCslRow(key, ExtraCslVariableCatalog.Find(key));
                ExtraCslRows.Add(row);
            }

            row.IsProjection = true;
        }

        RefreshExtraCslVariableChoices();
    }

    private static string? NullIfWhiteSpace(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private void OnProjectionFieldValueChanged(ItemFieldDescriptor field, string value)
    {
        if (_suppressProjectionSync || field.IdentifierScheme is null)
        {
            return;
        }

        if (_itemId is null)
        {
            SetProjectionValueForNewItem(field.IdentifierScheme, value);
        }
        else
        {
            SetProjectionValueForLoadedItem(field.IdentifierScheme, value);
        }
    }

    private void SetProjectionValueForNewItem(string scheme, string value)
    {
        _pendingIdentifiers.RemoveAll(input =>
            string.Equals(input.Scheme, scheme, StringComparison.OrdinalIgnoreCase));
        for (int i = Identifiers.Count - 1; i >= 0; i--)
        {
            if (Identifiers[i].IsPending &&
                string.Equals(Identifiers[i].Scheme, scheme, StringComparison.OrdinalIgnoreCase))
            {
                Identifiers.RemoveAt(i);
            }
        }

        string? trimmed = NullIfWhiteSpace(value);
        if (trimmed is not null)
        {
            ItemIdentifierInput input = new(scheme, trimmed, null);
            _pendingIdentifiers.Add(input);
            Identifiers.Add(new IdentifierItemViewModel(input));
        }
    }

    private void SetProjectionValueForLoadedItem(string scheme, string value)
    {
        // For an already-saved item the change is staged and applied to the database on save;
        // the identifiers card reflects the staged value immediately.
        _projectionStaged[scheme] = NullIfWhiteSpace(value) is { } trimmed
            ? new ItemIdentifierInput(scheme, trimmed, null)
            : null;
        RebuildProjectionRows();
    }

    private void RebuildProjectionRows()
    {
        for (int i = Identifiers.Count - 1; i >= 0; i--)
        {
            if (_projectionStaged.ContainsKey(Identifiers[i].Scheme))
            {
                Identifiers.RemoveAt(i);
            }
        }

        foreach ((string _, ItemIdentifierInput? staged) in _projectionStaged)
        {
            if (staged is not null)
            {
                Identifiers.Add(new IdentifierItemViewModel(staged));
            }
        }
    }

    /// <summary>Upserts one scheme's projection: removes persisted rows that differ from the
    /// staged value and adds the staged value when missing.</summary>
    private async Task<Result> ApplyProjectionIdentifierAsync(HostServices services, string scheme,
        ItemIdentifierInput? staged)
    {
        if (_itemId is null)
        {
            return Result.Success();
        }

        ItemId itemId = _itemId.Value;
        return await Task.Run(async () =>
        {
            Result<IReadOnlyList<ItemIdentifier>> identifiers =
                await services.Items.ListIdentifiersAsync(itemId);
            if (identifiers.IsFailure)
            {
                return Result.Failure(
                    identifiers.ErrorCode ?? AppErrorCodes.DatabaseError,
                    identifiers.ErrorMessage ?? "无法读取现有标识符。");
            }

            List<ItemIdentifier> persisted = identifiers.Value
                .Where(identifier => string.Equals(identifier.Scheme, scheme, StringComparison.OrdinalIgnoreCase))
                .ToList();
            bool alreadyStored = staged is not null &&
                                 persisted.Any(identifier =>
                                     string.Equals(identifier.Value, staged.Value, StringComparison.Ordinal));
            if (alreadyStored)
            {
                return Result.Success();
            }

            foreach (ItemIdentifier identifier in persisted)
            {
                Result removed = await services.Items.RemoveIdentifierAsync(itemId, identifier.IdentifierId);
                if (removed.IsFailure)
                {
                    return removed;
                }
            }

            if (staged is not null)
            {
                Result<ItemIdentifier> added =
                    await services.Items.AddIdentifierAsync(itemId, staged.Scheme, staged.Value, staged.Note);
                if (added.IsFailure)
                {
                    return Result.Failure(
                        added.ErrorCode ?? AppErrorCodes.DatabaseError,
                        added.ErrorMessage ?? "无法写入标识符。");
                }
            }

            return Result.Success();
        });
    }

    private async Task<IReadOnlyList<string>> ApplyStagedFileOpsAsync(HostServices services)
    {
        if (_itemId is not { } itemId)
        {
            return [];
        }

        List<string> failures = [];
        int generation = _main.LibraryGeneration;

        DocumentInstanceId[] removals = _pendingDocumentRemovals.ToArray();
        if (removals.Length > 0)
        {
            DocumentRemovalBatch removed = await _main.ModalOperations.RunAsync(
                new ModalOperationOptions("删除文档", "正在永久删除文档页面树及其全部历史...", true),
                async context =>
                {
                    // Translation runs are volatile host state: one still running would keep
                    // writing page_translations for a document that is about to disappear.
                    HashSet<DocumentInstanceId> translationBusy = [];
                    Result<IReadOnlyList<TranslationRunStatus>> translationRuns =
                        await services.TranslationRuns.ListAsync(context.CancellationToken);
                    if (translationRuns.IsSuccess)
                    {
                        translationBusy.UnionWith(translationRuns.Value
                            .Where(run => run.State == TranslationRunLifecycle.Running)
                            .Select(run => run.DocumentInstanceId));
                    }

                    List<(DocumentInstanceId Id, Result<DocumentInstanceRemoval> Result)> outcomes = [];
                    bool cancelled = false;
                    foreach (DocumentInstanceId documentId in removals)
                    {
                        if (context.CancellationToken.IsCancellationRequested)
                        {
                            cancelled = true;
                            break;
                        }

                        try
                        {
                            Result<DocumentInstanceRemoval> result = translationBusy.Contains(documentId)
                                ? Result<DocumentInstanceRemoval>.Failure(AppErrorCodes.InvalidState,
                                    "该文档存在正在运行的翻译任务，请先取消或等待其完成。")
                                : await services.Documents.RemoveDocumentInstanceAsync(itemId, documentId,
                                    context.CancellationToken);
                            outcomes.Add((documentId, result));
                            await context.ReportAsync(outcomes.Count, removals.Length, "正在删除文档...");
                        }
                        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
                        {
                            cancelled = true;
                            break;
                        }
                    }

                    return new DocumentRemovalBatch(outcomes, cancelled);
                });
            if (!_main.IsCurrentLibraryContext(services, generation) || _itemId != itemId)
            {
                return failures;
            }

            FileAssetId[] removedFileAssetIds = removed.Outcomes
                .Where(outcome => outcome.Result.IsSuccess)
                .SelectMany(outcome => outcome.Result.Value.FileAssetIds)
                .Distinct()
                .ToArray();
            if (removedFileAssetIds.Length > 0)
            {
                // Removal keeps the original FileAsset records; schedule them as GC candidates
                // exactly like permanent item purge does.
                LibraryShellViewModel.ScheduleFileAssetGc(services, removedFileAssetIds);
            }

            foreach ((DocumentInstanceId id, Result<DocumentInstanceRemoval> result) in removed.Outcomes)
            {
                if (result.IsSuccess)
                {
                    _pendingDocumentRemovals.Remove(id);
                }
                else
                {
                    failures.Add($"删除文档：{result.ErrorMessage}");
                }
            }

            if (removed.IsCancelled)
            {
                failures.Add("删除文档已取消，未完成的移除仍保留为待保存更改。");
            }
        }

        foreach (string path in _pendingFileRegistrations.ToArray())
        {
            Result<FileAsset> asset = await Task.Run(() => services.Files.RegisterFileAsync(path));
            if (!_main.IsCurrentLibraryContext(services, generation) || _itemId != itemId)
            {
                return failures;
            }

            if (asset.IsFailure)
            {
                failures.Add($"注册关联文件 {Path.GetFileName(path)}：{asset.ErrorMessage ?? path}");
                continue;
            }

            string title = GetFieldValue("Title");
            Result<DocumentInstance> document = await Task.Run(() => services.Documents.AttachDocumentInstanceAsync(
                itemId,
                asset.Value.FileAssetId,
                DocumentInstanceType.PrimaryScan,
                title,
                false));
            if (!_main.IsCurrentLibraryContext(services, generation) || _itemId != itemId)
            {
                return failures;
            }

            if (document.IsFailure)
            {
                failures.Add($"关联文件 {Path.GetFileName(path)}：{document.ErrorMessage ?? path}");
                continue;
            }

            _pendingFileRegistrations.Remove(path);
        }

        if (_pendingPrimaryDocumentId is { } primaryDocumentId)
        {
            Result result = await Task.Run(() =>
                services.Documents.SetPrimaryDocumentInstanceAsync(itemId, primaryDocumentId));
            if (!_main.IsCurrentLibraryContext(services, generation) || _itemId != itemId)
            {
                return failures;
            }

            if (result.IsSuccess)
            {
                _pendingPrimaryDocumentId = null;
            }
            else
            {
                failures.Add($"设置主要文件：{result.ErrorMessage}");
            }
        }

        await RefreshLinkedFilesAsync();
        return failures;
    }

    private sealed record DocumentRemovalBatch(
        IReadOnlyList<(DocumentInstanceId Id, Result<DocumentInstanceRemoval> Result)> Outcomes,
        bool IsCancelled) : IOperationOutcome
    {
        public bool IsSuccess => !IsCancelled && Outcomes.All(outcome => outcome.Result.IsSuccess);

        public string? ErrorMessage =>
            Outcomes.FirstOrDefault(outcome => outcome.Result.IsFailure).Result?.ErrorMessage;
    }

    private void SyncProjectionFields()
    {
        _suppressProjectionSync = true;
        try
        {
            foreach (ItemFieldDescriptor field in Fields.Concat(MoreFields))
            {
                if (field.IsIdentifierBacked && field.IdentifierScheme is not null)
                {
                    field.Value = CurrentProjectionValue(field.IdentifierScheme);
                    continue;
                }

                if (field.IsExtraCslBacked && field.ExtraCslVariableKey is not null)
                {
                    field.Value = ExtraCslRows.ToArray().LastOrDefault(row =>
                            row is not null && string.Equals(row.Key, field.ExtraCslVariableKey,
                                StringComparison.Ordinal))
                        ?.Value ?? "";
                }
            }
        }
        finally
        {
            _suppressProjectionSync = false;
        }
    }

    private string CurrentProjectionValue(string scheme)
    {
        if (_projectionStaged.TryGetValue(scheme, out ItemIdentifierInput? staged))
        {
            return staged?.Value ?? "";
        }

        return _pendingIdentifiers.ToArray().LastOrDefault(input =>
                   input is not null && string.Equals(input.Scheme, scheme, StringComparison.OrdinalIgnoreCase))?.Value
               ?? Identifiers.ToArray().LastOrDefault(row =>
                       row is not null && !row.IsPending &&
                       string.Equals(row.Scheme, scheme, StringComparison.OrdinalIgnoreCase))
                   ?.ItemIdentifier?.Value
               ?? "";
    }

    private Task AddCreatorAsync()
    {
        ItemFieldDescriptor? creatorField = GetCreatorField();
        creatorField?.Creators.Add(CreateCreatorItem());
        Raise(nameof(Creators));
        return Task.CompletedTask;
    }

    private CreatorItemViewModel CreateCreatorItem()
    {
        CreatorItemViewModel creator = new(RemoveCreator);
        ApplyRoleOptions(creator);
        return creator;
    }

    private void UpdateCreatorRoles(CslItemTypeProfile? profile)
    {
        _creatorRoleOptions = profile is null
            ? CreatorItemViewModel.DefaultRoleOptions()
            : profile.CreatorRoles
                .Select(role => new CreatorRoleOption(role, ItemCreatorRoles.DisplayLabelFor(role)))
                .ToArray();
        foreach (CreatorItemViewModel creator in _creatorCache)
        {
            ApplyRoleOptions(creator);
        }
    }

    private void ApplyRoleOptions(CreatorItemViewModel creator)
    {
        IReadOnlyList<CreatorRoleOption> options = _creatorRoleOptions;
        if (options.All(option => option.Key != creator.Role))
        {
            // Keep the loaded role selectable even when the current profile does not list it.
            options = options
                .Append(new CreatorRoleOption(creator.Role, ItemCreatorRoles.DisplayLabelFor(creator.Role)))
                .ToArray();
        }

        creator.AvailableRoles = options;
    }

    private void RemoveCreator(CreatorItemViewModel creator)
    {
        GetCreatorField()?.Creators.Remove(creator);
        _creatorCache.Remove(creator);
    }

    private ItemFieldDescriptor? GetCreatorField()
    {
        return Fields.FirstOrDefault(f => f.Type == "CreatorList");
    }

    private void SetFieldValue(string key, string value)
    {
        ItemFieldDescriptor? field = Fields.Concat(MoreFields).FirstOrDefault(f => f.Key == key);
        if (field is null)
        {
            return;
        }

        field.Value = value;
        RaiseEditorFieldProxies();
    }

    private void RaiseEditorFieldProxies()
    {
        Raise(nameof(Title));
        Raise(nameof(PublicationTitle));
        Raise(nameof(IssuedDate));
        Raise(nameof(Creators));
    }

    private void UpdateUnsavedCslPreviewState()
    {
        if (ItemType == "general")
        {
            HasCslPreviewWarning = true;
            CslPreviewText = "当前为通用文献，无法直接生成 CSL 引用。请先指定具体类型。";
            return;
        }

        if (_itemId is null)
        {
            HasCslPreviewWarning = false;
            CslPreviewText = "保存题录后可使用默认 CSL 样式预览。";
        }
    }

    private async Task RefreshCslPreviewAsync()
    {
        using IDisposable? operation = _operations.TryEnter();
        if (operation is null || !IsBoundLibraryCurrent || _main.IsRemoteSession)
        {
            return;
        }

        int previewGeneration = ++_cslPreviewGeneration;
        if (_itemId is null || ItemType == "general")
        {
            UpdateUnsavedCslPreviewState();
            return;
        }

        ItemId itemId = _itemId.Value;
        int libraryGeneration = _main.LibraryGeneration;
        string itemType = ItemType;
        HostServices services = await _main.ServicesAsync();
        Result<CslRenderResult> rendered =
            await Task.Run(() => services.CslRenderer.RenderAsync(new CslRenderRequest([itemId])));
        if (!_main.IsCurrentLibraryContext(services, libraryGeneration) || _itemId != itemId || ItemType != itemType ||
            previewGeneration != _cslPreviewGeneration)
        {
            return;
        }

        if (rendered.IsFailure)
        {
            HasCslPreviewWarning = true;
            CslPreviewText = rendered.ErrorMessage ?? "无法生成 CSL 预览。";
            return;
        }

        HasCslPreviewWarning = rendered.Value.Warnings.Count > 0;
        CslPreviewText = rendered.Value.RenderedText;
    }

    public Task RefreshStylePreviewAsync()
    {
        return RefreshCslPreviewAsync();
    }

    private void RaiseAll()
    {
        foreach (string property in new[]
                 {
                     nameof(ItemType),
                     nameof(SelectedItemTypeOption),
                     nameof(Status),
                     nameof(IsExtendedSectionEmpty),
                     nameof(CslPreviewText),
                     nameof(HasCslPreviewWarning),
                     nameof(IdentifierScheme),
                     nameof(IdentifierValue),
                     nameof(IdentifierNote),
                     nameof(IsMergedSource),
                     nameof(MergedIntoItemIdText),
                     nameof(MergedBannerText)
                 })
        {
            Raise(property);
        }

        RaiseEditorFieldProxies();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_editorDisposed)
        {
            _editorDisposed = true;
            _itemId = null;
            _cslPreviewGeneration++;
            _buildFieldsGeneration++;
            _operations.Dispose();
            _itemTypeRequests.Dispose();
            _fieldSubscriptions.Dispose();
        }

        base.Dispose(disposing);
    }

    internal async Task DetachLibraryContextAsync()
    {
        await _operations.DisposeAsync();
        _operations = new AsyncOperationLifetime();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _operations.DisposeAsync();
        _loadGate.Dispose();
    }
}
