using System.Buffers.Binary;
using System.Runtime.InteropServices;
using RenderLab;

internal static unsafe class WorldSkipChecks
{
    public static void Run()
    {
        TestViewBatchClassification();
        TestPredicates();
        TestSignatureParsingAndUniqueness();
        TestRipRelativeResolution();
        TestResetJobList();
        TestBackBufferClearHelpers();
        Console.WriteLine("WorldSkipChecks passed: view batch routing, strict AOB uniqueness, RIP resolution, JobList reset, and BackBuffer clear command formatting.");
    }

    private static void TestViewBatchClassification()
    {
        Program.Check(WorldSkipPolicy.ClassifyViewBatch(ReadOnlySpan<int>.Empty) == ViewBatchAction.Empty);

        // Shadow, environment, and reflection views (0x00..0x18, 0x1A..0x1D) must be skipped and cleared.
        Program.Check(WorldSkipPolicy.ClassifyViewBatch([0x00, 0x01, 0x02, 0x03]) == ViewBatchAction.SkipAndClear);
        Program.Check(WorldSkipPolicy.ClassifyViewBatch([0x18]) == ViewBatchAction.SkipAndClear);
        Program.Check(WorldSkipPolicy.ClassifyViewBatch([0x1A, 0x1B, 0x1C, 0x1D]) == ViewBatchAction.SkipAndClear);

        // UI-3D views (0x19, 0x55) and Main (0x1E, intercepted inside RenderView) must pass through.
        Program.Check(WorldSkipPolicy.ClassifyViewBatch([WorldSkipPolicy.ViewOffscreen8Slot]) == ViewBatchAction.PassThrough);
        Program.Check(WorldSkipPolicy.ClassifyViewBatch([WorldSkipPolicy.ViewOffscreenUi]) == ViewBatchAction.PassThrough);
        Program.Check(WorldSkipPolicy.ClassifyViewBatch([WorldSkipPolicy.ViewMain]) == ViewBatchAction.PassThrough);
        Program.Check(WorldSkipPolicy.ClassifyViewBatch([0x00, WorldSkipPolicy.ViewOffscreen8Slot]) == ViewBatchAction.PassThrough);
        Program.Check(WorldSkipPolicy.ClassifyViewBatch([0x1A, WorldSkipPolicy.ViewMain]) == ViewBatchAction.PassThrough);
    }

    private static void TestPredicates()
    {
        Program.Check(!WorldSkipPolicy.ShouldInterceptRenderView(false, WorldSkipPolicy.ViewMain));
        Program.Check(WorldSkipPolicy.ShouldInterceptRenderView(true, WorldSkipPolicy.ViewMain));
        Program.Check(!WorldSkipPolicy.ShouldInterceptRenderView(true, WorldSkipPolicy.ViewOffscreen8Slot));
        Program.Check(!WorldSkipPolicy.ShouldInterceptRenderView(true, WorldSkipPolicy.ViewOffscreenUi));
        Program.Check(!WorldSkipPolicy.ShouldInterceptRenderView(true, WorldSkipPolicy.ViewPresentation));

        Program.Check(!WorldSkipPolicy.ShouldSkipTargetLineRender(false));
        Program.Check(WorldSkipPolicy.ShouldSkipTargetLineRender(true));
        Program.Check(!WorldSkipPolicy.ShouldSkipZoneLines(false));
        Program.Check(WorldSkipPolicy.ShouldSkipZoneLines(true));
        Program.Check(!WorldSkipPolicy.ShouldSkipFrameTargetClears(false));
        Program.Check(WorldSkipPolicy.ShouldSkipFrameTargetClears(true));

        Program.Check(!WorldSkipPolicy.ShouldSkipDistortionCopy(false, 0));
        Program.Check(!WorldSkipPolicy.ShouldSkipDistortionCopy(false, 1));
        Program.Check(WorldSkipPolicy.ShouldSkipDistortionCopy(true, 0));
        Program.Check(WorldSkipPolicy.ShouldSkipDistortionCopy(true, 1));
        Program.Check(!WorldSkipPolicy.ShouldSkipDistortionCopy(true, 2));

        // Defensive null-target guard for Apricot_CopyDistortion (prevents ProcessCommands C0000005 @ +0x5C)
        Program.Check(!WorldSkipPolicy.HasValidDistortionTargets(1, 0x1000, 0x2000, 0));
        Program.Check(!WorldSkipPolicy.HasValidDistortionTargets(1, 0, 0x2000, 0x3000));
        Program.Check(WorldSkipPolicy.HasValidDistortionTargets(1, 0x1000, 0, 0x3000));
        Program.Check(!WorldSkipPolicy.HasValidDistortionTargets(0, 0x1000, 0, 0x3000));
        Program.Check(!WorldSkipPolicy.HasValidDistortionTargets(0, 0, 0x2000, 0x3000));
        Program.Check(WorldSkipPolicy.HasValidDistortionTargets(0, 0x1000, 0x2000, 0));
        Program.Check(WorldSkipPolicy.HasValidDistortionTargets(2, 0, 0, 0));
    }

