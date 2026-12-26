using System.Collections.Generic;
using System.Linq;
using Patchouli.Core.Bibliography;

namespace Patchouli.UI.ViewModels.Editor;

public sealed record ItemFieldDefinition(
    string Key,
    string Label,
    string Type,
    string? IdentifierScheme = null,
    string? ExtraCslVariable = null);

public sealed record ItemEditorFieldSet(
    IReadOnlyList<ItemFieldDefinition> VisibleFields,
    IReadOnlyList<ItemFieldDefinition> MoreFields);

public static class CslItemTypeProfileService
{
    public const string IdentifierBackedFieldType = "IdentifierBacked";
    public const string ExtraCslBackedFieldType = "ExtraCslBacked";

    private static readonly Dictionary<string, ItemFieldDefinition> KnownFields = new(StringComparer.Ordinal)
    {
        ["title"] = new ItemFieldDefinition("Title", UiText.Get("Title"), "String"),
        ["author"] = new ItemFieldDefinition("Creators", UiText.Get("AuthorsContributors"), "CreatorList"),
        ["editor"] = new ItemFieldDefinition("Creators", UiText.Get("AuthorsContributors"), "CreatorList"),
        ["issued"] = new ItemFieldDefinition("IssuedDate", UiText.Get("DatePublished"), "Date"),
        ["title-short"] = new ItemFieldDefinition("TitleShort", UiText.Get("ShortTitle"), "String"),
        ["subtitle"] = new ItemFieldDefinition("Subtitle", UiText.Get("Subtitle"), "String"),
        ["note"] = new ItemFieldDefinition("Note", UiText.Get("Note"), "Note"),
        ["publisher"] = new ItemFieldDefinition("Publisher", UiText.Get("PublisherInstitution"), "String"),
        ["publisher-place"] = new ItemFieldDefinition("Place", UiText.Get("Place"), "String"),
        ["edition"] = new ItemFieldDefinition("Edition", UiText.Get("Edition"), "String"),
        ["container-title"] = new ItemFieldDefinition("PublicationTitle", UiText.Get("PublicationSource"), "String"),
        ["container-title-short"] =
            new ItemFieldDefinition("ContainerTitleShort", UiText.Get("JournalAbbreviation"), "String"),
        ["publication-title"] = new ItemFieldDefinition("PublicationTitle", UiText.Get("PublicationSource"), "String"),
        ["volume"] = new ItemFieldDefinition("Volume", UiText.Get("Volume"), "String"),
        ["issue"] = new ItemFieldDefinition("Issue", UiText.Get("IssueNumberShort"), "String"),
        ["pages"] = new ItemFieldDefinition("Pages", UiText.Get("PageRange"), "String"),
        ["chapter-number"] = new ItemFieldDefinition("ChapterNumber", UiText.Get("ChapterNumber"), "String"),
        ["status"] = new ItemFieldDefinition("Status", UiText.Get("Status"), "String"),
        ["language"] = new ItemFieldDefinition("Language", UiText.Get("Language"), "Language"),
        ["abstract"] = new ItemFieldDefinition("AbstractText", UiText.Get("Abstract"), "MultilineString"),
        ["collection-title"] = new ItemFieldDefinition("CollectionTitle", UiText.Get("SeriesCollection"), "String"),
        ["genre"] = new ItemFieldDefinition("Genre", UiText.Get("GenreType"), "String"),
        ["number"] = new ItemFieldDefinition("Number", UiText.Get("Number"), "String"),
        ["version"] = new ItemFieldDefinition("Version", UiText.Get("Version"), "String"),
        ["accessed"] = new ItemFieldDefinition("AccessedDate", UiText.Get("AccessDate"), "Date"),
        ["original-date"] = new ItemFieldDefinition("OriginalDate", UiText.Get("OriginalDate"), "Date"),
        ["event-date"] = new ItemFieldDefinition("EventDate", UiText.Get("EventDate"), "Date"),
        ["submitted"] = new ItemFieldDefinition("SubmittedDate", UiText.Get("SubmissionDate"), "Date")
    };

    private static readonly ItemFieldDefinition[] GeneralVisibleFields =
    [
        new("Title", UiText.Get("Title"), "String"),
        new("Creators", UiText.Get("AuthorsContributors"), "CreatorList"),
        new("IssuedDate", UiText.Get("DatePublished"), "Date"),
        new("PublicationTitle", UiText.Get("PublicationSource"), "String"),
        new("Publisher", UiText.Get("PublisherInstitution"), "String"),
        new("Place", UiText.Get("Place"), "String"),
        new("Volume", UiText.Get("Volume"), "String"),
        new("Issue", UiText.Get("IssueNumberShort"), "String"),
        new("Pages", UiText.Get("PageRange"), "String"),
        new("Language", UiText.Get("Language"), "Language"),
        new("AbstractText", UiText.Get("Abstract"), "MultilineString")
    ];

