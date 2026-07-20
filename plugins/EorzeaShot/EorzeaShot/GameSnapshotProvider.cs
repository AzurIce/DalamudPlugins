using Dalamud.Plugin.Services;
using System.Globalization;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace EorzeaShot;

internal sealed unsafe class GameSnapshotProvider : IDisposable
{
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly IDataManager dataManager;
    private readonly IGameGui gameGui;
    private readonly object sync = new();
    private readonly List<GameSnapshot> snapshots = [];
    private DateTimeOffset lastCapture;
    private CameraSettingsSnapshot? cachedCameraSettings;

    public GameSnapshotProvider(
        IFramework framework,
        IClientState clientState,
        IObjectTable objectTable,
        IDataManager dataManager,
        IGameGui gameGui)
    {
        this.framework = framework;
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.dataManager = dataManager;
        this.gameGui = gameGui;
        framework.Update += OnFrameworkUpdate;
    }

    public GameSnapshot? CaptureNow(CorrelationKind correlation, long? nativeTimestamp = null)
    {
        var player = objectTable.LocalPlayer;
        if (player is null || clientState.TerritoryType == 0)
            return null;

        var now = DateTimeOffset.Now;
        var territoryId = clientState.TerritoryType;
        var territoryName = string.Empty;
        var mapName = string.Empty;
        uint mapId = 0;
        float? mapX = null;
        float? mapY = null;

        if (dataManager.GetExcelSheet<TerritoryType>().TryGetRow(territoryId, out var territory))
        {
            territoryName = territory.PlaceName.Value.Name.ToString();
            mapId = territory.Map.RowId;
            if (territory.Map.IsValid)
            {
                var map = territory.Map.Value;
                mapName = map.PlaceName.Value.Name.ToString();
                mapX = ToMapCoordinate(player.Position.X, map.OffsetX, map.SizeFactor);
                mapY = ToMapCoordinate(player.Position.Z, map.OffsetY, map.SizeFactor);
            }
        }

        var isGpose = clientState.IsGPosing;
        if (!isGpose)
            cachedCameraSettings = null;
        return new GameSnapshot(
            now,
            correlation,
            nativeTimestamp,
            isGpose,
            territoryId,
            territoryName,
            mapId,
            mapName,
            player.Position.X,
            player.Position.Y,
            player.Position.Z,
            mapX,
            mapY,
            GetEorzeaTime(now),
            CaptureCamera(isGpose),
            isGpose ? CaptureGpose() : null);
    }

    public GameSnapshot? GetNearest(DateTimeOffset timestamp)
    {
        lock (sync)
        {
            var source = snapshots
                .Where(snapshot => Math.Abs((snapshot.CapturedAt - timestamp).TotalSeconds) <= 10)
                .MinBy(snapshot => Math.Abs((snapshot.CapturedAt - timestamp).TotalMilliseconds));
            return source is null ? null : source with { Correlation = CorrelationKind.FilesystemEstimated };
        }
    }

    public GameSnapshot? GetLatest() => CaptureNow(CorrelationKind.ManualScan);

    public void Dispose() => framework.Update -= OnFrameworkUpdate;

    private void OnFrameworkUpdate(IFramework _)
    {
        var now = DateTimeOffset.Now;
        if ((now - lastCapture).TotalMilliseconds < 200)
            return;
        lastCapture = now;

        var snapshot = CaptureNow(CorrelationKind.FilesystemEstimated);
        if (snapshot is null)
            return;
        lock (sync)
        {
            snapshots.Add(snapshot);
            snapshots.RemoveAll(item => (now - item.CapturedAt).TotalSeconds > 30);
        }
    }

