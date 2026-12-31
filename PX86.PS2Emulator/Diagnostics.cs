using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using PX86.PS2Emulator.GS;
using PX86.PS2Emulator.GS.Vulkan;
using Vortice.Vulkan;

namespace PX86.PS2Emulator
{
    // ==================================================================================
    //  Test harness and sampling profiler of PX86.PS2Emulator. Nothing here runs unless
    //  one of the PX86_PS2_* variables below is set for the process.
    //
    //  The profiler: five seconds of RIP samples (about one per millisecond) of the
    //  emulation thread and the GS/GPU worker, ranked by emitted block, managed method or
    //  host module, written to dumps/native_profile_<time>.txt.
    // ==================================================================================
    internal static unsafe class Diagnostics
    {

        // ---- Thread sampler ------------------------------------------------------------

        private const uint THREAD_SUSPEND_RESUME = 0x0002;
        private const uint THREAD_GET_CONTEXT = 0x0008;
        private const uint THREAD_QUERY_INFORMATION = 0x0040;
        private const int ContextSize = 1232;
        private const int ContextFlagsOffset = 0x30;
        private const int ContextRspOffset = 0x98;
        private const int ContextRipOffset = 0xF8;
        // CONTEXT_AMD64 | CONTROL | INTEGER | FLOATING_POINT: everything RtlVirtualUnwind restores.
        private const uint CONTEXT_AMD64_FULL = 0x0010000B;
        // Frames kept per sample: the leaf, then return addresses up to the first one in our
        // own code (managed or emitted), which is the caller the report names.
        private const int MaxFrames = 12;

