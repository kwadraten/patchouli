using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UI.ViewModels.Core;
using Patchouli.UI.ViewModels.Editor;
using Patchouli.UseCases.ItemRead;
using TagEditorCommand = CommunityToolkit.Mvvm.Input.RelayCommand;

namespace Patchouli.UI.ViewModels;

public sealed partial class ItemInspectorViewModel : ViewModelBase, IAsyncDisposable
{
    private static readonly TimeSpan LoadRequestThrottle = TimeSpan.Zero;
    private readonly Func<Task<IItemService>> _itemServiceFactory;
    private readonly Func<Task<IItemTagService>> _tagServiceFactory;
    private readonly Func<Task<ICslItemTypeProfileService>> _profileServiceFactory;
    private readonly Func<Task<ICollectionService>> _collectionServiceFactory;
    private readonly Subject<Unit> _loadRequests = new();
    private readonly AsyncOperationLifetime _loadLifetime = new();
    private ItemId? _currentItemId;
    private Func<ItemId, string, bool, Task<bool>>? _remoteTagEdit;
    private ItemId? _latestLoadId;
    private TaskCompletionSource? _latestLoadCompletion;
    private bool _isDisposed;

    public ItemInspectorViewModel(
        Func<Task<IItemService>> itemServiceFactory,
        Func<Task<IItemTagService>> tagServiceFactory,
        Func<Task<ICslItemTypeProfileService>> profileServiceFactory,
        Func<Task<ICollectionService>> collectionServiceFactory)
    {
        _itemServiceFactory = itemServiceFactory;
        _tagServiceFactory = tagServiceFactory;
        _profileServiceFactory = profileServiceFactory;
        _collectionServiceFactory = collectionServiceFactory;
        Groups = new ObservableCollection<InspectorGroupViewModel>();
        Tags = new ObservableCollection<InspectorTagViewModel>();
        Collections = new ObservableCollection<InspectorCollectionViewModel>();
        Sections = new ObservableCollection<object>();
        TagsSection = new InspectorTagsSectionViewModel(this);
        CollectionsSection = new InspectorCollectionsSectionViewModel(this);
        Register(TagsSection);
        Register(CollectionsSection);
        AddTagCommand = new AsyncCommand(AddTagAsync, () => _currentItemId.HasValue);
        ToggleTagEditorCommand = new TagEditorCommand(
            () => IsTagEditorOpen = _currentItemId.HasValue && !IsTagEditorOpen,
            () => _currentItemId.HasValue);
        IScheduler uiScheduler = SynchronizationContext.Current is { } synchronizationContext
            ? new SynchronizationContextScheduler(synchronizationContext)
            : CurrentThreadScheduler.Instance;
        Register(ReactiveUiFlow.SubscribeLatest(
            _loadRequests,
            LoadRequestThrottle,
            TaskPoolScheduler.Default,
            uiScheduler,
            LoadLatestAsync,
            exception => UnexpectedExceptions.Sink.Report(exception, "item-inspector-load"), _loadLifetime));
    }

    [ObservableProperty] public partial string Title { get; private set; } = "";

    [ObservableProperty] public partial string Subtitle { get; private set; } = "";

    [ObservableProperty] public partial bool IsEmpty { get; private set; } = true;

    [ObservableProperty] public partial string UnavailableStatus { get; private set; } = "";

    public bool HasContent => !IsEmpty;
    public ObservableCollection<InspectorGroupViewModel> Groups { get; }
    public ObservableCollection<InspectorTagViewModel> Tags { get; }

    public ObservableCollection<InspectorCollectionViewModel> Collections { get; }

    public ObservableCollection<object> Sections { get; }

    internal InspectorTagsSectionViewModel TagsSection { get; }

    internal InspectorCollectionsSectionViewModel CollectionsSection { get; }

    [ObservableProperty] public partial string NewTagName { get; set; } = "";

    [ObservableProperty] public partial bool IsTagEditorOpen { get; private set; }

    public AsyncCommand AddTagCommand { get; }
    public TagEditorCommand ToggleTagEditorCommand { get; }

