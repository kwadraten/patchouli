using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Patchouli.Core.Library;
using Patchouli.UseCases.Catalog;

namespace Patchouli.UseCases.Changes;

/// <summary>Purpose-built bounded sequencing shared by the local event adapter and remote parser.</summary>
public sealed class LibraryChangeBuffer : ILibraryChangeSubscription
{
    private static long _nextGeneration;
    private readonly object _gate = new();
    private readonly Channel<LibraryChangeNotice> _queue;
    private readonly List<LibraryChangeSet> _beforeSnapshot = [];
    private readonly int _capacity;
    private Func<ValueTask>? _onDispose;
    private LibraryChangeSubscriptionState _state = LibraryChangeSubscriptionState.Subscribed;
    private LibraryChangeKind? _terminal;
    private string? _terminalError;
    private LibraryWatermark? _last;
    private long _baseline;
    private bool _initialized;
    private bool _disposed;

    public LibraryChangeBuffer(Func<ValueTask>? onDispose = null, int capacity = LibraryChangeLimits.BufferCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(capacity, LibraryChangeLimits.BufferCapacity);
        _capacity = capacity;
        _onDispose = onDispose;
        _queue = Channel.CreateBounded<LibraryChangeNotice>(new BoundedChannelOptions(capacity)
            { FullMode = BoundedChannelFullMode.Wait, SingleReader = false, AllowSynchronousContinuations = false });
    }

    public LibraryCatalogPage InitialSnapshot { get; private set; } = null!;
    public long Generation { get; } = Interlocked.Increment(ref _nextGeneration);

    public LibraryChangeSubscriptionState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public void Initialize(LibraryCatalogPage snapshot)
    {
        lock (_gate)
        {
            if (_initialized)
            {
                throw new InvalidOperationException("Subscription is already initialized.");
            }

            InitialSnapshot = snapshot;
            _last = snapshot.Watermark;
            _baseline = _last.LibraryRevision;
            _initialized = true;
            if (_terminal is { } terminal)
            {
                FinishLocked(terminal, _terminalError);
            }
            else
            {
                foreach (LibraryChangeSet change in _beforeSnapshot.OrderBy(change => change.NewRevision))
                {
                    PublishLocked(ToNotice(change));
                    if (_terminal is not null)
                    {
                        break;
                    }
                }
            }

            _beforeSnapshot.Clear();
        }
    }

    public void Publish(LibraryChangeSet change)
    {
        lock (_gate)
        {
            if (_terminal is not null)
            {
                return;
            }

            if (!_initialized)
            {
                if (_beforeSnapshot.Count == _capacity)
                {
                    FinishLocked(LibraryChangeKind.ResyncRequired, SessionErrorCodes.ResyncRequired);
                }
                else
                {
                    _beforeSnapshot.Add(change);
                }

                return;
            }

            PublishLocked(ToNotice(change));
        }
    }

    private LibraryChangeNotice ToNotice(LibraryChangeSet change)
    {
        bool itemScope = change.ItemIds.Count is > 0 and <= LibraryChangeLimits.MaxItemIds &&
                         change.DocumentInstanceIds.Count == 0 && change.StyleIds.Count == 0 &&
                         change.PageIds.Count == 0 &&
                         change.OcrRunIds.Count == 0 && change.CollectionIds.Count == 0 && !change.TagCatalogChanged;
        return new LibraryChangeNotice(new LibraryWatermark(_last!.LibraryId, change.NewRevision),
            itemScope ? LibraryChangeKind.ItemsChanged : LibraryChangeKind.FullRefresh,
            itemScope ? change.ItemIds.ToArray() : null);
    }

    public void Publish(LibraryChangeNotice notice)
    {
        lock (_gate)
        {
            PublishLocked(notice);
        }
    }

    private void PublishLocked(LibraryChangeNotice notice)
    {
        if (_terminal is not null || !_initialized)
        {
            return;
        }

        if (notice.Kind is LibraryChangeKind.ResyncRequired or LibraryChangeKind.Disconnected)
        {
            FinishLocked(notice.Kind, notice.ErrorCode);
            return;
        }

        if (notice.Watermark.LibraryId != _last!.LibraryId || notice.Watermark.LibraryRevision < 0)
        {
            FinishLocked(LibraryChangeKind.ResyncRequired, SessionErrorCodes.InvalidResponse);
            return;
        }

        long revision = notice.Watermark.LibraryRevision;
        if (revision <= _baseline || revision == _last.LibraryRevision)
        {
            return;
        }

        if (revision != _last.LibraryRevision + 1)
        {
            FinishLocked(LibraryChangeKind.ResyncRequired, SessionErrorCodes.ResyncRequired);
            return;
        }

        _last = notice.Watermark;
        if (notice.Kind != LibraryChangeKind.ItemsChanged || notice.ItemIds is not
                { Count: > 0 and <= LibraryChangeLimits.MaxItemIds } ||
            notice.ItemIds.Any(id => id.Value == Guid.Empty))
        {
            notice = notice with { Kind = LibraryChangeKind.FullRefresh, ItemIds = null };
        }

        if (!_queue.Writer.TryWrite(notice))
        {
            FinishLocked(LibraryChangeKind.ResyncRequired, SessionErrorCodes.ResyncRequired);
        }
    }

    public void Terminate(LibraryChangeKind kind, string? errorCode = null)
    {
        lock (_gate)
        {
            if (_terminal is null)
            {
                FinishLocked(kind, errorCode);
            }
        }
    }

    private void FinishLocked(LibraryChangeKind kind, string? errorCode)
    {
        _terminal = kind;
        _terminalError = errorCode;
        _state = kind == LibraryChangeKind.Disconnected
            ? LibraryChangeSubscriptionState.Disconnected
            : LibraryChangeSubscriptionState.ResyncRequired;
        if (!_initialized)
        {
            return;
        }

        // Terminal state is never dropped behind a full queue. Pending patches become invalid.
        while (_queue.Reader.TryRead(out _))
        {
        }

        _queue.Writer.TryWrite(new LibraryChangeNotice(_last!, kind, null, errorCode));
        _queue.Writer.TryComplete();
    }

    public async IAsyncEnumerable<LibraryChangeNotice> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (LibraryChangeNotice notice in
                       _queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return notice;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Func<ValueTask>? cleanup;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_terminal is null)
            {
                FinishLocked(LibraryChangeKind.Disconnected, SessionErrorCodes.Unavailable);
            }

            cleanup = _onDispose;
            _onDispose = null;
        }

        if (cleanup is not null)
        {
            await cleanup().ConfigureAwait(false);
        }
    }
}