    private static void TestSignatureParsingAndUniqueness()
    {
        Program.Check(!WorldSkipPolicy.TryParseSignature("", out _, out _));
        Program.Check(!WorldSkipPolicy.TryParseSignature("?? 48 89", out _, out _));
        Program.Check(!WorldSkipPolicy.TryParseSignature("48 ZZ 89", out _, out _));
        Program.Check(!WorldSkipPolicy.TryParseSignature("48 8", out _, out _));

        Program.Check(WorldSkipPolicy.TryParseSignature("48 8B ?? ? 28", out var b, out var m));
        Program.Check(b.Length == 5 && b[0] == 0x48 && b[1] == 0x8B && b[4] == 0x28);
        Program.Check(m[0] == 0xFF && m[1] == 0xFF && m[2] == 0x00 && m[3] == 0x00 && m[4] == 0xFF);

        byte[] hay =
        [
            0x90, 0x48, 0x8B, 0x05, 0x11, 0x22, 0x33, 0x44, 0xC3,
            0x90, 0x48, 0x8B, 0x05, 0x55, 0x66, 0x77, 0x88, 0xC2,
        ];

        // Unique match succeeds
        Program.Check(WorldSkipPolicy.TryFindUniquePattern(hay, "48 8B 05 ?? ?? ?? ?? C3", out int off, out int count));
        Program.Check(off == 1 && count == 1);

        // Zero matches rejected
        Program.Check(!WorldSkipPolicy.TryFindUniquePattern(hay, "48 8B 05 ?? ?? ?? ?? CC", out off, out count));
        Program.Check(off == -1 && count == 0);

        // Ambiguous (>1) matches rejected
        Program.Check(!WorldSkipPolicy.TryFindUniquePattern(hay, "48 8B 05 ?? ?? ?? ??", out off, out count));
        Program.Check(off == -1 && count == 2);
    }

    private static void TestRipRelativeResolution()
    {
        nint moduleBase = unchecked((nint)0x140000000L);
        int moduleSize = 0x04000000;
        nint fnBase = moduleBase + 0x2BA9E0;

        byte[] fnBytes = new byte[32];
        fnBytes[0] = 0x90;
        fnBytes[1] = 0x48;
        fnBytes[2] = 0x8B;
        fnBytes[3] = 0x35;
        BinaryPrimitives.WriteInt32LittleEndian(fnBytes.AsSpan(4, 4), 0x02642C20);
        fnBytes[8] = 0x4C;

        Program.Check(WorldSkipPolicy.TryResolveRipRelative(
            fnBytes, fnBase, "48 8B 35 ?? ?? ?? ?? 4C", 3, 7, moduleBase, moduleSize, out var target));
        Program.Check(target == fnBase + 1 + 7 + 0x02642C20);

        // Negative displacement inside module succeeds
        BinaryPrimitives.WriteInt32LittleEndian(fnBytes.AsSpan(4, 4), -0x1000);
        Program.Check(WorldSkipPolicy.TryResolveRipRelative(
            fnBytes, fnBase, "48 8B 35 ?? ?? ?? ?? 4C", 3, 7, moduleBase, moduleSize, out target));
        Program.Check(target == fnBase + 1 + 7 - 0x1000);

        // Out-of-module target rejected
        BinaryPrimitives.WriteInt32LittleEndian(fnBytes.AsSpan(4, 4), 0x05000000);
        Program.Check(!WorldSkipPolicy.TryResolveRipRelative(
            fnBytes, fnBase, "48 8B 35 ?? ?? ?? ?? 4C", 3, 7, moduleBase, moduleSize, out _));
    }

