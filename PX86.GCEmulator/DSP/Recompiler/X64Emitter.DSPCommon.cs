using System;
using System.Collections.Generic;
using O = PX86.DSP16.OpIndexes;
using E = PX86.DSP16.ExtensionOpIndexes;

namespace PX86.GCEmulator.DSP
{
    public sealed unsafe partial class X64DspEmitter
    {
        // DSP register operands are resolved ONCE at block compilation. Every
        // guest register access generated below is an x64 register/memory op.
        private static int Register(uint index) => checked((int)index) & 31;
        private void GuestRead(int dst, int number, bool signed = false) => LoadReg16(dst, number, signed);
        private void GuestWrite(int number, int src) => StoreReg16(number, src);
        // SR mode bits only (AM/SXM/SU): never needs a pending status.
        private void ReadSRMode(int dst)
        {
            bool saved = inStatusCore;
            inStatusCore = true;
            LoadReg16(dst, DSP.SR);
            inStatusCore = saved;
        }
        private void GuestWriteImmediate(int number, int value) => Store16Imm(12, number * 2, value);
        private void Error(int code)
        {
            Store32Imm(3, JITx86_DSP.OffsetError, code);
            EmitNativeLink();
        }

        // R14 holds the pinned DSP data RAM (dataMap[0].mem16, the same value
        // every data-RAM access read from the map before). The chain loads it
        // at entry and after its host callbacks; so does every block callback.
        private void ReloadDataRamBase()
        {
            Load64(14, 3, JITx86_DSP.OffsetDataMap);
            Load64(14, 14, 12);
        }

        // Decode the data-page index into the existing pinned 32-byte MapEntry.
        // Input: EAX = 16-bit DSP data address. Output: R10 = MapEntry*.
        // Clobbers ECX only. No interpreter/map-resolver trampoline.
        private void SelectDSPDataPage(bool instruction)
        {
            Mov32(1, 0);
            ShrImm(1, 8);
            ShlImm(1, 5);
            if (instruction) Load64(10, 3, JITx86_DSP.OffsetInstructionMap);
            else Load64(10, 3, JITx86_DSP.OffsetDataMap);
            Add64(10, 1);
            Load64(11, 10, 12); // mem16
            Test64(11);
            int mapped = Jcc(5);
            Error(DSP.HardwareUnavailable);
            Patch(mapped, Length);
        }

        // Slow data/hardware accesses are outlined ONCE per native head. Normal
        // DSP data-RAM reads/writes execute one address check and a direct
        // pointer access, with no call, shared dispatcher or skip jump.
        private readonly List<(int Jump, int Continuation)> coldDataReads = new();
        private readonly List<(int Jump, int Continuation)> coldDataWrites = new();

        // Input: EAX address. Result: EAX=value, zero-extended to 16 bits.
        private void ReadDSPWord(bool instruction = false, bool addressAlreadyMasked = false)
        {
            if (!addressAlreadyMasked) AndImm(0, 0xFFFF);
            if (!instruction)
            {
                CmpImm(0, 0x1000);
                int cold = Jcc(3); // JAE: DROM, MMIO or invalid mapping
                Load16Indexed(0, 14, 0, 1);                      // data RAM (R14)
                coldDataReads.Add((cold, Length));
                return;
            }
            // Instruction-bus reads use the independent IRAM/IROM map. This
            // path is rare relative to data RAM and preserves its full width
            // and hardware-validation logic without a second interpreter.
            SelectDSPDataPage(true);
            Load32(2, 10, 28); AndImm(2, 0xFFFF); // ramType (int16)
            CmpImm(2, 1);
            int normal = Jcc(5);
            Mov32(1, 0);
            Mov64Imm(0, (long)(delegate* unmanaged[Cdecl]<ushort, long>)&JITx86_DSP.ReadHardware);
            CallReg(0);
            ReloadDataRamBase();
            Mov64(2, 0);
            ShrImm(2, 32, true);
            Test32(2, 2);
            int good = Jcc(4);
            Store32(3, JITx86_DSP.OffsetError, 2);
            EmitNativeLink();
            Patch(good, Length);
            AndImm(0, 0xFFFF);
            int done = Jmp();
            Patch(normal, Length);
            Load32(2, 10, 0);
            Sub32(0, 2);
            ShlImm(0, 1);
            Add64(11, 0);
            Load16(0, 11, 0);
            Patch(done, Length);
        }

