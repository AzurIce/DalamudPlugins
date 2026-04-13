using System.Collections.Generic;
using Dalamud.Game.Inventory.InventoryEventArgTypes;

namespace SamplePlugin.Sources;

public class GilSourceManager : System.IDisposable
{
    private readonly List<IGilSource> _sources = new();

    public void Register(IGilSource source) => _sources.Add(source);

    public string? Detect(int delta, IReadOnlyCollection<InventoryEventArgs> events)
    {
        foreach (var source in _sources)
        {
            var label = source.Detect(delta, events);
            if (label != null) return label;
        }
        return null;
    }

    public void Dispose()
    {
        foreach (var source in _sources)
            source.Dispose();
        _sources.Clear();
    }
}
