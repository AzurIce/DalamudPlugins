using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;

namespace RenderLab.Scene;

internal sealed class SceneTransport : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Channel<Frame> frames;
    private readonly object layoutGate = new();
    private PierSnapshot? pendingFullLayout;
    private readonly Dictionary<int, PierItem> pendingDeltaItems = new(64);
    private readonly Dictionary<int, PierItem> pendingAppearedItems = new(32);
    private readonly HashSet<int> pendingRemovedIds = new(32);
    private uint pendingDeltaTerritory;
    private long pendingDeltaEpoch;
    private readonly Channel<byte> layoutWake;
    private readonly Channel<PooledCrowdPacket> crowdAppearances;
    private readonly Channel<PooledCrowdPacket> crowdPoses;
    private readonly Channel<byte> crowdWake;
    private readonly Channel<PooledVfxPacket> vfxPackets;
    private readonly SendState state, layout, crowd, vfx;
    private readonly Task workers;
    private int disposed;
    private int vfxResyncNeeded;
    public int Port { get; }
    public int CrowdPort { get; }
    public int VfxPort { get; }
    public bool Connected => state.Connected;
    public bool CrowdConnected => crowd.Connected;
    public bool VfxConnected => vfx.Connected;
    public bool AnyConnected => state.Connected || crowd.Connected || vfx.Connected;
    public long Connections => state.Connections;
    public long CrowdConnections => crowd.Connections;
    public long VfxConnections => vfx.Connections;

    public SceneTransport(int port, Action<Exception> report, int? crowdPort = null, int? vfxPort = null)
    {
        if (port is < 1 or >= 65535) throw new ArgumentOutOfRangeException(nameof(port));
        Port = port;
        CrowdPort = crowdPort ?? CrowdBinaryProtocol.ResolveCrowdPort(port);
        if (CrowdPort is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(crowdPort));
        VfxPort = vfxPort ?? VfxStreamProtocol.ResolveVfxPort(port);
        if (VfxPort is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(vfxPort));

        state = new(port);
        layout = new(port + 1);
        crowd = new(CrowdPort);
        vfx = new(VfxPort);
        frames = Latest<Frame>(state);
        layoutWake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        crowdAppearances = Channel.CreateBounded<PooledCrowdPacket>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        }, packet =>
        {
            crowd.Dropped();
            packet.Return();
        });
        crowdPoses = Channel.CreateBounded<PooledCrowdPacket>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        }, packet =>
        {
            crowd.Dropped();
            packet.Return();
        });
        crowdWake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });
        vfxPackets = Channel.CreateBounded<PooledVfxPacket>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        }, packet =>
        {
            vfx.Dropped();
            Volatile.Write(ref vfxResyncNeeded, 1);
            packet.Return();
        });

        var token = stop.Token;
        var tasks = new List<Task>(4)
        {
            Run(() => Send(frames.Reader, port, state, token)),
            Run(() => SendScene(port + 1, layout, token)),
        };
        if (CrowdPort > 0)
            tasks.Add(Run(() => SendCrowd(crowdAppearances.Reader, crowdPoses.Reader, crowdWake.Reader, CrowdPort, crowd, token)));
        if (VfxPort > 0)
            tasks.Add(Run(() => SendVfx(vfxPackets.Reader, VfxPort, vfx, token)));
        workers = Task.WhenAll(tasks);

        Task Run(Func<Task> send) => Task.Run(async () =>
        {
            try { await send(); }
            catch (Exception) when (token.IsCancellationRequested) { }
            catch (Exception e) { report(e); }
        });
    }

    private static Channel<T> Latest<T>(SendState counter) =>
        Channel.CreateBounded<T>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true,
        }, _ => counter.Dropped());

    public (ChannelSample State, ChannelSample Layout) Snapshot()
    {
        int layoutDepth;
        lock (layoutGate)
            layoutDepth = pendingFullLayout != null || pendingDeltaItems.Count > 0 || pendingAppearedItems.Count > 0 || pendingRemovedIds.Count > 0 ? 1 : 0;
        return (state.Snapshot(frames.Reader.Count), layout.Snapshot(layoutDepth));
    }

    public ChannelSample CrowdSnapshot() =>
        crowd.Snapshot(crowdPoses.Reader.Count + crowdAppearances.Reader.Count);

    public ChannelSample VfxSnapshot() =>
        vfx.Snapshot(vfxPackets.Reader.Count);

    public bool TakeVfxResyncNeeded() =>
        Interlocked.Exchange(ref vfxResyncNeeded, 0) != 0;

    public void Publish(Frame frame, long started)
    {
        state.Capture(started);
        frames.Writer.TryWrite(frame);
    }

    public void PublishLayout(PierSnapshot snapshot)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        lock (layoutGate)
        {
            if (pendingFullLayout != null)
                layout.Dropped();
            pendingFullLayout = snapshot;
            pendingDeltaItems.Clear();
            pendingAppearedItems.Clear();
            pendingRemovedIds.Clear();
            pendingDeltaTerritory = 0;
            pendingDeltaEpoch = 0;
        }
        layoutWake.Writer.TryWrite(1);
    }

    public void PublishLayoutDelta(uint territoryId, long sceneEpoch, PierItem[] updated) =>
        PublishLayoutFastDelta(territoryId, sceneEpoch, moved: updated, appeared: null, removed: null);

    public void PublishLayoutFastDelta(
        uint territoryId,
        long sceneEpoch,
        PierItem[]? moved,
        PierItem[]? appeared = null,
        int[]? removed = null)
    {
        bool hasMoved = moved is { Length: > 0 };
        bool hasAppeared = appeared is { Length: > 0 };
        bool hasRemoved = removed is { Length: > 0 };
        if ((!hasMoved && !hasAppeared && !hasRemoved) || territoryId == 0 || Volatile.Read(ref disposed) != 0)
            return;
        lock (layoutGate)
        {
            if (pendingFullLayout != null && pendingFullLayout.sceneEpoch != sceneEpoch)
                return;
            if ((pendingDeltaItems.Count > 0 || pendingAppearedItems.Count > 0 || pendingRemovedIds.Count > 0) &&
                pendingDeltaEpoch != sceneEpoch)
            {
                pendingDeltaItems.Clear();
                pendingAppearedItems.Clear();
                pendingRemovedIds.Clear();
            }
            pendingDeltaTerritory = territoryId;
            pendingDeltaEpoch = sceneEpoch;
            if (hasRemoved)
            {
                for (int i = 0; i < removed!.Length; i++)
                {
                    int id = removed[i];
                    if (id <= 0) continue;
                    pendingAppearedItems.Remove(id);
                    pendingDeltaItems.Remove(id);
                    pendingRemovedIds.Add(id);
                }
            }
            if (hasAppeared)
            {
                for (int i = 0; i < appeared!.Length; i++)
                {
                    var item = appeared[i];
                    pendingRemovedIds.Remove(item.id);
                    pendingDeltaItems.Remove(item.id);
                    pendingAppearedItems[item.id] = item;
                }
            }
            if (hasMoved)
            {
                for (int i = 0; i < moved!.Length; i++)
                {
                    var item = moved[i];
                    if (pendingRemovedIds.Contains(item.id)) continue;
                    if (pendingAppearedItems.ContainsKey(item.id))
                        pendingAppearedItems[item.id] = item;
                    else
                        pendingDeltaItems[item.id] = item;
                }
            }
        }
        layoutWake.Writer.TryWrite(1);
    }

    public void RecordScan(long started) => layout.Capture(started);

    public void PublishCrowdAppearance(PooledCrowdPacket packet)
    {
        if (!crowd.Connected || Volatile.Read(ref disposed) != 0)
        {
            packet.Return();
            return;
        }
        if (crowdAppearances.Writer.TryWrite(packet))
            crowdWake.Writer.TryWrite(1);
        else
            packet.Return();
    }

    public void PublishCrowdPose(PooledCrowdPacket packet, long started)
    {
        if (!crowd.Connected || Volatile.Read(ref disposed) != 0)
        {
            packet.Return();
            return;
        }
        crowd.Capture(started);
        if (crowdPoses.Writer.TryWrite(packet))
            crowdWake.Writer.TryWrite(1);
        else
            packet.Return();
    }

    public void PublishVfx(PooledVfxPacket packet, long started)
    {
        if (!vfx.Connected || Volatile.Read(ref disposed) != 0)
        {
            packet.Return();
            return;
        }
        vfx.Capture(started);
        if (!vfxPackets.Writer.TryWrite(packet))
        {
            Volatile.Write(ref vfxResyncNeeded, 1);
            packet.Return();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stop.Cancel();
        workers.GetAwaiter().GetResult();
        DrainPooled(crowdAppearances.Reader);
        DrainPooled(crowdPoses.Reader);
        DrainPooledVfx(vfxPackets.Reader);
        stop.Dispose();
    }

    private static void DrainPooled(ChannelReader<PooledCrowdPacket> reader)
    {
        while (reader.TryRead(out var leftover))
            leftover.Return();
    }

    private static void DrainPooledVfx(ChannelReader<PooledVfxPacket> reader)
    {
        while (reader.TryRead(out var leftover))
            leftover.Return();
    }

    internal static bool SameItem(PierItem a, PierItem b) =>
        MovingBgPartTracker.SameNonTransformFields(a, b) &&
        a.matrix.AsSpan().SequenceEqual(b.matrix);

    private static async Task Send(ChannelReader<Frame> source, int port, SendState state, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                await tcp.ConnectAsync(IPAddress.Loopback, port, stop);
                using var stream = tcp.GetStream();
                // A queued sample may belong to the map before a disconnect.
                while (source.TryRead(out _)) { }
                state.Connected = true;
                await foreach (var frame in source.ReadAllAsync(stop))
                {
                    using var frameDeadline=CancellationTokenSource.CreateLinkedTokenSource(stop);
                    frameDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                    await Write(stream,frame,state,frameDeadline.Token);
                    state.Commit(frame.sceneEpoch,frame.seq);
                }
            }
            catch (Exception e) when (e is SocketException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                if (!stop.IsCancellationRequested) state.Failed(e);
            }
            finally { state.Connected = false; }
            await Task.Delay(500, stop);
        }
    }

    private static async Task SendCrowd(
        ChannelReader<PooledCrowdPacket> appearances,
        ChannelReader<PooledCrowdPacket> poses,
        ChannelReader<byte> wake,
        int port,
        SendState state,
        CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                await tcp.ConnectAsync(IPAddress.Loopback, port, stop);
                using var stream = tcp.GetStream();
                DrainPooled(appearances);
                DrainPooled(poses);
                while (wake.TryRead(out _)) { }
                state.Connected = true;

                while (await wake.WaitToReadAsync(stop))
                {
                    while (wake.TryRead(out _)) { }

                    // Always drain appearance batches ahead of pose frames so new hashes arrive first.
                    while (appearances.TryRead(out var app))
                    {
                        try
                        {
                            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                            deadline.CancelAfter(TimeSpan.FromSeconds(2));
                            await WriteBinary(stream, app, state, deadline.Token);
                            state.Commit(app.SceneEpoch, app.Sequence);
                        }
                        finally { app.Return(); }
                    }

                    while (poses.TryRead(out var pose))
                    {
                        try
                        {
                            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                            deadline.CancelAfter(TimeSpan.FromSeconds(2));
                            await WriteBinary(stream, pose, state, deadline.Token);
                            state.Commit(pose.SceneEpoch, pose.Sequence);
                        }
                        finally { pose.Return(); }
                    }
                }
            }
            catch (Exception e) when (e is SocketException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                if (!stop.IsCancellationRequested) state.Failed(e);
            }
            finally
            {
                state.Connected = false;
                DrainPooled(appearances);
                DrainPooled(poses);
            }
            await Task.Delay(500, stop);
        }
    }

    private static async Task WriteBinary(NetworkStream stream, PooledCrowdPacket packet, SendState state, CancellationToken stop)
    {
        state.Begin();
        await stream.WriteAsync(packet.Buffer.AsMemory(0, packet.Length), stop);
        state.Sent(packet.Length);
    }

    private static async Task SendVfx(
        ChannelReader<PooledVfxPacket> packets,
        int port,
        SendState state,
        CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                await tcp.ConnectAsync(IPAddress.Loopback, port, stop);
                using var stream = tcp.GetStream();
                DrainPooledVfx(packets);
                state.Connected = true;

                var gone = new byte[1];
                var disconnected = stream.ReadAsync(gone.AsMemory(), stop).AsTask();
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(stop);
                using var registration = connection.Token.Register(() => tcp.Close());
                try
                {
                    while (!connection.IsCancellationRequested)
                    {
                        var read = packets.ReadAsync(connection.Token).AsTask();
                        if (await Task.WhenAny(read, disconnected) == disconnected)
                        {
                            connection.Cancel();
                            try
                            {
                                var late = await read;
                                late.Return();
                            }
                            catch (OperationCanceledException) { }
                            await disconnected;
                            throw new EndOfStreamException();
                        }

                        var packet = await read;
                        try
                        {
                            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
                            deadline.CancelAfter(TimeSpan.FromSeconds(2));
                            state.Begin();
                            await stream.WriteAsync(packet.Buffer.AsMemory(0, packet.Length), deadline.Token);
                            state.Sent(packet.Length);
                            state.Commit(packet.SceneEpoch, packet.Sequence);
                        }
                        finally { packet.Return(); }
                    }
                }
                finally
                {
                    connection.Cancel();
                    try { await disconnected; } catch (IOException) { } catch (OperationCanceledException) { }
                }
            }
            catch (Exception e) when (e is SocketException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                if (!stop.IsCancellationRequested) state.Failed(e);
            }
            finally
            {
                state.Connected = false;
                DrainPooledVfx(packets);
            }
            await Task.Delay(500, stop);
        }
    }

    private bool TryTakePendingLayout(
        out PierSnapshot? full,
        out uint deltaTerritory,
        out long deltaEpoch,
        List<PierItem> deltaOut,
        List<PierItem> appearedOut,
        List<int> removedOut)
    {
        deltaOut.Clear();
        appearedOut.Clear();
        removedOut.Clear();
        lock (layoutGate)
        {
            full = pendingFullLayout;
            pendingFullLayout = null;
            if (pendingDeltaItems.Count > 0 || pendingAppearedItems.Count > 0 || pendingRemovedIds.Count > 0)
            {
                deltaTerritory = pendingDeltaTerritory;
                deltaEpoch = pendingDeltaEpoch;
                foreach (var item in pendingDeltaItems.Values)
                    deltaOut.Add(item);
                foreach (var item in pendingAppearedItems.Values)
                    appearedOut.Add(item);
                foreach (var id in pendingRemovedIds)
                    removedOut.Add(id);
                pendingDeltaItems.Clear();
                pendingAppearedItems.Clear();
                pendingRemovedIds.Clear();
                pendingDeltaTerritory = 0;
                pendingDeltaEpoch = 0;
                return true;
            }
            deltaTerritory = 0;
            deltaEpoch = 0;
            return full != null;
        }
    }

    internal static object CreatePierAnimMessage(uint territoryId, long sceneEpoch, long revision, PierAnimItem[] instances) =>
        new
        {
            type = "pierAnim",
            version = 1,
            territoryId,
            sceneEpoch,
            revision,
            instances,
        };

    private static PierSnapshot BuildReconnectSnapshot(PierSnapshot baseline, Dictionary<int, PierItem> baselineById)
    {
        var items = new PierItem[baselineById.Count];
        int i = 0;
        foreach (var item in baselineById.Values) items[i++] = item;
        Array.Sort(items, static (a, b) => a.id.CompareTo(b.id));
        return baseline with { instances = items };
    }

    private async Task SendScene(int port, SendState state, CancellationToken stop)
    {
        PierSnapshot? latest = null;
        var deltaScratch = new List<PierItem>(64);
        var appearedScratch = new List<PierItem>(32);
        var removedScratch = new List<int>(32);
        var appliedDeltaScratch = new List<PierItem>(64);
        var appliedRemovedScratch = new List<int>(32);
        var appliedAnimScratch = new List<PierAnimItem>(64);
        var baselineById = new Dictionary<int, PierItem>(512);
        bool baselineDirty = false;
        var wakeReader = layoutWake.Reader;

        while (!stop.IsCancellationRequested)
        {
            while (wakeReader.TryRead(out _)) { }
            if (TryTakePendingLayout(out var pendingFull, out _, out _, deltaScratch, appearedScratch, removedScratch) && pendingFull != null)
                latest = pendingFull;

            if (latest is not { territoryId: > 0 })
            {
                await wakeReader.WaitToReadAsync(stop);
                continue;
            }

            try
            {
                using var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                await tcp.ConnectAsync(IPAddress.Loopback, port, stop);
                using var stream = tcp.GetStream();
                state.Connected = true;
                var gone = new byte[1];
                var disconnected = stream.ReadAsync(gone.AsMemory(), stop).AsTask();
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(stop);
                using var registration = connection.Token.Register(() => tcp.Close());
                PierSnapshot? baseline = null;
                baselineById.Clear();
                baselineDirty = false;
                long wireRevision = 0;
                try
                {
                    while (latest is { territoryId: > 0 })
                    {
                        var snapshot = latest;
                        var (territoryId, sceneEpoch, terrainRoot, _, lineLights, _) = snapshot;
                        var vfxList = snapshot.VfxList;
                        if (baseline is null || baseline.sceneEpoch != sceneEpoch)
                        {
                            var revision = ++wireRevision;
                            await WriteScene(stream, state, new { type = "pierBegin", version = 1, territoryId, sceneEpoch, terrainRoot, revision, count = snapshot.instances.Length }, connection.Token);
                            var offset = 0;
                            foreach (var part in snapshot.instances.Chunk(64))
                            {
                                await WriteScene(stream, state, new { type = "pierChunk", version = 1, territoryId, sceneEpoch, revision, offset, instances = part }, connection.Token);
                                offset += part.Length;
                            }
                            await WriteScene(stream, state, new { type = "pierCommit", version = 1, territoryId, sceneEpoch, revision, lineLights, vfxItems = vfxList }, connection.Token);
                            state.Commit(sceneEpoch, revision);
                            baselineById.Clear();
                            for (int i = 0; i < snapshot.instances.Length; i++)
                                baselineById[snapshot.instances[i].id] = snapshot.instances[i];
                            baselineDirty = false;
                        }
                        else
                        {
                            var old = new Dictionary<int, PierItem>(baselineById);
                            var updates = new List<PierItem>();
                            var nextBaseline = new Dictionary<int, PierItem>(snapshot.instances.Length);
                            foreach (var item in snapshot.instances)
                            {
                                if (!old.Remove(item.id, out var previous) || !SameItem(item, previous))
                                {
                                    updates.Add(item);
                                    nextBaseline[item.id] = item;
                                }
                                else
                                {
                                    nextBaseline[item.id] = previous;
                                }
                            }
                            var oldVfx = baseline.VfxList.ToDictionary(item => item.id);
                            var vfxUpdates = new List<VfxLayoutItem>();
                            foreach (var item in vfxList)
                                if (!oldVfx.Remove(item.id, out var prevVfx) || !item.SameSample(prevVfx)) vfxUpdates.Add(item);
                            var linesChanged = !snapshot.SameLines(baseline);
                            var changes = updates.Chunk(64).GetEnumerator();
                            var removals = old.Keys.Chunk(128).GetEnumerator();
                            var vfxChanges = vfxUpdates.Chunk(64).GetEnumerator();
                            var vfxRemovals = oldVfx.Keys.Chunk(128).GetEnumerator();
                            while (true)
                            {
                                var moreChanges = changes.MoveNext(); var moreRemovals = removals.MoveNext();
                                var moreVfxChanges = vfxChanges.MoveNext(); var moreVfxRemovals = vfxRemovals.MoveNext();
                                if (!moreChanges && !moreRemovals && !moreVfxChanges && !moreVfxRemovals && !linesChanged) break;
                                linesChanged = false;
                                var previous = wireRevision; var revision = ++wireRevision;
                                await WriteScene(stream, state, new
                                {
                                    type = "pierDelta", version = 1, territoryId, sceneEpoch, revision, @base = previous, lineLights,
                                    instances = moreChanges ? changes.Current : [],
                                    removed = moreRemovals ? removals.Current : [],
                                    vfxItems = moreVfxChanges ? vfxChanges.Current : [],
                                    removedVfx = moreVfxRemovals ? vfxRemovals.Current : [],
                                }, connection.Token);
                                state.Commit(sceneEpoch, revision);
                            }
                            baselineById.Clear();
                            foreach (var kv in nextBaseline)
                                baselineById[kv.Key] = kv.Value;
                            baselineDirty = false;
                        }
                        baseline = snapshot;

                        while (true)
                        {
                            while (wakeReader.TryRead(out _)) { }
                            if (TryTakePendingLayout(out var nextFull, out var deltaTerritory, out var deltaEpoch, deltaScratch, appearedScratch, removedScratch))
                            {
                                if (nextFull != null)
                                {
                                    latest = nextFull;
                                    break;
                                }
                                if ((deltaScratch.Count > 0 || appearedScratch.Count > 0 || removedScratch.Count > 0) &&
                                    deltaTerritory == baseline.territoryId && deltaEpoch == baseline.sceneEpoch)
                                {
                                    appliedDeltaScratch.Clear();
                                    appliedRemovedScratch.Clear();
                                    appliedAnimScratch.Clear();

                                    for (int i = 0; i < removedScratch.Count; i++)
                                    {
                                        int id = removedScratch[i];
                                        if (baselineById.Remove(id))
                                        {
                                            appliedRemovedScratch.Add(id);
                                            baselineDirty = true;
                                        }
                                    }

                                    for (int i = 0; i < appearedScratch.Count; i++)
                                    {
                                        var item = appearedScratch[i];
                                        if (!baselineById.TryGetValue(item.id, out var existing) || !SameItem(existing, item))
                                        {
                                            baselineById[item.id] = item;
                                            appliedDeltaScratch.Add(item);
                                            baselineDirty = true;
                                        }
                                    }

                                    for (int i = 0; i < deltaScratch.Count; i++)
                                    {
                                        var item = deltaScratch[i];
                                        if (baselineById.TryGetValue(item.id, out var existing) && !SameItem(existing, item))
                                        {
                                            baselineById[item.id] = item;
                                            baselineDirty = true;
                                            if (MovingBgPartTracker.SameNonTransformFields(existing, item))
                                                appliedAnimScratch.Add(new PierAnimItem(item.id, item.matrix));
                                            else
                                                appliedDeltaScratch.Add(item);
                                        }
                                    }

                                    // Visibility flips / attribute changes go through lightweight pierDelta (advances wireRevision).
                                    if (appliedDeltaScratch.Count > 0 || appliedRemovedScratch.Count > 0)
                                    {
                                        var changes = appliedDeltaScratch.Chunk(64).GetEnumerator();
                                        var removals = appliedRemovedScratch.Chunk(128).GetEnumerator();
                                        while (true)
                                        {
                                            var moreChanges = changes.MoveNext();
                                            var moreRemovals = removals.MoveNext();
                                            if (!moreChanges && !moreRemovals) break;
                                            var previous = wireRevision;
                                            var revision = ++wireRevision;
                                            await WriteScene(stream, state, new
                                            {
                                                type = "pierDelta",
                                                version = 1,
                                                territoryId = baseline.territoryId,
                                                sceneEpoch = baseline.sceneEpoch,
                                                revision,
                                                @base = previous,
                                                instances = moreChanges ? changes.Current : Array.Empty<PierItem>(),
                                                removed = moreRemovals ? removals.Current : Array.Empty<int>(),
                                            }, connection.Token);
                                            state.Commit(baseline.sceneEpoch, revision);
                                        }
                                    }

                                    // Transform-only fast-lane updates go through compact zero-log pierAnim.
                                    // DynamicPier::Receive requires revision > Revision and does NOT advance Revision for pierAnim,
                                    // so we send wireRevision + 1 while keeping wireRevision synced with UE's Revision.
                                    if (appliedAnimScratch.Count > 0)
                                    {
                                        foreach (var animChunk in appliedAnimScratch.Chunk(128))
                                        {
                                            await WriteScene(
                                                stream,
                                                state,
                                                CreatePierAnimMessage(baseline.territoryId, baseline.sceneEpoch, wireRevision + 1, animChunk),
                                                connection.Token);
                                            state.Commit(baseline.sceneEpoch, wireRevision);
                                        }
                                    }
                                }
                                continue;
                            }

                            var wait = wakeReader.WaitToReadAsync(connection.Token).AsTask();
                            if (await Task.WhenAny(wait, disconnected) == disconnected)
                            {
                                connection.Cancel();
                                try { await wait; } catch (OperationCanceledException) { }
                                await disconnected;
                                throw new EndOfStreamException();
                            }
                            await wait;
                        }
                    }
                }
                finally
                {
                    if (baseline != null && baselineDirty && latest != null && latest.sceneEpoch == baseline.sceneEpoch && latest.territoryId > 0)
                        latest = BuildReconnectSnapshot(baseline, baselineById);
                    connection.Cancel();
                    try { await disconnected; } catch (IOException) { } catch (OperationCanceledException) { }
                }
            }
            catch (Exception e) when (e is SocketException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                if (!stop.IsCancellationRequested) state.Failed(e);
            }
            finally { state.Connected = false; }
            await Task.Delay(500, stop);
        }
    }

    private static async Task WriteScene<T>(NetworkStream stream,SendState state,T message,CancellationToken stop)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        await Write(stream,message,state,deadline.Token);
    }

    internal static byte[] Serialize<T>(T message)
    {
        const int MaxStateBytes = 2304 * 1024;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        // XivBridge caps the state line at 2304 KiB. Preserve the original camera
        // if optional extensions alone would push it over the limit.
        if (bytes.Length <= MaxStateBytes || message is not Frame frame)
            return bytes;
        if (frame.envProbes is not null)
        {
            frame = frame with { envProbes = null };
            bytes = JsonSerializer.SerializeToUtf8Bytes(frame);
            if (bytes.Length <= MaxStateBytes) return bytes;
        }
        if (frame.envProbe is not null || frame.weather is not null)
            return JsonSerializer.SerializeToUtf8Bytes(frame with { envProbe = null, weather = null });
        return bytes;
    }

    private static async Task Write<T>(NetworkStream stream, T message, SendState state, CancellationToken stop)
    {
        state.Begin();
        var bytes = Serialize(message);
        var size = bytes.Length;
        Array.Resize(ref bytes, size + 1);
        bytes[size] = (byte)'\n';
        await stream.WriteAsync(bytes,stop);
        state.Sent(bytes.Length);
    }
}
