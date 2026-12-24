using PaperlessAgent.Core.Platform;
using PaperlessAgent.Core.Protocol;

namespace PaperlessAgent.Core.Handlers;

/// <summary>
/// The files uploads created since the agent started. Only these can be taken back in Upload Only
/// mode. Nothing is stored: after a restart such a file simply stays.
/// </summary>
public sealed class CreatedFiles
{
    private const int Capacity = 1000;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, ExpectedFile> _files = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    internal void Add(string path, Item item)
    {
        lock (_gate)
        {
            if (!_files.ContainsKey(path))
            {
                _order.Enqueue(path);
            }

            _files[path] = new ExpectedFile(item.FileId, item.Size, item.Modified);
            if (_order.Count > Capacity)
            {
                _files.Remove(_order.Dequeue());
            }
        }
    }

    /// <summary>The file as it was created, or null if no upload created it.</summary>
    internal ExpectedFile? Find(string path)
    {
        lock (_gate)
        {
            return _files.GetValueOrDefault(path);
        }
    }
}
