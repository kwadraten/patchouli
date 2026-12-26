namespace Patchouli.UI.Localization;

internal static class BibliographyText
{
    public static string ItemType(string? value)
    {
        return value switch
        {
            "general" => UiText.Get("General"),
            "article" => UiText.Get("ArticlePreprintWorkingPaper"),
            "article-journal" => UiText.Get("JournalArticle"),
            "article-magazine" => UiText.Get("MagazineArticle"),
            "article-newspaper" => UiText.Get("NewspaperArticle"),
            "bill" => UiText.Get("Bill"),
            "book" => UiText.Get("Book"),
            "broadcast" => UiText.Get("Broadcast"),
            "chapter" => UiText.Get("Chapter"),
            "classic" => UiText.Get("Classic"),
            "collection" => UiText.Get("ArchivalCollection"),
            "dataset" => UiText.Get("Dataset"),
            "document" => UiText.Get("DocumentLabel"),
            "entry" => UiText.Get("Entry"),
            "entry-dictionary" => UiText.Get("DictionaryEntry"),
            "entry-encyclopedia" => UiText.Get("EncyclopediaEntry"),
            "event" => UiText.Get("Event"),
            "figure" => UiText.Get("Figure"),
            "graphic" => UiText.Get("Artwork"),
            "hearing" => UiText.Get("Hearing"),
            "interview" => UiText.Get("Interview"),
            "legal_case" => UiText.Get("LegalCase"),
            "legislation" => UiText.Get("Legislation"),
            "manuscript" => UiText.Get("Manuscript"),
            "map" => UiText.Get("Map"),
            "motion_picture" => UiText.Get("FilmVideo"),
            "musical_score" => UiText.Get("MusicalScore"),
            "pamphlet" => UiText.Get("Pamphlet"),
            "paper-conference" => UiText.Get("ConferencePaper"),
            "patent" => UiText.Get("Patent"),
            "performance" => UiText.Get("Performance"),
            "periodical" => UiText.Get("PeriodicalWholeIssue"),
            "personal_communication" => UiText.Get("PersonalCommunication"),
            "post" => UiText.Get("Post"),
            "post-weblog" => UiText.Get("BlogPost"),
            "regulation" => UiText.Get("Regulation"),
            "report" => UiText.Get("Report"),
            "review" => UiText.Get("Review"),
            "review-book" => UiText.Get("BookReview"),
            "software" => UiText.Get("Software"),
            "song" => UiText.Get("Song"),
            "speech" => UiText.Get("Speech"),
            "standard" => UiText.Get("Standard"),
            "thesis" => UiText.Get("Thesis"),
            "treaty" => UiText.Get("Treaty"),
            "webpage" => UiText.Get("WebPage"),
            _ => value ?? ""
        };
    }

    public static string CreatorRole(string? value)
    {
        return value switch
        {
            "author" => UiText.Get("Author"),
            "editor" => UiText.Get("Editor"),
            "translator" => UiText.Get("Translator"),
            "container-author" => UiText.Get("ContainerAuthor"),
            "host" => UiText.Get("Host"),
            "producer" => UiText.Get("Producer"),
            "director" => UiText.Get("Director"),
            "composer" => UiText.Get("Composer"),
            "performer" => UiText.Get("Performer"),
            "interviewer" => UiText.Get("Interviewer"),
            "recipient" => UiText.Get("Recipient"),
            "script-writer" => UiText.Get("Scriptwriter"),
            "original-author" => UiText.Get("OriginalAuthor"),
            "organizer" => UiText.Get("Organizer"),
            "reviewed-author" => UiText.Get("ReviewedAuthor"),
            "holder" => UiText.Get("Holder"),
            _ => value ?? ""
        };
    }

    public static string Field(string? value)
    {
        return value switch
        {
            "期刊名" => UiText.Get("Journal"),
            "期号" => UiText.Get("IssueNumber"),
            "杂志名" => UiText.Get("Magazine"),
            "报纸名" => UiText.Get("Newspaper"),
            "文献出处" => UiText.Get("Publication"),
            "档案号" => UiText.Get("ArchiveNumber"),
            "受访者" => UiText.Get("Interviewee"),
            "会议录名" => UiText.Get("ProceedingsTitle"),
            "专利号" => UiText.Get("PatentNumber"),
            "专利局/机构" => UiText.Get("PatentOffice"),
            "发明人" => UiText.Get("Inventor"),
            "持有人" => UiText.Get("Holder"),
            "博客名" => UiText.Get("BlogTitle"),
            "编号" => UiText.Get("Number"),
            "授予机构" => UiText.Get("GrantingInstitution"),
            "索书号" => UiText.Get("CallNumber"),
            "标题" => UiText.Get("Title"),
            "作者/贡献者" => UiText.Get("AuthorsContributors"),
            "日期" => UiText.Get("Date"),
            "出版社/机构" => UiText.Get("PublisherInstitution"),
            "页码" => UiText.Get("PageRange"),
            _ => value ?? ""
        };
    }
}
