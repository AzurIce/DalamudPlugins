using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace DazedRecorder;

internal sealed class Observation(RecordingTarget target)
{
    private readonly nint[] previousControllers = new nint[14];
    private readonly int[] controllerGenerations = new int[14];
    private readonly PapObservation papObservation = new(target.BodyPapSuffix);
    private Vector2? previousPosition;

    internal unsafe PlayerSample? Read(nint address)
    {
        var character = (Character*)address;
        var sequencer = &character->Timeline.TimelineSequencer;
        if (sequencer->Parent != character)
            return null;

        var timelineIds = sequencer->TimelineIds;
        var activeSlots = new List<SlotSample>(3);
        var emoteId = character->EmoteController.EmoteId;
        var readPap = emoteId == target.EmoteId;
        for (var slot = 0; slot < timelineIds.Length; slot++)
        {
            var id = timelineIds[slot];
            readPap |= id == target.TimelineId;
            // Only follow scheduler objects associated with the target action.
            var controller = target.MatchesTimeline(id) ? sequencer->GetSchedulerTimeline((uint)slot) : null;
            if ((nint)controller != previousControllers[slot])
            {
                previousControllers[slot] = (nint)controller;
                controllerGenerations[slot]++;
            }

            if (id == 0)
                continue;

            var timestamp = controller == null ? float.NaN : controller->CurrentTimestamp;
            activeSlots.Add(new(
                slot,
                id,
                controller == null ? null : controllerGenerations[slot],
                float.IsFinite(timestamp) ? timestamp : null));
        }

        var position = new Vector2(character->Position.X, character->Position.Z);
        var displacement = previousPosition is { } last ? Vector2.Distance(last, position) : float.NaN;
        previousPosition = position;
        var pap = papObservation.Read(readPap ? character->DrawObject : null);
        return new(emoteId, (byte)character->Mode, character->ModeParam, activeSlots, pap,
            float.IsFinite(displacement) ? displacement : null);
    }
}

internal sealed record PlayerSample(ushort EmoteId, byte Mode, byte ModeParam, List<SlotSample> ActiveSlots,
    PapSample? Pap, float? HorizontalDelta);

internal readonly record struct SlotSample(int Slot, ushort TimelineId, int? ControllerGeneration, float? SchedulerTimestamp);
