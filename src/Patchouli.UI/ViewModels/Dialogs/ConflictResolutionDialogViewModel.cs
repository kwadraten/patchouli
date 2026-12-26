using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Bibliography.Biblatex;
using Patchouli.Core.Conflicts;
using Patchouli.UI.ViewModels.Core;

namespace Patchouli.UI.ViewModels.Dialogs;

public sealed record ConflictDialogResult(
    string ActionId,
    string? OptionId = null,
    IReadOnlyDictionary<string, string>? Choices = null);

public sealed record ConflictDialogOption(string OptionId, string Label, string Detail);

public sealed partial class ConflictFieldChoiceViewModel : ViewModelBase
{
    public ConflictFieldChoiceViewModel(string fieldKey, string label, string? localValue, string incomingValue)
    {
        FieldKey = fieldKey;
        Label = label;
        LocalValue = FormatValue(fieldKey, localValue);
        IncomingValue = FormatValue(fieldKey, incomingValue);
    }

    public string FieldKey { get; }
    public string Label { get; }
    public string LocalValue { get; }
    public string IncomingValue { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeepLocal))]
    [NotifyPropertyChangedFor(nameof(UseIncoming))]
    public partial string SelectedSide { get; set; } = BiblatexMappedItemMerge.ChoiceIncoming;

    public bool KeepLocal
    {
        get => string.Equals(SelectedSide, BiblatexMappedItemMerge.ChoiceLocal, StringComparison.Ordinal);
        set
        {
            if (value)
            {
                SelectedSide = BiblatexMappedItemMerge.ChoiceLocal;
            }
        }
    }

    public bool UseIncoming
    {
        get => string.Equals(SelectedSide, BiblatexMappedItemMerge.ChoiceIncoming, StringComparison.Ordinal);
        set
        {
            if (value)
            {
                SelectedSide = BiblatexMappedItemMerge.ChoiceIncoming;
            }
        }
    }

    private static string FormatValue(string fieldKey, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return UiText.Get("EmptyPlaceholder");
        }

        return fieldKey switch
        {
            "item_type" => LocalizeItemType(value),
            "creators" => FormatCreators(value),
            "dates" => FormatDates(value),
            "tags" => FormatStringArray(value),
            "identifiers" => FormatIdentifiers(value),
            _ => value
        };
    }

    private static string LocalizeItemType(string value)
    {
        return BibliographyText.ItemType(value);
    }

    private static string FormatCreators(string value)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return value;
            }

            string[] creators = document.RootElement.EnumerateArray()
                .Select(FormatCreator)
                .Where(static creator => creator.Length > 0)
                .ToArray();
            return creators.Length == 0
                ? UiText.Get("EmptyPlaceholder")
                : string.Join(UiText.Get("ClauseSeparator"), creators);
        }
        catch (JsonException)
        {
            return value;
        }
    }

    private static string FormatCreator(JsonElement creator)
    {
        string roleKey = ReadString(creator, "role") ?? "";
        string role = ItemCreatorRoles.Supported.Contains(roleKey)
            ? BibliographyText.CreatorRole(roleKey)
            : UiText.Get("Creators");
        string? literal = ReadString(creator, "literal");
        string name = literal ?? string.Join(" ", new[]
            {
                ReadString(creator, "given"),
                ReadString(creator, "particles"),
                ReadString(creator, "family"),
                ReadString(creator, "suffix")
            }
            .Where(static part => !string.IsNullOrWhiteSpace(part)));
        return string.IsNullOrWhiteSpace(name) ? "" : UiText.Format("LabelAndValue", role, name);
    }

    private static string FormatDates(string value)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return value;
            }

            string[] dates = document.RootElement.EnumerateArray()
                .Select(FormatDate)
                .Where(static date => date.Length > 0)
                .ToArray();
            return dates.Length == 0
                ? UiText.Get("EmptyPlaceholder")
                : string.Join(UiText.Get("ClauseSeparator"), dates);
        }
        catch (JsonException)
        {
            return value;
        }
    }

    private static string FormatDate(JsonElement date)
    {
        string role = ReadString(date, "role") switch
        {
            ItemDateRoles.Issued => UiText.Get("PublicationDate"),
            ItemDateRoles.Accessed => UiText.Get("AccessDate"),
            ItemDateRoles.OriginalDate => UiText.Get("OriginalDate"),
            ItemDateRoles.EventDate => UiText.Get("EventDate"),
            ItemDateRoles.Submitted => UiText.Get("SubmissionDate"),
            _ => UiText.Get("Date")
        };
        string? literal = ReadString(date, "literal");
        string? datePartsJson = ReadString(date, "date_parts_json");
        string display = literal ?? FormatDateParts(datePartsJson);
        return string.IsNullOrWhiteSpace(display) ? "" : UiText.Format("LabelAndValue", role, display);
    }

    private static string FormatDateParts(string? datePartsJson)
    {
        if (string.IsNullOrWhiteSpace(datePartsJson))
        {
            return "";
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(datePartsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return datePartsJson;
            }

            return string.Join(UiText.Get("ClauseSeparator"), document.RootElement.EnumerateArray()
                .Select(static parts =>
                    string.Join("-", parts.EnumerateArray().Select(static part => part.ToString()))));
        }
        catch (JsonException)
        {
            return datePartsJson;
        }
    }

    private static string FormatStringArray(string value)
    {
        try
        {
            string[]? values = JsonSerializer.Deserialize<string[]>(value);
            return values is null || values.Length == 0
                ? UiText.Get("EmptyPlaceholder")
                : string.Join(UiText.Get("ListSeparator"), values);
        }
        catch (JsonException)
        {
            return value;
        }
    }

    private static string FormatIdentifiers(string value)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return value;
            }

            string[] identifiers = document.RootElement.EnumerateArray()
                .Select(static identifier =>
                {
                    string? scheme = ReadString(identifier, "scheme");
                    string? identifierValue = ReadString(identifier, "value");
                    return string.IsNullOrWhiteSpace(identifierValue)
                        ? ""
                        : string.IsNullOrWhiteSpace(scheme)
                            ? identifierValue
                            : UiText.Format("LabelAndValue", scheme.ToUpperInvariant(), identifierValue);
                })
                .Where(static identifier => identifier.Length > 0)
                .ToArray();
            return identifiers.Length == 0
                ? UiText.Get("EmptyPlaceholder")
                : string.Join(UiText.Get("ClauseSeparator"), identifiers);
        }
        catch (JsonException)
        {
            return value;
        }
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement property) ||
            property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        string value = property.ToString().Trim();
        return value.Length == 0 ? null : value;
    }
}

