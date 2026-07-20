using System.Buffers.Binary;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace EorzeaShot;

internal sealed unsafe class GposeProbeService
{
    private const int ModuleStart = 0x48;
    private const int ModuleEnd = 0x140;
    private readonly IGameGui gameGui;
    private readonly IPluginLog log;
    private byte[]? previousModule;
    private Dictionary<int, string>? previousAtkValues;
    private Dictionary<uint, string>? previousTextNodes;

    public GposeProbeService(IGameGui gameGui, IPluginLog log)
    {
        this.gameGui = gameGui;
        this.log = log;
    }

    public void Reset()
    {
        previousModule = null;
        previousAtkValues = null;
        previousTextNodes = null;
        log.Information("[EorzeaShot] GPose probe baseline cleared.");
    }

    public void Capture()
    {
        var module = GroupPoseModule.Instance();
        if (module == null)
        {
            log.Warning("[EorzeaShot] GroupPoseModule is unavailable.");
            return;
        }

        var moduleBytes = new byte[ModuleEnd - ModuleStart];
        new ReadOnlySpan<byte>((byte*)module + ModuleStart, moduleBytes.Length).CopyTo(moduleBytes);
        LogModuleChanges(moduleBytes);

        var addon = (AtkUnitBase*)(nint)gameGui.GetAddonByName("CameraSetting");
        if (addon == null)
        {
            log.Warning("[EorzeaShot] AddonCameraSetting is not loaded; open the GPose settings window before probing.");
            previousAtkValues = null;
            previousTextNodes = null;
        }
        else
        {
            LogAtkValueChanges(ReadAtkValues(addon));
            LogTextNodeChanges(ReadTextNodes(addon));
        }

        previousModule = moduleBytes;
    }

    private void LogModuleChanges(byte[] current)
    {
        var entries = new List<string>();
        for (var relative = 0; relative + 4 <= current.Length; relative += 4)
        {
            var changed = previousModule is null ||
                          !current.AsSpan(relative, 4).SequenceEqual(previousModule.AsSpan(relative, 4));
            if (!changed)
                continue;

            var bits = BinaryPrimitives.ReadUInt32LittleEndian(current.AsSpan(relative, 4));
            var value = BitConverter.Int32BitsToSingle((int)bits);
            entries.Add($"0x{ModuleStart + relative:X}=0x{bits:X8}/f:{value:R}");
        }

        LogEntries(previousModule is null ? "module baseline" : "module changed", entries);
    }

    private void LogAtkValueChanges(Dictionary<int, string> current)
    {
        var entries = current
            .Where(pair => previousAtkValues is null ||
                           !previousAtkValues.TryGetValue(pair.Key, out var oldValue) || oldValue != pair.Value)
            .Select(pair => $"[{pair.Key}]={pair.Value}")
            .ToList();
        LogEntries(previousAtkValues is null ? "AtkValue baseline" : "AtkValue changed", entries);
        previousAtkValues = current;
    }

    private void LogTextNodeChanges(Dictionary<uint, string> current)
    {
        var entries = current
            .Where(pair => previousTextNodes is null ||
                           !previousTextNodes.TryGetValue(pair.Key, out var oldValue) || oldValue != pair.Value)
            .Select(pair => $"node:{pair.Key}={pair.Value}")
            .ToList();
        LogEntries(previousTextNodes is null ? "text baseline" : "text changed", entries);
        previousTextNodes = current;
    }

    private static Dictionary<int, string> ReadAtkValues(AtkUnitBase* addon)
    {
        var result = new Dictionary<int, string>();
        if (addon->AtkValues == null)
            return result;

        for (var index = 0; index < addon->AtkValuesCount; index++)
        {
            try
            {
                var value = addon->AtkValues[index];
                var text = value.GetValueAsString();
                if (!string.IsNullOrWhiteSpace(text))
                    result[index] = $"{value.Type}:{text}";
            }
            catch
            {
            }
        }
        return result;
    }

    private static Dictionary<uint, string> ReadTextNodes(AtkUnitBase* addon)
    {
        var result = new Dictionary<uint, string>();
        var uld = &addon->UldManager;
        if (uld->NodeList == null)
            return result;

        for (var index = 0; index < uld->NodeListCount; index++)
        {
            var node = uld->NodeList[index];
            if (node == null || node->Type != NodeType.Text)
                continue;
            try
            {
                var text = ((AtkTextNode*)node)->NodeText.ToString().Trim();
                if (!string.IsNullOrWhiteSpace(text))
                    result[node->NodeId] = text.Replace("\r", " ").Replace("\n", " ");
            }
            catch
            {
            }
        }
        return result;
    }

    private void LogEntries(string label, List<string> entries)
    {
        if (entries.Count == 0)
        {
            log.Information($"[EorzeaShot] GPose {label}: no changes");
            return;
        }

        const int entriesPerLine = 8;
        for (var index = 0; index < entries.Count; index += entriesPerLine)
        {
            var chunk = string.Join(" | ", entries.Skip(index).Take(entriesPerLine));
            log.Information($"[EorzeaShot] GPose {label}: {chunk}");
        }
    }
}
