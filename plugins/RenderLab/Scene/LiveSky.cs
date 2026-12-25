using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace RenderLab.Scene;

// The SDK exposes EnvManager but not the final texture bindings. See LiveSky.md.
internal static class LiveSky
{
    private const int RendererBlock = 0x42b8;
    private const int RenderSize = 0x44e8 - RendererBlock;
    private static readonly Lazy<Task<Module>> CheckedModule = new(() => Task.Run(FindVerifiedModule));

    internal sealed record Slot(int id, int phases, float weight);
    internal sealed record Sample(float phase, float horizon, float[] axis, Slot primary, Slot? secondary);
    internal readonly record struct Result(string Status, Sample? Sky = null, string? Client = null);
    internal readonly record struct Module(string Status, string? Client = null, nint Context = 0, nint Global = 0);
    internal delegate bool Reader(nint address, Span<byte> output);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe int ReadProcessMemory(nint process, nint address, byte* buffer, nuint size, out nuint read);

    private static unsafe bool TryRead(nint address, Span<byte> output)
    {
        fixed (byte* buffer = output)
            return ReadProcessMemory(-1, address, buffer, (nuint)output.Length, out var actual) != 0 &&
                actual == (nuint)output.Length;
    }

    private static Module FindVerifiedModule()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            using var module = process.MainModule;
            if (module is null || !module.ModuleName.Equals("ffxiv_dx11.exe", StringComparison.OrdinalIgnoreCase))
                return new("wrong-module");
            using var exe = File.OpenRead(module.FileName);
            return Verify(Convert.ToHexString(SHA256.HashData(exe)), module.BaseAddress, TryRead);
        }
        catch
        {
            return new("verification-error");
        }
    }

    internal static Module Verify(string sha256, nint image, Reader read)
    {
        bool Matches(int rva, int size, string digest)
        {
            Span<byte> bytes = stackalloc byte[size];
            return read(image + rva, bytes) && Convert.ToHexString(SHA256.HashData(bytes)) == digest;
        }

        switch (sha256)
        {
            case "15A24E8E26491B0CD0CB210897B8CC3540B786CF9D982E4102F6681FEFDB3FB4":
                // Context + call, texture/weight/phase-count transfer, renderer + projection writes.
                if (!Matches(0x7534d, 0x18, "20EC182BFAA4DD991027E345F8B1E244B7E445E295B76A806A0F0B0F33AD1433") ||
                    !Matches(0x7ff7e, 0x152, "C8CBDC4F018567CF9E75F681E1F133B360786E3EB27DC5BBBFED3302CEE58FFF") ||
                    !Matches(0x76daa, 0x208, "0CBAB01EA79703ED8D1925F1255B384E0297334014B2BB4402C6D320220BA580"))
                    return new("code-mismatch", "2026.11.25");
                return new("verified", "2026.11.25", image + 0x28fdbc0, image + 0x28fdf18);
            case "52042B60631CF2C48851B3AAEE36E9EC4FEDD6D7F2C68F0E9A8C3BEFB0AF9F98":
                Span<byte> check = stackalloc byte[14];
                if (!read(image + 0x80013, check) || !check.SequenceEqual(Convert.FromHexString("488B05FE8E8802488D159F7D0902")))
                    return new("code-mismatch", "2026.11.03");
                return new("verified", "2026.11.03", image + 0x2908bc0, image + 0x2908f18);
            default:
                return new("unsupported-client");
        }
    }

    public static Result Copy()
    {
        var task = CheckedModule.Value;
        return task.IsCompletedSuccessfully ? Capture(task.Result, TryRead) : new("verifying");
    }

    internal static Result Capture(Module module, Reader read)
    {
        Result Fail(string reason) => new(reason, Client: module.Client);
        if (module.Status != "verified") return Fail(module.Status);
        Span<byte> ptr = stackalloc byte[8];
        Span<byte> context = stackalloc byte[0x3c];
        Span<byte> render = stackalloc byte[RenderSize];
        Span<byte> check = stackalloc byte[RenderSize];
        if (!read(module.Global, ptr)) return Fail("global-read");
        var renderer = I64(ptr, 0);
        if (renderer == 0) return Fail("no-renderer");
        if (renderer < 0x10000 || renderer > 0x7fffffff0000 || (renderer & 7) != 0)
            return Fail("invalid-renderer");
        var block = (nint)renderer + RendererBlock;
        if (!read(module.Context, context)) return Fail("context-read");
        if (!read(block, render)) return Fail("renderer-read");
        // Reject concurrent changes to the fields we use. Texture handles are only compared.
        if (!read(block, check) || !check[..16].SequenceEqual(render[..16]) ||
            !check[0x200..0x214].SequenceEqual(render[0x200..0x214]) ||
            !check[0x224..].SequenceEqual(render[0x224..]) ||
            !read(module.Context, check[..context.Length]) || !check[..context.Length].SequenceEqual(context) ||
            !read(module.Global, ptr) || I64(ptr, 0) != renderer)
            return Fail("unstable");

        long t0 = I64(render, 0), t1 = I64(render, 8);
        long c0 = I64(context, 0x10), c1 = I64(context, 0x28);
        long id0 = I64(context, 8), id1 = I64(context, 0x20);
        if (t0 == 0 && t1 == 0) return Fail("empty");
        if (t0 == 0 || (t0 != c0 && t0 != c1) || (t1 != 0 && (t1 != c1 || t0 != c0)))
            return Fail("texture-mismatch");
        if (c0 == c1 && id0 != id1) return Fail("ambiguous-id");

        var phase = F32(render, 0x200);
        var horizon = F32(render, 0x208);
        var x = F32(render, 0x224);
        var y = F32(render, 0x228);
        var z = F32(render, 0x22c);
        if (!float.IsFinite(phase) || phase < 0 || phase >= 1) return Fail("invalid-phase");
        if (!float.IsFinite(horizon) || horizon is <= -1 or > 8) return Fail("invalid-horizon");
        if (!float.IsFinite(x + y + z) || MathF.Abs(x*x + y*y + z*z - 1) > .02f) return Fail("invalid-axis");

        var promoted = t0 != c0;
        var first = MakeSlot(promoted ? id1 : id0, U16(render, 0x204), F32(render, 0x20c));
        var second = t1 == 0 ? null : MakeSlot(id1, U16(render, 0x206), F32(render, 0x210));
        if (first is null) return Fail("invalid-primary");
        if (t1 != 0 && second is null) return Fail("invalid-secondary");
        if (t1 == 0 && F32(render, 0x210) != 0) return Fail("weight-mismatch");
        return new(second != null ? "dual" : promoted ? "promoted" : "single",
            new(phase, horizon, [x, y, z], first, second), module.Client);
    }

    private static Slot? MakeSlot(long id, int phases, float weight) =>
        id is > 0 and < 600 && phases is > 0 and <= 128 && float.IsFinite(weight) && weight is > 0 and <= 8
            ? new((int)id, phases, weight) : null;

    private static long I64(ReadOnlySpan<byte> b, int off) => BinaryPrimitives.ReadInt64LittleEndian(b[off..]);
    private static int U16(ReadOnlySpan<byte> b, int off) => BinaryPrimitives.ReadUInt16LittleEndian(b[off..]);
    private static float F32(ReadOnlySpan<byte> b, int off) => BinaryPrimitives.ReadSingleLittleEndian(b[off..]);
}
