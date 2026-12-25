using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace RenderLab.Scene;

/// <summary>
/// 6-channel x [Right, Left] facial wrinkle weights matching FFXIV 7.x shader constant
/// <c>g_WrinklessWeightRate</c> (<c>float4[3]</c> = 12 floats interleaved as
/// <c>[R0, L0, R1, L1, R2, L2, R3, L3, R4, L4, R5, L5]</c>).
/// Value type with zero heap allocations.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FacialWrinkleWeights
{
    public float R0, L0;
    public float R1, L1;
    public float R2, L2;
    public float R3, L3;
    public float R4, L4;
    public float R5, L5;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly float Get(int channel, int side) => (channel * 2 + side) switch
    {
        0 => R0,
        1 => L0,
        2 => R1,
        3 => L1,
        4 => R2,
        5 => L2,
        6 => R3,
        7 => L3,
        8 => R4,
        9 => L4,
        10 => R5,
        11 => L5,
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(int channel, int side, float value)
    {
        switch (channel * 2 + side)
        {
            case 0: R0 = value; break;
            case 1: L0 = value; break;
            case 2: R1 = value; break;
            case 3: L1 = value; break;
            case 4: R2 = value; break;
            case 5: L2 = value; break;
            case 6: R3 = value; break;
            case 7: L3 = value; break;
            case 8: R4 = value; break;
            case 9: L4 = value; break;
            case 10: R5 = value; break;
            case 11: L5 = value; break;
            default: throw new ArgumentOutOfRangeException(nameof(channel));
        }
    }

    /// <summary>
    /// Populates one side (<c>0 = Right / j_f_wrinkle_a_r</c>, <c>1 = Left / j_f_wrinkle_a_l</c>)
    /// from the bone's Havok local-space transform following the verified client formula:
    /// channels 0..2 = <c>Translation.xyz - 1.0f</c>, channels 3..5 = <c>Scale.xyz - 1.0f</c>.
    /// Non-finite values are zeroed and weights are clamped to <c>[-2.0f, 4.0f]</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetSideFromLocal(Vector3 localTranslation, Vector3 localScale, int side)
    {
        float w0 = SanitizeWeight(localTranslation.X - 1.0f);
        float w1 = SanitizeWeight(localTranslation.Y - 1.0f);
        float w2 = SanitizeWeight(localTranslation.Z - 1.0f);
        float w3 = SanitizeWeight(localScale.X - 1.0f);
        float w4 = SanitizeWeight(localScale.Y - 1.0f);
        float w5 = SanitizeWeight(localScale.Z - 1.0f);

        if (side == 0)
        {
            R0 = w0; R1 = w1; R2 = w2; R3 = w3; R4 = w4; R5 = w5;
        }
        else
        {
            L0 = w0; L1 = w1; L2 = w2; L3 = w3; L4 = w4; L5 = w5;
        }
    }

    /// <summary>
    /// Read-only inverse composition matching Havok <c>hkQsTransformf::setMulInverseMul</c>
    /// (<c>PartialSkeleton::GetBoneLocalTransform</c> at RVA <c>0x2F3200</c>) when
    /// <c>F_BONE_LOCAL_DIRTY</c> is set and only <c>ModelPose</c> is in sync.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryComputeLocalFromModel(
        Vector3 parentPos,
        Quaternion parentRot,
        Vector3 parentScale,
        Vector3 childPos,
        Vector3 childScale,
        out Vector3 localTranslation,
        out Vector3 localScale)
    {
        localTranslation = Vector3.One;
        localScale = Vector3.One;

        float qLenSq = parentRot.X * parentRot.X + parentRot.Y * parentRot.Y +
            parentRot.Z * parentRot.Z + parentRot.W * parentRot.W;
        if (!float.IsFinite(qLenSq) || qLenSq < 1e-8f)
            return false;
        if (!float.IsFinite(parentScale.X) || !float.IsFinite(parentScale.Y) || !float.IsFinite(parentScale.Z) ||
            MathF.Abs(parentScale.X) < 1e-6f || MathF.Abs(parentScale.Y) < 1e-6f || MathF.Abs(parentScale.Z) < 1e-6f)
            return false;

        var invParentRot = Quaternion.Inverse(parentRot);
        localTranslation = Vector3.Transform(childPos - parentPos, invParentRot);
        localScale = new Vector3(
            childScale.X / parentScale.X,
            childScale.Y / parentScale.Y,
            childScale.Z / parentScale.Z);
        return float.IsFinite(localTranslation.X) && float.IsFinite(localTranslation.Y) && float.IsFinite(localTranslation.Z) &&
            float.IsFinite(localScale.X) && float.IsFinite(localScale.Y) && float.IsFinite(localScale.Z);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool HasAnyActivity(float epsilon = LiveWrinkles.ActivityEpsilon) =>
        MathF.Abs(R0) > epsilon || MathF.Abs(L0) > epsilon ||
        MathF.Abs(R1) > epsilon || MathF.Abs(L1) > epsilon ||
        MathF.Abs(R2) > epsilon || MathF.Abs(L2) > epsilon ||
        MathF.Abs(R3) > epsilon || MathF.Abs(L3) > epsilon ||
        MathF.Abs(R4) > epsilon || MathF.Abs(L4) > epsilon ||
        MathF.Abs(R5) > epsilon || MathF.Abs(L5) > epsilon;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void WriteAsymmetricFp16Bits(Span<ushort> dst)
    {
        dst[0] = FloatToFp16Bits(R0);
        dst[1] = FloatToFp16Bits(L0);
        dst[2] = FloatToFp16Bits(R1);
        dst[3] = FloatToFp16Bits(L1);
        dst[4] = FloatToFp16Bits(R2);
        dst[5] = FloatToFp16Bits(L2);
        dst[6] = FloatToFp16Bits(R3);
        dst[7] = FloatToFp16Bits(L3);
        dst[8] = FloatToFp16Bits(R4);
        dst[9] = FloatToFp16Bits(L4);
        dst[10] = FloatToFp16Bits(R5);
        dst[11] = FloatToFp16Bits(L5);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void WriteSymmetricFp16Bits(Span<ushort> dst)
    {
        dst[0] = FloatToFp16Bits(0.5f * (R0 + L0));
        dst[1] = FloatToFp16Bits(0.5f * (R1 + L1));
        dst[2] = FloatToFp16Bits(0.5f * (R2 + L2));
        dst[3] = FloatToFp16Bits(0.5f * (R3 + L3));
        dst[4] = FloatToFp16Bits(0.5f * (R4 + L4));
        dst[5] = FloatToFp16Bits(0.5f * (R5 + L5));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryReadAsymmetricFp16(ReadOnlySpan<byte> src, out FacialWrinkleWeights weights, bool validateFinite = true)
    {
        weights = default;
        if (src.Length < LiveWrinkles.AsymmetricBytes) return false;
        if (!TryReadHalf(src.Slice(0, 2), validateFinite, out weights.R0) ||
            !TryReadHalf(src.Slice(2, 2), validateFinite, out weights.L0) ||
            !TryReadHalf(src.Slice(4, 2), validateFinite, out weights.R1) ||
            !TryReadHalf(src.Slice(6, 2), validateFinite, out weights.L1) ||
            !TryReadHalf(src.Slice(8, 2), validateFinite, out weights.R2) ||
            !TryReadHalf(src.Slice(10, 2), validateFinite, out weights.L2) ||
            !TryReadHalf(src.Slice(12, 2), validateFinite, out weights.R3) ||
            !TryReadHalf(src.Slice(14, 2), validateFinite, out weights.L3) ||
            !TryReadHalf(src.Slice(16, 2), validateFinite, out weights.R4) ||
            !TryReadHalf(src.Slice(18, 2), validateFinite, out weights.L4) ||
            !TryReadHalf(src.Slice(20, 2), validateFinite, out weights.R5) ||
            !TryReadHalf(src.Slice(22, 2), validateFinite, out weights.L5))
            return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryReadSymmetricFp16(ReadOnlySpan<byte> src, out FacialWrinkleWeights weights, bool validateFinite = true)
    {
        weights = default;
        if (src.Length < LiveWrinkles.SymmetricBytes) return false;
        if (!TryReadHalf(src.Slice(0, 2), validateFinite, out float w0) ||
            !TryReadHalf(src.Slice(2, 2), validateFinite, out float w1) ||
            !TryReadHalf(src.Slice(4, 2), validateFinite, out float w2) ||
            !TryReadHalf(src.Slice(6, 2), validateFinite, out float w3) ||
            !TryReadHalf(src.Slice(8, 2), validateFinite, out float w4) ||
            !TryReadHalf(src.Slice(10, 2), validateFinite, out float w5))
            return false;
        weights.R0 = weights.L0 = w0;
        weights.R1 = weights.L1 = w1;
        weights.R2 = weights.L2 = w2;
        weights.R3 = weights.L3 = w3;
        weights.R4 = weights.L4 = w4;
        weights.R5 = weights.L5 = w5;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SanitizeWeight(float value)
    {
        if (!float.IsFinite(value)) return 0f;
        return Math.Clamp(value, LiveWrinkles.MinWeight, LiveWrinkles.MaxWeight);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort FloatToFp16Bits(float value) =>
        BitConverter.HalfToUInt16Bits((Half)SanitizeWeight(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadHalf(ReadOnlySpan<byte> src, bool validateFinite, out float value)
    {
        ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(src);
        var h = BitConverter.UInt16BitsToHalf(bits);
        if (validateFinite && !Half.IsFinite(h))
        {
            value = 0f;
            return false;
        }
        value = (float)h;
        return true;
    }
}

/// <summary>
/// Constants, wire quantization helpers, and static PE code-digest verification for
/// FFXIV 7.x 6-channel x [R, L] facial expression wrinkle weights (<c>g_WrinklessWeightRate</c>).
/// Runtime capture uses 100% typed FFXIVClientStructs <c>hkaPose</c> fields in <c>LiveBodyPose</c>;
/// the PE code-digest guard here audits client layout invariants without touching live processes.
/// </summary>
internal static class LiveWrinkles
{
    public const int ChannelCount = 6;
    public const int WeightCount = 12; // 6 channels x [R, L]
    public const int SymmetricBytes = ChannelCount * 2; // 6 x fp16 = 12 B
    public const int AsymmetricBytes = WeightCount * 2; // 12 x fp16 = 24 B
    public const float MinWeight = -2.0f;
    public const float MaxWeight = 4.0f;
    public const float ActivityEpsilon = 1e-4f;

    public const string RightBoneName = "j_f_wrinkle_a_r";
    public const string LeftBoneName = "j_f_wrinkle_a_l";
    public const string ConstantNameString = "g_WrinklessWeightRate";

    // Verified static RVAs & Render::Model offsets on ffxiv_dx11.exe 2026.11.25.0000.0000:
    //   Model + 0x120 : uint16* WrinkleBoneIndices[2] (high 4 bits partialIdx, low 12 bits boneIdx)
    //   Model + 0x128 : uint32  WrinkleBoneCount (2)
    //   Model + 0x130 : ConstantBuffer* WrinkleWeightCBuffer (48 B TLS transient ring)
    internal const int BoneNamesTableRva = 0x28A6D50;
    internal const int ConstantNameRva = 0x21423D8;
    internal const int ModelWrinkleBoneIndicesOffset = 0x120;
    internal const int ModelWrinkleBoneCountOffset = 0x128;
    internal const int ModelWrinkleWeightCBufferOffset = 0x130;

    internal const int WrinkleBoneBindRva = 0x0027303E;
    internal const int WrinkleBoneBindSize = 0x005D;
    internal const int UpdateWrinkleCBufferRva = 0x00276850;
    internal const int UpdateWrinkleCBufferSize = 0x0285;
    internal const int RegisterWrinklessWeightRateRva = 0x00280765;
    internal const int RegisterWrinklessWeightRateSize = 0x0013;

    internal readonly record struct Module(
        string Status,
        string? Client = null,
        nint BoneNamesTable = 0,
        nint ConstantName = 0);

    internal static Module Verify(string sha256, nint image, LiveSky.Reader read)
    {
        bool Matches(int rva, int size, string digest)
        {
            Span<byte> bytes = stackalloc byte[size];
            return read(image + rva, bytes) && Convert.ToHexString(SHA256.HashData(bytes)) == digest;
        }

        switch (sha256)
        {
            case "15A24E8E26491B0CD0CB210897B8CC3540B786CF9D982E4102F6681FEFDB3FB4":
                // WrinkleBoneBind (0x27303E, 93 B): kWrinkleBoneNames lookup + Model+0x120/+0x128/+0x130 writes.
                // UpdateWrinkleCBuffer (0x276850, 645 B): GetBoneLocalTransform + T/S - 1.0f interleaved 12-float write.
                // RegisterWrinklessWeightRate (0x280765, 19 B): "g_WrinklessWeightRate" constant slot registration.
                if (!Matches(WrinkleBoneBindRva, WrinkleBoneBindSize,
                        "7486E8B0EFF28E40AB0EA681426F2437928721413493E2BEE0767D45331292EF") ||
                    !Matches(UpdateWrinkleCBufferRva, UpdateWrinkleCBufferSize,
                        "73E46F33A287CC2A40A710C1DF1DE36AA589A7954D0CD752EA07B02E76569B79") ||
                    !Matches(RegisterWrinklessWeightRateRva, RegisterWrinklessWeightRateSize,
                        "350E6171F0EA83D40B173C2B0FCF2C0C74596A57E1F387A727FCDC6F8304EC35"))
                    return new("code-mismatch", "2026.11.25");

                return new(
                    "verified",
                    "2026.11.25",
                    image + BoneNamesTableRva,
                    image + ConstantNameRva);
            default:
                return new("unsupported-client");
        }
    }
}