    private static CameraSnapshot? CaptureCamera(bool isGpose)
    {
        var manager = CameraManager.Instance();
        var camera = manager == null ? null : manager->GetActiveCamera();
        if (camera == null)
            return null;

        var scene = &camera->CameraBase.SceneCamera;
        var render = scene->RenderCamera;
        var position = scene->Object.Position;
        var lookAt = scene->LookAtVector;
        var addedFov = isGpose ? *(float*)((byte*)camera + 0x13C) : 0f;
        var panX = isGpose ? *(float*)((byte*)camera + 0x160) : 0f;
        var panY = isGpose ? *(float*)((byte*)camera + 0x164) : 0f;
        var roll = isGpose ? *(float*)((byte*)camera + 0x170) : 0f;

        return new CameraSnapshot(
            position.X,
            position.Y,
            position.Z,
            lookAt.X,
            lookAt.Y,
            lookAt.Z,
            camera->Distance,
            camera->FoV,
            addedFov,
            render == null ? 0f : render->FoV,
            camera->DirH,
            camera->DirV,
            panX,
            panY,
            roll,
            render == null ? 0f : render->AspectRatio,
            render == null ? 0f : render->NearPlane,
            render == null ? 0f : render->FarPlane);
    }

    private GposeSnapshot? CaptureGpose()
    {
        var module = GroupPoseModule.Instance();
        var graphics = GraphicsConfig.Instance();
        if (module == null)
            return null;

        var lights = new List<GposeLightSnapshot>(3);
        for (var index = 0; index < 3; index++)
        {
            var light = module->Lights[index];
            lights.Add(new GposeLightSnapshot(
                light.IsEnabled,
                light.Type,
                light.Red,
                light.Green,
                light.Blue,
                light.Position.X,
                light.Position.Y,
                light.Position.Z));
        }

        var cameraSettings = ReadCameraSettings();
        var moduleRaw = new byte[0x140 - 0x48];
        new ReadOnlySpan<byte>((byte*)module + 0x48, moduleRaw.Length).CopyTo(moduleRaw);

        return new GposeSnapshot(
            graphics != null && graphics->DepthOfField,
            cameraSettings.Aperture,
            cameraSettings.ApertureIndex,
            cameraSettings.ManualFocusEnabled,
            cameraSettings.ManualFocusDistanceNative,
            cameraSettings.ChromaticAberrationIntensityNative,
            graphics != null && graphics->PortraitPreview,
            graphics != null && graphics->PortraitMode,
            cameraSettings.ManualBrightnessEnabled ?? module->IsManualBrightnessEnabled,
            cameraSettings.ManualBrightnessNative,
            module->ManualBrightness,
            module->CharacterLighting,
            *(bool*)((byte*)module + 0x48),
            *(bool*)((byte*)module + 0x49),
            *(float*)((byte*)module + 0x4C),
            *(float*)((byte*)module + 0x50),
            lights,
            cameraSettings.RawValues ?? [],
            Convert.ToBase64String(moduleRaw));
    }

    private CameraSettingsSnapshot ReadCameraSettings()
    {
        var addon = (AtkUnitBase*)(nint)gameGui.GetAddonByName("CameraSetting");
        if (addon == null || addon->AtkValues == null)
            return cachedCameraSettings ?? default;

        int? apertureIndex = null;
        float? aperture = null;
        bool? manualFocus = null;
        uint? manualFocusDistance = null;
        int? chromaticAberrationIntensity = null;
        bool? manualBrightnessEnabled = null;
        uint? manualBrightness = null;
        if (addon->AtkValuesCount > 44)
        {
            var value = addon->AtkValues[44];
            if (value.Type == AtkValueType.UInt && value.UInt < ApertureValues.Length)
            {
                apertureIndex = (int)value.UInt;
                aperture = ApertureValues[value.UInt];
            }
        }
        if (addon->AtkValuesCount > 6 && addon->AtkValues[6].Type == AtkValueType.Bool)
            manualFocus = addon->AtkValues[6].Bool;
        if (addon->AtkValuesCount > 45 && addon->AtkValues[45].Type == AtkValueType.UInt)
            manualFocusDistance = addon->AtkValues[45].UInt;
        if (addon->AtkValuesCount > 41 && addon->AtkValues[41].Type == AtkValueType.Int)
            chromaticAberrationIntensity = addon->AtkValues[41].Int;
        if (addon->AtkValuesCount > 8 && addon->AtkValues[8].Type == AtkValueType.Bool)
            manualBrightnessEnabled = addon->AtkValues[8].Bool;
        if (addon->AtkValuesCount > 42 && addon->AtkValues[42].Type == AtkValueType.UInt)
            manualBrightness = addon->AtkValues[42].UInt;

        var rawValues = ReadRawCameraSettings(addon);
        var result = new CameraSettingsSnapshot(
            aperture,
            apertureIndex,
            manualFocus,
            manualFocusDistance,
            chromaticAberrationIntensity,
            manualBrightnessEnabled,
            manualBrightness,
            rawValues);
        cachedCameraSettings = result;
        return result;
    }

