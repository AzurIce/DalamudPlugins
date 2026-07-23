using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Network;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace AzurIce.Dalamud.Networking;

public sealed unsafe class ZonePacketSource : IDisposable
{
    private const int IpcHeaderLength = 0x10;
    private const int MaximumSegmentLength = 0x10000;
    private const int MaximumQueueDepth = 256;

    public const int MaximumPayloadLength = MaximumSegmentLength - IpcHeaderLength;

    private readonly ConcurrentDictionary<ushort, ZonePacketFilter> filters = new();
    private readonly ConcurrentQueue<CapturedZonePacket> pendingPackets = new();
    private readonly object enqueueGate = new();
    private readonly IPluginLog log;
    private Hook<PacketDispatcher.Delegates.OnReceivePacket>? receiveHook;
    private int pendingPacketCount;
    private long droppedPacketCount;
    private long observedIpcPacketCount;
    private long matchedPacketCount;
    private int captureFailureLogged;
    private int disposed;

    public ZonePacketSource(
        IGameInteropProvider interop,
        IPluginLog log,
        IEnumerable<ZonePacketFilter> initialFilters)
    {
        ArgumentNullException.ThrowIfNull(interop);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(initialFilters);

        this.log = log;
        foreach (var filter in initialFilters)
            filters[filter.Opcode] = filter;

        try
        {
            var virtualTable = PacketDispatcher.StaticVirtualTablePointer;
            if (virtualTable == null || virtualTable->OnReceivePacket == null)
                throw new InvalidOperationException("PacketDispatcher.OnReceivePacket is unavailable.");

            receiveHook = interop.HookFromAddress<PacketDispatcher.Delegates.OnReceivePacket>(
                (nint)virtualTable->OnReceivePacket,
                OnReceivePacket);
            receiveHook.Enable();
            IsAvailable = true;
        }
        catch (Exception ex)
        {
            receiveHook?.Dispose();
            receiveHook = null;
            UnavailableReason = ex.Message;
            log.Warning(ex, "[AzurIce.Dalamud.Networking] Zone packet observation is unavailable.");
        }
    }

    public bool IsAvailable { get; }

    public string? UnavailableReason { get; }

    public long DroppedPacketCount => Interlocked.Read(ref droppedPacketCount);

    /// <summary>Number of inbound IPC callbacks observed by the dispatcher hook.</summary>
    public long ObservedIpcPacketCount => Interlocked.Read(ref observedIpcPacketCount);

    /// <summary>Number of callbacks whose opcode matched a configured filter.</summary>
    public long MatchedPacketCount => Interlocked.Read(ref matchedPacketCount);

    public void AddOrUpdateFilter(ZonePacketFilter filter)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(filter);
        filters[filter.Opcode] = filter;
    }

    public bool RemoveFilter(ushort opcode) => filters.TryRemove(opcode, out _);

    public bool TryDequeue(out CapturedZonePacket? packet)
    {
        if (!pendingPackets.TryDequeue(out packet))
            return false;

        Interlocked.Decrement(ref pendingPacketCount);
        return true;
    }

    private void OnReceivePacket(PacketDispatcher* dispatcher, uint targetId, nint packetData)
    {
        try
        {
            CapturePacket(targetId, packetData);
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref captureFailureLogged, 1) == 0)
                log.Error(ex, "[AzurIce.Dalamud.Networking] Failed to capture a zone packet; further failures will be suppressed.");
        }
        finally
        {
            receiveHook!.Original(dispatcher, targetId, packetData);
        }
    }

    private void CapturePacket(uint dispatcherTargetId, nint packetData)
    {
        if (Volatile.Read(ref disposed) != 0 || packetData == 0 || filters.IsEmpty)
            return;

        // PacketDispatcher receives an IPC-header pointer. The original outer
        // segment is already owned by the game dispatcher, so its preceding bytes
        // are not a trustworthy frame-length validation boundary here. Consumers
        // therefore opt into a fixed, version-verified payload length per opcode.
        var ipcHeader = (byte*)packetData;
        var opcode = Unsafe.ReadUnaligned<ushort>(ipcHeader + 0x02);
        Interlocked.Increment(ref observedIpcPacketCount);
        if (!filters.TryGetValue(opcode, out var filter))
            return;

        Interlocked.Increment(ref matchedPacketCount);
        var payloadLength = filter.PayloadLength;

        var payload = GC.AllocateUninitializedArray<byte>(payloadLength);
        new ReadOnlySpan<byte>(ipcHeader + IpcHeaderLength, payloadLength).CopyTo(payload);

        var serverId = Unsafe.ReadUnaligned<ushort>(ipcHeader + 0x06);
        var serverTimestamp = Unsafe.ReadUnaligned<uint>(ipcHeader + 0x08);
        var capturedPacket = new CapturedZonePacket(
            opcode,
            serverId,
            0,
            dispatcherTargetId,
            serverTimestamp,
            payload);

        // Disposal and enqueue must be serialized: a callback can already be in
        // flight when the hook is disabled, but it must not repopulate the queue
        // after Dispose has drained it.
        lock (enqueueGate)
        {
            if (Volatile.Read(ref disposed) != 0)
                return;

            if (Volatile.Read(ref pendingPacketCount) >= MaximumQueueDepth)
            {
                Interlocked.Increment(ref droppedPacketCount);
                return;
            }

            Interlocked.Increment(ref pendingPacketCount);
            pendingPackets.Enqueue(capturedPacket);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        receiveHook?.Disable();

        lock (enqueueGate)
        {
            while (pendingPackets.TryDequeue(out _))
                Interlocked.Decrement(ref pendingPacketCount);
        }

        receiveHook?.Dispose();
    }
}
