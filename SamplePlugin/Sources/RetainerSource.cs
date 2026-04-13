using System.Collections.Generic;
using Dalamud.Game.Inventory;
using Dalamud.Game.Inventory.InventoryEventArgTypes;

namespace SamplePlugin.Sources;

public class RetainerSource : IGilSource
{
    public string? Detect(int delta, IReadOnlyCollection<InventoryEventArgs> events)
    {
        foreach (var args in events)
            if (args.Item.ContainerType == GameInventoryType.RetainerGil && args.Item.ItemId == 1)
                return "雇员";
        return null;
    }

    public void Dispose() { }
}