    private static IReadOnlyList<CameraSettingRawValue> ReadRawCameraSettings(AtkUnitBase* addon)
    {
        var result = new List<CameraSettingRawValue>();
        for (var index = 0; index < addon->AtkValuesCount; index++)
        {
            var value = addon->AtkValues[index];
            string? text = value.Type switch
            {
                AtkValueType.Bool => value.Bool ? "true" : "false",
                AtkValueType.Int => value.Int.ToString(CultureInfo.InvariantCulture),
                AtkValueType.Int64 => value.Int64.ToString(CultureInfo.InvariantCulture),
                AtkValueType.UInt => value.UInt.ToString(CultureInfo.InvariantCulture),
                AtkValueType.UInt64 => value.UInt64.ToString(CultureInfo.InvariantCulture),
                AtkValueType.Float => value.Float.ToString("R", CultureInfo.InvariantCulture),
                AtkValueType.ManagedString => ReadManagedString(value),
                _ => null,
            };
            if (text is not null)
                result.Add(new CameraSettingRawValue(index, value.Type.ToString(), text));
        }
        return result;
    }

    private static string? ReadManagedString(AtkValue value)
    {
        try
        {
            var text = value.String.ToString().Replace("\r", " ").Replace("\n", " ").Trim();
            if (string.IsNullOrEmpty(text))
                return null;
            return text.Length <= 512 ? text : text[..512];
        }
        catch
        {
            return null;
        }
    }

    private readonly record struct CameraSettingsSnapshot(
        float? Aperture,
        int? ApertureIndex,
        bool? ManualFocusEnabled,
        uint? ManualFocusDistanceNative,
        int? ChromaticAberrationIntensityNative,
        bool? ManualBrightnessEnabled,
        uint? ManualBrightnessNative,
        IReadOnlyList<CameraSettingRawValue>? RawValues);

    private static readonly float[] ApertureValues =
    [
        0.5f, 0.56f, 0.63f, 0.7f, 0.8f, 0.9f, 1.0f, 1.1f, 1.2f, 1.4f,
        1.6f, 1.8f, 2.0f, 2.2f, 2.5f, 2.8f, 3.2f, 3.5f, 4.0f, 4.5f,
        5.0f, 5.6f, 6.3f, 7.1f, 8.0f, 9.0f, 10.0f, 11.0f, 13.0f, 14.0f,
        16.0f, 18.0f, 20.0f, 22.0f, 25.0f, 29.0f, 32.0f, 36.0f, 40.0f, 45.0f,
        51.0f,
    ];

    private static float ToMapCoordinate(float position, short offset, ushort sizeFactor)
    {
        var normalized = ((position + offset) / 1024f * 20.5f) + 20.5f;
        return normalized / sizeFactor * 100f + 1f;
    }

    private static string GetEorzeaTime(DateTimeOffset realTime)
    {
        const double eorzeaMultiplier = 3600d / 175d;
        var secondsInDay = (long)Math.Floor(realTime.ToUnixTimeMilliseconds() / 1000d * eorzeaMultiplier) % 86400;
        if (secondsInDay < 0)
            secondsInDay += 86400;
        return $"{secondsInDay / 3600:00}:{secondsInDay % 3600 / 60:00}";
    }
}