public sealed partial class ConflictLinkChoiceViewModel : ViewModelBase
{
    public ConflictLinkChoiceViewModel(
        string sourceEntryKey,
        string sourceTitle,
        IReadOnlyList<ConflictDialogOption> options)
    {
        SourceEntryKey = sourceEntryKey;
        SourceTitle = sourceTitle;
        foreach (ConflictDialogOption option in options)
        {
            Options.Add(option);
        }

        SelectedOption = Options.FirstOrDefault();
    }

    public string SourceEntryKey { get; }
    public string SourceTitle { get; }
    public ObservableCollection<ConflictDialogOption> Options { get; } = new();

    [ObservableProperty] public partial ConflictDialogOption? SelectedOption { get; set; }
}

public sealed partial class ConflictDialogActionViewModel : ViewModelBase
{
    private readonly ConflictResolutionDialogViewModel _owner;

    public ConflictDialogActionViewModel(ConflictAction action, ConflictResolutionDialogViewModel owner)
    {
        ActionId = action.ActionId;
        Label = action.ActionId switch
        {
            "choose_fields" => UiText.Get("ApplyFieldChoices"),
            "resolve_links" => UiText.Get("ApplyLinkChoices"),
            _ => action.Label
        };
        Description = action.ActionId switch
        {
            "choose_fields" => UiText.Get("ChooseLocalOrImportedValuesForEach"),
            "resolve_links" => UiText.Get("ChooseAnExistingItemOrCreateOne"),
            _ => action.Description ?? ""
        };
        IsRecommended = action.IsRecommended;
        RequiresOption = action.RequiresOption;
        _owner = owner;
        SelectCommand = new AsyncCommand(() => _owner.SubmitAsync(ActionId));
    }