        // Input: EAX=address, EDX=value. Retains the exact guest side effects
        // of the existing hardware bus and DROM permissions on the cold path.
        private void WriteDSPWord(bool addressAlreadyMasked = false)
        {
            if (!addressAlreadyMasked) AndImm(0, 0xFFFF);
            CmpImm(0, 0x1000);
            int cold = Jcc(3);
            Store16Indexed(14, 0, 1, 2);                         // data RAM (R14)
            coldDataWrites.Add((cold, Length));
        }

        private void EmitColdDSPRead()
        {
            SelectDSPDataPage(false);
            Load32(2, 10, 28); AndImm(2, 0xFFFF); // ramType (int16)
            CmpImm(2, 1);
            int normal = Jcc(5);
            // Only MMIO can introduce a new asynchronous DSP boundary event.
            // The native instruction following a memory access checks this flag
            // before entering the full interrupt/invalidation observer.
            // The mailbox words other than CMBL are plain register reads with
            // no side effect (TLB.HW_Read_DSP): read them here instead of
            // through the host callback. Only the CPU changes them, never while
            // the DSP runs, so they cannot create a DSP boundary event either:
            // the following instruction continues in the head.
            List<int> mailbox = new();
            foreach (var (address, word, high) in new (int, int, bool)[]
            {
                (0xFFFE, HWController.DSPInterface.MAIL_TO_DSP, true),
                (0xFFFC, HWController.DSPInterface.MAIL_TO_CPU, true),
                (0xFFFD, HWController.DSPInterface.MAIL_TO_CPU, false)
            })
            {
                CmpImm(0, address);
                int other = Jcc(5);
                Load64(11, 3, JITx86_DSP.OffsetHWRegisters);
                Load32(0, 11, word * 4);
                if (high) ShrImm(0, 16);
                mailbox.Add(Jmp());
                Patch(other, Length);
            }
            // The read callback marks actual pending accelerator exceptions.
            // Register reads and ordinary samples stay in the current head.
            Mov32(1, 0);
            Mov64Imm(0, (long)(delegate* unmanaged[Cdecl]<ushort, long>)&JITx86_DSP.ReadHardware);
            CallReg(0);
            ReloadDataRamBase();
            Mov64(2, 0);
            ShrImm(2, 32, true);
            Test32(2, 2);
            int good = Jcc(4);
            Store32(3, JITx86_DSP.OffsetError, 2);
            EmitNativeLink();
            Patch(good, Length);
            foreach (int jump in mailbox) Patch(jump, Length);
            AndImm(0, 0xFFFF);
            int done = Jmp();
            Patch(normal, Length);
            Load32(2, 10, 0);
            Sub32(0, 2);
            ShlImm(0, 1);
            Add64(11, 0);
            Load16(0, 11, 0);
            Patch(done, Length);
            Load64(11, 3, JITx86_DSP.OffsetColdContinuation);
            JmpReg(11);
        }

        private void EmitColdDSPWrite()
        {
            SelectDSPDataPage(false);
            Load32(8, 10, 28); AndImm(8, 0xFFFF); // ramType (int16)
            CmpImm(8, 1);
            int normal = Jcc(5);
            // Only MMIO can introduce a new asynchronous DSP boundary event.
            // The native instruction following a memory access checks this flag
            // before entering the full interrupt/invalidation observer.
            Store8Imm(3, JITx86_DSP.OffsetMemoryHardwareEvent, 1);
            Mov32(1, 0);
            Mov64Imm(0, (long)(delegate* unmanaged[Cdecl]<ushort, ushort, int>)&JITx86_DSP.WriteHardware);
            CallReg(0);
            ReloadDataRamBase();
            Test32(0, 0);
            int good = Jcc(4);
            Store32(3, JITx86_DSP.OffsetError, 0);
            EmitNativeLink();
            Patch(good, Length);
            int done = Jmp();
            Patch(normal, Length);
            Load32(8, 10, 24);
            TestImm(8, 4);
            int readOnly = Jcc(5);
            Load32(8, 10, 0);
            Sub32(0, 8);
            ShlImm(0, 1);
            Add64(11, 0);
            Store16(11, 0, 2);
            Patch(readOnly, Length);
            Patch(done, Length);
            Load64(11, 3, JITx86_DSP.OffsetColdContinuation);
            JmpReg(11);
        }

