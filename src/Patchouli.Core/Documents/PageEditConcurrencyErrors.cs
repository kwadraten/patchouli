namespace Patchouli.Core.Documents;

public static class PageEditConcurrencyErrors
{
    public const string SupersededDraft = "page_edit_superseded_draft";
    public const string StaleDraft = "page_edit_stale_draft";
    public const string EndedSession = "page_edit_session_ended";
}
