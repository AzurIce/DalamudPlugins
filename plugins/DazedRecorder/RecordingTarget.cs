namespace DazedRecorder;

internal sealed record RecordingTarget(string Name, ushort EmoteId, ushort TextCommandId, byte ModeParam,
    ushort IntroTimelineId, ushort TimelineId, string AnimationKey)
{
    internal const byte LoopMode = 3;

    internal static readonly RecordingTarget Dazed = new("晕头转向", 293, 694, 79, 8141, 8142, "sp64");
    private static readonly RecordingTarget[] Targets =
    [
        Dazed,
        new("节拍声援小白", 322, 723, 95, 13355, 13356, "sp87"),
        new("前后声援小白", 264, 665, 67, 8086, 8087, "sp47"),
        new("摇摆声援小黄", 311, 712, 89, 8182, 8183, "sp74"),
        new("摇摆声援小蓝", 323, 724, 96, 13357, 13358, "sp88"),
        new("摇摆声援小绿", 324, 725, 97, 13359, 13360, "sp89"),
    ];

    internal static RecordingTarget? Find(string value) =>
        ushort.TryParse(value, out var id) ? Array.Find(Targets, target => target.EmoteId == id) : null;

    internal string IntroTimelineKey => $"emote_sp/{AnimationKey}_start";
    internal string TimelineKey => $"emote_sp/{AnimationKey}_loop";
    internal string BodyPapSuffix => $"/bt_common/{TimelineKey}.pap";

    internal bool MatchesTimeline(ushort id) => id == IntroTimelineId || id == TimelineId;
    internal bool MatchesMode(PlayerSample player) => player.Mode == LoopMode && player.ModeParam == ModeParam;
}