        // JAE from the ordinary data-RAM access targets an out-of-line shim.
        // The shim obtains the exact continuation using RIP-relative LEA,
        // then jumps to the shared full map/MMIO sequence without pushing a
        // second stack frame. An error can therefore link out normally.
        internal void FinalizeColdDSPMemory()
        {
            // Each slow edge: R11 = its continuation, then the shared full
            // map/MMIO sequence at the start of the DSP code arena.
            foreach ((int jump, int continuation) in coldDataReads) EmitColdShim(jump, continuation, JITx86_DSP.ColdReadHandler);
            foreach ((int jump, int continuation) in coldDataWrites) EmitColdShim(jump, continuation, JITx86_DSP.ColdWriteHandler);
            coldDataReads.Clear(); coldDataWrites.Clear();
        }
        private void EmitColdShim(int jump, int continuation, nint handler)
        {
            Patch(jump, Length);
            Bytes(0x4C, 0x8D, 0x1D); // LEA R11, [RIP+disp32]
            int displacement = Length;
            Dword(0);
            Patch(displacement, continuation);
            Mov64Imm(10, (long)handler);
            JmpReg(10);
        }
        // Shared handlers (emitted once into the arena): R11 = continuation.
        internal byte[] EmitSharedColdHandlers(out int readOffset, out int writeOffset)
        {
            readOffset = Length;
            Store64(3, JITx86_DSP.OffsetColdContinuation, 11);
            EmitColdDSPRead();
            writeOffset = Length;
            Store64(3, JITx86_DSP.OffsetColdContinuation, 11);
            EmitColdDSPWrite();
            // Error exits link to the chain.
            int linkEntry = Length;
            foreach (int fixup in nativeLinkFixups) Patch(fixup, linkEntry);
            nativeLinkFixups.Clear();
            Mov64Imm(0, (long)JITx86_DSP.ChainLink);
            JmpReg(0);
            return Code.ToArray();
        }

        // Fault-only branches from stack operations go to one native exit
        // emitted at the end of this head. There are no additional host
        // calls, and successful push/pop uses exactly one bounds branch.
        private readonly List<int> stackFaultBranches = new();
        internal void EmitSharedStackFault()
        {
            if (stackFaultBranches.Count == 0) return;
            int target = Length;
            foreach (int branch in stackFaultBranches) Patch(branch, target);
            stackFaultBranches.Clear();
            Store32Imm(3, JITx86_DSP.OffsetError, DSP.StackFault);
            EmitNativeLink();
        }

        // DSP architectural stack 0 has 8 entries, stacks 1..3 have 4.
        // Input EAX = value for Push; Pop produces EAX. R8-R11 scratch.
        private void PushDSPStack(int stack)
        {
            Load64(8, 3, JITx86_DSP.OffsetStackDepth);
            Load8(9, 8, stack);
            CmpImm(9, stack == 0 ? 8 : 4);
            stackFaultBranches.Add(Jcc(3)); // JAE: full stack, cold fault
            Store16Indexed(5, 9, 1, 0, stack * 16);
            AddImm(9, 1);
            Store8(8, stack, 9);
        }
        // LOOP/BLOOP validate all three depths before writing any stack.
        // Store each word at the ORIGINAL depth; after all three successful
        // stores the caller advances depth bytes 0,2,3 in a single native
        // 32-bit add. No callback can observe an intermediate stack depth.
        private void StoreDSPValidatedLoopStack(int stack)
        {
            Load8(9, 8, stack);
            Store16Indexed(5, 9, 1, 0, stack * 16);
        }
        private void PopDSPStack(int stack)
        {
            Load64(8, 3, JITx86_DSP.OffsetStackDepth);
            Load8(9, 8, stack);
            Test32(9, 9);
            stackFaultBranches.Add(Jcc(4)); // JE: empty stack, cold fault
            SubImm(9, 1);
            Store8(8, stack, 9);
            // Same byte-for-byte stack index as before, folded into SIB.
            Load16Indexed(0, 5, 9, 1, stack * 16);
        }

        // Extension results are held in the chain-state staging bus. The
        // native primary operation reads the unmodified guest registers;
        // EmitParallelCommit resolves any shared destination with bitwise OR.
        private void StageDSPWrite(int slot, int register, int source)
        {
            if (!packedExtensionWrites)
            {
                // The compiled commit already knows the destination, so
                // store only the 16-bit bus value. No runtime register-ID
                // packing, indexing or count dispatch is required.
                Store16(3, JITx86_DSP.OffsetExtWrites + slot * 4, source);
                return;
            }
            Mov32(11, source);
            AndImm(11, 0xFFFF);
            OrImm(11, register << 16);
            Store32(3, JITx86_DSP.OffsetExtWrites + slot * 4, 11);
        }
        private void StageDSPWriteImmediate(int slot, int register, int value)
        {
            if (!packedExtensionWrites && value == 0)
            {
                zeroExtensionSlots |= 1u << slot;
                return;
            }
            if (!packedExtensionWrites)
                Store16Imm(3, JITx86_DSP.OffsetExtWrites + slot * 4, value);
            else
                Store32Imm(3, JITx86_DSP.OffsetExtWrites + slot * 4,
                    (register << 16) | (value & 0xFFFF));
        }
        private void StageDSPCount(int count)
        {
            if (packedExtensionWrites) Store32Imm(3, JITx86_DSP.OffsetExtCount, count);
        }

