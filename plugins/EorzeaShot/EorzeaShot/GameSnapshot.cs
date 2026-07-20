namespace EorzeaShot;

internal enum CorrelationKind
{
    NativeScreenshotCallback,
    FilesystemEstimated,
    ManualScan,
}

internal sealed record CameraSnapshot(
    float PositionX,
    float PositionY,
    float PositionZ,
    float LookAtX,
    float LookAtY,
    float LookAtZ,
    float Distance,
    float BaseFov,
    float AddedFov,
    float RenderFov,
    float Yaw,
    float Pitch,
    float PanX,
    float PanY,
    float Roll,
    float AspectRatio,
    float NearPlane,
    float FarPlane);

internal sealed record GposeLightSnapshot(
    bool Enabled,
    uint Type,
    float Red,
    float Green,
    float Blue,
    float PositionX,
    float PositionY,
    float PositionZ);

internal sealed record CameraSettingRawValue(int Index, string Type, string Value);

internal sealed record GposeSnapshot(
    bool DepthOfFieldEnabled,
    float? Aperture,
    int? ApertureIndex,
    bool? ManualFocusEnabled,
    uint? ManualFocusDistanceNative,
    int? ChromaticAberrationIntensityNative,
    bool PortraitPreview,
    bool PortraitMode,
    bool ManualBrightnessEnabled,
    uint? ManualBrightnessNative,
    float ManualBrightnessModuleRaw,
    byte CharacterLighting,
    bool RawFlag48,
    bool RawFlag49,
    float RawFloat4C,
    float RawFloat50,
    IReadOnlyList<GposeLightSnapshot> Lights,
    IReadOnlyList<CameraSettingRawValue> CameraSettingsRaw,
    string GroupPoseModuleRawBase64);

internal sealed record GameSnapshot(
    DateTimeOffset CapturedAt,
    CorrelationKind Correlation,
    long? NativeTimestamp,
    bool IsGpose,
    uint TerritoryId,
    string TerritoryName,
    uint MapId,
    string MapName,
    float WorldX,
    float WorldY,
    float WorldZ,
    float? MapX,
    float? MapY,
    string EorzeaTime,
    CameraSnapshot? Camera,
    GposeSnapshot? Gpose);
