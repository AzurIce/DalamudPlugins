using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DazedRecorder;

internal sealed class Recording(RecordingTarget target, string gameVersion, string dalamudVersion, string clientStructsVersion)
{
    internal const int DurationSeconds = 60;
    internal const int SamplesPerSecond = 60;
    internal const int MaxMarks = 64;
    internal const int MaxMarkLength = 80;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
    private readonly Guid recordingId = Guid.NewGuid();
    private readonly List<SampleEntry> samples = new(DurationSeconds * SamplesPerSecond);
    private readonly List<MarkEntry> marks = [];
    private int nextSample;
    private double stoppedAtMs;
    private string? stopReason;

    internal double ElapsedMs => Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    internal bool IsSampleDue(double atMs) => atMs * SamplesPerSecond >= nextSample * 1000d;

    internal void AddSample(double atMs, PlayerSample player)
    {
        var previous = samples.Count == 0 ? null : samples[^1];
        var events = previous is null ? [] : Compare(previous.Player, player);
        samples.Add(new(atMs, player, events));
        // Skip missed intervals instead of emitting duplicate observations on one framework update.
        nextSample = (int)(atMs * SamplesPerSecond / 1000) + 1;
    }

    internal bool Mark(string label)
    {
        if (marks.Count >= MaxMarks)
            return false;

        marks.Add(new(ElapsedMs, label));
        return true;
    }

    internal void Stop(string reason)
    {
        stoppedAtMs = ElapsedMs;
        stopReason = reason;
    }

    internal string Save(string directory)
    {
        Directory.CreateDirectory(directory);
        var name = target == RecordingTarget.Dazed ? "dazed" : $"emote-{target.EmoteId}";
        var path = Path.Combine(directory, $"{name}-{startedAtUtc:yyyyMMdd-HHmmssfff}-{recordingId:N}.json");
        var partial = path + ".partial";
        using (var output = new FileStream(partial, FileMode.Create))
        {
            JsonSerializer.Serialize(output, new
            {
                schemaVersion = 2,
                gameVersion,
                dalamudVersion,
                clientStructsVersion,
                pluginVersion = typeof(Recording).Assembly.GetName().Version?.ToString(),
                startedAtUtc,
                sampleLimitHz = SamplesPerSecond,
                durationLimitSeconds = DurationSeconds,
                target = new
                {
                    target.Name,
                    target.EmoteId,
                    target.TextCommandId,
                    mode = RecordingTarget.LoopMode,
                    target.ModeParam,
                    target.IntroTimelineId,
                    target.IntroTimelineKey,
                    target.TimelineId,
                    target.TimelineKey,
                    target.BodyPapSuffix,
                },
                observations = new
                {
                    actionProgress = "slot_scheduler_raw_timestamp",
                    papPhase = "local_body_havok_control_matched_by_pap_and_binding",
                    particleLifecycle = "unavailable",
                },
                stoppedAtMs,
                stopReason,
                marks,
                samples,
            }, JsonOptions);
        }
        File.Move(partial, path);
        return path;
    }

    private List<SampleEvent> Compare(PlayerSample previous, PlayerSample current)
    {
        List<SampleEvent> events = [];
        var matchesEmote = current.EmoteId == target.EmoteId;
        if ((previous.EmoteId == target.EmoteId) != matchesEmote)
            events.Add(new(matchesEmote ? "emote_enter" : "emote_exit"));
        var matchesMode = target.MatchesMode(current);
        if (target.MatchesMode(previous) != matchesMode)
            events.Add(new(matchesMode ? "mode_enter" : "mode_exit"));

        foreach (var before in previous.ActiveSlots)
        {
            if (!target.MatchesTimeline(before.TimelineId))
                continue;

            var after = current.ActiveSlots.Find(slot => slot.Slot == before.Slot);
            if (after.TimelineId != before.TimelineId)
                events.Add(new("action_end", before.Slot, before.TimelineId));
            else if (after.ControllerGeneration != before.ControllerGeneration)
                events.Add(new("scheduler_controller_changed", before.Slot, before.TimelineId));
            else if (after.SchedulerTimestamp is float newTime && before.SchedulerTimestamp is float oldTime && newTime < oldTime)
                events.Add(new("scheduler_timestamp_decreased", before.Slot, before.TimelineId));
        }

        foreach (var after in current.ActiveSlots)
        {
            if (target.MatchesTimeline(after.TimelineId) &&
                !previous.ActiveSlots.Exists(slot => slot.Slot == after.Slot && slot.TimelineId == after.TimelineId))
                events.Add(new("action_start", after.Slot, after.TimelineId));
        }

        if (previous.Pap is { } oldPap && current.Pap is { } newPap && oldPap.ControlGeneration == newPap.ControlGeneration)
        {
            if (newPap.OverflowCount > oldPap.OverflowCount)
                events.Add(new("pap_overflow"));
            else if (newPap.OverflowCount < oldPap.OverflowCount)
                events.Add(new("pap_overflow_counter_decreased"));
            else if (newPap.LocalTimeSeconds < oldPap.LocalTimeSeconds)
                events.Add(new("pap_local_time_decreased"));
        }

        return events;
    }

    private sealed record SampleEntry(double AtMs, PlayerSample Player, List<SampleEvent> Events);
    private sealed record SampleEvent(string Kind, int? Slot = null, ushort? TimelineId = null);
    private sealed record MarkEntry(double AtMs, string Label);
}
