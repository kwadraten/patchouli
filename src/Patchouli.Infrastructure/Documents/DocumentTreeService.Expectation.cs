using Patchouli.Core.Documents;
using Patchouli.Core.Ids;

namespace Patchouli.Infrastructure.Documents;

/// <summary>Host-only optimistic edit boundary. The comparison runs inside the EXISTING SQLite writer transaction.</summary>
public interface IPageEditExpectationProvider
{
    IPageEditExpectationLease ExpectDraft(PageEditSession session, IReadOnlyList<DocumentBox> boxes);
}

public interface IPageEditExpectationLease : IDisposable
{
    IReadOnlyList<DocumentBox>? WrittenBoxes { get; }
}

public sealed partial class DocumentTreeService
{
    private readonly AsyncLocal<DraftExpectation?> _draftExpectation = new();

    private sealed record DraftExpectation(PageEditSession Session, IReadOnlyList<DocumentBox> Boxes)
    {
        public IReadOnlyList<DocumentBox>? WrittenBoxes { get; set; }
    }

    public IPageEditExpectationLease ExpectDraft(PageEditSession session, IReadOnlyList<DocumentBox> boxes)
    {
        DraftExpectation? previous = _draftExpectation.Value;
        DraftExpectation expected = new(session, boxes);
        _draftExpectation.Value = expected;
        return new ExpectationLease(expected, () => _draftExpectation.Value = previous);
    }

    private void CaptureExpectedDraftWrite(PageEditSessionId sessionId, IReadOnlyList<DocumentBox> boxes)
    {
        if (_draftExpectation.Value is { } expected && expected.Session.SessionId == sessionId)
        {
            // The native comparator consumes GetBoxesAsync's existing canonical document order, not mutation-list append order.
            expected.WrittenBoxes = InDocumentOrder(boxes);
        }
    }

    // EXACTLY the same stored-box comparison as ApplyPageOcrAsync; native OCR's path is untouched.
    private bool IsStaleExpectedDraft(PageEditSessionId sessionId, DocumentTreeRevision revision,
        IReadOnlyList<DocumentBox> boxes)
    {
        return _draftExpectation.Value is { } expected && expected.Session.SessionId == sessionId &&
               (revision.TreeRevisionId != expected.Session.DraftRevisionId ||
                revision.DocumentInstanceId != expected.Session.DocumentInstanceId ||
                revision.PageId != expected.Session.PageId ||
                !boxes.SequenceEqual(expected.Boxes));
    }

    private sealed class ExpectationLease(DraftExpectation expected, Action release) : IPageEditExpectationLease
    {
        public IReadOnlyList<DocumentBox>? WrittenBoxes => expected.WrittenBoxes;
        private Action? _release = release;

        public void Dispose()
        {
            Interlocked.Exchange(ref _release, null)?.Invoke();
        }
    }
}
