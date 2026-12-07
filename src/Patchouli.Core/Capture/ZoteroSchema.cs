using Patchouli.Core.Bibliography;

namespace Patchouli.Core.Capture;

/// <summary>
/// The subset of the official Zotero schema (<c>zotero/zotero-schema</c> <c>schema.json</c>,
/// version 45, commit b86c79b) that web capture needs: item types with their fields, base
/// fields and creator types, and the official <c>csl.types</c>, <c>csl.fields</c> and
/// <c>csl.names</c> mappings. The tables are transcribed, not invented (issue #59 "数据映射");
/// Patchouli-specific decisions live in <see cref="ZoteroItemMapper"/>.
/// </summary>
public static class ZoteroSchema
{
    public const int SchemaVersion = 45;

    /// <summary>Official <c>csl.types</c>, inverted to Zotero item type → CSL type.</summary>
    public static readonly IReadOnlyDictionary<string, string> CslTypeByItemType =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["preprint"] = "article",
            ["journalArticle"] = "article-journal",
            ["magazineArticle"] = "article-magazine",
            ["newspaperArticle"] = "article-newspaper",
            ["bill"] = "bill",
            ["book"] = "book",
            ["podcast"] = "broadcast",
            ["tvBroadcast"] = "broadcast",
            ["radioBroadcast"] = "broadcast",
            ["bookSection"] = "chapter",
            ["dataset"] = "dataset",
            ["document"] = "document",
            ["dictionaryEntry"] = "entry-dictionary",
            ["encyclopediaArticle"] = "entry-encyclopedia",
            ["artwork"] = "graphic",
            ["hearing"] = "hearing",
            ["interview"] = "interview",
            ["case"] = "legal_case",
            ["statute"] = "legislation",
            ["manuscript"] = "manuscript",
            ["map"] = "map",
            ["film"] = "motion_picture",
            ["videoRecording"] = "motion_picture",
            ["conferencePaper"] = "paper-conference",
            ["patent"] = "patent",
            ["letter"] = "personal_communication",
            ["email"] = "personal_communication",
            ["instantMessage"] = "personal_communication",
            ["forumPost"] = "post",
            ["blogPost"] = "post-weblog",
            ["report"] = "report",
            ["computerProgram"] = "software",
            ["audioRecording"] = "song",
            ["presentation"] = "speech",
            ["standard"] = "standard",
            ["thesis"] = "thesis",
            ["webpage"] = "webpage"
        };

    /// <summary>Zotero item types that are not bibliographic records (child or structural objects).</summary>
    public static readonly IReadOnlySet<string> NonRegularItemTypes =
        new HashSet<string>(StringComparer.Ordinal) { "note", "attachment", "annotation" };

    /// <summary>
    /// Official <c>csl.fields.text</c>, inverted to Zotero field → CSL variable. A field that is
    /// not listed directly resolves through its base field.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> CslVariableByField =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["abstractNote"] = "abstract",
            ["archive"] = "archive",
            ["archiveLocation"] = "archive_location",
            ["authority"] = "authority",
            ["callNumber"] = "call-number",
            ["applicationNumber"] = "call-number",
            ["session"] = "chapter-number",
            ["citationKey"] = "citation-key",
            ["seriesNumber"] = "collection-number",
            ["seriesTitle"] = "collection-title",
            ["series"] = "collection-title",
            ["publicationTitle"] = "container-title",
            ["reporter"] = "container-title",
            ["code"] = "container-title",
            ["artworkSize"] = "dimensions",
            ["runningTime"] = "dimensions",
            ["DOI"] = "DOI",
            ["edition"] = "edition",
            ["eventPlace"] = "event-place",
            ["meetingName"] = "event-title",
            ["conferenceName"] = "event-title",
            ["type"] = "genre",
            ["programmingLanguage"] = "genre",
            ["ISBN"] = "ISBN",
            ["ISSN"] = "ISSN",
            ["issue"] = "issue",
            ["priorityNumbers"] = "issue",
            ["journalAbbreviation"] = "journalAbbreviation",
            ["language"] = "language",
            ["rights"] = "license",
            ["medium"] = "medium",
            ["system"] = "medium",
            ["extra"] = "note",
            ["number"] = "number",
            ["numPages"] = "number-of-pages",
            ["numberOfVolumes"] = "number-of-volumes",
            ["originalPublisher"] = "original-publisher",
            ["originalPlace"] = "original-publisher-place",
            ["partNumber"] = "part-number",
            ["partTitle"] = "part-title",
            ["pages"] = "page",
            ["PMID"] = "PMID",
            ["PMCID"] = "PMCID",
            ["publisher"] = "publisher",
            ["place"] = "publisher-place",
            ["history"] = "references",
            ["references"] = "references",
            ["scale"] = "scale",
            ["section"] = "section",
            ["committee"] = "section",
            ["shortTitle"] = "title-short",
            ["libraryCatalog"] = "source",
            ["status"] = "status",
            ["title"] = "title",
            ["url"] = "URL",
            ["versionNumber"] = "version",
            ["volume"] = "volume",
            ["codeNumber"] = "volume"
        };

    /// <summary>Official <c>csl.fields.date</c>, inverted to Zotero (base) field → CSL date variable.</summary>
    public static readonly IReadOnlyDictionary<string, string> CslDateByField =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["accessDate"] = "accessed",
            ["date"] = "issued",
            ["filingDate"] = "submitted",
            ["originalDate"] = "original-date"
        };

    /// <summary>Official <c>csl.names</c>: Zotero creator type → CSL name variable.</summary>
    public static readonly IReadOnlyDictionary<string, string> CslNameByCreatorType =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["author"] = "author",
            ["bookAuthor"] = "container-author",
            ["chair"] = "chair",
            ["castMember"] = "performer",
            ["composer"] = "composer",
            ["contributor"] = "contributor",
            ["creator"] = "author",
            ["director"] = "director",
            ["editor"] = "editor",
            ["executiveProducer"] = "executive-producer",
            ["guest"] = "guest",
            ["host"] = "host",
            ["interviewer"] = "interviewer",
            ["narrator"] = "narrator",
            ["originalCreator"] = "original-author",
            ["organizer"] = "organizer",
            ["podcaster"] = "host",
            ["producer"] = "producer",
            ["recipient"] = "recipient",
            ["reviewedAuthor"] = "reviewed-author",
            ["seriesCreator"] = "series-creator",
            ["seriesEditor"] = "collection-editor",
            ["scriptwriter"] = "script-writer",
            ["translator"] = "translator"
        };

    // itemType: field[>baseField],... | primaryCreator | creatorType,...
    private static readonly string[] ItemTypeRows =
    [
        "artwork|title,abstractNote,artworkMedium>medium,artworkSize,date,eventPlace,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|artist|artist,contributor",
        "audioRecording|title,abstractNote,audioRecordingFormat>medium,seriesTitle,volume,numberOfVolumes,label>publisher,place,date,runningTime,ISBN,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|performer|performer,originalCreator,composer,wordsBy,translator,contributor",
        "bill|title,abstractNote,billNumber>number,code,codeVolume>volume,section,codePages>pages,legislativeBody>authority,session,history,date,DOI,citationKey,url,accessDate,shortTitle,language,rights,extra|sponsor|sponsor,cosponsor,contributor",
        "blogPost|title,abstractNote,blogTitle>publicationTitle,websiteType>type,date,DOI,citationKey,url,accessDate,ISSN,shortTitle,language,rights,extra|author|author,translator,commenter,contributor",
        "book|title,abstractNote,series,seriesNumber,volume,numberOfVolumes,edition,date,publisher,place,originalDate,originalPublisher,originalPlace,format>medium,numPages,ISBN,DOI,citationKey,url,accessDate,ISSN,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,contributor,editor,translator,seriesEditor",
        "bookSection|title,abstractNote,bookTitle>publicationTitle,series,seriesNumber,volume,numberOfVolumes,edition,date,publisher,place,originalDate,originalPublisher,originalPlace,format>medium,pages,ISBN,DOI,citationKey,url,accessDate,ISSN,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,contributor,editor,bookAuthor,translator,seriesEditor",
        "case|caseName>title,abstractNote,court>authority,dateDecided>date,docketNumber>number,reporter,reporterVolume>volume,firstPage>pages,history,DOI,citationKey,url,accessDate,shortTitle,language,rights,extra|author|author,counsel,contributor",
        "computerProgram|title,abstractNote,seriesTitle,versionNumber,date,system,company>publisher,place,programmingLanguage,rights,citationKey,url,accessDate,DOI,ISBN,archive,archiveLocation,libraryCatalog,callNumber,shortTitle,extra|programmer|programmer,contributor",
        "conferencePaper|title,abstractNote,proceedingsTitle>publicationTitle,conferenceName,publisher,place,date,eventPlace,volume,issue,numberOfVolumes,pages,series,seriesNumber,DOI,ISBN,citationKey,url,accessDate,ISSN,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,contributor,editor,translator,seriesEditor",
        "dataset|title,abstractNote,identifier>number,type,versionNumber,date,repository>publisher,repositoryLocation>place,format>medium,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,contributor",
        "dictionaryEntry|title,abstractNote,dictionaryTitle>publicationTitle,series,seriesNumber,volume,numberOfVolumes,edition,date,publisher,place,pages,ISBN,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,contributor,editor,translator,seriesEditor",
        "document|title,abstractNote,type,date,publisher,place,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,contributor,editor,translator,reviewedAuthor",
        "email|subject>title,abstractNote,date,DOI,citationKey,url,accessDate,shortTitle,language,rights,extra|author|author,translator,contributor,recipient",
        "encyclopediaArticle|title,abstractNote,encyclopediaTitle>publicationTitle,series,seriesNumber,volume,numberOfVolumes,edition,date,publisher,place,pages,ISBN,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,contributor,editor,translator,seriesEditor",
        "film|title,abstractNote,distributor>publisher,place,date,genre>type,videoRecordingFormat>medium,runningTime,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|director|director,producer,scriptwriter,castMember,host,guest,narrator,translator,contributor",
        "forumPost|title,abstractNote,forumTitle>publicationTitle,postType>type,date,DOI,citationKey,url,accessDate,shortTitle,language,rights,extra|author|author,contributor",
        "hearing|title,abstractNote,committee,publisher,numberOfVolumes,documentNumber>number,pages,legislativeBody>authority,session,history,date,place,DOI,citationKey,url,accessDate,shortTitle,language,rights,extra|contributor|contributor",
        "instantMessage|title,abstractNote,date,DOI,citationKey,url,accessDate,shortTitle,language,rights,extra|author|author,contributor,recipient",
        "interview|title,abstractNote,interviewMedium>medium,date,publisher,place,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|interviewee|interviewee,contributor,interviewer,translator",
        "journalArticle|title,abstractNote,publicationTitle,publisher,place,date,volume,issue,section,partNumber,partTitle,pages,series,seriesTitle,seriesText,journalAbbreviation,DOI,citationKey,url,accessDate,PMID,PMCID,ISSN,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,contributor,editor,translator,reviewedAuthor",
        "letter|title,abstractNote,letterType>type,date,eventPlace,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,recipient,contributor,translator",
        "magazineArticle|title,abstractNote,publicationTitle,publisher,place,date,volume,issue,pages,ISSN,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,contributor,translator,reviewedAuthor",
        "manuscript|title,abstractNote,manuscriptType>type,institution>publisher,place,date,numPages,number,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,contributor,translator",
        "map|title,abstractNote,mapType>type,scale,seriesTitle,edition,publisher,place,date,DOI,ISBN,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|cartographer|cartographer,contributor,seriesEditor",
        "newspaperArticle|title,abstractNote,publicationTitle,publisher,place,date,volume,issue,edition,section,pages,ISSN,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,contributor,translator,reviewedAuthor",
        "patent|title,abstractNote,place,country,assignee,issuingAuthority>authority,patentNumber>number,filingDate,pages,applicationNumber,priorityNumbers,issueDate>date,priorityDate>originalDate,references,legalStatus>status,DOI,citationKey,url,accessDate,shortTitle,language,rights,extra|inventor|inventor,attorneyAgent,contributor",
        "podcast|title,abstractNote,seriesTitle,episodeNumber>number,audioFileType>medium,date,publisher,place,runningTime,DOI,citationKey,url,accessDate,shortTitle,language,rights,extra|podcaster|podcaster,guest,producer,executiveProducer,seriesCreator,director,scriptwriter,castMember,translator,contributor",
        "preprint|title,abstractNote,genre>type,repository>publisher,archiveID>number,place,date,series,seriesNumber,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,contributor,editor,translator,reviewedAuthor",
        "presentation|title,abstractNote,presentationType>type,date,meetingName,place,series,sessionTitle>publicationTitle,DOI,citationKey,url,accessDate,shortTitle,language,rights,extra|presenter|presenter,chair,organizer,contributor,translator",
        "radioBroadcast|title,abstractNote,programTitle>publicationTitle,episodeNumber>number,audioRecordingFormat>medium,network>publisher,place,date,runningTime,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|creator|creator,host,guest,producer,executiveProducer,seriesCreator,director,scriptwriter,castMember,translator,contributor",
        "report|title,abstractNote,reportNumber>number,reportType>type,institution>publisher,place,date,seriesTitle,seriesNumber,pages,DOI,ISBN,citationKey,url,accessDate,ISSN,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,editor,contributor,translator,seriesEditor",
        "standard|title,abstractNote,organization>authority,committee,type,number,versionNumber,edition,status,date,publisher,place,partNumber,partTitle,ISBN,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,numPages,language,libraryCatalog,callNumber,rights,extra|author|author,editor,contributor",
        "statute|nameOfAct>title,abstractNote,code,codeNumber,publicLawNumber>number,dateEnacted>date,pages,section,session,history,DOI,citationKey,url,accessDate,shortTitle,language,rights,extra|author|author,contributor",
        "thesis|title,abstractNote,thesisType>type,university>publisher,place,date,series,seriesNumber,numPages,DOI,ISBN,citationKey,url,accessDate,ISSN,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|author|author,contributor",
        "tvBroadcast|title,abstractNote,programTitle>publicationTitle,episodeNumber>number,videoRecordingFormat>medium,network>publisher,place,date,runningTime,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|director|director,producer,executiveProducer,seriesCreator,scriptwriter,castMember,host,guest,narrator,translator,contributor",
        "videoRecording|title,abstractNote,videoRecordingFormat>medium,seriesTitle,volume,numberOfVolumes,studio>publisher,place,date,runningTime,ISBN,DOI,citationKey,url,accessDate,archive,archiveLocation,shortTitle,language,libraryCatalog,callNumber,rights,extra|creator|creator,director,producer,scriptwriter,executiveProducer,castMember,host,guest,narrator,translator,contributor",
        "webpage|title,abstractNote,websiteTitle>publicationTitle,websiteType>type,date,publisher,place,DOI,citationKey,url,accessDate,shortTitle,language,rights,extra|author|author,contributor,translator"
    ];

    /// <summary>Regular item types with their field → base-field table, primary creator and creator types.</summary>
    public static readonly IReadOnlyDictionary<string, ZoteroItemTypeDefinition> ItemTypes = BuildItemTypes();

    /// <summary>Every field name that appears in any regular item type.</summary>
    public static readonly IReadOnlySet<string> AllFields =
        ItemTypes.Values.SelectMany(static type => type.Fields.Keys).ToHashSet(StringComparer.Ordinal);

    /// <summary>Every creator type that appears in any regular item type.</summary>
    public static readonly IReadOnlySet<string> AllCreatorTypes =
        ItemTypes.Values.SelectMany(static type => type.CreatorTypes).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Resolves a Zotero creator type to a supported Patchouli creator role, following the
    /// official CSL export rule: the item type's primary creator type is exported as
    /// <c>author</c>, every other type through <c>csl.names</c>. Returns <see langword="null"/>
    /// when Patchouli has no role for the resulting CSL name variable (never a silent fallback
    /// to <c>author</c>).
    /// </summary>
    public static string? ResolveCreatorRole(ZoteroItemTypeDefinition itemType, string creatorType)
    {
        if (string.Equals(creatorType, itemType.PrimaryCreatorType, StringComparison.Ordinal))
        {
            return ItemCreatorRoles.Author;
        }

        return CslNameByCreatorType.TryGetValue(creatorType, out string? cslName) &&
               ItemCreatorRoles.Supported.Contains(cslName)
            ? cslName
            : null;
    }

    private static Dictionary<string, ZoteroItemTypeDefinition> BuildItemTypes()
    {
        Dictionary<string, ZoteroItemTypeDefinition> types = new(StringComparer.Ordinal);
        foreach (string row in ItemTypeRows)
        {
            string[] parts = row.Split('|');
            Dictionary<string, string?> fields = new(StringComparer.Ordinal);
            foreach (string field in parts[1].Split(','))
            {
                int separator = field.IndexOf('>');
                if (separator < 0)
                {
                    fields[field] = null;
                }
                else
                {
                    fields[field[..separator]] = field[(separator + 1)..];
                }
            }

            types[parts[0]] = new ZoteroItemTypeDefinition(parts[0], CslTypeByItemType[parts[0]], fields, parts[2],
                parts[3].Split(',').ToHashSet(StringComparer.Ordinal));
        }

        return types;
    }
}

/// <summary>One regular Zotero item type: CSL type, field → base field (null when the field is its own base), creators.</summary>
public sealed record ZoteroItemTypeDefinition(
    string ItemType,
    string CslType,
    IReadOnlyDictionary<string, string?> Fields,
    string PrimaryCreatorType,
    IReadOnlySet<string> CreatorTypes)
{
    /// <summary>The base field of <paramref name="field"/>, or the field itself.</summary>
    public string BaseOf(string field)
    {
        return Fields.TryGetValue(field, out string? baseField) && baseField is not null ? baseField : field;
    }
}