        [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32")] private static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);
        [DllImport("kernel32")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32", CharSet = CharSet.Unicode)]
        private static extern bool GetModuleHandleExW(uint flags, IntPtr address, out IntPtr module);
        [DllImport("kernel32", CharSet = CharSet.Unicode)]
        private static extern uint GetModuleFileNameW(IntPtr module, char* name, uint size);

        // Everything SampleThread calls while its target is suspended is a raw function
        // pointer resolved before any thread is ever suspended: a first-call P/Invoke stub
        // is built by the JIT, under the JIT's lock, and a thread suspended while holding
        // that lock never releases it. No GC transition either: the sampler stays in
        // cooperative mode for the few microseconds the target is held.
        private static delegate* unmanaged[SuppressGCTransition]<IntPtr, uint> suspendThread;
        private static delegate* unmanaged[SuppressGCTransition]<IntPtr, uint> resumeThread;
        private static delegate* unmanaged[SuppressGCTransition]<IntPtr, void*, int> getThreadContext;
        private static delegate* unmanaged[SuppressGCTransition]<uint, ulong, ulong, IntPtr, void*, IntPtr*, ulong*, IntPtr, IntPtr> rtlVirtualUnwind;

        private static IntPtr emulationThread;
        private static IntPtr gpuWorkerThread;
        private static int profiling;


        /// <summary>The emulation thread calls this when it starts. Only the first call samples it.</summary>
        internal static void RegisterEmulationThread()
        {
            if (emulationThread != IntPtr.Zero || !OperatingSystem.IsWindows())
                return;
            emulationThread = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_INFORMATION,
                false, GetCurrentThreadId());
            if (emulationThread == IntPtr.Zero)
                return;
            IntPtr kernel32 = NativeLibrary.Load("kernel32.dll");
            IntPtr ntdll = NativeLibrary.Load("ntdll.dll");
            suspendThread = (delegate* unmanaged[SuppressGCTransition]<IntPtr, uint>)NativeLibrary.GetExport(kernel32, "SuspendThread");
            resumeThread = (delegate* unmanaged[SuppressGCTransition]<IntPtr, uint>)NativeLibrary.GetExport(kernel32, "ResumeThread");
            getThreadContext = (delegate* unmanaged[SuppressGCTransition]<IntPtr, void*, int>)NativeLibrary.GetExport(kernel32, "GetThreadContext");
            rtlVirtualUnwind = (delegate* unmanaged[SuppressGCTransition]<uint, ulong, ulong, IntPtr, void*, IntPtr*, ulong*, IntPtr, IntPtr>)
                NativeLibrary.GetExport(ntdll, "RtlVirtualUnwind");
            // Compiled now, fully optimized, so the first sample never enters the JIT.
            System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(
                typeof(Diagnostics).GetMethod(nameof(SampleThread),
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.MethodHandle);
            ManagedCodeMap.Start();
        }

        /// <summary>The GS/GPU worker calls this from its own thread when it starts.</summary>
        internal static void RegisterGpuWorker()
        {
            if (!OperatingSystem.IsWindows())
                return;
            IntPtr handle = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_INFORMATION,
                false, GetCurrentThreadId());
            IntPtr old = Interlocked.Exchange(ref gpuWorkerThread, handle);
            if (old != IntPtr.Zero)
                CloseHandle(old);
        }

        internal static void StartProfile()
        {
            if (emulationThread == IntPtr.Zero || Interlocked.Exchange(ref profiling, 1) != 0)
                return;
            new Thread(Profile) { IsBackground = true, Name = "Native profile" }.Start();
        }

        // Native (non-.NET) modules loaded at profile time: only these are unwound. Managed
        // and emitted code have no unwind data the OS can use without calling back into the
        // runtime, so the walk stops at the first frame outside them. Each module's own
        // RUNTIME_FUNCTION table (.pdata) is searched directly while a thread is suspended --
        // never RtlLookupFunctionEntry, which takes the loader's function-table lock.
        private static long[] nativeModuleBase = Array.Empty<long>();
        private static long[] nativeModuleEnd = Array.Empty<long>();
        private static string[] nativeModuleName = Array.Empty<string>();
        private static long[] nativeModulePdata = Array.Empty<long>();
        private static int[] nativeModulePdataCount = Array.Empty<int>();

        private static void SnapshotNativeModules()
        {
            var bases = new List<long>();
            var ends = new List<long>();
            var names = new List<string>();
            var pdata = new List<long>();
            var pdataCount = new List<int>();
            foreach (System.Diagnostics.ProcessModule m in System.Diagnostics.Process.GetCurrentProcess().Modules)
            {
                byte* b = (byte*)m.BaseAddress;
                byte* opt = b + *(int*)(b + 0x3C) + 0x18;
                // PE32+ only; the COM descriptor (data directory 14) marks a .NET image.
                if (*(ushort*)opt != 0x20B || *(uint*)(opt + 0x70 + 14 * 8) != 0)
                    continue;
                bases.Add((long)m.BaseAddress);
                ends.Add((long)m.BaseAddress + m.ModuleMemorySize);
                names.Add(m.ModuleName);
                // Data directory 3: the exception table.
                uint pdataRva = *(uint*)(opt + 0x70 + 3 * 8);
                uint pdataSize = *(uint*)(opt + 0x70 + 3 * 8 + 4);
                pdata.Add(pdataRva == 0 ? 0 : (long)(b + pdataRva));
                pdataCount.Add((int)(pdataSize / 12));
            }
            nativeModuleBase = bases.ToArray();
            nativeModuleEnd = ends.ToArray();
            nativeModuleName = names.ToArray();
            nativeModulePdata = pdata.ToArray();
            nativeModulePdataCount = pdataCount.ToArray();
        }

        private static int NativeModuleIndex(long address)
        {
            for (int i = 0; i < nativeModuleBase.Length; i++)
                if (address >= nativeModuleBase[i] && address < nativeModuleEnd[i])
                    return i;
            return -1;
        }

        // Suspends the thread, records its RIP and -- when that is inside a native module --
        // the return addresses out to the first frame in our own code, and resumes it.
        // Nothing between the suspend and the resume may need the runtime: no call into a
        // method that might not be compiled yet, no P/Invoke stub, no allocation.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int SampleThread(IntPtr thread, void* context, long* frames)
        {
            if (suspendThread(thread) == 0xFFFFFFFFu)
                return -1;
            *(uint*)((byte*)context + ContextFlagsOffset) = CONTEXT_AMD64_FULL;
            if (getThreadContext(thread, context) == 0)
            {
                resumeThread(thread);
                return 0;
            }

            long[] moduleBase = nativeModuleBase, moduleEnd = nativeModuleEnd;
            long rip = *(long*)((byte*)context + ContextRipOffset);
            frames[0] = rip;
            int n = 1;
            while (n < MaxFrames)
            {
                int module = -1;
                for (int i = 0; i < moduleBase.Length; i++)
                    if (rip >= moduleBase[i] && rip < moduleEnd[i]) { module = i; break; }
                if (module < 0)
                    break;
                ulong imageBase = (ulong)nativeModuleBase[module];
                uint rva = (uint)((ulong)rip - imageBase);
                uint* table = (uint*)nativeModulePdata[module];
                IntPtr entry = IntPtr.Zero;
                int lo = 0, hi = nativeModulePdataCount[module] - 1;
                while (table != null && lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    uint* f = table + mid * 3;
                    if (rva < f[0]) hi = mid - 1;
                    else if (rva >= f[1]) lo = mid + 1;
                    else { entry = (IntPtr)f; break; }
                }
                if (entry == IntPtr.Zero)
                {
                    // A leaf function: the return address is on top of the stack.
                    long rsp = *(long*)((byte*)context + ContextRspOffset);
                    rip = *(long*)rsp;
                    *(long*)((byte*)context + ContextRspOffset) = rsp + 8;
                    *(long*)((byte*)context + ContextRipOffset) = rip;
                }
                else
                {
                    IntPtr handlerData;
                    ulong establisher;
                    rtlVirtualUnwind(0, imageBase, (ulong)rip, entry, context, &handlerData, &establisher, IntPtr.Zero);
                    rip = *(long*)((byte*)context + ContextRipOffset);
                }
                if (rip == 0)
                    break;
                frames[n++] = rip;
            }
            // Frame 0 outside every module (runtime stubs) has no unwind data; as a leaf its
            // return address is on top of the stack.
            if (n == 1)
                frames[n++] = *(long*)*(long*)((byte*)context + ContextRspOffset);
            resumeThread(thread);
            return n;
        }

        private static void Profile()
        {
            IntPtr gpuThread = Volatile.Read(ref gpuWorkerThread);
            ConsoleOutput.PrintLine(ConsoleColor.Cyan, gpuThread != IntPtr.Zero
                ? "[PROFILE] sampling the emulation thread and the GPU worker for 5 s..."
                : "[PROFILE] sampling the emulation thread for 5 s...");
            SnapshotNativeModules();
            long[] countersBefore = ReadCounters();
            long windowStart = System.Diagnostics.Stopwatch.GetTimestamp();
            void* context = NativeMemory.AlignedAlloc(ContextSize, 16);
            const int MaxSamples = 8000;
            long[] emuFrames = new long[MaxSamples * MaxFrames];
            long[] gpuFrames = new long[MaxSamples * MaxFrames];
            int[] emuDepth = new int[MaxSamples];
            int[] gpuDepth = new int[MaxSamples];
            int emuTaken = 0, gpuTaken = 0;
            long end = windowStart + System.Diagnostics.Stopwatch.Frequency * 5;
            fixed (long* emu = emuFrames)
            fixed (long* gpu = gpuFrames)
            {
                while (emuTaken < MaxSamples && System.Diagnostics.Stopwatch.GetTimestamp() < end)
                {
                    int depth = SampleThread(emulationThread, context, emu + emuTaken * MaxFrames);
                    if (depth < 0)
                        break;
                    if (depth > 0)
                        emuDepth[emuTaken++] = depth;
                    if (gpuThread != IntPtr.Zero && gpuTaken < MaxSamples)
                    {
                        depth = SampleThread(gpuThread, context, gpu + gpuTaken * MaxFrames);
                        if (depth > 0)
                            gpuDepth[gpuTaken++] = depth;
                    }
                    long next = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency / 1000;
                    while (System.Diagnostics.Stopwatch.GetTimestamp() < next) Thread.SpinWait(16);
                }
            }
            NativeMemory.AlignedFree(context);
            long[] countersAfter = ReadCounters();
            double seconds = (System.Diagnostics.Stopwatch.GetTimestamp() - windowStart) /
                (double)System.Diagnostics.Stopwatch.Frequency;

            ManagedCodeMap.Snapshot();
            var sb = new StringBuilder();
            sb.AppendLine($"native profile over {seconds:0.00} s; managed methods known: {ManagedCodeMap.SnapshotCount}");
            AppendCounters(sb, countersBefore, countersAfter, seconds);
            AppendThreadProfile(sb, "emulation thread", emuFrames, emuDepth, emuTaken);
            if (gpuThread != IntPtr.Zero)
            {
                AppendThreadProfile(sb, "GS/GPU worker", gpuFrames, gpuDepth, gpuTaken);
                // The same samples, only those taken while the emulation thread waited for the
                // worker: the work a wait is made of.
                if (gpuTaken == emuTaken)
                {
                    long[] waitFrames = new long[gpuFrames.Length];
                    int[] waitDepth = new int[MaxSamples];
                    int waits = 0;
                    for (int i = 0; i < emuTaken; i++)
                    {
                        string outer = Describe(emuFrames[i * MaxFrames + emuDepth[i] - 1]);
                        if (!outer.Contains("SyncFront", StringComparison.Ordinal) &&
                            !outer.Contains("WaitForGpuJobsIdle", StringComparison.Ordinal))
                            continue;
                        Array.Copy(gpuFrames, i * MaxFrames, waitFrames, waits * MaxFrames, MaxFrames);
                        waitDepth[waits++] = gpuDepth[i];
                    }
                    AppendThreadProfile(sb, "worker during emulation-thread waits", waitFrames, waitDepth, waits);
                }
            }
            // Timestamped, so consecutive captures (early vs late in a scene) never overwrite.
            System.IO.Directory.CreateDirectory("dumps");
            string path = $"dumps/native_profile_{DateTime.Now:yyyyMMdd_HHmmss}.txt";
            System.IO.File.WriteAllText(path, sb.ToString());
            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[PROFILE] written to {path}");
            Volatile.Write(ref profiling, 0);
        }

        // ---- Report ------------------------------------------------------------------

        // Sampled at both ends of the window; a name ending " ms" is Stopwatch ticks,
        // reported as ms per second.
        private static readonly string[] CounterNames =
        {
            "draws", "render passes", "pipeline barriers", "compute dispatches", "submits",
            "CLUT loads", "CLUT snapshots", "texture decodes", "image uploads",
            "GPU worker busy ms", "worker blocked on GPU fences ms",
            "emu waiting for prim batches ms", "emu waiting for upload queues ms",
            "GS readbacks synced with the GPU", "GS readback wait ms",
        };

        private static long[] ReadCounters() => new long[]
        {
            VkHardwareRenderer.DrawCount, VkGsDevice.CmdRenderPassCount, VkGsDevice.CmdBarrierCount, VkGsDevice.CmdDispatchCount,
            VkGsDevice.SubmitCount, VkGsDevice.ClutLoadCount, VkGsDevice.ClutSnapshotCount, VkGsDevice.DecodeCount, VkGsDevice.UploadCount,
            (long)(VkHardwareRenderer.GpuBusyTicks * ((double)System.Diagnostics.Stopwatch.Frequency / FastClock.Frequency)), VkGsDevice.FenceWaitTicks, PS2Vulkan.PrimBatchWaitTicks, VkImageTransferQueue.RentWaitTicks,
            VkGsDevice.ReadbackCount, VkGsDevice.ReadbackWaitTicks,
        };

        private static void AppendCounters(StringBuilder sb, long[] before, long[] after, double seconds)
        {
            sb.AppendLine();
            sb.AppendLine($"===== GS workload over the window ({seconds:0.00} s), per second");
            double tickMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            for (int i = 0; i < CounterNames.Length; i++)
            {
                double delta = after[i] - before[i];
                if (CounterNames[i].EndsWith(" ms", StringComparison.Ordinal))
                    delta *= tickMs;
                sb.AppendLine($"{delta / Math.Max(0.001, seconds),14:N0}  {CounterNames[i]}");
            }
        }


        private static void Count(Dictionary<string, int> map, string key) =>
            map[key] = map.GetValueOrDefault(key) + 1;

        private static void AppendRanked(StringBuilder sb, string title, Dictionary<string, int> map, int taken, int maxLines)
        {
            if (map.Count == 0)
                return;
            sb.AppendLine(title);
            int lines = 0;
            foreach (var kv in System.Linq.Enumerable.OrderByDescending(map, e => e.Value))
            {
                sb.AppendLine($"{100.0 * kv.Value / Math.Max(1, taken),6:0.0}%  {kv.Value,6}  {kv.Key}");
                if (++lines == maxLines)
                    break;
            }
        }

        private static void AppendThreadProfile(StringBuilder sb, string thread, long[] frames, int[] depths, int taken)
        {
            // Views: the leaf's block / method / module; inside a labelled block (pairs,
            // routines), the label; for a native leaf, who in our code called it.
            var byRegion = new Dictionary<string, int>();
            var byLabel = new Dictionary<string, int>();
            var byNativeCaller = new Dictionary<string, int>();
            var byNativeChain = new Dictionary<string, int>();
            var byUnknownCaller = new Dictionary<string, int>();
            var regionAddress = new Dictionary<string, long>();
            var regionOffsets = new Dictionary<string, Dictionary<long, int>>();
            for (int i = 0; i < taken; i++)
            {
                long leaf = frames[i * MaxFrames];
                string d = Describe(leaf);
                int cut = d.IndexOf(" +0x", StringComparison.Ordinal);
                string region = cut > 0 ? d.Substring(0, cut) : d;
                // Every compiled version of a VU program has the same name: its start tells
                // them apart, or offsets into one are read against another's code.
                if (cut > 0 && region.StartsWith("smartV2 program", StringComparison.Ordinal))
                {
                    long start = 0;
                    for (int c = cut + 4; c < d.Length && HexDigit(d[c]) >= 0; c++)
                        start = (start << 4) | (uint)HexDigit(d[c]);
                    region += $" @0x{leaf - start:X}";
                }
                Count(byRegion, region);
                if (!regionAddress.ContainsKey(region) && EE.JITx86.JITx86ExecutableMemory.DescribeAddress(leaf) != null)
                    regionAddress[region] = leaf;
                // The sample's offset in its region, for the region dumps below.
                int offAt = d.IndexOf(" +0x", StringComparison.Ordinal);
                if (offAt > 0)
                {
                    long off = 0;
                    for (int c = offAt + 4; c < d.Length && HexDigit(d[c]) >= 0; c++)
                        off = (off << 4) | (uint)HexDigit(d[c]);
                    if (!regionOffsets.TryGetValue(region, out var offs))
                        regionOffsets[region] = offs = new Dictionary<long, int>();
                    offs[off] = offs.GetValueOrDefault(off) + 1;
                }
                int label = d.IndexOf("(pair ", StringComparison.Ordinal);
                if (label < 0)
                    label = d.IndexOf("(at ", StringComparison.Ordinal);
                if (label > 0)
                {
                    int labelEnd = d.IndexOf(" +0x", label, StringComparison.Ordinal);
                    Count(byLabel, region + " " + (labelEnd > 0 ? d.Substring(label + 1, labelEnd - label - 1) : d.Substring(label + 1)));
                }

                // Code with no JIT load event (stubs, precode, code compiled before the
                // listener): charge it to the first frame that has a name.
                if (region.StartsWith("unknown", StringComparison.Ordinal))
                {
                    string owner = "(walk ended in unnamed code)";
                    for (int f = 1; f < depths[i]; f++)
                    {
                        string c = Describe(frames[i * MaxFrames + f]);
                        if (c.StartsWith("unknown", StringComparison.Ordinal))
                            continue;
                        int cc = c.IndexOf(" +0x", StringComparison.Ordinal);
                        owner = cc > 0 ? c.Substring(0, cc) : c;
                        break;
                    }
                    Count(byUnknownCaller, $"unknown  <=  {owner}");
                    continue;
                }

                if (NativeModuleIndex(leaf) < 0)
                    continue;
                var chain = new StringBuilder();
                string caller = "(walk ended inside native code)";
                for (int f = 0; f < depths[i]; f++)
                {
                    long address = frames[i * MaxFrames + f];
                    if (NativeModuleIndex(address) < 0)
                    {
                        string c = Describe(address);
                        int cc = c.IndexOf(" +0x", StringComparison.Ordinal);
                        // The runtime's own wait frames say nothing: go on to who asked for the wait.
                        if (caller.StartsWith("(walk", StringComparison.Ordinal))
                            caller = cc > 0 ? c.Substring(0, cc) : c;
                        else
                            caller += " <= " + (cc > 0 ? c.Substring(0, cc) : c);
                        if (caller.EndsWith("Thread.Sleep", StringComparison.Ordinal) || caller.EndsWith("Thread.Yield", StringComparison.Ordinal))
                            continue;
                        break;
                    }
                    if (chain.Length != 0)
                        chain.Append(" < ");
                    chain.Append(NativeName(address));
                }
                Count(byNativeCaller, $"{NativeName(leaf)}  <=  {caller}");
                Count(byNativeChain, $"{chain}  <=  {caller}");
            }

            sb.AppendLine();
            sb.AppendLine($"===== {thread}: {taken} samples");
            AppendRanked(sb, "--- by block / managed method / module", byRegion, taken, 300);
            AppendRanked(sb, "--- by pair / routine inside labelled blocks", byLabel, taken, 200);
            AppendRanked(sb, "--- native leaf (export) <= first caller in our code", byNativeCaller, taken, 60);
            AppendRanked(sb, "--- full native chains (leaf first) <= first caller in our code", byNativeChain, taken, 60);
            AppendRanked(sb, "--- unnamed managed code <= first named caller", byUnknownCaller, taken, 40);

            // The hottest instructions of emitted code: per labelled routine, the sampled
            // offsets from its label and the code bytes from the label to just past the last
            // hot one, to disassemble offline (a sample's RIP is the instruction about to run).
            var routineHits = new Dictionary<string, Dictionary<long, int>>();
            var routineBase = new Dictionary<string, long>();
            var routineTotal = new Dictionary<string, int>();
            for (int i = 0; i < taken; i++)
            {
                long leaf = frames[i * MaxFrames];
                string? emitted = EE.JITx86.JITx86ExecutableMemory.DescribeAddress(leaf);
                if (emitted == null)
                    continue;
                int at = emitted.LastIndexOf(" +0x", StringComparison.Ordinal);
                if (at < 0)
                    continue;
                long off = 0;
                for (int c = at + 4; c < emitted.Length; c++)
                {
                    int v = HexDigit(emitted[c]);
                    if (v < 0)
                        break;
                    off = (off << 4) | (uint)v;
                }
                string routine = emitted.Substring(0, at);
                if (!routineHits.ContainsKey(routine))
                {
                    routineHits[routine] = new Dictionary<long, int>();
                    routineBase[routine] = leaf - off;
                    routineTotal[routine] = 0;
                }
                Dictionary<long, int> hits = routineHits[routine];
                hits[off] = hits.ContainsKey(off) ? hits[off] + 1 : 1;
                routineTotal[routine]++;
            }
            // Every sampled RIP inside an EE block, so samples can be charged to the
            // guest instruction and the x64 instruction offline (with the code @ address of
            // the guest-word listing below).
            var eeLeaves = new Dictionary<long, int>();
            for (int i = 0; i < taken; i++)
            {
                long leaf = frames[i * MaxFrames];
                string? emitted = EE.JITx86.JITx86ExecutableMemory.DescribeAddress(leaf);
                if (emitted != null && emitted.StartsWith("EE block 0x", StringComparison.Ordinal))
                    eeLeaves[leaf] = eeLeaves.TryGetValue(leaf, out int n) ? n + 1 : 1;
            }
            if (eeLeaves.Count != 0)
            {
                sb.AppendLine("--- EE block sample addresses (address x samples)");
                var line = new StringBuilder();
                foreach (var kv in eeLeaves)
                {
                    line.Append($" 0x{kv.Key:X}x{kv.Value}");
                    if (line.Length > 160)
                    {
                        sb.AppendLine(line.ToString());
                        line.Clear();
                    }
                }
                if (line.Length != 0)
                    sb.AppendLine(line.ToString());
            }

            // Leaves nothing names (runtime stubs, code JIT'd before the method map started):
            // the hottest addresses with their next frame and the code there, to identify offline.
            var unknownLeaves = new Dictionary<long, int>();
            var unknownCaller = new Dictionary<long, long>();
            for (int i = 0; i < taken; i++)
            {
                long leaf = frames[i * MaxFrames];
                if (!Describe(leaf).StartsWith("unknown", StringComparison.Ordinal))
                    continue;
                unknownLeaves[leaf] = unknownLeaves.TryGetValue(leaf, out int n) ? n + 1 : 1;
                if (depths[i] > 1)
                    unknownCaller[leaf] = frames[i * MaxFrames + 1];
            }
            if (unknownLeaves.Count != 0)
            {
                sb.AppendLine("--- unknown leaves (address x samples, next frame, code from address - 16)");
                var top = new List<KeyValuePair<long, int>>(unknownLeaves);
                top.Sort((a, b) => b.Value.CompareTo(a.Value));
                for (int k = 0; k < top.Count && k < 24; k++)
                {
                    long leaf = top[k].Key;
                    string caller = unknownCaller.TryGetValue(leaf, out long c) ? $"0x{c:X} {Describe(c)}" : "-";
                    // Only the leaf's own page is known to be mapped.
                    long from = Math.Max(leaf - 16, leaf & ~0xFFFL);
                    long to = Math.Min(leaf + 32, (leaf | 0xFFFL) + 1);
                    var hex = new StringBuilder(96);
                    for (long b = from; b < to; b++)
                        hex.Append(((byte*)b)[0].ToString("X2"));
                    sb.AppendLine($"  0x{leaf:X}x{top[k].Value}  <= {caller}");
                    sb.AppendLine($"    bytes (from -0x{leaf - from:X}) {hex}");
                }
            }

            // The hottest managed methods: sampled offsets and the method's code, to disassemble
            // offline (as the emitted routines below).
            var managedHits = new Dictionary<long, Dictionary<long, int>>();
            var managedInfo = new Dictionary<long, (int Size, string Name)>();
            var managedTotal = new Dictionary<long, int>();
            for (int i = 0; i < taken; i++)
            {
                long leaf = frames[i * MaxFrames];
                if (!ManagedCodeMap.Find(leaf, out long mStart, out int mSize, out string mName))
                    continue;
                if (!managedHits.TryGetValue(mStart, out var mh))
                {
                    managedHits[mStart] = mh = new Dictionary<long, int>();
                    managedInfo[mStart] = (mSize, mName);
                    managedTotal[mStart] = 0;
                }
                long mOff = leaf - mStart;
                mh[mOff] = mh.TryGetValue(mOff, out int mc) ? mc + 1 : 1;
                managedTotal[mStart]++;
            }
            var hotManaged = new List<KeyValuePair<long, int>>(managedTotal);
            hotManaged.Sort((a, b) => b.Value.CompareTo(a.Value));
            for (int r = 0; r < hotManaged.Count && r < 20; r++)
            {
                long mStart = hotManaged[r].Key;
                (int mSize, string mName) = managedInfo[mStart];
                sb.AppendLine($"--- managed method {mName.Replace(' ', '_')} @0x{mStart:X} {mSize} bytes: {hotManaged[r].Value} samples");
                var line = new StringBuilder("  samples");
                foreach (var kv in managedHits[mStart])
                    line.Append($" +0x{kv.Key:X}x{kv.Value}");
                sb.AppendLine(line.ToString());
                int length = Math.Min(mSize, 65536);
                var hex = new StringBuilder(length * 2);
                for (int b = 0; b < length; b++)
                    hex.Append(((byte*)mStart)[b].ToString("X2"));
                sb.AppendLine($"  code {hex}");
            }

            var hotRoutines = new List<KeyValuePair<string, int>>(routineTotal);
            hotRoutines.Sort((a, b) => b.Value.CompareTo(a.Value));
            if (hotRoutines.Count != 0)
                sb.AppendLine("--- hottest emitted routines: sampled offsets (+off x samples) and code bytes from the label");
            for (int r = 0; r < hotRoutines.Count && r < 2000; r++)
            {
                string routine = hotRoutines[r].Key;
                var hits = new List<KeyValuePair<long, int>>(routineHits[routine]);
                hits.Sort((a, b) => b.Value.CompareTo(a.Value));
                long maxOff = 0;
                var line = new StringBuilder();
                for (int k = 0; k < hits.Count && k < 1000; k++)
                {
                    line.Append($" +0x{hits[k].Key:X}x{hits[k].Value}");
                    if (hits[k].Key > maxOff) maxOff = hits[k].Key;
                }
                sb.AppendLine($"  {routine}: {hotRoutines[r].Value} samples;{line}");
                int length = (int)Math.Min(65536, maxOff + 16);
                byte* code = (byte*)routineBase[routine];
                var hex = new StringBuilder(length * 2);
                for (int b = 0; b < length; b++)
                    hex.Append(code[b].ToString("X2"));
                sb.AppendLine($"    bytes {hex}");
            }

            // The hottest emitted regions other than EE blocks (VU programs and chains, the
            // GIF/VIF/GS routines), whole, for per-pair disassembly offline.
            var hotRegions = new List<KeyValuePair<string, int>>();
            foreach (var kv in byRegion)
                if (regionAddress.ContainsKey(kv.Key) && !kv.Key.StartsWith("EE block 0x", StringComparison.Ordinal))
                    hotRegions.Add(kv);
            hotRegions.Sort((a, b) => b.Value.CompareTo(a.Value));
            for (int i = 0; i < hotRegions.Count && i < 28; i++)
            {
                EE.JITx86.JITx86ExecutableMemory.AppendRegionCode(sb, regionAddress[hotRegions[i].Key]);
                if (regionOffsets.TryGetValue(hotRegions[i].Key, out var offs))
                {
                    var line = new StringBuilder("  samples");
                    foreach (var kv in System.Linq.Enumerable.OrderByDescending(offs, o => o.Value))
                        line.Append($" +0x{kv.Key:X}x{kv.Value}");
                    sb.AppendLine(line.ToString());
                }
            }

            // The guest code of the hottest EE blocks, so they can be compiled offline.
            var hotBlocks = new List<KeyValuePair<string, int>>();
            foreach (var kv in byRegion)
                if (kv.Key.StartsWith("EE block 0x", StringComparison.Ordinal))
                    hotBlocks.Add(kv);
            hotBlocks.Sort((a, b) => b.Value.CompareTo(a.Value));
            if (hotBlocks.Count != 0)
                sb.AppendLine("--- guest words of the hottest EE blocks (PC  word  x64 offset)");
            for (int i = 0; i < hotBlocks.Count && i < 40; i++)
                EE.JITx86.JITx86ExecutableMemory.AppendEeBlockWords(sb, hotBlocks[i].Key);
        }

        private static int HexDigit(char c) =>
            c >= '0' && c <= '9' ? c - '0' : c >= 'A' && c <= 'F' ? c - 'A' + 10 : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;

        // module!export for native frames: the nearest named export at or below the address
        // when it is close enough to be the containing function, else module+offset.
        private static readonly Dictionary<long, (uint[] Rvas, string[] Names)> exportTables = new();

        private static string NativeName(long address)
        {
            int m = NativeModuleIndex(address);
            if (m < 0)
                return "?";
            long moduleBase = nativeModuleBase[m];
            if (!exportTables.TryGetValue(moduleBase, out var table))
            {
                table = ReadExports((byte*)moduleBase);
                exportTables[moduleBase] = table;
            }
            uint rva = (uint)(address - moduleBase);
            int lo = 0, hi = table.Rvas.Length - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (table.Rvas[mid] <= rva) { found = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            if (found >= 0 && rva - table.Rvas[found] < 0x800)
                return $"{nativeModuleName[m]}!{table.Names[found]}";
            return $"{nativeModuleName[m]}+0x{rva:X}";
        }

        private static (uint[] Rvas, string[] Names) ReadExports(byte* b)
        {
            byte* opt = b + *(int*)(b + 0x3C) + 0x18;
            uint dirRva = *(uint*)(opt + 0x70);
            uint dirSize = *(uint*)(opt + 0x74);
            if (dirRva == 0)
                return (Array.Empty<uint>(), Array.Empty<string>());
            byte* dir = b + dirRva;
            uint nameCount = *(uint*)(dir + 0x18);
            uint* functions = (uint*)(b + *(uint*)(dir + 0x1C));
            uint* nameRvas = (uint*)(b + *(uint*)(dir + 0x20));
            ushort* ordinals = (ushort*)(b + *(uint*)(dir + 0x24));
            var rvas = new List<uint>((int)nameCount);
            var names = new List<string>((int)nameCount);
            for (uint i = 0; i < nameCount; i++)
            {
                uint fn = functions[ordinals[i]];
                if (fn >= dirRva && fn < dirRva + dirSize)
                    continue; // forwarder string, not code
                rvas.Add(fn);
                names.Add(Marshal.PtrToStringAnsi((IntPtr)(b + nameRvas[i])) ?? "?");
            }
            uint[] r = rvas.ToArray();
            string[] n = names.ToArray();
            Array.Sort(r, n);
            return (r, n);
        }

        private static string Describe(long rip)
        {
            string? emitted = EE.JITx86.JITx86ExecutableMemory.DescribeAddress(rip);
            if (emitted != null)
                return emitted;
            string? managed = ManagedCodeMap.Describe(rip);
            if (managed != null)
                return managed;
            // GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | UNCHANGED_REFCOUNT
            if (GetModuleHandleExW(0x4 | 0x2, (IntPtr)rip, out IntPtr module) && module != IntPtr.Zero)
            {
                char* name = stackalloc char[260];
                uint length = GetModuleFileNameW(module, name, 260);
                string path = new string(name, 0, (int)length);
                return $"{System.IO.Path.GetFileName(path)} +0x{rip - module.ToInt64():X} (managed or runtime code if this is the .NET host)";
            }
            return "unknown (not in the JIT arena or a loaded module: managed JIT code)";
        }

        // ---- Managed code ranges ---------------------------------------------------------

        // The runtime reports every method it compiles (start, size, name) as a JIT event;
        // this keeps those ranges so a sampled RIP in managed code names its method. Each
        // tier of a method is its own range. The cost is one event per compiled method.
        private sealed class ManagedCodeMap : System.Diagnostics.Tracing.EventListener
        {
            private const int MethodLoadVerboseEventId = 143;
            private const long JitKeyword = 0x10;

            private static ManagedCodeMap? listener;
            private static readonly object gate = new();
            private static readonly List<long> starts = new(65536);
            private static readonly List<int> sizes = new(65536);
            private static readonly List<string> names = new(65536);

            // Sorted copy taken when a profile is written.
            private static long[] snapStarts = Array.Empty<long>();
            private static int[] snapSizes = Array.Empty<int>();
            private static string[] snapNames = Array.Empty<string>();

            internal static int SnapshotCount => snapStarts.Length;

            internal static void Start() => listener ??= new ManagedCodeMap();

            protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource eventSource)
            {
                if (eventSource.Name == "Microsoft-Windows-DotNETRuntime")
                    EnableEvents(eventSource, System.Diagnostics.Tracing.EventLevel.Verbose,
                        (System.Diagnostics.Tracing.EventKeywords)JitKeyword);
            }

            protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
            {
                if (e.EventId != MethodLoadVerboseEventId || e.Payload == null || e.PayloadNames == null)
                    return;
                int startIndex = e.PayloadNames.IndexOf("MethodStartAddress");
                int sizeIndex = e.PayloadNames.IndexOf("MethodSize");
                int nsIndex = e.PayloadNames.IndexOf("MethodNamespace");
                int nameIndex = e.PayloadNames.IndexOf("MethodName");
                if (startIndex < 0 || sizeIndex < 0 || nameIndex < 0)
                    return;
                long start = (long)Convert.ToUInt64(e.Payload[startIndex]);
                int size = (int)Convert.ToUInt32(e.Payload[sizeIndex]);
                string? ns = nsIndex >= 0 ? e.Payload[nsIndex] as string : null;
                string? method = e.Payload[nameIndex] as string;
                if (start == 0 || size <= 0)
                    return;
                // "PX86.PS2Emulator.HWController.Gif" -> "Gif"; nested types keep "+Outer".
                if (ns != null)
                {
                    int dot = ns.LastIndexOf('.');
                    if (dot >= 0)
                        ns = ns.Substring(dot + 1);
                }
                string name = ns != null ? ns + "." + method : method ?? "?";
                lock (gate)
                {
                    starts.Add(start);
                    sizes.Add(size);
                    names.Add(name);
                }
            }

            internal static void Snapshot()
            {
                lock (gate)
                {
                    int n = starts.Count;
                    long[] s = starts.ToArray();
                    int[] z = sizes.ToArray();
                    string[] m = names.ToArray();
                    // Later entries win on equal starts (a recompiled tier reusing the address).
                    int[] order = new int[n];
                    for (int i = 0; i < n; i++)
                        order[i] = i;
                    Array.Sort(order, (a, b) => s[a] != s[b] ? s[a].CompareTo(s[b]) : a.CompareTo(b));
                    snapStarts = new long[n];
                    snapSizes = new int[n];
                    snapNames = new string[n];
                    for (int i = 0; i < n; i++)
                    {
                        snapStarts[i] = s[order[i]];
                        snapSizes[i] = z[order[i]];
                        snapNames[i] = m[order[i]];
                    }
                }
            }

            // The managed method holding rip: its start, size and name.
            internal static bool Find(long rip, out long start, out int size, out string name)
            {
                long[] s = snapStarts;
                int lo = 0, hi = s.Length - 1, found = -1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (s[mid] <= rip) { found = mid; lo = mid + 1; }
                    else hi = mid - 1;
                }
                for (int i = found; i >= 0 && i > found - 8; i--)
                    if (rip < s[i] + snapSizes[i])
                    {
                        start = s[i]; size = snapSizes[i]; name = snapNames[i];
                        return true;
                    }
                start = 0; size = 0; name = "";
                return false;
            }

            internal static string? Describe(long rip)
            {
                long[] s = snapStarts;
                int lo = 0, hi = s.Length - 1, found = -1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (s[mid] <= rip) { found = mid; lo = mid + 1; }
                    else hi = mid - 1;
                }
                // The nearest start at or below the RIP, walking back over shorter ranges
                // that ended before it (a method's tiers can sit side by side).
                for (int i = found; i >= 0 && i > found - 8; i--)
                    if (rip < s[i] + snapSizes[i])
                        return $"{snapNames[i]} +0x{rip - s[i]:X}";
                return null;
            }
        }