    private static void TestResetJobList()
    {
        const int entryCount = 3;
        byte* jobList = (byte*)NativeMemory.AllocZeroed(0x100);
        byte* entries = (byte*)NativeMemory.AllocZeroed((nuint)(entryCount * WorldSkipPolicy.JobEntryStride));
        uint* counters = (uint*)NativeMemory.AllocZeroed((nuint)(WorldSkipPolicy.JobListCounterSlots * sizeof(uint)));
        try
        {
            *(byte**)(jobList + WorldSkipPolicy.JobListEntriesPtrOffset) = entries;
            *(uint*)(jobList + WorldSkipPolicy.JobListEntryCountOffset) = entryCount;
            *(uint*)(jobList + WorldSkipPolicy.JobListTotalCountOffset) = 42;

            for (int i = 0; i < entryCount; i++)
            {
                byte* e = entries + i * WorldSkipPolicy.JobEntryStride;
                *(uint*)(e + WorldSkipPolicy.JobEntryStatusOffset) = 1u;
                *(nint*)(e + WorldSkipPolicy.JobEntryOutPtrOffset) = (nint)(0x1000 + i);
            }
            for (int i = 0; i < WorldSkipPolicy.JobListCounterSlots; i++)
            {
                counters[i] = (uint)(i + 1);
                *(uint**)(jobList + WorldSkipPolicy.JobListCountersOffset + i * sizeof(nint)) = &counters[i];
            }

            // When ActiveFn (+0x28) != 0, ResetJobList must NOT mutate anything (worker active safety).
            *(nint*)(jobList + WorldSkipPolicy.JobListActiveFnOffset) = 0x1234;
            WorldSkipPolicy.ResetJobList(jobList, 0x10u);
            Program.Check(*(uint*)(jobList + WorldSkipPolicy.JobListTotalCountOffset) == 42);
            Program.Check(counters[0] == 1);
            Program.Check(*(uint*)(entries + WorldSkipPolicy.JobEntryStatusOffset) == 1u);

            // When ActiveFn == 0, ResetJobList clears entries, counter targets, and total count.
            *(nint*)(jobList + WorldSkipPolicy.JobListActiveFnOffset) = 0;
            WorldSkipPolicy.ResetJobList(jobList, 0x10u);
            Program.Check(*(uint*)(jobList + WorldSkipPolicy.JobListTotalCountOffset) == 0);
            for (int i = 0; i < entryCount; i++)
            {
                byte* e = entries + i * WorldSkipPolicy.JobEntryStride;
                Program.Check(*(uint*)(e + WorldSkipPolicy.JobEntryStatusOffset) == 0x10u);
                Program.Check(*(nint*)(e + WorldSkipPolicy.JobEntryOutPtrOffset) == 0);
            }
            for (int i = 0; i < WorldSkipPolicy.JobListCounterSlots; i++)
                Program.Check(counters[i] == 0);
        }
        finally
        {
            NativeMemory.Free(counters);
            NativeMemory.Free(entries);
            NativeMemory.Free(jobList);
        }
    }

    private static void TestBackBufferClearHelpers()
    {
        Program.Check(WorldSkipPolicy.ComputeBackBufferClearSortKey(0x21234567u, 0) == 0xC0000000u);
        Program.Check(WorldSkipPolicy.ComputeBackBufferClearSortKey(0x91234567u, 1) == 0x90000000u);

        byte* cmd = stackalloc byte[(int)WorldSkipPolicy.ClearCmdBytes];
        WorldSkipPolicy.FormatClearCommand(cmd, 0.25f, 0.5f, 0.75f, 1.0f);
        Program.Check(*(uint*)(cmd + 0x00) == 4u);
        Program.Check(*(uint*)(cmd + 0x04) == 1u);
        Program.Check(*(float*)(cmd + 0x08) == 0.25f);
        Program.Check(*(float*)(cmd + 0x0C) == 0.5f);
        Program.Check(*(float*)(cmd + 0x10) == 0.75f);
        Program.Check(*(float*)(cmd + 0x14) == 1.0f);
        Program.Check(*(float*)(cmd + 0x18) == 1.0f);
        Program.Check(*(ushort*)(cmd + 0x1C) == 0xFF00);
        Program.Check(*(ulong*)(cmd + 0x20) == 0UL);
    }
}