    public static ItemEditorFieldSet GetProfile(CslItemTypeProfile? profile)
    {
        if (profile is null || profile.ItemType == "general")
        {
            ItemFieldDefinition urlProjection = new(
                ProjectionKey(BuiltInIdentifierSchemes.URL),
                UiText.Get("LinkURL"),
                IdentifierBackedFieldType,
                BuiltInIdentifierSchemes.URL);
            ItemFieldDefinition[] generalVisible = GeneralVisibleFields
                .Take(GeneralVisibleFields.Length - 1)
                .Append(urlProjection)
                .Concat(GeneralVisibleFields.TakeLast(1))
                .ToArray();
            return new ItemEditorFieldSet(generalVisible, []);
        }

        List<ItemFieldDefinition> projections = profile.IdentifierSchemes
            .Where(static scheme => !string.IsNullOrWhiteSpace(scheme))
            .Select(static scheme => scheme.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Select(scheme => CreateProjectionField(profile, scheme))
            .Where(field => field is not null)
            .Cast<ItemFieldDefinition>()
            .ToList();

        IEnumerable<ItemFieldDefinition> typeFields = profile.PrimaryFields.Concat(profile.RecommendedFields)
            .Select(field => ResolveField(profile, field))
            .Where(field => field is not null)
            .Cast<ItemFieldDefinition>();

        List<ItemFieldDefinition> visible = [];
        if (profile.ItemType == "webpage")
        {
            visible.AddRange(projections);
        }

        visible.Add(new ItemFieldDefinition("Title", UiText.Get("Title"), "String"));
        visible.Add(new ItemFieldDefinition("Creators", UiText.Get("AuthorsContributors"), "CreatorList"));
        visible.Add(new ItemFieldDefinition("IssuedDate", UiText.Get("DatePublished"), "Date"));
        visible.AddRange(typeFields);
        if (profile.ItemType != "webpage")
        {
            visible.AddRange(projections);
        }

        visible.Add(new ItemFieldDefinition("AbstractText", UiText.Get("Abstract"), "MultilineString"));

        ItemFieldDefinition[] visibleDistinct = visible
            .Where(field => field.Key is not "Note" and not "Subtitle")
            .DistinctBy(field => field.Key)
            .ToArray();
        HashSet<string> visibleKeys = new(visibleDistinct.Select(field => field.Key), StringComparer.Ordinal);

        ItemFieldDefinition[] more = profile.AdvancedFields
            .Concat(profile.HiddenByDefaultFields)
            .Concat(KnownFields.Keys)
            .Distinct(StringComparer.Ordinal)
            .Select(field => ResolveField(profile, field))
            .Where(field => field is not null)
            .Cast<ItemFieldDefinition>()
            .Where(field => !visibleKeys.Contains(field.Key))
            .DistinctBy(field => field.Key)
            .ToArray();

        return new ItemEditorFieldSet(visibleDistinct, more);
    }

    public static string GetIdentifierSchemeLabel(CslItemTypeProfile? profile, string scheme)
    {
        return scheme switch
        {
            BuiltInIdentifierSchemes.DOI => "DOI",
            BuiltInIdentifierSchemes.ISBN => "ISBN",
            BuiltInIdentifierSchemes.ISSN => "ISSN",
            BuiltInIdentifierSchemes.URL => UiText.Get("Link"),
            BuiltInIdentifierSchemes.ArXiv => "arXiv",
            BuiltInIdentifierSchemes.CallNumber => profile is not null &&
                                                   profile.FieldLabels.TryGetValue("call-number", out string? label)
                ? BibliographyText.Field(label)
                : profile?.ItemType is "manuscript" or "collection"
                    ? UiText.Get("ArchiveNumber")
                    : UiText.Get("CallNumber"),
            _ => scheme
        };
    }

    public static string ProjectionKey(string scheme)
    {
        return $"Identifier:{scheme}";
    }

    public static string ExtraCslProjectionKey(string variable)
    {
        return $"ExtraCsl:{variable}";
    }

    private static ItemFieldDefinition? CreateProjectionField(CslItemTypeProfile profile, string scheme)
    {
        return scheme switch
        {
            BuiltInIdentifierSchemes.URL => new ItemFieldDefinition(
                ProjectionKey(scheme), UiText.Get("LinkURL"), IdentifierBackedFieldType, scheme),
            BuiltInIdentifierSchemes.CallNumber => new ItemFieldDefinition(
                ProjectionKey(scheme), GetIdentifierSchemeLabel(profile, scheme), IdentifierBackedFieldType, scheme),
            _ => null
        };
    }

    private static ItemFieldDefinition? ResolveField(CslItemTypeProfile profile, string cslField)
    {
        if (KnownFields.TryGetValue(cslField, out ItemFieldDefinition? field))
        {
            return profile.FieldLabels.TryGetValue(cslField, out string? label)
                ? field with { Label = BibliographyText.Field(label) }
                : field;
        }

        ExtraCslVariableOption? option = ExtraCslVariableCatalog.Find(cslField);
        if (option is null)
        {
            return null;
        }

        string resolvedLabel = profile.FieldLabels.TryGetValue(cslField, out string? overrideLabel)
            ? BibliographyText.Field(overrideLabel)
            : option.Label;
        return new ItemFieldDefinition(
            ExtraCslProjectionKey(option.Key),
            resolvedLabel,
            ExtraCslBackedFieldType,
            ExtraCslVariable: option.Key);
    }
}