    private async Task AddTagAsync()
    {
        if (_currentItemId is not { } itemId)
        {
            return;
        }

        string? normalized = TagNormalizer.Normalize(NewTagName);
        if (normalized is null)
        {
            return;
        }

        if (_remoteTagEdit is { } edit)
        {
            if (await edit(itemId, normalized, true) && _currentItemId == itemId &&
                TagNormalizer.Normalize(NewTagName) == normalized)
            {
                NewTagName = "";
            }

            return;
        }

        IItemTagService tagService = await _tagServiceFactory();
        if (_currentItemId != itemId || _remoteTagEdit is not null)
        {
            return;
        }

        Result result = await tagService.AddTagsToItemsAsync([itemId], [normalized]);
        if (result.IsSuccess && _currentItemId == itemId)
        {
            NewTagName = "";
            await LoadAsync(itemId);
        }
    }

    private async Task RemoveTagAsync(InspectorTagViewModel tag)
    {
        if (_currentItemId is not { } itemId)
        {
            return;
        }

        if (_remoteTagEdit is { } edit)
        {
            await edit(itemId, tag.Name, false);
            return;
        }

        IItemTagService tagService = await _tagServiceFactory();
        if (_currentItemId != itemId || _remoteTagEdit is not null)
        {
            return;
        }

        Result result = await tagService.RemoveTagFromItemsAsync([itemId], tag.Name);
        if (result.IsSuccess && _currentItemId == itemId)
        {
            await LoadAsync(itemId);
        }
    }

    private async Task<IReadOnlyList<string>> LoadCollectionNamesAsync(ItemId itemId,
        CancellationToken cancellationToken)
    {
        ICollectionService collectionService = await Task.Run(_collectionServiceFactory, cancellationToken);
        Result<IReadOnlyList<CollectionId>> membership =
            await Task.Run(() => collectionService.GetItemCollectionIdsAsync(itemId, cancellationToken),
                cancellationToken);
        if (membership.IsFailure || membership.Value.Count == 0)
        {
            return [];
        }

        Result<IReadOnlyList<Collection>> catalog =
            await Task.Run(() => collectionService.ListCollectionsAsync(cancellationToken), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (catalog.IsFailure)
        {
            return [];
        }

        HashSet<CollectionId> memberOf = membership.Value.ToHashSet();
        return catalog.Value.Where(collection => memberOf.Contains(collection.CollectionId))
            .Select(collection => collection.Name)
            .ToArray();
    }

    public Task LoadAsync(ItemId? itemId)
    {
        return LoadAsync(itemId, CancellationToken.None);
    }

    public Task LoadAsync(ItemId? itemId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_isDisposed)
        {
            return Task.CompletedTask;
        }

        _latestLoadCompletion?.TrySetResult();
        _latestLoadCompletion =
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _latestLoadId = itemId;
        _loadRequests.OnNext(Unit.Default);
        return _latestLoadCompletion.Task.WaitAsync(cancellationToken);
    }

    private async Task LoadLatestAsync(CancellationToken cancellationToken)
    {
        if (_latestLoadCompletion is not { } completion)
        {
            return;
        }

        try
        {
            await LoadCoreAsync(_latestLoadId, completion, cancellationToken);
        }
        finally
        {
            completion.TrySetResult();
        }
    }

    private async Task LoadCoreAsync(ItemId? itemId, TaskCompletionSource completion,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (itemId is null)
        {
            Clear();
            return;
        }

        try
        {
            IItemService itemService = await Task.Run(_itemServiceFactory, cancellationToken);
            Result<ItemMetadata> result =
                await Task.Run(() => itemService.GetItemAsync(itemId.Value), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_latestLoadCompletion, completion))
            {
                return;
            }

            if (result.IsFailure || result.Value is null)
            {
                Clear();
                return;
            }

            ItemMetadata metadata = result.Value;
            IReadOnlyList<string> collections = await LoadCollectionNamesAsync(metadata.ItemId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_latestLoadCompletion, completion))
            {
                return;
            }

