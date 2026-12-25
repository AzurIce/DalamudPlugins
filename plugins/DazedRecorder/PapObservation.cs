using System.Text;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

namespace DazedRecorder;

internal sealed class PapObservation(string bodyPapSuffix)
{
    private readonly byte[] expectedSuffix = Encoding.UTF8.GetBytes(bodyPapSuffix);
    private (nint Control, nint Resource, nint Binding) previousControl;
    private int generation;
    private string resourcePath = string.Empty;

    internal unsafe PapSample? Read(DrawObject* drawObject)
    {
        var sample = ReadBodyControl(drawObject);
        if (sample is null)
            previousControl = default;
        return sample;
    }

    private unsafe PapSample? ReadBodyControl(DrawObject* drawObject)
    {
        if (drawObject == null || drawObject->GetObjectType() != ObjectType.CharacterBase)
            return null;

        var skeleton = ((CharacterBase*)drawObject)->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount is < 1 or > 32)
            return null;

        var body = &skeleton->PartialSkeletons[0];
        if (body->Skeleton != skeleton || body->AnimationControllers.Count is < 1 or > 64)
            return null;

        // Match the resource and its binding on the local player's root skeleton.
        // Leave the sample empty if a blend exposes more than one matching control.
        PapSample? sample = null;
        (nint Control, nint Resource, nint Binding) matchedControl = default;
        foreach (var pointer in body->AnimationControllers)
        {
            var controller = pointer.Value;
            if (controller == null || controller->PapResourceHandle == null || controller->HavokAnimationControl == null)
                continue;

            var pap = controller->PapResourceHandle;
            var path = pap->FileName.AsSpan();
            var control = controller->HavokAnimationControl;
            var binding = control->Binding.ptr;
            if (path.Length > 128 || !path.StartsWith("chara/human/"u8) ||
                !path.EndsWith(expectedSuffix) ||
                pap->HavokAnimationContainer == null || pap->HavokAnimationContainer->Bindings.Length != 1 ||
                binding == null || binding != pap->HavokAnimationContainer->Bindings[0].ptr ||
                binding->Animation.ptr == null)
                continue;

            var duration = binding->Animation.ptr->Duration;
            if (!float.IsFinite(control->LocalTime) || !float.IsFinite(duration) || duration <= 0 || !float.IsFinite(control->Weight))
                continue;

            if (sample is not null)
                return null;

            matchedControl = ((nint)control, (nint)pap, (nint)binding);
            var sameControl = matchedControl == previousControl;
            sample = new(
                sameControl ? generation : generation + 1,
                sameControl ? resourcePath : Encoding.UTF8.GetString(path),
                control->LocalTime,
                duration,
                control->OverflowCount,
                control->Weight);
        }

        if (sample is { } reading)
        {
            previousControl = matchedControl;
            generation = reading.ControlGeneration;
            resourcePath = reading.ResourcePath;
        }

        return sample;
    }
}

internal readonly record struct PapSample(int ControlGeneration, string ResourcePath, float LocalTimeSeconds,
    float DurationSeconds, uint OverflowCount, float Weight);
