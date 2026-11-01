using PX86;
using PX86.PS2Emulator.VU.VU0;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.VU.VU1
{
    public unsafe partial class VU1
    {
        //=================================================================================================================================================
        // Native entry points, built once by the recompiler at construction. Every one
        // of these is real x86 with its own bases baked in: managed code calls them
        // through these pointers, the chain reaches the same addresses with a native
        // CALL, and LinkVu() hands them to the EE/VU0 recompilers so a macro can call
        // straight into VU1 with no managed frame anywhere in between.
        // Takes nothing: it reads the EE's COUNT and runs to it. Returns the
        // number of instruction pairs it actually retired.
        public delegate* unmanaged<int> RunX86Chain;
        // Runs an explicit number of instruction pairs instead of following the EE.
        // For the self-test and the differential verifier, and for the finish/wait
        // helpers, which have to run past the EE's COUNT.
        public delegate* unmanaged<uint, int> RunX86Pairs;
        // Worker entry reuses the native frame across newly published EE budgets.
        internal delegate* unmanaged<uint, int> RunX86WorkerPairs;

        // Brings VU1 level with the EE: takes the cycles it owes, clears the counter
        // and runs them. This is the consumer-side sync every VIF/GIF/EE observer needs.
        public delegate* unmanaged<int> SyncX86;
        // Runs the microprogram to its E bit regardless of what the EE has retired. VIF
        // needs this: it parks a VU-synchronized command while VBS1/VEW is set, and a VU1
        // that has already reached the EE's COUNT would otherwise never get budget to
        // finish, so the command would never un-park.
        public delegate* unmanaged<int> FinishX86;

        // smartVU's own entrances into its own chain image (X86SmartChainInit), built
        // unconditionally next to the CD chain. Same contracts as the four above; the
        // chain they enter runs each pair out of the whole-program image compiled for
        // the micro-memory image VU1 is in.
        public delegate* unmanaged<int> SmartRunX86Chain;
        public delegate* unmanaged<uint, int> SmartRunX86Pairs;
        public delegate* unmanaged<int> SmartSyncX86;
        public delegate* unmanaged<int> SmartFinishX86;

        // smartV2's own entrances into its own chain image (X86SmartV2ChainInit), built
        // unconditionally next to smartVU's. Same contracts as the four above; the chain
        // they enter dispatches through the unit's smartV2 row table.
        // The run entrance lives in native memory: the emitted VIF launch (VIFx86VuSync)
        // calls it for the catch-up run when the VIF1 MFIFO walk reaches a launch.
        public delegate* unmanaged<int> SmartV2RunX86Chain
        {
            get => (delegate* unmanaged<int>)*SmartV2RunChainSlot;
            set => *SmartV2RunChainSlot = (nint)value;
        }
        internal static readonly nint* SmartV2RunChainSlot =
            (nint*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(nint));
        public delegate* unmanaged<uint, int> SmartV2RunX86Pairs;
        // Thread mode's worker entrance (frame kept across newly published EE budgets).
        public delegate* unmanaged<uint, int> SmartV2RunX86WorkerPairs;
        public delegate* unmanaged<int> SmartV2SyncX86;
        public delegate* unmanaged<int> SmartV2FinishX86;

        // The pipeline, interlock and flag helpers are chain-internal: they run under
        // the chain's register ABI and are reached by a native CALL from a compiled
        // pair, so they are not published here.


        // Manual native-code snapshot for hang analysis. Call this from your own trigger.
        public void DumpActiveX86(string directory = "dumps/VU1_XCache")
        {
            Directory.CreateDirectory(directory);
            foreach (string old in Directory.GetFiles(directory, "*.bin"))
                File.Delete(old);

            using StreamWriter manifest = new StreamWriter(Path.Combine(directory, "manifest.txt"), false);
            manifest.WriteLine($"VU1 TPC=0x{v1registers->TPC:X4} Position=0x{Position:X4} Running={Running} Count={runState->Count}");
            manifest.WriteLine($"RunX86Chain=0x{(ulong)RunX86Chain:X16}  {PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress((long)RunX86Chain)}");
            DumpNativeRegion((IntPtr)RunX86Chain, Path.Combine(directory, "VU1_RunX86Chain.bin"));
            manifest.WriteLine($"RunX86Pairs=0x{(ulong)RunX86Pairs:X16}  {PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress((long)RunX86Pairs)}");
            manifest.WriteLine($"SyncX86=0x{(ulong)SyncX86:X16}  {PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress((long)SyncX86)}");
            manifest.WriteLine($"FinishX86=0x{(ulong)FinishX86:X16}  {PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress((long)FinishX86)}");
            manifest.WriteLine($"SmartRunX86Chain=0x{(ulong)SmartRunX86Chain:X16}  {PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress((long)SmartRunX86Chain)}");
            manifest.WriteLine($"SmartRunX86Pairs=0x{(ulong)SmartRunX86Pairs:X16}  {PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress((long)SmartRunX86Pairs)}");
            manifest.WriteLine($"SmartSyncX86=0x{(ulong)SmartSyncX86:X16}  {PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress((long)SmartSyncX86)}");
            manifest.WriteLine($"SmartFinishX86=0x{(ulong)SmartFinishX86:X16}  {PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress((long)SmartFinishX86)}");
            manifest.WriteLine();

            HashSet<long> dumped = new HashSet<long>();
            for (int i = 0; i < VU_CD_ICache.Length; i++)
            {
                ref VU_CD_ICacheEntry e = ref VU_CD_ICache[i];
                if (!e.Valid || e.x86DelegatePtr == IntPtr.Zero)
                    continue;

                long ptr = e.x86DelegatePtr.ToInt64();
                manifest.WriteLine($"PAIR=0x{i:X4} PC=0x{i * 8:X4} PTR=0x{ptr:X16} LINEAR=0x{e.Linear_x86DelegatePtr.ToInt64():X16} NEXT=0x{e.Next_x86DelegatePtr.ToInt64():X16} RAW=0x{e.u64:X16} NEXTPC=0x{e.NextPC:X4} DESC={PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress(ptr)}");

                if (dumped.Add(ptr))
                    DumpNativeRegion(e.x86DelegatePtr,
                        Path.Combine(directory, $"VU1_PAIR_{i:X4}_{unchecked((ulong)ptr):X16}.bin"));
            }

            if (SmartVU_Cache != null)
            {
                Dictionary<string, IntPtr> smartRegions = new Dictionary<string, IntPtr>();
                for (int i = 0; i < VU_CD_ICache.Length; i++)
                {
                    IntPtr ptr = SmartVU_Cache[i].Entry;
                    if (ptr == IntPtr.Zero)
                        continue;

                    long address = ptr.ToInt64();
                    string desc = PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress(address);
                    manifest.WriteLine($"SMART_PAIR=0x{i:X4} PC=0x{i * 8:X4} PTR=0x{address:X16} DESC={desc}");
                    if (desc == null)
                        continue;

                    string key = NativeRegionKey(desc);
                    if (!smartRegions.TryGetValue(key, out IntPtr first) || address < first.ToInt64())
                        smartRegions[key] = ptr;
                }

                int n = 0;
                foreach (var r in smartRegions)
                    DumpNativeRegion(r.Value, Path.Combine(directory, $"VU1_SMART_{n++:D2}_{unchecked((ulong)r.Value.ToInt64()):X16}.bin"));
            }
        }

        private static void DumpNativeRegion(IntPtr entry, string path)
        {
            if (entry == IntPtr.Zero)
                return;

            long start = entry.ToInt64();
            string first = PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress(start);
            if (first == null)
                return;

            string key = NativeRegionKey(first);
            const int maxDump = 1024 * 1024;
            int end = 0;

            for (int off = 16; off <= maxDump; off += 16)
            {
                string d = PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress(start + off);
                if (d != null && NativeRegionKey(d) == key)
                {
                    end = off;
                    continue;
                }

                int begin = Math.Max(0, off - 16);
                for (int b = begin; b < off; b++)
                {
                    d = PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress(start + b);
                    if (d == null || NativeRegionKey(d) != key)
                    {
                        end = b;
                        break;
                    }
                    end = b + 1;
                }
                break;
            }

            if (end <= 0)
                return;

            byte[] code = new byte[end];
            Marshal.Copy(entry, code, 0, end);
            File.WriteAllBytes(path, code);
        }

        private static string NativeRegionKey(string description)
        {
            int p = description.IndexOf(" +0x", StringComparison.Ordinal);
            return p >= 0 ? description.Substring(0, p) : description;
        }

        //=================================================================================================================================================
        public void SetTraceLogger(bool enabled)
        {
            VU1_JITx86.EnableTraceLog = enabled;
            if (enabled)
                VU1_JITx86.TraceLogPath = Path.Combine("dumps", "JITx86_vu1_trace.txt");
        }

        //=================================================================================================================================================
    }
}
