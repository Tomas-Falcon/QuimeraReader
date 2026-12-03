using System.Collections.Concurrent;
using System.Threading.Channels;

namespace QuimeraReader.Infrastructure.Services;

/// <summary>
/// Portadas que hay que reparar fuera de la petición GET (sacarlas del EPUB abre el ZIP y puede tardar).
/// Sin duplicados en cola, y un libro que ya se intentó no se reintenta durante un rato aunque se vuelva a pedir
/// su portada (si no, cada tarjeta de la grilla volvería a encolarlo).
/// </summary>
public sealed class CoverRepairQueue
{
    private static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);
    private const int MaxRemembered = 50_000;

    private readonly Channel<int> _queue = Channel.CreateBounded<int>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly ConcurrentDictionary<int, byte> _queued = new();
    private readonly ConcurrentDictionary<int, DateTime> _attempted = new();
    private readonly TimeProvider _time;

    public CoverRepairQueue() : this(TimeProvider.System) { }

    public CoverRepairQueue(TimeProvider time) => _time = time;

    /// <summary>Encola el libro si no está ya en cola ni se intentó hace poco. Devuelve si se encoló.</summary>
    public bool TryEnqueue(int bookId)
    {
        if (bookId <= 0) return false;
        var now = _time.GetUtcNow().UtcDateTime;
        if (_attempted.TryGetValue(bookId, out var at) && now - at < RetryAfter) return false;
        if (!_queued.TryAdd(bookId, 0)) return false;
        if (_queue.Writer.TryWrite(bookId)) return true;
        _queued.TryRemove(bookId, out _);
        return false;
    }

    public async IAsyncEnumerable<int> DequeueAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var bookId in _queue.Reader.ReadAllAsync(cancellationToken))
        {
            if (_attempted.Count > MaxRemembered) _attempted.Clear();
            _attempted[bookId] = _time.GetUtcNow().UtcDateTime;
            _queued.TryRemove(bookId, out _);
            yield return bookId;
        }
    }
}