            ICslItemTypeProfileService profileService = await Task.Run(_profileServiceFactory, cancellationToken);
            Result<CslItemTypeProfile> profile = await Task.Run(
                () => profileService.GetProfileAsync(metadata.ItemType), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (ReferenceEquals(_latestLoadCompletion, completion))
            {
                Project(metadata, collections, profile.IsSuccess ? profile.Value.FieldLabels : EmptyFieldLabels,
                    metadata.ItemId);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
        _isDisposed = true;
        if (disposing)
        {
            _loadLifetime.Dispose();
            _latestLoadCompletion?.TrySetResult();
        }

        base.Dispose(disposing);
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _loadLifetime.DisposeAsync();
    }

    public void Clear()
    {
        CancelLocalProjection();
        UnavailableStatus = "";
        Title = "";
        Subtitle = "";
        IsEmpty = true;
        SetEditableItem(null);
        Groups.Clear();
        Tags.Clear();
        Collections.Clear();
        Sections.Clear();
        Raise(nameof(Tags));
        Raise(nameof(Collections));
        Raise(nameof(Sections));
    }

    public void ShowUnavailableStatus(string message)
    {
        Clear();
        UnavailableStatus = message;
    }

    public void LoadFromRemoteMetadata(LibraryId libraryId, LibraryItemMetadata item,
        IReadOnlyList<CollectionId> collections, IReadOnlyDictionary<CollectionId, string> collectionNames,
        Func<ItemId, string, bool, Task<bool>>? editTag)
    {
        CancelLocalProjection();
        ItemMetadata metadata = new(item.ItemId, libraryId, item.ItemType, item.CitationKey, item.Title,
            item.Subtitle, item.TitleShort, item.CreatorsJson,
            item.Creators.Select(creator => new ItemCreator("", item.ItemId, creator.Role, creator.Family,
                creator.Given, creator.Literal, creator.Suffix, creator.Particles, creator.SequenceIndex,
                item.UpdatedAt)).ToArray(),
            item.Date,
            item.Dates.Select(date => new ItemDate("", item.ItemId, date.Role, date.DatePartsJson, date.Circa,
                date.Season, date.Literal, item.UpdatedAt)).ToArray(),
            item.Identifiers.Select(identifier => new ItemIdentifier(default, item.ItemId, identifier.Scheme,
                identifier.Value, identifier.Note, item.UpdatedAt)).ToArray(),
            item.PublicationTitle, item.ContainerTitleShort, item.CollectionTitle, item.Publisher, item.Place,
            item.Edition, item.Genre, item.Number, item.ChapterNumber, item.Volume, item.Version, item.Issue,
            item.Pages, item.Language, item.Status, item.Note, item.Abstract, item.TagsJson, item.CollectionsJson,
            item.CustomFieldsJson, item.UpdatedAt, item.UpdatedAt);
        _remoteTagEdit = editTag;
        string[] names = collections.Where(collectionNames.ContainsKey)
            .Select(id => collectionNames[id]).Order(StringComparer.Ordinal).ToArray();
        Project(metadata, names, EmptyFieldLabels, editTag is null ? null : item.ItemId);
    }

    private void CancelLocalProjection()
    {
        _latestLoadCompletion?.TrySetResult();
        _latestLoadCompletion = null;
    }

    private void SetEditableItem(ItemId? itemId)
    {
        _currentItemId = itemId;
        if (itemId is null)
        {
            _remoteTagEdit = null;
            IsTagEditorOpen = false;
            NewTagName = "";
        }

        AddTagCommand.NotifyCanExecuteChanged();
        ToggleTagEditorCommand.NotifyCanExecuteChanged();
    }

    private void Project(ItemMetadata metadata, IReadOnlyList<string> collections,
        IReadOnlyDictionary<string, string> fieldLabels, ItemId? editableItemId)
    {
        UnavailableStatus = "";
        Title = metadata.Title;
        Subtitle = metadata.ItemType;
        IsEmpty = false;
        SetEditableItem(editableItemId);

        Tags.Clear();
        Func<InspectorTagViewModel, Task>? removeTag = editableItemId is { } projectedId
            ? tag => _currentItemId == projectedId && Tags.Contains(tag) ? RemoveTagAsync(tag) : Task.CompletedTask
            : null;
        foreach (string tag in ParseTags(metadata.TagsJson).OrderBy(static t => t, StringComparer.Ordinal))
        {
            Tags.Add(new InspectorTagViewModel(tag, removeTag));
        }

        Collections.Clear();
        foreach (string collection in collections)
        {
            Collections.Add(new InspectorCollectionViewModel(collection));
        }

        Groups.Clear();

        InspectorGroupViewModel basic = new(UiText.Get("BasicInformation"));
        basic.Fields.Add(Field(UiText.Get("EntryType"), BibliographyText.ItemType(metadata.ItemType)));
        AddIfPresent(basic.Fields, UiText.Get("Title"), metadata.Title);
        AddIfPresent(basic.Fields, UiText.Get("Author"), FormatCreators(metadata.Creators));
        AddIfPresent(basic.Fields, UiText.Get("DatePublished"), ItemDateText.Format(
            metadata.Dates.FirstOrDefault(date => date.Role == ItemDateRoles.Issued), metadata.Date));
        AddIfPresent(basic.Fields, UiText.Get("Language"), metadata.Language);
        AddIfPresent(basic.Fields, UiText.Get("Status"), metadata.Status);
        AddIfPresent(basic.Fields, LabelFor(fieldLabels, "container-title", UiText.Get("PublicationSource")),
            metadata.PublicationTitle);
        AddIfPresent(basic.Fields, LabelFor(fieldLabels, "publisher", UiText.Get("PublisherInstitution")),
            metadata.Publisher);
        AddIfPresent(basic.Fields, UiText.Get("Conference"), metadata.CollectionTitle);
        AddIfPresent(basic.Fields, UiText.Get("Version"), metadata.Edition);
        AddIfPresent(basic.Fields, UiText.Get("Volume"), metadata.Volume);
        AddIfPresent(basic.Fields, UiText.Get("IssueNumberShort"), metadata.Issue);
        AddIfPresent(basic.Fields, UiText.Get("PageRange"), metadata.Pages);
        if (metadata.ItemType is not "manuscript" and not "collection")
        {
            AddIfPresent(basic.Fields, UiText.Get("PlaceOfPublication"), metadata.Place);
        }

        Dictionary<string, string> customFields = ParseCustomFields(metadata.CustomFieldsJson);
        if (customFields.TryGetValue("archive", out string? archive))
        {
            AddIfPresent(basic.Fields, LabelFor(fieldLabels, "archive", UiText.Get("Archive")), archive);
        }

        if (customFields.TryGetValue("archive_location", out string? archiveLoc))
        {
            AddIfPresent(basic.Fields, LabelFor(fieldLabels, "archive_location", UiText.Get("HoldingLocation")),
                archiveLoc);
        }

        if (customFields.TryGetValue("archive-place", out string? archivePlace))
        {
            AddIfPresent(basic.Fields, LabelFor(fieldLabels, "archive-place", UiText.Get("ArchiveLocationLabel")),
                archivePlace);
        }

        if (customFields.TryGetValue("archive_collection", out string? archiveCol))
        {
            AddIfPresent(basic.Fields, LabelFor(fieldLabels, "archive_collection", UiText.Get("ArchiveCollection")),
                archiveCol);
        }

        if (customFields.TryGetValue("event-title", out string? eventTitle))
        {
            AddIfPresent(basic.Fields, LabelFor(fieldLabels, "event-title", UiText.Get("ConferenceName")), eventTitle);
        }

        if (customFields.TryGetValue("event-place", out string? eventPlace))
        {
            AddIfPresent(basic.Fields, LabelFor(fieldLabels, "event-place", UiText.Get("ConferenceLocation")),
                eventPlace);
        }

        if (basic.Fields.Count > 0)
        {
            Groups.Add(basic);
        }

        if (metadata.Identifiers.Count > 0)
        {
            InspectorGroupViewModel identifiers = new(UiText.Get("Identifiers"));
            foreach (ItemIdentifier identifier in metadata.Identifiers.OrderBy(static i => i.Scheme,
                         StringComparer.Ordinal))
            {
                string schemeLabel;
                if (string.Equals(identifier.Scheme, BuiltInIdentifierSchemes.CallNumber,
                        StringComparison.OrdinalIgnoreCase))
                {
                    schemeLabel = fieldLabels.TryGetValue("call-number", out string? customCallNum)
                        ? BibliographyText.Field(customCallNum)
                        : metadata.ItemType is "manuscript" or "collection"
                            ? UiText.Get("ArchiveNumber")
                            : UiText.Get("CallNumber");
                }
                else if (string.Equals(identifier.Scheme, BuiltInIdentifierSchemes.ArXiv,
                             StringComparison.OrdinalIgnoreCase))
                {
                    schemeLabel = "arXiv";
                }
                else
                {
                    schemeLabel = identifier.Scheme.ToUpperInvariant();
                }

                identifiers.Fields.Add(Field(schemeLabel, identifier.Value));
            }

            Groups.Add(identifiers);
        }

        InspectorGroupViewModel extended = new(UiText.Get("AdditionalInformation"));
        HashSet<string> basicCustomKeys = new(StringComparer.Ordinal)
        {
            "archive", "archive_location", "archive-place", "archive_collection", "event-title", "event-place"
        };
        foreach ((string key, string value) in customFields.OrderBy(static kvp => kvp.Key, StringComparer.Ordinal))
        {
            if (basicCustomKeys.Contains(key))
            {
                continue;
            }

            ExtraCslVariableOption? option = ExtraCslVariableCatalog.Find(key);
            string label = fieldLabels.TryGetValue(key, out string? customLabel)
                ? BibliographyText.Field(customLabel)
                : option?.Label ?? (key == "original_biblatex_entry_type" ? UiText.Get("OriginalBibLaTeXType") : key);
            bool wrap = option?.IsMultiline ?? false;
            AddIfPresent(extended.Fields, label, value, wrap);
        }

        if (extended.Fields.Count > 0)
        {
            Groups.Add(extended);
        }

        InspectorGroupViewModel other = new(UiText.Get("Other"));
        AddIfPresent(other.Fields, UiText.Get("Subtitle"), metadata.Subtitle);
        AddIfPresent(other.Fields, UiText.Get("ShortTitle"), metadata.TitleShort);
        AddIfPresent(other.Fields, UiText.Get("Genre"), metadata.Genre);
        AddIfPresent(other.Fields, UiText.Get("Number"), metadata.Number);
        AddIfPresent(other.Fields, UiText.Get("ChapterNumber"), metadata.ChapterNumber);
        AddIfPresent(other.Fields, UiText.Get("VersionNumber"), metadata.Version);
        AddIfPresent(other.Fields, UiText.Get("CitationKey"), metadata.CitationKey);
        AddIfPresent(other.Fields, UiText.Get("Note"), metadata.Note, true);
        AddIfPresent(other.Fields, UiText.Get("Abstract"), metadata.Abstract, true);
        if (other.Fields.Count > 0)
        {
            Groups.Add(other);
        }

        Raise(nameof(Groups));

        Sections.Clear();
        if (Groups.Count > 0)
        {
            Sections.Add(Groups[0]);
        }

        Sections.Add(TagsSection);
        Sections.Add(CollectionsSection);
        foreach (InspectorGroupViewModel group in Groups.Skip(1))
        {
            Sections.Add(group);
        }

        Raise(nameof(Sections));
    }

    private static string LabelFor(IReadOnlyDictionary<string, string> fieldLabels, string fieldKey, string fallback)
    {
        return fieldLabels.TryGetValue(fieldKey, out string? label) ? BibliographyText.Field(label) : fallback;
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyFieldLabels =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static void AddIfPresent(Collection<InspectorFieldViewModel> fields, string label, string? value,
        bool wrap = false)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        fields.Add(new InspectorFieldViewModel(label, value.Trim(), wrap));
    }

    private static InspectorFieldViewModel Field(string label, string value, bool wrap = false)
    {
        return new InspectorFieldViewModel(label, value, wrap);
    }

    private static string FormatCreators(IReadOnlyList<ItemCreator> creators)
    {
        if (creators.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(", ", creators
            .OrderBy(static creator => creator.SequenceIndex)
            .Select(static creator => creator.DisplayName)
            .Where(static name => !string.IsNullOrWhiteSpace(name)));
    }

    private static IReadOnlyList<string> ParseTags(string tagsJson)
    {
        if (string.IsNullOrWhiteSpace(tagsJson))
        {
            return Array.Empty<string>();
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(tagsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<string>();
            }

            return document.RootElement.EnumerateArray()
                .Select(element => element.GetString())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static Dictionary<string, string> ParseCustomFields(string? json)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    string val = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? ""
                        : prop.Value.ToString();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        result[prop.Name] = val.Trim();
                    }
                }
            }
        }
        catch (JsonException)
        {
            return result;
        }

