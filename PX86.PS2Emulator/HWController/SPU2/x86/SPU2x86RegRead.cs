using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class SPU2
    {
        // ======================================================================================
        //  The SPU2 register interface, as native code: every 16-bit register read and write
        //  (SPU2.Read / SPU2.Write), the transfer FIFO with its IRQ-address test, the SPU2
        //  interrupt (SetSpu2Irq: IRQINFO, the core's IrqPending, IOP I_STAT), ATTR's IRQ /
        //  DMA-mode side effects, the voice gate / PMON / NON / MMIX words, KEY ON / KEY OFF,
        //  the core volumes, voice volume sweeps and loop addresses, ADMA stop and the PSX
        //  ADMA mode, SPDIF play mode -- and the IRQ events of the emitted advance, delivered
        //  as it returns. Each halfword register slot has its own handler, reached through a
        //  per-slot table. The SPU2 instance's state blocks are found through RegCtx, which
        //  every SPU2 installs.
        //
        //  Entries (Win64): uint Read(uint address), void Write(uint address, uint value),
        //  the IOP JIT's Read16S / Read16U / Write16 (Register32* g, uint address, int rt),
        //  uint Advance(int cycles) -> the DMA completion events left for the IOP DMAC.
        // ======================================================================================
        private const int CRegs = 0x00, CRam = 0x08, CVoices = 0x10, CCores = 0x18, CRuntime = 0x20,
            CIopRegs = 0x28, CSlabAdvance = 0x30, CScratch = 0x38, CScratch2 = 0x3C;
        private static readonly long* RegCtx = (long*)NativeMemory.AllocZeroed(0x40);

        internal static delegate* unmanaged[SuppressGCTransition]<uint, uint> RegReadX86;
        internal static delegate* unmanaged[SuppressGCTransition]<uint, uint, void> RegWriteX86;
        internal static delegate* unmanaged[SuppressGCTransition]<int, uint> AdvanceFullX86;
        private static long jitRead16S, jitRead16U, jitWrite16;
        private static bool registerModuleBuilt;

        // Called once the instance's state blocks and the emitted slab exist.
        private void InstallRegisterModule()
        {
            RegCtx[CRegs / 8] = (long)REGS16;
            RegCtx[CRam / 8] = (long)SPU_RAM8;
            RegCtx[CVoices / 8] = (long)VoiceStates;
            RegCtx[CCores / 8] = (long)CoreStates;
            RegCtx[CRuntime / 8] = (long)RuntimeState;
            RegCtx[CIopRegs / 8] = (long)IOP_HW_REGS32;
            RegCtx[CSlabAdvance / 8] = (long)x86Advance;
            BuildRegisterModule();
        }

        // The IOP JIT's entries (its static setup may run before any SPU2 exists).
        internal static long Read16Entry(bool signed) { BuildRegisterModule(); return signed ? jitRead16S : jitRead16U; }
        internal static long Write16Entry() { BuildRegisterModule(); return jitWrite16; }

        private static int VoiceState(int core, int voice) => (core * 24 + voice) * sizeof(Spu2VoiceState);
        private static int CoreState(int core) => core * sizeof(Spu2CoreState);
        private static int RtOff(string f) => (int)Marshal.OffsetOf<Spu2RuntimeState>(f);
        private static int CoreOff(string f) => (int)Marshal.OffsetOf<Spu2CoreState>(f);
        private static int VoiceOff(string f) => (int)Marshal.OffsetOf<Spu2VoiceState>(f);

        private static void BuildRegisterModule()
        {
            if (registerModuleBuilt)
                return;
            registerModuleBuilt = true;

            var x = new X64Emitter();
            var calls = new List<(int at, string target)>();
            var labels = new Dictionary<string, int>();
            void Call(string target) { x.U8(0xE8); calls.Add((x.Position, target)); x.I32(0); }
            void RetZero() { x.Xor32RegReg(RAX, RAX); x.Ret(); }
            // R9 = REGS16 base, R10 = runtime state, R11 = RegCtx. Subroutines keep them.
            void Bases()
            {
                x.MovReg64Imm64(R11, (long)RegCtx);
                x.Mov64(R9, R11, CRegs);
                x.Mov64(R10, R11, CRuntime);
            }
            void Store(int mem) => x.MovMem16FromReg16(R9, mem, RDX);
            int spdifIrq = RtOff(nameof(Spu2RuntimeState.SpdifIrq));
            int admaFlags = RtOff(nameof(Spu2RuntimeState.AdmaFlags));

            // ---------------- subroutines ----------------
            // SetSpu2Irq(core): with the core's IRQ enabled (ATTR bit 6) and its IRQINFO bit
            // clear, the bit set, IRQINFO stored, the core's IrqPending set and the SPU2
            // interrupt raised at the IOP INTC. RAX, RCX clobbered.
            for (int c = 0; c < 2; c++)
            {
                labels["irq" + c] = x.Position;
                int bit = c == 0 ? 4 : 8;
                x.Movzx32FromMem16(RAX, R9, c == 0 ? CORE0_ATTR : CORE1_ATTR);
                x.Test32Imm(RAX, 0x40);
                int off = x.JzRel32Placeholder();
                x.Mov32(RAX, R10, spdifIrq);
                x.Test32Imm(RAX, bit);
                int already = x.JnzRel32Placeholder();
                x.Or32Imm(RAX, bit);
                x.MovMem32(R10, spdifIrq, RAX);
                x.MovMem16FromReg16(R9, SPU2_IRQINFO, RAX);
                x.Mov64(RCX, R11, CCores);
                x.MovMem32Imm32(RCX, CoreState(c) + CoreOff(nameof(Spu2CoreState.IrqPending)), 1);
                x.Mov64(RCX, R11, CIopRegs);
                x.OrMem32Imm32(RCX, 0x70, 1 << (int)IOP_Intc.IRQBit.SPU2);
                x.PatchRel32(off, x.Position);
                x.PatchRel32(already, x.Position);
                x.Ret();
            }

            // CheckIrqAddress(ECX = SPU address): each core whose IRQ is enabled and whose IRQ
            // address it is raises. RAX, RCX, R8 clobbered.
            labels["checkIrqAddress"] = x.Position;
            x.MovMem32(R11, CScratch2, RCX);
            for (int c = 0; c < 2; c++)
            {
                int attr = c == 0 ? CORE0_ATTR : CORE1_ATTR, irqa = c == 0 ? CORE0_IRQ_ADDR : CORE1_IRQ_ADDR;
                x.Movzx32FromMem16(RAX, R9, attr);
                x.Test32Imm(RAX, 0x40);
                int next = x.JzRel32Placeholder();
                x.Movzx32FromMem16(RAX, R9, irqa);
                x.Shl32Imm(RAX, 16);
                x.Movzx32FromMem16(R8, R9, irqa + 2);
                x.Or32RegReg(RAX, R8);
                x.And32Imm(RAX, 0xFFFFF);
                x.Cmp32(RAX, R11, CScratch2);
                int miss = x.JnzRel32Placeholder();
                Call("irq" + c);
                x.PatchRel32(next, x.Position);
                x.PatchRel32(miss, x.Position);
            }
            x.Ret();

            // UpdateSpdifMode -> PlayMode.
            labels["spdifMode"] = x.Position;
            {
                int playMode = RtOff(nameof(Spu2RuntimeState.PlayMode));
                var set = new List<int>();
                x.Movzx32FromMem16(RAX, R10, RtOff(nameof(Spu2RuntimeState.SpdifOut)));
                x.MovReg32Imm32(RCX, 8);
                x.Test32Imm(RAX, 0x0004);
                set.Add(x.JnzRel32Placeholder());
                x.Test32Imm(RAX, SPDIF_OUT_BYPASS);
                int notBypass = x.JzRel32Placeholder();
                x.Movzx32FromMem16(RCX, R10, RtOff(nameof(Spu2RuntimeState.SpdifMode)));
                x.Test32Imm(RCX, SPDIF_MODE_BYPASS_BITSTREAM);
                x.MovReg32Imm32(RCX, 4);
                set.Add(x.JzRel32Placeholder());
                x.MovReg32Imm32(RCX, 2);
                set.Add(x.JmpRel32Placeholder());
                x.PatchRel32(notBypass, x.Position);
                x.Xor32RegReg(RCX, RCX);
                x.Test32Imm(RAX, SPDIF_OUT_PCM);
                set.Add(x.JzRel32Placeholder());
                x.MovReg32Imm32(RCX, 1);
                foreach (int j in set) x.PatchRel32(j, x.Position);
                x.MovMem32(R10, playMode, RCX);
                x.Ret();
            }

            // KillAdma(core): the ADMA stopped, its counters cleared, its input area zeroed.
            for (int c = 0; c < 2; c++)
            {
                labels["killAdma" + c] = x.Position;
                x.AndMem32Imm32(R10, admaFlags, ~(int)(c == 0 ? Spu2RuntimeState.AdmaInProgress0 : Spu2RuntimeState.AdmaInProgress1));
                x.MovMem32Imm32(R10, RtOff(c == 0 ? nameof(Spu2RuntimeState.AdmaPendingBytes0) : nameof(Spu2RuntimeState.AdmaPendingBytes1)), 0);
                x.MovMem32Imm32(R10, RtOff(c == 0 ? nameof(Spu2RuntimeState.AdmaDataTransferred0) : nameof(Spu2RuntimeState.AdmaDataTransferred1)), 0);
                x.MovMem32Imm32(R10, RtOff(c == 0 ? nameof(Spu2RuntimeState.PlainDmaCounter0) : nameof(Spu2RuntimeState.PlainDmaCounter1)), 0);
                // ClearAdmaMemin: halfwords 0x2000/0x2200 (core 1: 0x2400/0x2600) + 0..0x1FF,
                // one contiguous 0x800-byte run of SPU RAM.
                x.Mov64(RCX, R11, CRam);
                x.Add64Imm(RCX, 0x4000 + c * 0x800);
                x.PxorXmm(0, 0);
                x.MovReg32Imm32(RAX, 0x800 / 16);
                int loop = x.Position;
                x.MovdquStore(RCX, 0, 0);
                x.Add64Imm(RCX, 16);
                x.Sub32Imm(RAX, 1);
                x.PatchRel32(x.JnzRel32Placeholder(), loop);
                x.Ret();
            }

            // ApplyPsxAdmasMode: core 1's effects off, its effects area at the PSX location,
            // and every core-1 voice silenced with its addresses parked.
            labels["psxAdmas"] = x.Position;
            {
                x.Mov64(RCX, R11, CCores);
                x.MovMem32Imm32(RCX, CoreState(1) + CoreOff(nameof(Spu2CoreState.FxEnable)), 0);
                x.MovMem16Imm16(R9, CORE1_ESA, 0x0007);
                x.MovMem16Imm16(R9, CORE1_ESA + 2, 0xFFF8);
                x.Mov64(RCX, R11, CVoices);
                for (int v = 0; v < 24; v++)
                {
                    int regs = 0x400 + v * 0x10, addr = CORE1_ADDR_BASE + v * 0x0C, vs = VoiceState(1, v);
                    foreach (int r in new[] { 0x0, 0x2, 0x4, 0xA, 0xC, 0xE })
                        x.MovMem16Imm16(R9, regs + r, 0);
                    x.AndMem32Imm32(RCX, vs + VoiceOff(nameof(Spu2VoiceState.Flags)), ~Spu2VoiceState.FlagModulated);
                    foreach (string f in new[] { nameof(Spu2VoiceState.VolLCounter), nameof(Spu2VoiceState.VolLValue),
                                                 nameof(Spu2VoiceState.VolRCounter), nameof(Spu2VoiceState.VolRValue) })
                        x.MovMem32Imm32(RCX, vs + VoiceOff(f), 0);
                    x.MovMem16Imm16(RCX, vs + VoiceOff(nameof(Spu2VoiceState.VolLReg)), 0);
                    x.MovMem16Imm16(RCX, vs + VoiceOff(nameof(Spu2VoiceState.VolRReg)), 0);
                    int[] park = { 0x0006, 0xFFF8, 0x0006, 0xFFF8, 0x0006, 0xFFFF };
                    for (int k = 0; k < 6; k++)
                        x.MovMem16Imm16(R9, addr + k * 2, park[k]);
                }
                x.Ret();
            }

            // ---------------- dispatch ----------------
            long* readTable = (long*)NativeMemory.AllocZeroed(0x400 * 8);
            long* writeTable = (long*)NativeMemory.AllocZeroed(0x400 * 8);

            int eRead = x.Position;                                      // ECX = address
            Bases();
            x.MovReg32Reg32(RAX, RCX);
            x.And32Imm(RAX, 0x7FE);
            x.Shl32Imm(RAX, 2);
            x.MovReg64Imm64(RDX, (long)readTable);
            x.Mov64BaseIndex(RAX, RDX, RAX);
            x.JmpReg(RAX);

            int eWrite = x.Position;                                     // ECX = address, EDX = value
            Bases();
            x.Movzx32FromReg16(RDX, RDX);
            x.MovReg32Reg32(RAX, RCX);
            x.And32Imm(RAX, 0x7FE);
            x.Shl32Imm(RAX, 2);
            x.MovReg64Imm64(R8, (long)writeTable);
            x.Mov64BaseIndex(RAX, R8, RAX);
            x.JmpReg(RAX);

            // The IOP JIT's contract: (Register32* g, uint address, int rt).
            int eJitRead16S = 0, eJitRead16U = 0;
            for (int signed = 1; signed >= 0; signed--)
            {
                if (signed != 0) eJitRead16S = x.Position; else eJitRead16U = x.Position;
                x.Push(RCX);
                x.Push(R8);
                x.MovReg32Reg32(RCX, RDX);
                x.U8(0xE8);
                int at = x.Position;
                x.I32(0);
                x.PatchRel32(at, eRead);
                x.Pop(R8);
                x.Pop(RCX);
                if (signed != 0) { x.Shl32Imm(RAX, 16); x.Sar32Imm(RAX, 16); }
                else x.Movzx32FromReg16(RAX, RAX);
                x.And32Imm(R8, 31);
                x.MovMem32BaseIndexScale4(RCX, R8, RAX);
                RetZero();
            }
            int eJitWrite16 = x.Position;
            x.And32Imm(R8, 31);
            x.MovReg64Reg64(RAX, RCX);
            x.Lea64BaseIndexScale4(RAX, RAX, R8);
            x.Movzx32FromMem16(RAX, RAX, 0);
            x.MovReg32Reg32(RCX, RDX);
            x.MovReg32Reg32(RDX, RAX);
            x.PatchRel32(x.JmpRel32Placeholder(), eWrite);

            // ---------------- per-slot handlers ----------------
            var readAt = new int[0x400];
            var writeAt = new int[0x400];
            for (int slot = 0; slot < 0x400; slot++)
            {
                int mem = slot << 1;
                readAt[slot] = x.Position;
                EmitRegisterRead(x, mem, Call);
                writeAt[slot] = x.Position;
                EmitRegisterWrite(x, mem, Call, Store, RetZero);
            }

            foreach (var (at, target) in calls)
                x.PatchRel32(at, labels[target]);

            IntPtr code = JITx86ExecutableMemory.Allocate(x, x.Code.Count);
            JITx86ExecutableMemory.NameRegionLabels(code, "SPU2 registers",
                new[] { "read", "write", "jit read16s", "jit write16" },
                new[] { eRead, eWrite, eJitRead16S, eJitWrite16 });
            long b = (long)code;
            for (int i = 0; i < 0x400; i++)
            {
                readTable[i] = b + readAt[i];
                writeTable[i] = b + writeAt[i];
            }
            RegReadX86 = (delegate* unmanaged[SuppressGCTransition]<uint, uint>)(b + eRead);
            RegWriteX86 = (delegate* unmanaged[SuppressGCTransition]<uint, uint, void>)(b + eWrite);
            jitRead16S = b + eJitRead16S;
            jitRead16U = b + eJitRead16U;
            jitWrite16 = b + eJitWrite16;
            irqEntry[0] = b + labels["irq0"];
            irqEntry[1] = b + labels["irq1"];

            BuildAdvanceEntry();
        }

        // SPU2.Read for one register slot -> EAX.
        private static void EmitRegisterRead(X64Emitter x, int mem, Action<string> call)
        {
            int core = (mem & 0x400) != 0 ? 1 : 0;
            switch (mem)
            {
                case CORE0_TRANSFER_FIFO:
                case CORE1_TRANSFER_FIFO:
                    {
                        // ReadTransferFifo: the IRQ address test, the halfword, TSA + 1.
                        int tsa = core == 0 ? CORE0_TRANSFER_ADDR : CORE1_TRANSFER_ADDR;
                        x.Movzx32FromMem16(RCX, R9, tsa);
                        x.Shl32Imm(RCX, 16);
                        x.Movzx32FromMem16(RAX, R9, tsa + 2);
                        x.Or32RegReg(RCX, RAX);
                        x.And32Imm(RCX, 0xFFFFF);
                        x.MovMem32(R11, CScratch, RCX);
                        call("checkIrqAddress");
                        x.Mov32(RCX, R11, CScratch);
                        x.Mov64(RDX, R11, CRam);
                        x.MovReg32Reg32(RAX, RCX);
                        x.Add32RegReg(RAX, RAX);
                        x.And32Imm(RAX, 0x1FFFFF);
                        x.Add64RegReg(RDX, RAX);
                        x.Movzx32FromMem16(RAX, RDX, 0);
                        x.Add32Imm(RCX, 1);
                        x.And32Imm(RCX, 0xFFFFF);
                        x.MovReg32Reg32(RDX, RCX);
                        x.Shr32Imm(RDX, 16);
                        x.MovMem16FromReg16(R9, tsa, RDX);
                        x.MovMem16FromReg16(R9, tsa + 2, RCX);
                        x.Ret();
                        return;
                    }
                case SPU2_IRQINFO:
                    x.Movzx32FromMem16(RAX, R10, RtOff(nameof(Spu2RuntimeState.SpdifIrq)));
                    x.Ret();
                    return;
                case CORE0_KEY_ON: case CORE0_KEY_ON + 2: case CORE1_KEY_ON: case CORE1_KEY_ON + 2:
                case CORE0_KEY_OFF: case CORE0_KEY_OFF + 2: case CORE1_KEY_OFF: case CORE1_KEY_OFF + 2:
                    {
                        bool off = (mem & 0x3FF) >= CORE0_KEY_OFF;
                        string f = off ? (core == 0 ? nameof(Spu2RuntimeState.KeyOff0) : nameof(Spu2RuntimeState.KeyOff1))
                                       : (core == 0 ? nameof(Spu2RuntimeState.KeyOn0) : nameof(Spu2RuntimeState.KeyOn1));
                        x.Movzx32FromMem16(RAX, R10, RtOff(f) + ((mem & 2) != 0 ? 2 : 0));
                        x.Ret();
                        return;
                    }
                case REG_P_MVOLXL: case REG_P_MVOLXR:
                case REG_P_MVOLXL + CORE_EXT_STRIDE: case REG_P_MVOLXR + CORE_EXT_STRIDE:
                    {
                        int c = mem >= REG_P_MVOLXL + CORE_EXT_STRIDE ? 1 : 0;
                        bool right = ((mem - REG_P_MVOLXL) % CORE_EXT_STRIDE) != 0;
                        x.Mov64(RAX, R11, CCores);
                        x.Movzx32FromMem16(RAX, RAX, CoreState(c) + CoreOff(right ? nameof(Spu2CoreState.MasterVolR) : nameof(Spu2CoreState.MasterVolL)));
                        x.Ret();
                        return;
                    }
                default:
                    x.Movzx32FromMem16(RAX, R9, mem);
                    x.Ret();
                    return;
            }
        }

        // SPU2.Write for one register slot (EDX = the value).
        private static void EmitRegisterWrite(X64Emitter x, int mem, Action<string> call, Action<int> store, Action retZero)
        {
            int core = (mem & 0x400) != 0 ? 1 : 0;
            int coreBase = CoreState(core);

            // TryWriteCoreExtendedRegister: the core volumes.
            if (mem >= REG_P_MVOLL && mem < REG_P_MVOLL + CORE_EXT_STRIDE * 2)
            {
                int c = mem >= REG_P_MVOLL + CORE_EXT_STRIDE ? 1 : 0;
                int offset = mem - REG_P_MVOLL - c * CORE_EXT_STRIDE;
                int cb = CoreState(c);
                if (offset == 0x10 || offset == 0x12)
                {
                    retZero();
                    return;
                }
                if (offset == 0x00 || offset == 0x02)
                {
                    bool r = offset == 0x02;
                    x.Mov64(RAX, R11, CCores);
                    x.MovMem16FromReg16(RAX, cb + CoreOff(r ? nameof(Spu2CoreState.MasterRReg) : nameof(Spu2CoreState.MasterLReg)), RDX);
                    x.Test32Imm(RDX, 0x8000);
                    int sweep = x.JnzRel32Placeholder();
                    x.MovReg32Reg32(RCX, RDX);
                    x.Shl32Imm(RCX, 1);
                    x.Shl32Imm(RCX, 16);
                    x.Sar32Imm(RCX, 16);
                    x.MovMem32(RAX, cb + CoreOff(r ? nameof(Spu2CoreState.MasterRValue) : nameof(Spu2CoreState.MasterLValue)), RCX);
                    x.MovMem16FromReg16(RAX, cb + CoreOff(r ? nameof(Spu2CoreState.MasterVolR) : nameof(Spu2CoreState.MasterVolL)), RCX);
                    x.PatchRel32(sweep, x.Position);
                }
                else if (offset >= 0x04 && offset <= 0x0E)
                {
                    string[] f = { nameof(Spu2CoreState.EffectVolL), nameof(Spu2CoreState.EffectVolR), nameof(Spu2CoreState.ExternalVolL),
                                   nameof(Spu2CoreState.ExternalVolR), nameof(Spu2CoreState.InputVolL), nameof(Spu2CoreState.InputVolR) };
                    x.Mov64(RAX, R11, CCores);
                    x.MovMem16FromReg16(RAX, cb + CoreOff(f[(offset - 4) >> 1]), RDX);
                }
                store(mem);
                retZero();
                return;
            }

            switch (mem)
            {
                case CORE0_ENDX:
                case CORE1_ENDX:
                    {
                        // WriteEndx(ReadEndx() & 0x00FF0000): the low half cleared, the high to 8 bits.
                        x.MovMem16Imm16(R9, mem, 0);
                        x.Movzx32FromMem16(RAX, R9, mem + 2);
                        x.And32Imm(RAX, 0xFF);
                        x.MovMem16FromReg16(R9, mem + 2, RAX);
                        retZero();
                        return;
                    }
                case CORE0_ENDX + 2:
                case CORE1_ENDX + 2:
                    x.MovMem16Imm16(R9, mem, 0);
                    retZero();
                    return;

                case CORE0_TRANSFER_FIFO:
                case CORE1_TRANSFER_FIFO:
                    {
                        int tsa = core == 0 ? CORE0_TRANSFER_ADDR : CORE1_TRANSFER_ADDR;
                        x.MovMem32(R11, CScratch, RDX);                  // the value
                        x.Movzx32FromMem16(RCX, R9, tsa);
                        x.Shl32Imm(RCX, 16);
                        x.Movzx32FromMem16(RAX, R9, tsa + 2);
                        x.Or32RegReg(RCX, RAX);
                        x.And32Imm(RCX, 0xFFFFF);
                        x.Push(RCX);
                        x.Push(RCX);
                        call("checkIrqAddress");
                        x.Pop(RCX);
                        x.Pop(RCX);
                        x.Mov64(RDX, R11, CRam);
                        x.MovReg32Reg32(RAX, RCX);
                        x.Add32RegReg(RAX, RAX);
                        x.And32Imm(RAX, 0x1FFFFF);
                        x.Add64RegReg(RDX, RAX);
                        x.Mov32(RAX, R11, CScratch);
                        x.MovMem16FromReg16(RDX, 0, RAX);
                        x.Add32Imm(RCX, 1);
                        x.And32Imm(RCX, 0xFFFFF);
                        x.MovReg32Reg32(RDX, RCX);
                        x.Shr32Imm(RDX, 16);
                        x.MovMem16FromReg16(R9, tsa, RDX);
                        x.MovMem16FromReg16(R9, tsa + 2, RCX);
                        retZero();
                        return;
                    }

                case CORE0_ATTR:
                case CORE1_ATTR:
                    {
                        int status = core == 0 ? CORE0_STATUS : CORE1_STATUS;
                        x.Movzx32FromMem16(R8, R9, mem);                 // old
                        x.Mov64(RCX, R11, CCores);
                        x.Xor32RegReg(RAX, RAX);
                        x.Test32Imm(RDX, 0x80);
                        int noFx = x.JzRel32Placeholder();
                        x.MovReg32Imm32(RAX, 1);
                        x.PatchRel32(noFx, x.Position);
                        x.MovMem32(RCX, coreBase + CoreOff(nameof(Spu2CoreState.FxEnable)), RAX);
                        x.MovReg32Reg32(RAX, RDX);
                        x.Shr32Imm(RAX, 8);
                        x.And32Imm(RAX, 0x3F);
                        x.MovMem32(RCX, coreBase + CoreOff(nameof(Spu2CoreState.NoiseClock)), RAX);
                        // IRQ enable dropped: the core's IRQINFO bit, IrqPending and pending DMA IRQ cleared.
                        x.Test32Imm(R8, 0x40);
                        int keep = x.JzRel32Placeholder();
                        x.Test32Imm(RDX, 0x40);
                        int keep2 = x.JnzRel32Placeholder();
                        x.Mov32(RAX, R10, RtOff(nameof(Spu2RuntimeState.SpdifIrq)));
                        x.And32Imm(RAX, ~(core == 0 ? 4 : 8));
                        x.MovMem32(R10, RtOff(nameof(Spu2RuntimeState.SpdifIrq)), RAX);
                        x.MovMem16FromReg16(R9, SPU2_IRQINFO, RAX);
                        x.MovMem32Imm32(RCX, coreBase + CoreOff(nameof(Spu2CoreState.IrqPending)), 0);
                        x.AndMem32Imm32(R10, RtOff(nameof(Spu2RuntimeState.AdmaFlags)),
                            ~(int)(core == 0 ? Spu2RuntimeState.DmaIrqPending0 : Spu2RuntimeState.DmaIrqPending1));
                        x.PatchRel32(keep, x.Position);
                        x.PatchRel32(keep2, x.Position);
                        store(mem);
                        // UpdateStatxOnAttrWrite.
                        x.Movzx32FromMem16(RAX, R9, status);
                        x.Test32Imm(RDX, 0x30);
                        int newDma = x.JnzRel32Placeholder();
                        x.Test32Imm(RAX, 0x400);
                        int done = x.JnzRel32Placeholder();
                        x.And32Imm(RAX, ~0x80);
                        int write = x.JmpRel32Placeholder();
                        x.PatchRel32(newDma, x.Position);
                        x.Test32Imm(R8, 0x30);
                        int done2 = x.JnzRel32Placeholder();
                        x.Or32Imm(RAX, 0x80);
                        x.PatchRel32(write, x.Position);
                        x.MovMem16FromReg16(R9, status, RAX);
                        x.PatchRel32(done, x.Position);
                        x.PatchRel32(done2, x.Position);
                        retZero();
                        return;
                    }

                case CORE0_PMON: case CORE0_PMON + 2: case CORE1_PMON: case CORE1_PMON + 2:
                case CORE0_NON: case CORE0_NON + 2: case CORE1_NON: case CORE1_NON + 2:
                    {
                        bool pmon = (mem & 0x3FF) < CORE0_NON;
                        bool high = (mem & 2) != 0;
                        int flag = pmon ? Spu2VoiceState.FlagModulated : Spu2VoiceState.FlagNoise;
                        store(mem);
                        x.Mov64(RCX, R11, CVoices);
                        int start = high ? 16 : 0, end = high ? 24 : 16;
                        for (int v = start; v < end; v++)
                        {
                            int flags = VoiceState(core, v) + VoiceOff(nameof(Spu2VoiceState.Flags));
                            if (pmon && v == 0)
                            {
                                x.AndMem32Imm32(RCX, flags, ~flag);
                                continue;
                            }
                            x.Test32Imm(RDX, 1 << (v - start));
                            int clear = x.JzRel32Placeholder();
                            x.OrMem32Imm32(RCX, flags, flag);
                            int next = x.JmpRel32Placeholder();
                            x.PatchRel32(clear, x.Position);
                            x.AndMem32Imm32(RCX, flags, ~flag);
                            x.PatchRel32(next, x.Position);
                        }
                        retZero();
                        return;
                    }

                case CORE0_VMIXL: case CORE0_VMIXL + 2: case CORE1_VMIXL: case CORE1_VMIXL + 2:
                case CORE0_VMIXR: case CORE0_VMIXR + 2: case CORE1_VMIXR: case CORE1_VMIXR + 2:
                case CORE0_VMIXEL: case CORE0_VMIXEL + 2: case CORE1_VMIXEL: case CORE1_VMIXEL + 2:
                case CORE0_VMIXER: case CORE0_VMIXER + 2: case CORE1_VMIXER: case CORE1_VMIXER + 2:
                    {
                        int reg = (mem & 0x3FF) & ~2;
                        string gate = reg == CORE0_VMIXL ? nameof(Spu2CoreState.VoiceDryL)
                            : reg == CORE0_VMIXR ? nameof(Spu2CoreState.VoiceDryR)
                            : reg == CORE0_VMIXEL ? nameof(Spu2CoreState.VoiceWetL) : nameof(Spu2CoreState.VoiceWetR);
                        int g = coreBase + CoreOff(gate);
                        store(mem);
                        x.Mov64(RCX, R11, CCores);
                        x.Mov32(RAX, RCX, g);
                        if ((mem & 2) == 0)
                        {
                            x.And32Imm(RAX, unchecked((int)0xFFFF0000u));
                            x.Or32RegReg(RAX, RDX);
                        }
                        else
                        {
                            x.And32Imm(RAX, 0xFFFF);
                            x.MovReg32Reg32(R8, RDX);
                            x.And32Imm(R8, 0xFF);
                            x.Shl32Imm(R8, 16);
                            x.Or32RegReg(RAX, R8);
                        }
                        x.MovMem32(RCX, g, RAX);
                        retZero();
                        return;
                    }

                case CORE0_MMIX:
                case CORE1_MMIX:
                    {
                        // WriteMmix: the twelve gates from the masked value.
                        (int src, int gate)[] map =
                        {
                            (0x001, 11), (0x002, 10), (0x004, 5), (0x008, 4), (0x010, 7), (0x020, 6),
                            (0x040, 1), (0x080, 0), (0x100, 9), (0x200, 8), (0x400, 3), (0x800, 2)
                        };
                        int maskValue = core == 0 ? 0x0FF0 : 0x0FFF;
                        x.Xor32RegReg(RAX, RAX);
                        foreach (var (src, gate) in map)
                        {
                            if ((src & maskValue) == 0)
                                continue;
                            x.Test32Imm(RDX, src);
                            int skip = x.JzRel32Placeholder();
                            x.Or32Imm(RAX, 1 << gate);
                            x.PatchRel32(skip, x.Position);
                        }
                        x.Mov64(RCX, R11, CCores);
                        x.MovMem32(RCX, coreBase + CoreOff(nameof(Spu2CoreState.MixGates)), RAX);
                        store(mem);
                        retZero();
                        return;
                    }

                case CORE0_KEY_ON: case CORE0_KEY_ON + 2: case CORE1_KEY_ON: case CORE1_KEY_ON + 2:
                case CORE0_KEY_OFF: case CORE0_KEY_OFF + 2: case CORE1_KEY_OFF: case CORE1_KEY_OFF + 2:
                    {
                        bool off = (mem & 0x3FF) >= CORE0_KEY_OFF;
                        string f = off ? (core == 0 ? nameof(Spu2RuntimeState.KeyOff0) : nameof(Spu2RuntimeState.KeyOff1))
                                       : (core == 0 ? nameof(Spu2RuntimeState.KeyOn0) : nameof(Spu2RuntimeState.KeyOn1));
                        if ((mem & 2) == 0)
                            x.MovMem16FromReg16(R10, RtOff(f), RDX);
                        else
                        {
                            x.And32Imm(RDX, 0xFF);
                            x.MovMem16FromReg16(R10, RtOff(f) + 2, RDX);
                        }
                        retZero();
                        return;
                    }

                case CORE0_AUTODMA_STAT:
                case CORE1_AUTODMA_STAT:
                    {
                        x.Cmp32Imm(RDX, 0x7FFF);
                        int notPsx = x.JnzRel32Placeholder();
                        call("psxAdmas");
                        retZero();
                        x.PatchRel32(notPsx, x.Position);
                        store(mem);
                        x.Test32Imm(RDX, 3);
                        int stays = x.JnzRel32Placeholder();
                        x.Mov32(RAX, R10, RtOff(nameof(Spu2RuntimeState.AdmaFlags)));
                        x.Test32Imm(RAX, (int)(core == 0 ? Spu2RuntimeState.AdmaInProgress0 : Spu2RuntimeState.AdmaInProgress1));
                        int idle = x.JzRel32Placeholder();
                        call("killAdma" + core);
                        x.PatchRel32(stays, x.Position);
                        x.PatchRel32(idle, x.Position);
                        retZero();
                        return;
                    }

                case SPU2_IRQINFO:
                    x.MovMem32(R10, RtOff(nameof(Spu2RuntimeState.SpdifIrq)), RDX);
                    store(mem);
                    call("spdifMode");
                    retZero();
                    return;

                case SPDIF_OUT:
                case SPDIF_MODE:
                case SPDIF_MEDIA:
                case SPDIF_PROTECT:
                    {
                        string f = mem == SPDIF_OUT ? nameof(Spu2RuntimeState.SpdifOut)
                            : mem == SPDIF_MODE ? nameof(Spu2RuntimeState.SpdifMode)
                            : mem == SPDIF_MEDIA ? nameof(Spu2RuntimeState.SpdifMedia) : nameof(Spu2RuntimeState.SpdifProtect);
                        x.MovMem16FromReg16(R10, RtOff(f), RDX);
                        store(mem);
                        call("spdifMode");
                        retZero();
                        return;
                    }
            }

            // TryWriteVoiceVolumeRegister: VOLL / VOLR and their sweep.
            int voiceOffset = mem < CORE0_PMON ? mem : mem >= 0x400 && mem < 0x400 + 24 * 0x10 ? mem - 0x400 : -1;
            if (voiceOffset >= 0 && (voiceOffset >> 4) < 24 && ((voiceOffset & 0xF) == 0 || (voiceOffset & 0xF) == 2))
            {
                bool right = (voiceOffset & 0xF) == 2;
                int vs = VoiceState(core, voiceOffset >> 4);
                store(mem);
                x.Mov64(RCX, R11, CVoices);
                x.MovMem16FromReg16(RCX, vs + VoiceOff(right ? nameof(Spu2VoiceState.VolRReg) : nameof(Spu2VoiceState.VolLReg)), RDX);
                x.MovMem32Imm32(RCX, vs + VoiceOff(right ? nameof(Spu2VoiceState.VolRCounter) : nameof(Spu2VoiceState.VolLCounter)), 0);
                x.Test32Imm(RDX, 0x8000);
                int sweep = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RAX, RDX);
                x.Shl32Imm(RAX, 1);
                x.Shl32Imm(RAX, 16);
                x.Sar32Imm(RAX, 16);
                x.MovMem32(RCX, vs + VoiceOff(right ? nameof(Spu2VoiceState.VolRValue) : nameof(Spu2VoiceState.VolLValue)), RAX);
                x.PatchRel32(sweep, x.Position);
                retZero();
                return;
            }

            // WriteVoiceAddressRegister: SSA / LSAX / NAX with their masks; a loop-address
            // write puts the voice in loop mode.
            int addrBase = mem >= CORE0_ADDR_BASE && mem < CORE0_ADDR_BASE + 24 * 0x0C ? CORE0_ADDR_BASE
                : mem >= CORE1_ADDR_BASE && mem < CORE1_ADDR_BASE + 24 * 0x0C ? CORE1_ADDR_BASE : -1;
            if (addrBase >= 0)
            {
                int c = addrBase == CORE1_ADDR_BASE ? 1 : 0;
                int voice = (mem - addrBase) / 0x0C, field = (mem - addrBase) % 0x0C;
                if (field == 0x00 || field == 0x04 || field == 0x08)
                    x.And32Imm(RDX, 0x000F);
                else if (field == 0x02 || field == 0x06 || field == 0x0A)
                    x.And32Imm(RDX, 0xFFF8);
                if (field == 0x0A)
                    x.Or32Imm(RDX, 0x0001);
                if (field == 0x04 || field == 0x06)
                {
                    x.Mov64(RCX, R11, CVoices);
                    x.OrMem32Imm32(RCX, VoiceState(c, voice) + VoiceOff(nameof(Spu2VoiceState.Flags)), Spu2VoiceState.FlagLoopMode);
                }
                store(mem);
                retZero();
                return;
            }

            store(mem);
            retZero();
        }

        // uint Advance(int cycles): the emitted advance, then its SPU IRQ events delivered
        // here (SetSpu2Irq) and, for a DMA completion, the pending DMA IRQs published; the
        // completion events are returned for the IOP DMAC's completion scheduling.
        private static void BuildAdvanceEntry()
        {
            var x = new X64Emitter();
            x.SubRspImm32(0x28);
            x.RecordUnwindStackAllocation(0x28);
            x.MovReg64Imm64(RAX, (long)RegCtx);
            x.Mov64(RAX, RAX, CSlabAdvance);
            x.CallReg(RAX);
            x.MovReg64Imm64(R11, (long)RegCtx);
            x.Mov64(R9, R11, CRegs);
            x.Mov64(R10, R11, CRuntime);
            int events = RtOff(nameof(Spu2RuntimeState.EventFlags));
            // The events the advance returned, taken out of the event word.
            x.MovMem32(R11, CScratch, RAX);
            x.Not32(RAX);
            x.And32(RAX, R10, events);
            x.MovMem32(R10, events, RAX);
            // Delivered in the managed order: core 0, core 1, then the pending DMA IRQs.
            x.TestMem8Imm8(R11, CScratch, (byte)Spu2RuntimeState.EventSpuIrq0);
            int no0 = x.JzRel32Placeholder();
            EmitCallIrq(x, 0);
            x.PatchRel32(no0, x.Position);
            x.TestMem8Imm8(R11, CScratch, (byte)Spu2RuntimeState.EventSpuIrq1);
            int no1 = x.JzRel32Placeholder();
            EmitCallIrq(x, 1);
            x.PatchRel32(no1, x.Position);
            x.TestMem8Imm8(R11, CScratch, (byte)(Spu2RuntimeState.EventDma4Complete | Spu2RuntimeState.EventDma7Complete));
            int noDma = x.JzRel32Placeholder();
            int admaFlags = RtOff(nameof(Spu2RuntimeState.AdmaFlags));
            for (int c = 0; c < 2; c++)
            {
                uint pending = c == 0 ? Spu2RuntimeState.DmaIrqPending0 : Spu2RuntimeState.DmaIrqPending1;
                x.TestMem8Imm8(R10, admaFlags, (byte)pending);
                int none = x.JzRel32Placeholder();
                x.AndMem32Imm32(R10, admaFlags, ~(int)pending);
                EmitCallIrq(x, c);
                x.PatchRel32(none, x.Position);
            }
            x.PatchRel32(noDma, x.Position);
            x.Mov32(RAX, R11, CScratch);
            x.And32Imm(RAX, (int)(Spu2RuntimeState.EventDma4Complete | Spu2RuntimeState.EventDma7Complete));
            x.AddRspImm32(0x28);
            x.Ret();
            IntPtr code = JITx86ExecutableMemory.Allocate(x, x.Code.Count);
            JITx86ExecutableMemory.NameRegionLabels(code, "SPU2 advance", new[] { "advance" }, new[] { 0 });
            AdvanceFullX86 = (delegate* unmanaged[SuppressGCTransition]<int, uint>)code;
        }

        // A call to the register module's SetSpu2Irq(core) (absolute: it lives in the other
        // buffer). R9/R10/R11 stay loaded across it.
        private static void EmitCallIrq(X64Emitter x, int core)
        {
            x.MovReg64Imm64(RAX, irqEntry[core]);
            x.CallReg(RAX);
        }

        private static readonly long[] irqEntry = new long[2];
    }
}