        // PowerPC-style direct native integer sequence for DSP addressing:
        //   IR: AR+1, modulo WR; DR: AR+WR, modulo WR.
        // The original DSP interpreter uses the XOR boundary test below.
        // EAX is the resulting AR. Clobbers ECX,EDX,R8.
        private void CalculateDSPAddressNext(int ar, int kind, int stepReg = -1)
        {
            // WR = 0xFFFF: the modulo logic reduces to 16-bit AR+1, AR-1,
            // AR+IX, AR-IX (callers keep the low 16 bits of EAX).
            if (WrapKnown)
            {
                GuestRead(0, ar);
                if (kind == 0) AddImm(0, 1);
                else if (kind == 1) SubImm(0, 1);
                else
                {
                    GuestRead(2, stepReg);
                    if (kind == 2) Add32(0, 2); else Sub32(0, 2);
                }
                return;
            }
            // IR increment has a fixed +1 step. Emit its actual wrap
            // formula directly instead of building a step register and a
            // WR-derived mask which the old path overwrote before testing.
            // Old: result = (AR + 1) - (AR^(AR+1) >= 2*(WR|1)+1 ? WR+1 : 0).
            // (WR|1)<<1 == (WR<<1)|2, and "< that + 1" is "<= that".
            if (kind == 0)
            {
                GuestRead(0, ar);
                GuestRead(1, ar + 8);
                Bytes(0x44, 0x8D, 0x40, 0x01); // lea r8d,[rax+1]
                Xor32(8, 0);
                Bytes(0x44, 0x8D, 0x14, 0x09); // lea r10d,[rcx+rcx]
                OrImm(10, 2);
                AddImm(0, 1);
                Cmp32(8, 10);
                int noWrap = Jcc(6); // JBE
                AddImm(1, 1);
                Sub32(0, 1);
                Patch(noWrap, Length);
                return;
            }
            GuestRead(0, ar);
            GuestRead(1, ar + 8);
            if (kind == 1) Mov32(2, 1);
            else GuestRead(2, stepReg, true);
            Mov32(8, 0); // original AR
            if (kind == 3) Sub32(0, 2);
            else Add32(0, 2);
            Xor32(8, 0);
            if (kind >= 2)
            {
                if (kind == 3)
                {
                    Mov32(10, 2); Not32(10); Xor32(8, 10);
                }
                else Xor32(8, 2);
            }
            Mov32(9, 1);
            OrImm(9, 1); ShlImm(9, 1);
            And32(8, 9);
            Mov32(9, 1); AddImm(9, 1); // wrap + 1
            if (kind >= 2)
            {
                Test32(2, 2);
                int negative = Jcc(8); // JS
                if (kind == 3)
                {
                    int reverse = Jmp();
                    int forwards = Length;
                    Patch(negative, forwards);
                    CmpImm(2, short.MinValue);
                    int min = Jcc(4);
                    EmitDSPWrapForward();
                    int done = Jmp();
                    Patch(min, Length); Patch(reverse, Length);
                    EmitDSPWrapReverse();
                    Patch(done, Length);
                    return;
                }
                EmitDSPWrapForward();
                int end = Jmp();
                Patch(negative, Length);
                EmitDSPWrapReverse();
                Patch(end, Length);
                return;
            }
            EmitDSPWrapForward();
        }
        private void EmitDSPWrapForward()
        {
            Cmp32(8, 9);
            int noWrap = Jcc(2);
            Sub32(0, 9);
            Patch(noWrap, Length);
        }
        private void EmitDSPWrapReverse()
        {
            Mov32(10, 0); Add32(10, 9);
            Xor32(10, 0); And32(10, 8);
            Cmp32(10, 9);
            int noWrap = Jcc(3);
            Add32(0, 9);
            Patch(noWrap, Length);
        }

    }
}
