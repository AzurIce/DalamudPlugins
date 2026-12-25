using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace RenderLab.Scene;

// Version-verified read-only supplement to typed FFXIVClientStructs EnvManager/EnvState fields.
// Follows LiveSky's module SHA-256 + code-digest verification model so unsupported client patches
// safely degrade to SDK-only fields without reading unverified offsets.
internal static class LiveEnvState
{
    // Verified EnvManager offsets on client 2026.11.25.0000.0000 (EnvState starts at +0x58):
    //   +0x26 : byte  prevWeatherId (compared against ActiveWeather at +0x27 in 0x140074735)
    //   +0x1C8: float Track 3 rain density (EnvState + 0x170; tested by IsRaining at 0x1408b3179)
    //   +0x1FC: float Track 4/5 snow/dust density (EnvState + 0x1A4; evaluated in 0x14006e1b9)
    //   +0x230..+0x250: Track 6 wind (EnvState + 0x1D8..+0x1F8; uploaded in 0x140075422)
    internal const int PrevWeatherOffset = 0x26;
    internal const int RainDensityOffset = 0x1C8;
    internal const int PrecipDensityOffset = 0x1FC;
    internal const int WindBlockOffset = 0x230;
    internal const int WindBlockSize = 0x20;
    private const int EnvReadStart = 0x24;
    private const int EnvReadSize = (WindBlockOffset + WindBlockSize) - EnvReadStart; // 0x22C

    private static readonly Lazy<Task<Module>> CheckedModule = new(() => Task.Run(FindVerifiedModule));

    internal readonly record struct Module(string Status, string? Client = null);

    internal readonly record struct ExtraSample(
        int? PrevWeatherId,
        float? RainIntensity,
        float? PrecipIntensity,
        WindState? Wind);