    public string ActionId { get; }
    public string Label { get; }
    public string Description { get; }
    public bool IsRecommended { get; }
    public bool RequiresOption { get; }

    [ObservableProperty] public partial bool IsEnabled { get; private set; }

    public AsyncCommand SelectCommand { get; }

    public void RefreshCanSubmit(bool canSubmit)
    {
        IsEnabled = !RequiresOption || canSubmit;
    }
}

public sealed partial class ConflictResolutionDialogViewModel : ViewModelBase
{
    private readonly bool _isConstructing;

    public ConflictResolutionDialogViewModel()
        : this(new ConflictDescriptor(
            "unknown", ConflictDomain.SnapshotSync, ConflictSeverity.Blocking,
            "unknown", "unknown", UiText.Get("LocalAndIncomingVersionsDiffer"),
            "", "", []))
    {
    }

    public ConflictResolutionDialogViewModel(
        ConflictDescriptor descriptor,
        IReadOnlyList<ConflictDialogOption>? options = null)
    {
        _isConstructing = true;
        ConflictCode = descriptor.ConflictCode;
        Title = descriptor.ConflictCode switch
        {
            Patchouli.Core.Conflicts.ConflictCode.BiblatexItemFieldConflict => UiText.Get("ResolveItemFieldConflicts"),
            Patchouli.Core.Conflicts.ConflictCode.BiblatexBatchLinkCandidates => UiText.Get("ResolveItemLinkConflicts"),
            Patchouli.Core.Conflicts.ConflictCode.ItemLevelBranch => UiText.Get("ResolveItemBranchStatusConflicts"),
            _ => UiText.Get("ResolveConflicts")
        };
        ConflictDescription = descriptor.ConflictCode switch
        {
            Patchouli.Core.Conflicts.ConflictCode.BiblatexItemFieldConflict =>
                UiText.Get("ImportedBibLaTeXFieldsDifferFromTheTarget"),
            Patchouli.Core.Conflicts.ConflictCode.BiblatexBatchLinkCandidates =>
                UiText.Get("SomeBibLaTeXEntriesHavePotentialMatchesLink"),
            Patchouli.Core.Conflicts.ConflictCode.ItemLevelBranch =>
                UiText.Get("ItemLifecycleStatesDifferAcrossBranchesChoose"),
            _ => descriptor.Summary
        };
        Severity = descriptor.Severity switch
        {
            ConflictSeverity.Blocking => UiText.Get("Required"),
            ConflictSeverity.Warning => UiText.Get("Warning"),
            _ => UiText.Get("Information")
        };
        SeverityDescription = descriptor.Severity switch
        {
            ConflictSeverity.Blocking => UiText.Get("ResolveThisConflictToContinue"),
            ConflictSeverity.Warning => UiText.Get("YouCanContinueRisksAndRecoveryActions"),
            _ => UiText.Get("YouCanContinue")
        };
        LocalContent = DescribeSnapshot(descriptor.LocalSnapshot, UiText.Get("NoLocalState"));
        IncomingContent = DescribeSnapshot(descriptor.IncomingSnapshot, UiText.Get("NoIncomingState"));
        IsFieldChoiceMode = string.Equals(
            descriptor.ConflictCode,
            Patchouli.Core.Conflicts.ConflictCode.BiblatexItemFieldConflict,
            StringComparison.Ordinal);
        IsLinkChoiceMode = string.Equals(
            descriptor.ConflictCode,
            Patchouli.Core.Conflicts.ConflictCode.BiblatexBatchLinkCandidates,
            StringComparison.Ordinal);

        if (IsFieldChoiceMode)
        {
            foreach (ConflictFieldChoiceViewModel row in BuildFieldChoices(descriptor))
            {
                FieldChoices.Add(row);
            }
        }
        else if (IsLinkChoiceMode)
        {
            foreach (ConflictLinkChoiceViewModel row in BuildLinkChoices(descriptor))
            {
                LinkChoices.Add(row);
            }
        }
        else
        {
            foreach (ConflictDialogOption option in options ?? descriptor.AvailableOptions.Select(option =>
                         new ConflictDialogOption(option.OptionId, option.Label, option.Detail)))
            {
                Options.Add(option);
            }
        }

        foreach (ConflictAction action in descriptor.RecommendedActions)
        {
            Actions.Add(new ConflictDialogActionViewModel(action, this));
        }

        Actions.Add(new ConflictDialogActionViewModel(
            new ConflictAction("leave_unresolved", UiText.Get("Defer"), UiText.Get("LeaveConflictUnresolved"), false),
            this));

        IObservable<Unit> optionsChanged = Observable
            .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                h => Options.CollectionChanged += h,
                h => Options.CollectionChanged -= h)
            .Select(_ => Unit.Default);