        return result;
    }
}

public sealed class InspectorTagsSectionViewModel : ViewModelBase
{
    private readonly ItemInspectorViewModel _parent;

    public InspectorTagsSectionViewModel(ItemInspectorViewModel parent)
    {
        _parent = parent;
        IObservable<EventPattern<PropertyChangedEventArgs>> parentPropertyChanged = Observable
            .FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                handler => _parent.PropertyChanged += handler,
                handler => _parent.PropertyChanged -= handler);
        Register(parentPropertyChanged
            .Where(pattern => pattern.EventArgs.PropertyName is nameof(ItemInspectorViewModel.IsTagEditorOpen)
                or nameof(ItemInspectorViewModel.NewTagName))
            .Subscribe(pattern => Raise(pattern.EventArgs.PropertyName)));
        Register(Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                handler => _parent.Tags.CollectionChanged += handler,
                handler => _parent.Tags.CollectionChanged -= handler)
            .Subscribe(_ => Raise(nameof(HasNoTags))));
    }

    public string Title => UiText.Get("Tags");
    public ObservableCollection<InspectorTagViewModel> Tags => _parent.Tags;
    public bool HasNoTags => Tags.Count == 0;

    public string NewTagName
    {
        get => _parent.NewTagName;
        set => _parent.NewTagName = value;
    }

    public bool IsTagEditorOpen => _parent.IsTagEditorOpen;
    public AsyncCommand AddTagCommand => _parent.AddTagCommand;
    public TagEditorCommand ToggleTagEditorCommand => _parent.ToggleTagEditorCommand;
}