    internal readonly record struct Result(string Status, ExtraSample? Extra = null, string? Client = null);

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
                // EnvManager::Update weather transition (+0x26/+0x27), Track 6 wind upload (+0x230..+0x24c),
                // IsRaining (+0x1c8), and EnvState precipitation evaluator (+0x170/+0x1a4/+0x1d8).
                if (!Matches(0x74735, 0x137, "05105CA4B30D86E08D7D40EB7A7176755FC5D33583985181B6BFFD18FA738DA2") ||
                    !Matches(0x75422, 0xfe, "1E4F8F5E2A6A1805B7A130F743EEFF8D35007994D34BF9378625D208A6266352") ||
                    !Matches(0x8b3179, 0x18, "493A97758F6D874C5365CC0F2893A7A33628BA688C3BED233604AB06CE91EC13") ||
                    !Matches(0x6e162, 0x9e, "C5B5A75AF5FD772BD163368FE52F93007A92C81BF84D32A70CD302D0F1E1810A"))
                    return new("code-mismatch", "2026.11.25");
                return new("verified", "2026.11.25");
            default:
                return new("unsupported-client");
        }
    }

    public static Result Copy(nint envManagerAddress)
    {
        if (envManagerAddress == 0) return new("no-environment");
        var task = CheckedModule.Value;
        return task.IsCompletedSuccessfully ? Capture(task.Result, envManagerAddress, TryRead) : new("verifying");
    }

    internal static Result Capture(Module module, nint envManagerAddress, LiveSky.Reader read)
    {
        Result Fail(string reason) => new(reason, Client: module.Client);
        if (module.Status != "verified") return Fail(module.Status);
        if (envManagerAddress == 0) return Fail("no-environment");
        if (envManagerAddress < 0x10000 || (envManagerAddress & 7) != 0) return Fail("invalid-env-manager");

        Span<byte> snap = stackalloc byte[EnvReadSize];
        Span<byte> check = stackalloc byte[EnvReadSize];
        var baseAddr = envManagerAddress + EnvReadStart;
        if (!read(baseAddr, snap)) return Fail("env-read");
        if (!read(baseAddr, check)) return Fail("env-read");

        const int prevOff = PrevWeatherOffset - EnvReadStart;
        const int rainOff = RainDensityOffset - EnvReadStart;
        const int precipOff = PrecipDensityOffset - EnvReadStart;
        const int windOff = WindBlockOffset - EnvReadStart;

        if (snap[prevOff] != check[prevOff] ||
            !snap.Slice(rainOff, 4).SequenceEqual(check.Slice(rainOff, 4)) ||
            !snap.Slice(precipOff, 4).SequenceEqual(check.Slice(precipOff, 4)) ||
            !snap.Slice(windOff, WindBlockSize).SequenceEqual(check.Slice(windOff, WindBlockSize)))
            return Fail("unstable");

        byte prevWeatherByte = snap[prevOff];
        int? prevWeather = prevWeatherByte > 0 ? prevWeatherByte : null;

        float rawRain = F32(snap, rainOff);
        float? rain = float.IsFinite(rawRain) && rawRain is >= 0f and <= 16f ? rawRain : null;

        float rawPrecip = F32(snap, precipOff);
        float? precip = float.IsFinite(rawPrecip) && rawPrecip is >= 0f and <= 16f ? rawPrecip : null;

        float az1 = F32(snap, windOff + 0x00);
        float el1 = F32(snap, windOff + 0x04);
        float spd1 = F32(snap, windOff + 0x08);
        float az2 = F32(snap, windOff + 0x10);
        float el2 = F32(snap, windOff + 0x18);
        float spd2 = F32(snap, windOff + 0x1C);
        var wind = BuildWind(az1, el1, spd1, az2, el2, spd2);

        return new("verified", new ExtraSample(prevWeather, rain, precip, wind), module.Client);
    }

    // Matches ffxiv_dx11.exe 0x140075422..0x140075636:
    //   v(az, el, speed) = (cos(el) * sin(az), sin(el), -cos(el) * cos(az)) * speed
    internal static WindState? BuildWind(float az1, float el1, float spd1, float az2, float el2, float spd2)
    {
        if (!IsValidAngle(az1) || !IsValidAngle(el1) || !float.IsFinite(spd1) || spd1 is < 0f or > 1000f)
            return null;

        bool hasSecondary = IsValidAngle(az2) && IsValidAngle(el2) && float.IsFinite(spd2) && spd2 is > 0f and <= 1000f;
        float effSpd2 = hasSecondary ? spd2 : 0f;

        var (x1, y1, z1) = WindVector(az1, el1, spd1);
        float vx = x1, vy = y1, vz = z1;
        if (hasSecondary)
        {
            var (x2, y2, z2) = WindVector(az2, el2, effSpd2);
            float total = spd1 + effSpd2;
            float w1 = total > 0f ? spd1 / total : 1f;
            float w2 = 1f - w1;
            vx = x1 * w1 + x2 * w2;
            vy = y1 * w1 + y2 * w2;
            vz = z1 * w1 + z2 * w2;
        }

        float mag = MathF.Sqrt(vx * vx + vy * vy + vz * vz);
        float[] dir;
        if (mag > 1e-5f && float.IsFinite(mag))
        {
            dir = [vx / mag, vy / mag, vz / mag];
        }
        else
        {
            // Preserve primary orientation unit vector when wind speed is 0.
            var (ux, uy, uz) = WindVector(az1, el1, 1f);
            dir = [ux, uy, uz];
            mag = 0f;
        }

        return new WindState(
            dir,
            mag,
            az1,
            el1,
            spd1,
            hasSecondary ? az2 : null,
            hasSecondary ? el2 : null,
            hasSecondary ? effSpd2 : null);
    }

    internal static WeatherState? BuildWeatherState(
        int? activeWeather,
        float? transitionProgress,
        float? activeTransitionTime,
        float? currentTransitionTime,
        float? sdkRain,
        int? nextWeatherId,
        int? weatherOverride,
        float? fadeTimeLeft,
        float? fadeLength,
        float? weatherWetness,
        float? swimmingWetness,
        bool? isCoveredFromRain,
        Result extra)
    {
        if (activeWeather is not (>= 0 and <= 255))
            return null;

        float? rain = extra.Extra?.RainIntensity ?? sdkRain;
        float? prog = transitionProgress is >= 0f and <= 1f ? transitionProgress : null;
        float? tTime = activeTransitionTime is > 0f and <= 3600f ? activeTransitionTime : null;
        float? curTime = currentTransitionTime is >= 0f and <= 3600f ? currentTransitionTime : null;
        float? fLeft = fadeTimeLeft is >= 0f and <= 86400f ? fadeTimeLeft : null;
        float? fLen = fadeLength is > 0f and <= 86400f ? fadeLength : null;
        float? wet = weatherWetness is >= 0f and <= 1f ? weatherWetness : null;
        float? swimWet = swimmingWetness is >= 0f and <= 1f ? swimmingWetness : null;
        int? next = nextWeatherId is > 0 and <= 255 ? nextWeatherId : null;
        int? ovr = weatherOverride is > 0 and <= 255 ? weatherOverride : null;

        return new WeatherState(
            extra.Status,
            activeWeather.Value,
            prevWeatherId: extra.Extra?.PrevWeatherId,
            nextWeatherId: next,
            weatherOverride: ovr,
            transitionProgress: prog,
            transitionTime: tTime,
            currentTransitionTime: curTime,
            fadeTimeLeft: fLeft,
            fadeLength: fLen,
            rain: rain,
            precipIntensity: extra.Extra?.PrecipIntensity,
            wetness: wet,
            swimmingWetness: swimWet,
            isCoveredFromRain: isCoveredFromRain,
            wind: extra.Extra?.Wind,
            client: extra.Client);
    }

    private static (float X, float Y, float Z) WindVector(float az, float el, float speed)
    {
        float sinAz = MathF.Sin(az);
        float cosAz = MathF.Cos(az);
        float sinEl = MathF.Sin(el);
        float cosEl = MathF.Cos(el);
        return (cosEl * sinAz * speed, sinEl * speed, -cosEl * cosAz * speed);
    }

    private static bool IsValidAngle(float rad) => float.IsFinite(rad) && MathF.Abs(rad) <= 100f;
    private static float F32(ReadOnlySpan<byte> b, int off) => BinaryPrimitives.ReadSingleLittleEndian(b[off..]);
}
