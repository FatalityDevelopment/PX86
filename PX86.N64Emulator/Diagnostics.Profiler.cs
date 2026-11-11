using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PX86.N64Emulator
{
    // DIAG: sampling profiler for the emulation thread. Enabled by PX86_N64_PROFILE=1.
    // Every millisecond a background thread suspends the emulation thread, reads its
    // RIP, resumes it, and only then classifies the address (so it never takes a lock
    // the frozen thread may hold): a JIT region (JITx86ExecutableMemory.DescribeAddress)
    // or the module containing it. dumps/n64_profile.txt is rewritten every 5 seconds.
    // Delete this file and its // DIAG call site to remove it.
    internal static unsafe class Profiler
    {
        private const uint THREAD_ALL = 0x001F03FF;
        private const uint CONTEXT_CONTROL = 0x00100001;
        private const int ContextBytes = 1232;
        private const int ContextFlagsOffset = 0x30;
        private const int RipOffset = 0xF8;

        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")] private static extern IntPtr OpenThread(uint access, bool inherit, uint id);
        [DllImport("kernel32.dll")] private static extern uint SuspendThread(IntPtr thread);
        [DllImport("kernel32.dll")] private static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll")] private static extern bool GetThreadContext(IntPtr thread, void* context);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetModuleHandleExW(uint flags, IntPtr address, out IntPtr module);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetModuleFileNameW(IntPtr module, char* name, uint size);

        private static Thread? sampler;

        internal static void Start()
        {
            if (Environment.GetEnvironmentVariable("PX86_N64_PROFILE") != "1" || sampler != null)
                return;
            IntPtr target = OpenThread(THREAD_ALL, false, GetCurrentThreadId());
            if (target == IntPtr.Zero)
                return;
            sampler = new Thread(() => Run(target)) { IsBackground = true, Name = "N64 profiler" };
            sampler.Start();
        }

        private static void Run(IntPtr target)
        {
            byte* context = (byte*)NativeMemory.AlignedAlloc(ContextBytes, 16);
            var buckets = new Dictionary<string, long>();
            var hot = new Dictionary<long, long>();
            var modules = new Dictionary<long, string>();
            long total = 0;
            long nextReport = Environment.TickCount64 + 5000;
            while (true)
            {
                Thread.Sleep(1);
                NativeMemory.Clear(context, ContextBytes);
                *(uint*)(context + ContextFlagsOffset) = CONTEXT_CONTROL;
                if (SuspendThread(target) == uint.MaxValue)
                    return;
                bool ok = GetThreadContext(target, context);
                ResumeThread(target);
                if (!ok)
                    continue;
                long rip = *(long*)(context + RipOffset);
                int phase = Diagnostics.Phase;
                total++;
                string bucket;
                if (JITx86_VR4300.JITx86ExecutableMemory.InArena(rip))
                {
                    string? where = JITx86_VR4300.JITx86ExecutableMemory.DescribeAddress(rip);
                    bucket = where == null ? "JIT ?" : "JIT " + Coarse(where);
                    long line = rip & ~15L;
                    hot[line] = hot.TryGetValue(line, out long h) ? h + 1 : 1;
                }
                else
                {
                    long page = rip & ~0xFFFFL;
                    if (!modules.TryGetValue(page, out string? name))
                    {
                        name = "managed/unknown";
                        // FROM_ADDRESS | UNCHANGED_REFCOUNT
                        if (GetModuleHandleExW(6, (IntPtr)rip, out IntPtr module) && module != IntPtr.Zero)
                        {
                            char* buffer = stackalloc char[260];
                            uint length = GetModuleFileNameW(module, buffer, 260);
                            name = Path.GetFileName(new string(buffer, 0, (int)length));
                        }
                        modules[page] = name;
                    }
                    bucket = name;
                    if (name == "managed/unknown")
                    {
                        // JIT code outside the arena (overflow slabs) is still a named region.
                        string? where = JITx86_VR4300.JITx86ExecutableMemory.DescribeAddress(rip);
                        if (where != null)
                        {
                            bucket = "JIT(slab) " + Coarse(where);
                            long line = rip & ~15L;
                            hot[line] = hot.TryGetValue(line, out long h) ? h + 1 : 1;
                        }
                    }
                }
                bucket = PhaseName(phase) + " | " + bucket;
                buckets[bucket] = buckets.TryGetValue(bucket, out long c) ? c + 1 : 1;

                if (Environment.TickCount64 >= nextReport)
                {
                    nextReport += 5000;
                    var sb = new StringBuilder();
                    sb.AppendLine($"==== {DateTime.Now:HH:mm:ss}  {total:N0} samples (cumulative)");
                    foreach (var kv in buckets.OrderByDescending(k => k.Value).Take(40))
                        sb.AppendLine($"{100.0 * kv.Value / total,6:0.00}%  {kv.Key}");
                    sb.AppendLine();
                    sb.AppendLine("Hottest JIT addresses (16-byte lines):");
                    foreach (var kv in hot.OrderByDescending(k => k.Value).Take(40))
                        sb.AppendLine($"{100.0 * kv.Value / total,6:0.00}%  0x{kv.Key:X}  " +
                            (JITx86_VR4300.JITx86ExecutableMemory.DescribeAddress(kv.Key) ?? "?"));
                    try
                    {
                        string root = Path.GetFullPath("dumps");
                        Directory.CreateDirectory(root);
                        File.WriteAllText(Path.Combine(root, "n64_profile.txt"), sb.ToString());
                    }
                    catch { }
                }
            }
        }

        private static string PhaseName(int phase) => phase switch
        {
            Diagnostics.PhaseCpu => "cpu", Diagnostics.PhaseRsp => "rsp", Diagnostics.PhaseRdp => "rdp",
            Diagnostics.PhaseVi => "vi", Diagnostics.PhaseAi => "ai", Diagnostics.PhasePresent => "present",
            Diagnostics.PhasePacing => "pacing", Diagnostics.PhaseCommands => "commands", _ => "phase" + phase
        };

        // "X.cs:123 +0x40 (...)" -> "X.cs:123"; "EE block 0x8001 +0x.." -> "EE block 0x8001".
        private static string Coarse(string where)
        {
            int plus = where.IndexOf(" +0x", StringComparison.Ordinal);
            return plus < 0 ? where : where.Substring(0, plus);
        }
    }
}