public sealed class InspectorCollectionsSectionViewModel : ViewModelBase
{
    private readonly ItemInspectorViewModel _parent;

    public InspectorCollectionsSectionViewModel(ItemInspectorViewModel parent)
    {
        _parent = parent;
        Register(Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                handler => _parent.Collections.CollectionChanged += handler,
                handler => _parent.Collections.CollectionChanged -= handler)
            .Subscribe(_ => Raise(nameof(HasNoCollections))));
    }

    public string Title => UiText.Get("Collections");
    public ObservableCollection<InspectorCollectionViewModel> Collections => _parent.Collections;
    public bool HasNoCollections => Collections.Count == 0;
}

public sealed class InspectorTagViewModel : ViewModelBase
{
    public InspectorTagViewModel(string name, Func<InspectorTagViewModel, Task>? remove)
    {
        Name = name;
        RemoveCommand = new AsyncCommand(() => remove?.Invoke(this) ?? Task.CompletedTask, () => remove is not null);
    }

    public string Name { get; }
    public AsyncCommand RemoveCommand { get; }
}

public sealed class InspectorCollectionViewModel : ViewModelBase
{
    public InspectorCollectionViewModel(string name)
    {
        Name = name;
    }

    public string Name { get; }
}

public sealed class InspectorGroupViewModel : ViewModelBase
{
    public InspectorGroupViewModel(string title)
    {
        Title = title;
        Fields = new ObservableCollection<InspectorFieldViewModel>();
    }

    public string Title { get; }
    public ObservableCollection<InspectorFieldViewModel> Fields { get; }
}

public sealed class InspectorFieldViewModel : ViewModelBase
{
    public InspectorFieldViewModel(string label, string value, bool wrapText)
    {
        Label = label;
        Value = value;
        WrapText = wrapText;
    }

    public string Label { get; }
    public string Value { get; }
    public bool WrapText { get; }
}