        // ---- Headless test harness (nothing runs unless a variable is set) --------------
        //   PX86_PS2_METRICSLOG    file: one block per second (VBS, FPS, metrics, GPU text)
        //   PX86_PS2_FRAMEDUMP     "v1,v2,...": VBlank counts (since the first VBlank of this
        //                          process) after which the next present's swapchain image is
        //                          written to <PX86_PS2_DUMPPREFIX or dumps/frame>_<v>.ppm
        //   PX86_PS2_PADSCRIPT     "v:button:value,...": Pad button index (0 Up .. 15 R3)
        //   PX86_PS2_PROFILE_AT    VBlank count that starts the native profile
        //   PX86_PS2_EXIT_AFTER    VBlank count that ends the process (after pending dumps)
        //   PX86_PS2_SETSIZE       "vblank=render_size;...": a live Render Size change
        //   PX86_PS2_PIPECACHE_DIR a private pipeline cache / recipe directory
        internal static class Headless
        {
            private static readonly string? MetricsLog = Environment.GetEnvironmentVariable("PX86_PS2_METRICSLOG");
            private static readonly long[] dumpAt = ParseList(Environment.GetEnvironmentVariable("PX86_PS2_FRAMEDUMP"));
            private static readonly string DumpPrefix = Environment.GetEnvironmentVariable("PX86_PS2_DUMPPREFIX") ??
                System.IO.Path.Combine(AppContext.BaseDirectory, "dumps", "frame");
            private static readonly (long At, int Button, float Value)[] pad = ParsePad(Environment.GetEnvironmentVariable("PX86_PS2_PADSCRIPT"));
            private static readonly long profileAt = ParseOne(Environment.GetEnvironmentVariable("PX86_PS2_PROFILE_AT"));
            private static readonly long exitAfter = ParseOne(Environment.GetEnvironmentVariable("PX86_PS2_EXIT_AFTER"));
            private static readonly string? setSize = Environment.GetEnvironmentVariable("PX86_PS2_SETSIZE");
            internal static readonly string? PipelineCacheDir = Environment.GetEnvironmentVariable("PX86_PS2_PIPECACHE_DIR");
            private static readonly bool Active = MetricsLog != null || setSize != null || dumpAt.Length != 0 || pad.Length != 0 || profileAt > 0 || exitAfter > 0;
            private static long vblanks;
            private static int padPos, dumpPos;
            private static int dumpRequested; // VBlank label of a requested dump not yet claimed by a present, 0 none
            private static int dumpsPending;
            private static VkBuffer dumpBuffer; private static VkDeviceMemory dumpMemory; private static void* dumpMapped;
            private static int dumpW, dumpH, dumpLabel; private static VkFormat dumpFormat;

