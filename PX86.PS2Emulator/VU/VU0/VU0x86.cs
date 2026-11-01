using PX86;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.VU.VU1;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.VU.VU0
{
    public unsafe partial class VU0
    {
        //=================================================================================================================================================
        // Takes nothing: it reads the EE's COUNT and runs to it. Returns the
        // number of instruction pairs it actually retired.
        public delegate* unmanaged<int> RunX86Chain;
        // Runs an explicit number of instruction pairs instead of following the EE.
        // For the self-test and the differential verifier, and for the finish/wait
        // helpers, which have to run past the EE's COUNT.
        public delegate* unmanaged<uint, int> RunX86Pairs;

        // Brings VU0 level with the EE: takes the cycles it owes, clears the counter
        // and runs them. This is the consumer-side sync every EE/VIF/SPR observer
        // needs, and it is entirely native -- the recompiler is standalone and never
        // reaches into the interpreter's own sync.
        public delegate* unmanaged<int> SyncX86;

        // Run VU0 to the end of its microprogram, and the same with the M-bit park
        // as a second stopping condition. The EE's macro gate calls these directly
        // when VU0 is native, so the whole wait is emitted code.
        public delegate* unmanaged<int> FinishX86;
        public delegate* unmanaged<int> WaitX86;

        // smartV2's entrances (vu0 mode 3), the same five contracts as the CD chain's:
        // run to the EE's COUNT, run an explicit budget, sync, and run to the end of the
        // program with and without the M-bit park as a stop.
        public delegate* unmanaged<int> SmartV2RunX86Chain;
        public delegate* unmanaged<uint, int> SmartV2RunX86Pairs;
        public delegate* unmanaged<int> SmartV2SyncX86;
        public delegate* unmanaged<int> SmartV2FinishX86;
        public delegate* unmanaged<int> SmartV2WaitX86;



        // Manual native-code snapshot for hang analysis. Call this from your own trigger.
        public void DumpActiveX86(string directory = "dumps/VU0_XCache")
        {
            Directory.CreateDirectory(directory);
            foreach (string old in Directory.GetFiles(directory, "*.bin"))
                File.Delete(old);

            using StreamWriter manifest = new StreamWriter(Path.Combine(directory, "manifest.txt"), false);
            manifest.WriteLine($"VU0 TPC=0x{v0registers->TPC:X4} Position=0x{Position:X4} Running={Running} Count={runState->Count}");
            manifest.WriteLine($"RunX86Chain=0x{(ulong)RunX86Chain:X16}  {PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress((long)RunX86Chain)}");
            DumpNativeRegion((IntPtr)RunX86Chain, Path.Combine(directory, "VU0_RunX86Chain.bin"));
            manifest.WriteLine($"RunX86Pairs=0x{(ulong)RunX86Pairs:X16}  {PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress((long)RunX86Pairs)}");
            manifest.WriteLine($"SyncX86=0x{(ulong)SyncX86:X16}  {PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress((long)SyncX86)}");
            manifest.WriteLine($"FinishX86=0x{(ulong)FinishX86:X16}  {PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress((long)FinishX86)}");
            manifest.WriteLine($"WaitX86=0x{(ulong)WaitX86:X16}  {PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.DescribeAddress((long)WaitX86)}");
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
                        Path.Combine(directory, $"VU0_PAIR_{i:X4}_{unchecked((ulong)ptr):X16}.bin"));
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
                    DumpNativeRegion(r.Value, Path.Combine(directory, $"VU0_SMART_{n++:D2}_{unchecked((ulong)r.Value.ToInt64()):X16}.bin"));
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
            VU0_JITx86.EnableTraceLog = enabled;
            if (enabled)
                VU0_JITx86.TraceLogPath = Path.Combine("dumps", "JITx86_vu0_trace.txt");
        }
        //=================================================================================================================================================
    }
}