        optionsChanged
            .Select(_ => Options.Count > 0)
            .BindOutput(this, has => HasOptions = has, ImmediateScheduler.Instance, null, true, Options.Count > 0);

        _isConstructing = false;
        RefreshActionAvailability();
    }

    public string ConflictCode { get; }
    public string Title { get; }
    public string ConflictDescription { get; }
    public string Severity { get; }
    public string SeverityDescription { get; }
    public string LocalContent { get; }
    public string IncomingContent { get; }
    public bool IsFieldChoiceMode { get; }
    public bool IsLinkChoiceMode { get; }
    public bool IsSimpleOptionMode => !IsFieldChoiceMode && !IsLinkChoiceMode;
    public ObservableCollection<ConflictDialogActionViewModel> Actions { get; } = new();
    public ObservableCollection<ConflictDialogOption> Options { get; } = new();
    public ObservableCollection<ConflictFieldChoiceViewModel> FieldChoices { get; } = new();
    public ObservableCollection<ConflictLinkChoiceViewModel> LinkChoices { get; } = new();

    [ObservableProperty] public partial bool HasOptions { get; private set; }

    public bool ShowSnapshotPanels => IsSimpleOptionMode;

    [ObservableProperty] public partial ConflictDialogOption? SelectedOption { get; set; }

    partial void OnSelectedOptionChanged(ConflictDialogOption? value)
    {
        if (_isConstructing)
        {
            return;
        }

        RefreshActionAvailability();
    }

    public Action<object?>? RequestClose { get; set; }

    internal Task SubmitAsync(string actionId)
    {
        ConflictDialogActionViewModel? action = Actions.SingleOrDefault(candidate => candidate.ActionId == actionId);
        if (action is null || !action.IsEnabled)
        {
            return Task.CompletedTask;
        }

        IReadOnlyDictionary<string, string>? choices = null;
        if (IsFieldChoiceMode)
        {
            choices = FieldChoices.ToDictionary(
                static row => row.FieldKey,
                static row => row.SelectedSide,
                StringComparer.Ordinal);
        }
        else if (IsLinkChoiceMode)
        {
            choices = LinkChoices.ToDictionary(
                static row => row.SourceEntryKey,
                static row =>
                {
                    string optionId = row.SelectedOption?.OptionId ?? "";
                    int separator = optionId.IndexOf('|');
                    return separator < 0 ? optionId : optionId[(separator + 1)..];
                },
                StringComparer.Ordinal);
        }

        RequestClose?.Invoke(new ConflictDialogResult(actionId, SelectedOption?.OptionId, choices));
        return Task.CompletedTask;
    }

    private void RefreshActionAvailability()
    {
        bool canSubmit = IsFieldChoiceMode
            ? FieldChoices.Count > 0
            : IsLinkChoiceMode
                ? LinkChoices.Count > 0 && LinkChoices.All(static row => row.SelectedOption is not null)
                : SelectedOption is not null;
        foreach (ConflictDialogActionViewModel action in Actions)
        {
            action.RefreshCanSubmit(canSubmit);
        }
    }

    private static IEnumerable<ConflictFieldChoiceViewModel> BuildFieldChoices(ConflictDescriptor descriptor)
    {
        Dictionary<string, string?> locals = ReadFieldMap(descriptor.LocalSnapshot, "local");
        Dictionary<string, string> incomings = ReadFieldMap(descriptor.IncomingSnapshot, "incoming")
            .ToDictionary(static pair => pair.Key, static pair => pair.Value ?? "", StringComparer.Ordinal);
        Dictionary<string, string> labels = ReadFieldLabels(descriptor.IncomingSnapshot);

        foreach (ConflictActionOption option in descriptor.AvailableOptions)
        {
            locals.TryGetValue(option.OptionId, out string? local);
            incomings.TryGetValue(option.OptionId, out string? incoming);
            labels.TryGetValue(option.OptionId, out string? label);
            yield return new ConflictFieldChoiceViewModel(
                option.OptionId,
                label ?? option.Label,
                local,
                incoming ?? option.Detail);
        }
    }

    private static IEnumerable<ConflictLinkChoiceViewModel> BuildLinkChoices(ConflictDescriptor descriptor)
    {
        List<(string Key, ConflictActionOption Option)> pairs = [];
        foreach (ConflictActionOption option in descriptor.AvailableOptions)
        {
            int separator = option.OptionId.IndexOf('|');
            string key = separator < 0 ? option.OptionId : option.OptionId[..separator];
            pairs.Add((key, option));
        }

        foreach (IGrouping<string, (string Key, ConflictActionOption Option)> group in pairs.GroupBy(
                     static pair => pair.Key, StringComparer.Ordinal))
        {
            ConflictDialogOption[] options = group
                .Select(static pair => new ConflictDialogOption(
                    pair.Option.OptionId,
                    pair.Option.Label,
                    pair.Option.Detail))
                .ToArray();
            string title = options.FirstOrDefault()?.Detail ?? group.Key;
            yield return new ConflictLinkChoiceViewModel(group.Key, title, options);
        }
    }

    private static Dictionary<string, string?> ReadFieldMap(string? snapshot, string valueProperty)
    {
        Dictionary<string, string?> map = new(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(snapshot))
        {
            return map;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(snapshot);
            if (!document.RootElement.TryGetProperty("fields", out JsonElement fields) ||
                fields.ValueKind != JsonValueKind.Array)
            {
                return map;
            }

            foreach (JsonElement field in fields.EnumerateArray())
            {
                string? key = field.TryGetProperty("field", out JsonElement fieldName)
                    ? fieldName.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                string? value = field.TryGetProperty(valueProperty, out JsonElement valueNode)
                    ? valueNode.ValueKind == JsonValueKind.Null ? null : valueNode.ToString()
                    : null;
                map[key] = value;
            }
        }
        catch (JsonException)
        {
            return map;
        }

        return map;
    }

    private static Dictionary<string, string> ReadFieldLabels(string? snapshot)
    {
        Dictionary<string, string> map = new(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(snapshot))
        {
            return map;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(snapshot);
            if (!document.RootElement.TryGetProperty("fields", out JsonElement fields) ||
                fields.ValueKind != JsonValueKind.Array)
            {
                return map;
            }

            foreach (JsonElement field in fields.EnumerateArray())
            {
                string? key = field.TryGetProperty("field", out JsonElement fieldName)
                    ? fieldName.GetString()
                    : null;
                string? label = field.TryGetProperty("label", out JsonElement labelNode)
                    ? labelNode.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(label))
                {
                    map[key] = label;
                }
            }
        }
        catch (JsonException)
        {
            return map;
        }

        return map;
    }

    private static string DescribeSnapshot(string? snapshot, string emptyText)
    {
        if (string.IsNullOrWhiteSpace(snapshot))
        {
            return emptyText;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(snapshot);
            return document.RootElement.ValueKind != JsonValueKind.Object
                ? snapshot
                : string.Join("\n", document.RootElement.EnumerateObject().Select(property =>
                    $"{property.Name.Replace('_', ' ')}: {property.Value}"));
        }
        catch (JsonException)
        {
            return snapshot;
        }
    }
}
