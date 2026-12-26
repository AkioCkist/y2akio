using System;
using System.Threading.Tasks;

namespace y2akio.Services.Downloads;

/// <summary>
/// Connections that several downloads share, for servers that limit how many one client may open in total.
/// When one file is finished, the others take over its connections.
/// </summary>
public sealed class ConnectionPool
{
    private readonly object _lock = new();
    private readonly int _size;
    private int _free;
    private bool _refused;
    private TaskCompletionSource _freed = NewSignal();

    public ConnectionPool(int size)
    {
        if (size < 1) throw new ArgumentOutOfRangeException(nameof(size));
        _free = _size = size;
    }

    public int InUse { get { lock (_lock) return _size - _free; } }

    /// <summary>Completes when it is worth trying <see cref="TryTake"/> again. Read it before trying.</summary>
    public Task Freed { get { lock (_lock) return _freed.Task; } }

    public bool TryTake()
    {
        lock (_lock)
        {
            if (_free > 0) { _free--; return true; }
            _refused = true;
            return false;
        }
    }

    /// <summary>For a file's first connection, which must not wait: a file without any would never finish.</summary>
    public void Take()
    {
        lock (_lock) _free--;
    }

    public void Return()
    {
        TaskCompletionSource? signal = null;
        lock (_lock)
        {
            _free++;
            // Only when somebody was refused: a download that has no use for a connection hands it straight back,
            // and must not wake the others (and they it) over and over.
            if (_refused && _free > 0)
            {
                _refused = false;
                signal = _freed;
                _freed = NewSignal();
            }
        }
        signal?.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
