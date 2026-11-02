using PX86;
using PX86.PS2Emulator.GS;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.IOP;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.VU.VU0;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using static global::PX86.PS2Emulator.EE.JITx86.Instructions;
using MacroAsm = global::PX86.MacroAsm;

namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {
        /*
            Break Point Operations - Handled by the interpreter to not mess up the JIT recompiler
        */
        [Flags]
        public enum BPFlags : byte
        {
            None = 0,
            PauseEmulator = 1 << 0,     // Bit 1
            ConsoleOutput = 1 << 1,     // Bit 2
            FileOutput = 1 << 2,        // Bit 3
            PineCallback = 1 << 3,      // Bit 4
            Reserved5 = 1 << 4,         // Bit 5
            Reserved6 = 1 << 5,         // Bit 6
            Reserved7 = 1 << 6,         // Bit 7
            Reserved8 = 1 << 7          // Bit 8
        }

        private uint BPCColor = 0xFF4D9D;
        public const byte BP_Pause      = 0x01;
        public const byte BP_RegDump    = 0x02;
        public const byte BP_StackTrace = 0x03;
        public const byte BP_MemDump    = 0x04;

        public int HandleBreakpoint()
        {
            ref var icache = ref ICache[runState->GlobalIndex];

            switch (icache.breakPointOpType)
            {
                case BP_Pause: //------------------------- System pause
                    if (CanResume()) return 0;
                    return BreakPointOperation;
                case BP_RegDump: //------------------------- Register dump
                    {
                        byte flags = icache.breakPointFlags;

                        bool pause = (flags & (byte)BPFlags.PauseEmulator) != 0;
                        bool console = (flags & (byte)BPFlags.ConsoleOutput) != 0;
                        bool file = (flags & (byte)BPFlags.FileOutput) != 0;

                        if (pause && CanResume())
                            return 0;

                        if (console || file)
                        {
                            string dump = regDump();

                            if (console)
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8}\n{dump}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\EE_Registers_{Position:X8}.txt");
                                System.IO.File.WriteAllText(path, dump);
                            }
                        }

                        return pause ? BreakPointOperation : 0;
                    }
                case BP_StackTrace: //------------------------- Stack trace
                    {
                        byte flags = icache.breakPointFlags;

                        bool pause = (flags & (byte)BPFlags.PauseEmulator) != 0;
                        bool console = (flags & (byte)BPFlags.ConsoleOutput) != 0;
                        bool file = (flags & (byte)BPFlags.FileOutput) != 0;

                        if (pause && CanResume())
                            return 0;

                        if (console || file)
                        {
                            string trace = StackTrace();

                            if (console)
                                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8} Stack Trace:\n{trace}");

                            if (file)
                            {
                                string path = TryNextFileName($"Dumps\\EE_StackTrace_{Position:X8}.txt");
                                System.IO.File.WriteAllText(path, trace);
                            }
                        }

                        return pause ? BreakPointOperation : 0;
                    }
                case BP_MemDump: //------------------------- Memory dump
                    {
                        byte flags = icache.breakPointFlags;

                        bool pause = (flags & (byte)BPFlags.PauseEmulator) != 0;
                        bool console = (flags & (byte)BPFlags.ConsoleOutput) != 0;
                        bool file = (flags & (byte)BPFlags.FileOutput) != 0;

                        if (pause && CanResume())
                            return 0;

                        ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] PC={Position:X8} Memory Dump");

                        string path = TryNextFileName($"Dumps\\EE_Registers_{Position:X8}.txt");
                        System.IO.File.WriteAllText(path, regDump());

                        ConsoleOutput.PrintLine(BPCColor, $"    Registers dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\EE_StackTrace_{Position:X8}.txt");
                        System.IO.File.WriteAllText(path, StackTrace());

                        ConsoleOutput.PrintLine(BPCColor, $"    Stack trace dumped to '{path}'");

                        path = TryNextFileName($"Dumps\\EE_Dump_{Position:X8}.bin");
                        File.WriteAllBytes(path, MemoryMarshal.AsBytes(RAM.EE.AsSpan()));

                        ConsoleOutput.PrintLine(BPCColor, $"    RAM dumped to '{path}'");


                        return pause ? BreakPointOperation : 0;
                    }
                case 0x05: //------------------------- 

                case 0x06: //------------------------- 
                case 0x07: //------------------------- 
                default:
                    return UnknownBreakPointOperation;
            }
        }
        private bool CanResume()
        {
            ref var icache = ref ICache[runState->GlobalIndex];

            icache.breakPointResume = (byte)(1 - icache.breakPointResume);
            if (icache.breakPointResume == 0) return true;

            return false;
        }
        private string TryNextFileName(string fileName)
        {
            if (!System.IO.File.Exists(fileName))
                return fileName;

            string directory = Path.GetDirectoryName(fileName) ?? "";
            string name = Path.GetFileNameWithoutExtension(fileName);
            string extension = Path.GetExtension(fileName);

            int index = 1;
            string nextFileName;

            do { nextFileName = Path.Combine(directory, $"{name}_{index++}{extension}"); }
            while (System.IO.File.Exists(nextFileName));

            return nextFileName;
        }

        public unsafe void SetBreakpoint(uint address, byte breakType, byte breakFlags)
        {
            uint bAddr = 0, pAddr = 0;
            uint[] backing = null;
            uint* ptr = null;

            if (tlb.TranslateAddress(address, ref bAddr, ref pAddr, ref backing, ref ptr) != 0)
                return;

            R5900.ICacheEntry[] cache;

            string cacheName = null;
            if (backing == RAM.EE)
            {
                cache = EE_RAM_Cache;
                cacheName = "RAM";
            }
            else if (backing == RAM.ROM0)
            {
                cache = EE_ROM0_Cache;
                cacheName = "ROM0";
            }
            else if (backing == RAM.EE_EXPANSION_RAM)
            {
                cache = EE_EXPANSION_Cache;
                cacheName = "Expansion";
            }
            else
                return;

            int index = (int)(pAddr >> 2);
            if ((uint)index >= (uint)cache.Length)
                return;

            ref R5900.ICacheEntry ic = ref cache[index];

            ic.breakPointOpType = breakType;
            ic.breakPointFlags = breakFlags;
            ic.breakPointResume = 0;
            ic.canJIT = false;
            InvalidateCache(index, backing);

            if (breakType != 0)
                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Set: {address:X8} Cache: {cacheName}");
            else
                ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Cleared: {address:X8}");
        }

        public byte SetBreakpointFlag(byte flags, BPFlags flag, bool enabled = true)
        {
            return enabled
                ? (byte)(flags | (byte)flag)
                : (byte)(flags & ~(byte)flag);
        }

        public bool HasBreakpointFlag(byte flags, BPFlags flag)
        {
            return flag != BPFlags.None && (flags & (byte)flag) == (byte)flag;
        }
    }
}
