namespace Chat.Gui;

/// <summary>
/// Bounded handoff between client callback threads and the WinForms thread.
/// When the UI cannot keep up, the oldest pending event is dropped so memory
/// stays bounded and the newest state is still rendered.
/// </summary>
public sealed class UiEventQueue
{
    private readonly object _gate = new();
    private readonly Queue<(string Kind, object? Payload)> _events = new();
    private readonly int _maxSize;

    public UiEventQueue(int maxSize = 4096)
    {
        _maxSize = Math.Max(1, maxSize);
    }

    public void Post(string kind, object? payload = null)
    {
        lock (_gate)
        {
            if (_events.Count >= _maxSize)
            {
                _events.Dequeue();
            }
            _events.Enqueue((kind, payload));
        }
    }

    public int Drain(List<(string Kind, object? Payload)> destination, int limit)
    {
        lock (_gate)
        {
            var count = Math.Min(limit, _events.Count);
            for (var i = 0; i < count; i++)
            {
                destination.Add(_events.Dequeue());
            }
            return count;
        }
    }
}
