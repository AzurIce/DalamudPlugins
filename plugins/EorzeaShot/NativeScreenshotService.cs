using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.File;
using FFXIVClientStructs.FFXIV.Client.System.Photo;

namespace EorzeaShot;

internal sealed unsafe class NativeScreenshotService : IDisposable
{
    private readonly GameSnapshotProvider snapshots;
    private readonly MetadataProcessor processor;
    private readonly IPluginLog log;
    private readonly Hook<ScheduleScreenShotDelegate> hook;
    private bool disposed;

    private delegate bool ScheduleScreenShotDelegate(
        ScreenShot* self,
        delegate* unmanaged<void*, int, void> callback,
        void* callbackParam);

    public NativeScreenshotService(
        IGameInteropProvider interop,
        GameSnapshotProvider snapshots,
        MetadataProcessor processor,
        IPluginLog log)
    {
        this.snapshots = snapshots;
        this.processor = processor;
        this.log = log;
        hook = interop.HookFromAddress<ScheduleScreenShotDelegate>(
            ScreenShot.Addresses.ScheduleScreenShot.Value,
            ScheduleScreenShotDetour);
    }

    public bool Enabled => hook.IsEnabled;

    public void SetEnabled(bool enabled)
    {
        if (enabled && !hook.IsEnabled)
            hook.Enable();
        else if (!enabled && hook.IsEnabled)
            hook.Disable();
    }

    public void Dispose()
    {
        disposed = true;
        hook.Dispose();
    }

    private bool ScheduleScreenShotDetour(
        ScreenShot* self,
        delegate* unmanaged<void*, int, void> callback,
        void* callbackParam)
    {
        CallbackContext? context = null;
        GCHandle handle = default;
        var originalCalled = false;
        try
        {
            var snapshot = snapshots.CaptureNow(CorrelationKind.NativeScreenshotCallback);
            if (snapshot is null)
                return hook.Original(self, callback, callbackParam);

            context = new CallbackContext(this, snapshot, (nint)callback, (nint)callbackParam);
            handle = GCHandle.Alloc(context);
            originalCalled = true;
            var accepted = hook.Original(self, &ScreenshotCompleted, (void*)GCHandle.ToIntPtr(handle));
            if (!accepted)
                handle.Free();
            return accepted;
        }
        catch (Exception exception)
        {
            if (handle.IsAllocated)
                handle.Free();
            log.Error(exception, "[EorzeaShot] Native screenshot detour failed.");
            return originalCalled ? false : hook.Original(self, callback, callbackParam);
        }
    }

    [UnmanagedCallersOnly]
    private static void ScreenshotCompleted(void* callbackParam, int result)
    {
        var handle = GCHandle.FromIntPtr((nint)callbackParam);
        var context = (CallbackContext?)handle.Target;
        try
        {
            context?.Owner.OnScreenshotCompleted(context, result);
        }
        catch
        {
            // Exceptions cannot cross an unmanaged callback boundary.
        }
        finally
        {
            handle.Free();
        }
    }

    private void OnScreenshotCompleted(CallbackContext context, int result)
    {
        string path = string.Empty;
        long timestamp = 0;
        try
        {
            var screenShot = ScreenShot.Instance();
            if (screenShot != null)
            {
                timestamp = screenShot->ScreenShotTimestamp;
                path = ((ScreenShotAccess*)screenShot)->Location.ToString();
            }
        }
        catch (Exception exception)
        {
            log.Error(exception, "[EorzeaShot] Could not read the completed screenshot path.");
        }

        if (context.OriginalCallback != 0)
        {
            var callback = (delegate* unmanaged<void*, int, void>)context.OriginalCallback;
            callback((void*)context.OriginalCallbackParam, result);
        }

        if (disposed)
            return;
        if (result != (int)ScreenShot.ScreenShotResultCode.Success)
        {
            log.Warning($"[EorzeaShot] Native screenshot failed with result {result}.");
            return;
        }
        if (string.IsNullOrWhiteSpace(path))
        {
            log.Warning("[EorzeaShot] Native screenshot completed without an output path.");
            return;
        }

        processor.Queue(path, context.Snapshot with { NativeTimestamp = timestamp });
    }

    private sealed record CallbackContext(
        NativeScreenshotService Owner,
        GameSnapshot Snapshot,
        nint OriginalCallback,
        nint OriginalCallbackParam);

    [StructLayout(LayoutKind.Explicit, Size = 0x288)]
    private struct ScreenShotAccess
    {
        [FieldOffset(0x78)] public FileAccessPath Location;
    }
}
