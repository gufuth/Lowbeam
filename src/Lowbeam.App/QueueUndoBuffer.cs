namespace Lowbeam.App;

internal sealed class QueueUndoBuffer
{
    private StudioQueueEntry? _entry;
    private int _index;

    internal bool CanUndo => _entry is not null;

    internal void Capture(StudioQueueEntry entry, int index)
    {
        _entry = entry;
        _index = Math.Max(0, index);
    }

    internal StudioQueueEntry? Restore(IList<StudioQueueEntry> queue)
    {
        StudioQueueEntry? entry = _entry;
        _entry = null;
        if (entry is null || queue.Any(item =>
            item.MediaPath.Equals(entry.MediaPath, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        queue.Insert(Math.Min(_index, queue.Count), entry);
        return entry;
    }

    internal void Clear() => _entry = null;
}
