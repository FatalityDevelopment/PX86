using ISA = PX86.ARMv3;
using ICacheEntry = PX86.ARMv3.ICacheEntry;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        private const int WordMask = RAM.SIZE_AICA_RAM / 4 - 1;

        // Execute for 'cycles' ARM clocks. Returns the clocks run (the last opcode may
        // run past the budget), or a negative emulator error.
        public long RunX(long cycles)
        {
            RuntimeState* rs = runState;
            Register* r = GPr;
            uint* cpsr = CPSR;
            byte* ram = aicaRAM;
            int index = rs->GlobalIndex;
            long cyclesRan = 0, retired = 0;
            ICacheEntry* icache = ICache;
            XCacheEntry* xcache = XCache;
            while (cyclesRan < cycles)
            {
                if (rs->FIQLine != 0 && (*cpsr & F) == 0)
                {
                    // FIQ entry: bank to FIQ mode, save CPSR, mask IRQ and FIQ, vector 0x1C (2S+1N).
                    uint previous = *cpsr;
                    SetStatus((previous & ~0x1Fu) | MODE_FIQ | I | F);
                    *SPSR = previous;
                    r[LR].u32 = ((uint)index << 2) + 4;
                    index = 0x1C >> 2;
                    cyclesRan += 3;
                }

                index &= WordMask;
                uint raw = *(uint*)(ram + ((uint)index << 2));
                XCacheEntry* x = xcache + index;
                if (x->Clocks == 0 || x->Raw != raw)
                {
                    if (!Decode(index, raw))
                    {
                        rs->Cycle += (ulong)cyclesRan; rs->Count += retired;
                        rs->GlobalIndex = index;
                        return UnknownInstruction;
                    }
                }
                if (BreakpointCount != 0)
                {
                    if (Breakpoints[index].OpType != 0)
                    {
                        rs->GlobalIndex = index;
                        int brt = HandleBreakpoint();
                        if (brt < 0)
                        {
                            rs->Cycle += (ulong)cyclesRan; rs->Count += retired;
                            r[PC].u32 = (uint)index << 2;
                            return brt;
                        }
                    }
                    if (Traced) Program.instance?.Grpc.Executed(1, (uint)index << 2);
                }
                if (((x->Passes >> (int)(*cpsr >> 28)) & 1) == 0)
                {
                    index++;
                    cyclesRan++;
                    continue;
                }
                r[PC].u32 = ((uint)index << 2) + 8;
                rs->Branched = 0;
                int result = x->Exec(this, ref icache[index]);
                if (result < 0)
                {
                    rs->Cycle += (ulong)cyclesRan; rs->Count += retired;
                    rs->GlobalIndex = index;
                    rs->Opcode = raw;
                    rs->FaultPC = (uint)index << 2;
                    if (FaultContext.Length == 0) FaultContext = $"ARM7 opcode {raw:X8} ({ISA.Disassemble(raw)}) at {rs->FaultPC:X8} failed.";
                    return result;
                }
                retired++;
                cyclesRan += x->Clocks;
                index++;
                if (rs->Branched != 0)
                {
                    index = (int)(r[PC].u32 >> 2);
                    cyclesRan += 2;
                }
                // A memory watch saw this opcode's access: the machine holds after it (an LDM/STM
                // part-way through would not run again as it was).
                if (Debugger.MemoryWatches.ArmHit)
                {
                    Debugger.MemoryWatches.ArmHit = false;
                    rs->GlobalIndex = index;
                    rs->Cycle += (ulong)cyclesRan; rs->Count += retired;
                    r[PC].u32 = (uint)index << 2;
                    return BreakPointOperation;
                }
            }
            rs->GlobalIndex = index;
            rs->Cycle += (ulong)cyclesRan;
            rs->Count += retired;
            r[PC].u32 = (uint)index << 2;
            return cyclesRan;
        }

        // One opcode, whatever breakpoint it carries (debugger stepping): a marked opcode runs
        // instead of stopping.
        public int Exec1()
        {
            BreakpointResume = Breakpoints + (runState->GlobalIndex & WordMask);
            long result = RunX(1);
            BreakpointResume = null;
            return result < 0 ? (int)result : 0;
        }

        // The word at 'index' is new or changed. False: not an instruction.
        internal bool Decode(int index, uint raw)
        {
            decodedPages[index / CachePageEntries] = 1;
            ref ICacheEntry icache = ref ICache[index];
            ref XCacheEntry xcache = ref XCache[index];
            int op = ISA.FetchARM(raw);
            if (op < 0 && (raw >> 28) != 0xF)
            {
                runState->Opcode = raw;
                runState->FaultPC = (uint)index << 2;
                FaultContext = $"Undefined ARM7 opcode {raw:X8} at {(uint)index << 2:X8}.";
                return false;
            }
            DecodeCount++;
            xcache.Raw = raw;
            if (op < 0)
            {
                // Condition NV: never executed, whatever the rest of the word encodes.
                icache = default;
                icache.Width = 4;
                icache.Raw32 = raw;
                icache.Condition = 0xF;
                xcache.Exec = null;
                xcache.Passes = 0;
                xcache.Clocks = 1;
                return true;
            }
            fixed (ICacheEntry* p = &icache)
                ISA.FetchRegsARM(raw, op, p);
            xcache.Exec = ExecTable[op];
            ushort passes = 0;
            for (uint flags = 0; flags < 16; flags++)
            {
                uint n = flags >> 3, z = (flags >> 2) & 1, c = (flags >> 1) & 1, v = flags & 1;
                bool pass = icache.Condition switch
                {
                    0x0 => z != 0, 0x1 => z == 0, 0x2 => c != 0, 0x3 => c == 0,
                    0x4 => n != 0, 0x5 => n == 0, 0x6 => v != 0, 0x7 => v == 0,
                    0x8 => c != 0 && z == 0, 0x9 => c == 0 || z != 0,
                    0xA => n == v, 0xB => n != v,
                    0xC => z == 0 && n == v, 0xD => z != 0 || n != v,
                    0xE => true, _ => false
                };
                if (pass) passes |= (ushort)(1 << (int)flags);
            }
            xcache.Passes = passes;
            // ARM7DI timing without wait states: data processing 1S (+1I for a
            // register shift), MUL/MLA 1S+mI (m taken as 2), long multiplies one
            // more, LDR 1S+1N+1I, STR 2N, LDM nS+1N+1I, STM (n-1)S+2N, SWP 1S+2N+1I,
            // branches and SWI 2S+1N (the R15 write adds 1S+1N to any opcode).
            int registers = System.Numerics.BitOperations.PopCount(raw & 0xFFFFu);
            xcache.Clocks = (ushort)(
                op == ISA.OpIndexes.ASM_MUL ? 3 :
                op == ISA.OpIndexes.ASM_MLA ? 4 :
                op == ISA.OpIndexes.ASM_UMULL || op == ISA.OpIndexes.ASM_SMULL ? 4 :
                op == ISA.OpIndexes.ASM_UMLAL || op == ISA.OpIndexes.ASM_SMLAL ? 5 :
                op == ISA.OpIndexes.ASM_LDR || op == ISA.OpIndexes.ASM_LDRB ? 3 :
                op == ISA.OpIndexes.ASM_STR || op == ISA.OpIndexes.ASM_STRB ? 2 :
                op == ISA.OpIndexes.ASM_LDM ? registers + 2 :
                op == ISA.OpIndexes.ASM_STM ? registers + 1 :
                op == ISA.OpIndexes.ASM_SWP || op == ISA.OpIndexes.ASM_SWPB ? 4 :
                (raw & 0x0E000000u) == 0 && (raw & 0x10u) != 0 ? 2 : 1);
            return true;
        }
    }
}