            private static long[] ParseList(string? v)
            {
                if (string.IsNullOrWhiteSpace(v)) return Array.Empty<long>();
                var l = new List<long>();
                foreach (string p in v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (long.TryParse(p, out long x)) l.Add(x);
                l.Sort();
                return l.ToArray();
            }
            private static long ParseOne(string? v) => long.TryParse(v, out long x) ? x : 0;
            private static (long, int, float)[] ParsePad(string? v)
            {
                if (string.IsNullOrWhiteSpace(v)) return Array.Empty<(long, int, float)>();
                var l = new List<(long, int, float)>();
                foreach (string p in v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string[] f = p.Split(':');
                    if (f.Length == 3 && long.TryParse(f[0], out long a) && int.TryParse(f[1], out int b) &&
                        float.TryParse(f[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float c))
                        l.Add((a, b, c));
                }
                l.Sort((x, y) => x.Item1.CompareTo(y.Item1));
                return l.ToArray();
            }

            // Emulation thread, at each VBlank start.
            internal static void OnVBlank()
            {
                if (!Active) return;
                long v = ++vblanks;
                while (padPos < pad.Length && pad[padPos].At <= v)
                {
                    var c = HWController.Sio2.instance?.controllers[0, 0];
                    c?.SetInputButton(pad[padPos].Button, pad[padPos].Value);
                    padPos++;
                }
                while (dumpPos < dumpAt.Length && dumpAt[dumpPos] <= v)
                {
                    Interlocked.Increment(ref dumpsPending);
                    Volatile.Write(ref dumpRequested, (int)dumpAt[dumpPos]);
                    dumpPos++;
                }
                // A live Render Size change, as committing it in the settings UI does
                // (Program.LoadSettings).
                if (setSize != null)
                    foreach (string part in setSize.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    {
                        int eq = part.IndexOf('=');
                        if (eq > 0 && long.TryParse(part.AsSpan(0, eq), out long at) && at == v)
                        {
                            string value = part.Substring(eq + 1);
                            if (value.StartsWith("scale:", StringComparison.Ordinal) &&
                                float.TryParse(value.AsSpan(6), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float k))
                            {
                                GS.Vulkan.VkSurfaceCache.RequestedRenderScale = k;
                                GS.Vulkan.VkSurfaceCache.RequestedRenderLines = 0;
                                continue;
                            }
                            GS.Vulkan.VkSurfaceCache.RequestedRenderScale = PX86.Menus.ConsoleSettings.Playstation2.RenderScaleOf(value);
                            GS.Vulkan.VkSurfaceCache.RequestedRenderLines = PX86.Menus.ConsoleSettings.Playstation2.RenderLinesOf(value);
                        }
                    }
                if (profileAt > 0 && v == profileAt)
                    StartProfile();
                // The run goes on until its last dump and profile are written (bounded): stopping
                // here to wait for them would be sampled as the emulator's own time.
                if (exitAfter > 0 && v >= exitAfter && (v >= exitAfter + 3000 ||
                    Volatile.Read(ref dumpsPending) == 0 && Volatile.Read(ref profiling) == 0))
                {
                    if (MetricsLog != null)
                        try { System.IO.File.AppendAllText(MetricsLog, $"EXIT at vblank {v}\n"); } catch { }
                    Environment.Exit(0);
                }
            }

            internal static void LogSecond(double vbs, double fps, string metrics, string gpu)
            {
                if (MetricsLog == null) return;
                try
                {
                    System.IO.File.AppendAllText(MetricsLog,
                        $"=== vblank {vblanks} VBS {vbs:0.0} FPS {fps:0.0} scale {GS.Vulkan.VkSurfaceCache.RenderScale:0.0000}\n{metrics}\n{gpu}\n");
                }
                catch { }
            }

            // The emulation thread, queueing a present: a requested dump goes with that present
            // (whatever the worker happens to be showing when the request is made is not it).
            internal static int ClaimDump() => dumpRequested == 0 ? 0 : Interlocked.Exchange(ref dumpRequested, 0);

            // A claimed dump whose present did not take it: the next present's.
            internal static void RepostDump(int label)
            {
                if (label != 0)
                    Interlocked.CompareExchange(ref dumpRequested, label, 0);
            }

            // GS worker, inside PresentDisplay with the swapchain image in ColorAttachmentOptimal:
            // the dump the present carries (label), 0 none.
            internal static void RecordDump(VkGsDevice device, VkCommandBuffer cmd, int label)
            {
                if (label == 0) return;
                if (dumpBuffer != VkBuffer.Null) { RepostDump(label); return; }
                int w = device.SwapchainWidth, h = device.SwapchainHeight;
                dumpBuffer = device.CreateBuffer((ulong)w * (ulong)h * 4, VkBufferUsageFlags.TransferDst,
                    VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, out dumpMemory, out dumpMapped);
                dumpW = w; dumpH = h; dumpLabel = label; dumpFormat = device.SwapchainFormat;
                device.ImageBarrier(device.CurrentSwapchainImage, VkImageLayout.ColorAttachmentOptimal, VkImageLayout.TransferSrcOptimal,
                    VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                    VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead);
                var region = new VkBufferImageCopy
                {
                    bufferRowLength = (uint)w,
                    bufferImageHeight = (uint)h,
                    imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                    imageExtent = new VkExtent3D((uint)w, (uint)h, 1),
                };
                device.Api.vkCmdCopyImageToBuffer(cmd, device.CurrentSwapchainImage, VkImageLayout.TransferSrcOptimal, dumpBuffer, 1, &region);
                device.ImageBarrier(device.CurrentSwapchainImage, VkImageLayout.TransferSrcOptimal, VkImageLayout.ColorAttachmentOptimal,
                    VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead,
                    VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
            }

            // GS worker, after the frame was submitted.
            internal static void WriteDump(VkGsDevice device)
            {
                if (dumpBuffer == VkBuffer.Null) return;
                device.WaitIdle();
                bool bgr = dumpFormat == VkFormat.B8G8R8A8Unorm || dumpFormat == VkFormat.B8G8R8A8Srgb;
                byte[] rgb = new byte[dumpW * dumpH * 3];
                byte* src = (byte*)dumpMapped;
                for (int i = 0, n = dumpW * dumpH; i < n; i++)
                {
                    rgb[i * 3 + 0] = src[i * 4 + (bgr ? 2 : 0)];
                    rgb[i * 3 + 1] = src[i * 4 + 1];
                    rgb[i * 3 + 2] = src[i * 4 + (bgr ? 0 : 2)];
                }
                device.Api.vkDestroyBuffer(dumpBuffer);
                device.Api.vkFreeMemory(dumpMemory);
                dumpBuffer = VkBuffer.Null;
                try
                {
                    string path = $"{DumpPrefix}_{dumpLabel}.ppm";
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                    using var f = System.IO.File.Create(path);
                    f.Write(Encoding.ASCII.GetBytes($"P6\n{dumpW} {dumpH}\n255\n"));
                    f.Write(rgb);
                }
                catch { }
                Interlocked.Decrement(ref dumpsPending);
            }
        }
    }
}
