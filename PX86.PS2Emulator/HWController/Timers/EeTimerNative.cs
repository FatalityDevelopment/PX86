using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  The EE timers 0-3, as native code: register reads and writes, the time advance
    //  (the slice advance with its held-back cycles, the advance a register access does,
    //  the settle before a blanking edge or a save), the prescalers, compare / overflow
    //  events with their interrupts (IntcNative.Raise), H-blank counting, gates and the
    //  blanking edges. COUNT / MODE / COMP / HOLD live in the EE register file; the rest in
    //  State. EETimers only constructs, resets and save/loads this state and calls the
    //  entries.
    //
    //  Entries (Win64; internal calls only, plus IntcNative.Raise):
    //    uint Read(uint cls)               the register's word
    //    void Write(uint cls, uint value)  the whole word (a narrower store merged first)
    //    void AdvanceSlice(), Advance(), Settle(), HBlankStart(), HBlankEnd(),
    //    void VBlankStart(), VBlankEnd()
    //  cls = 0x20 + timer * 4 + register (COUNT 0, MODE 1, COMP 2, HOLD 3), as the TLB's EE
    //  register class tables carry it.
    // ======================================================================================
    internal static unsafe class EeTimerNative
    {
        [StructLayout(LayoutKind.Explicit)]
        internal struct State
        {
            [FieldOffset(0x00)] public uint Ready;
            [FieldOffset(0x04)] public uint Deferred;
            [FieldOffset(0x08)] public uint DeferLimit;
            [FieldOffset(0x0C)] public uint LastCount;
            [FieldOffset(0x10)] public fixed uint Prescale[4];
            [FieldOffset(0x20)] public uint ActiveMask;
            [FieldOffset(0x24)] public byte HBlanking;
            [FieldOffset(0x25)] public byte VBlanking;
            [FieldOffset(0x28)] public ulong EeCount;       // uint*: the EE's COP0 COUNT
            [FieldOffset(0x30)] public uint ScratchTotal;
            [FieldOffset(0x34)] public uint ScratchValue;
            [FieldOffset(0x38)] public uint ScratchOrig;
            [FieldOffset(0x3C)] public uint ScratchWrite;
        }

        private const int NDeferred = 0x04, NLimit = 0x08, NLast = 0x0C, NPrescale = 0x10, NActive = 0x20,
            NHBlank = 0x24, NVBlank = 0x25, NEeCount = 0x28, NTotal = 0x30, NValue = 0x34, NOrig = 0x38, NWrite = 0x3C;

        private const int ModeGate = 0x4, ModeGateVBlank = 0x8, ModeZret = 0x40, ModeCue = 0x80,
            ModeCmpe = 0x100, ModeOvfe = 0x200, ModeEquf = 0x400, ModeOvff = 0x800;

        internal static readonly State* Ptr = (State*)NativeMemory.AllocZeroed((nuint)sizeof(State));

        internal static delegate* unmanaged[SuppressGCTransition]<uint, uint> Read;
        internal static delegate* unmanaged[SuppressGCTransition]<uint, uint, void> Write;
        internal static delegate* unmanaged[SuppressGCTransition]<void> AdvanceSlice;
        internal static delegate* unmanaged[SuppressGCTransition]<void> Advance;
        internal static delegate* unmanaged[SuppressGCTransition]<void> Settle;
        internal static delegate* unmanaged[SuppressGCTransition]<void> HBlankStart;
        internal static delegate* unmanaged[SuppressGCTransition]<void> HBlankEnd;
        internal static delegate* unmanaged[SuppressGCTransition]<void> VBlankStart;
        internal static delegate* unmanaged[SuppressGCTransition]<void> VBlankEnd;
        internal static long ReadEntry, WriteEntry;

        private static GCHandle regsPin;
        private static bool built;

        private static int Count(int t) => t * 0x800;
        private static int Mode(int t) => t * 0x800 + 0x10;
        private static int Comp(int t) => t * 0x800 + 0x20;
        private static int IrqBit(int t) => (int)Intc.IRQ.TIMER0 + t;

        internal static void Build()
        {
            if (built)
                return;
            built = true;
            IntcNative.Build();
            if (!regsPin.IsAllocated)
                regsPin = GCHandle.Alloc(PX86.PS2Emulator.Memory.RAM.HW_REGS, GCHandleType.Pinned);
            long regs = (long)regsPin.AddrOfPinnedObject();

            var x = new X64Emitter();
            var calls = new List<(int at, string target)>();
            var labels = new Dictionary<string, int>();
            void Call(string target)
            {
                x.U8(0xE8);
                calls.Add((x.Position, target));
                x.I32(0);
            }
            void Bases()
            {
                x.MovReg64Imm64(R10, (long)Ptr);
                x.MovReg64Imm64(R11, regs);
            }

            // ---------------- subroutines (R10 = State, R11 = registers) ----------------
            // AdvanceActive(ScratchTotal) over the counting timers.
            labels["advanceActive"] = x.Position;
            for (int t = 0; t < 4; t++)
            {
                x.TestMem8Imm8(R10, NActive, (byte)(1 << t));
                int skip = x.JzRel32Placeholder();
                EmitAdvanceTimer(x, t);
                x.PatchRel32(skip, x.Position);
            }
            x.Ret();

            labels["deferLimit"] = x.Position;
            EmitDeferLimit(x);

            labels["advance"] = x.Position;
            EmitTakeCycles(x);
            x.Mov32(RAX, R10, NDeferred);
            x.Add32RegReg(RAX, RCX);
            x.MovMem32Imm32(R10, NDeferred, 0);
            x.MovMem32Imm32(R10, NLimit, 0);
            var advanceDone = new List<int>();
            x.Test32RegReg(RAX, RAX); advanceDone.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R10, NActive, 0); advanceDone.Add(x.JeRel32Placeholder());
            x.MovMem32(R10, NTotal, RAX);
            Call("advanceActive");
            foreach (int j in advanceDone) x.PatchRel32(j, x.Position);
            x.Ret();

            labels["settle"] = x.Position;
            x.Mov32(RAX, R10, NDeferred);
            x.MovMem32Imm32(R10, NDeferred, 0);
            x.MovMem32Imm32(R10, NLimit, 0);
            var settleDone = new List<int>();
            x.Test32RegReg(RAX, RAX); settleDone.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R10, NActive, 0); settleDone.Add(x.JeRel32Placeholder());
            x.MovMem32(R10, NTotal, RAX);
            Call("advanceActive");
            foreach (int j in settleDone) x.PatchRel32(j, x.Position);
            x.Ret();

            // ---------------- entries ----------------
            int eAdvanceSlice = x.Position;
            Bases();
            EmitTakeCycles(x);
            var sliceDone = new List<int>();
            x.Test32RegReg(RCX, RCX); sliceDone.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R10, NActive, 0); sliceDone.Add(x.JeRel32Placeholder());
            x.Mov32(RAX, R10, NDeferred);
            x.Add32RegReg(RAX, RCX);
            x.Cmp32(RAX, R10, NLimit);
            int tick = x.JaeRel32Placeholder();
            x.MovMem32(R10, NDeferred, RAX);
            x.Ret();
            x.PatchRel32(tick, x.Position);
            x.MovMem32Imm32(R10, NDeferred, 0);
            x.MovMem32(R10, NTotal, RAX);
            Call("advanceActive");
            Call("deferLimit");
            x.MovMem32(R10, NLimit, RAX);
            foreach (int j in sliceDone) x.PatchRel32(j, x.Position);
            x.Ret();

            int eAdvance = x.Position;
            Bases();
            Call("advance");
            x.Ret();

            int eSettle = x.Position;
            Bases();
            Call("settle");
            x.Ret();

            int eHBlankStart = x.Position;
            Bases();
            Call("settle");
            for (int t = 0; t < 4; t++)
            {
                x.TestMem8Imm8(R10, NActive, (byte)(1 << t));
                int skip = x.JzRel32Placeholder();
                EmitAdvanceHBlank(x, t);
                x.PatchRel32(skip, x.Position);
            }
            x.MovMem8Imm8(R10, NHBlank, 1);
            for (int t = 0; t < 4; t++)
                EmitGate(x, t, vblank: false, start: true);
            x.Ret();

            int eHBlankEnd = x.Position;
            Bases();
            Call("settle");
            x.MovMem8Imm8(R10, NHBlank, 0);
            for (int t = 0; t < 4; t++)
                EmitGate(x, t, vblank: false, start: false);
            x.Ret();

            int eVBlankStart = x.Position;
            Bases();
            Call("settle");
            x.MovMem8Imm8(R10, NVBlank, 1);
            for (int t = 0; t < 4; t++)
                EmitGate(x, t, vblank: true, start: true);
            x.Ret();

            int eVBlankEnd = x.Position;
            Bases();
            Call("settle");
            x.MovMem8Imm8(R10, NVBlank, 0);
            for (int t = 0; t < 4; t++)
                EmitGate(x, t, vblank: true, start: false);
            x.Ret();

            long* readTable = (long*)NativeMemory.AllocZeroed(16 * 8);
            long* writeTable = (long*)NativeMemory.AllocZeroed(16 * 8);
            int eRead = x.Position;
            x.MovReg32Reg32(RAX, RCX);
            x.And32Imm(RAX, 0xF);
            x.MovReg64Imm64(RDX, (long)readTable);
            x.Mov64BaseIndexScale8Disp32(RAX, RDX, RAX, 0);
            x.JmpReg(RAX);
            int eWrite = x.Position;
            x.MovReg32Reg32(RAX, RCX);
            x.And32Imm(RAX, 0xF);
            x.MovReg64Imm64(R8, (long)writeTable);
            x.Mov64BaseIndexScale8Disp32(RAX, R8, RAX, 0);
            x.JmpReg(RAX);

            var readAt = new int[16];
            var writeAt = new int[16];
            for (int t = 0; t < 4; t++)
            {
                for (int reg = 0; reg < 4; reg++)
                {
                    readAt[t * 4 + reg] = x.Position;
                    Bases();
                    EmitRead(x, t, reg, Call);
                    writeAt[t * 4 + reg] = x.Position;
                    Bases();
                    EmitWrite(x, t, reg, Call);
                }
            }

            foreach (var (at, target) in calls)
                x.PatchRel32(at, labels[target]);

            IntPtr code = JITx86ExecutableMemory.Allocate(x, x.Code.Count);
            JITx86ExecutableMemory.NameRegionLabels(code, "EE timers",
                new[] { "slice", "advance", "settle", "read", "write", "hblank start", "hblank end", "vblank start", "vblank end" },
                new[] { eAdvanceSlice, eAdvance, eSettle, eRead, eWrite, eHBlankStart, eHBlankEnd, eVBlankStart, eVBlankEnd });
            long b = (long)code;
            for (int i = 0; i < 16; i++)
            {
                readTable[i] = b + readAt[i];
                writeTable[i] = b + writeAt[i];
            }
            AdvanceSlice = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eAdvanceSlice);
            Advance = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eAdvance);
            Settle = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eSettle);
            HBlankStart = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eHBlankStart);
            HBlankEnd = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eHBlankEnd);
            VBlankStart = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eVBlankStart);
            VBlankEnd = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eVBlankEnd);
            Read = (delegate* unmanaged[SuppressGCTransition]<uint, uint>)(b + eRead);
            Write = (delegate* unmanaged[SuppressGCTransition]<uint, uint, void>)(b + eWrite);
            ReadEntry = b + eRead;
            WriteEntry = b + eWrite;
        }

        // ECX = EE COUNT - LastCount, LastCount = COUNT.
        private static void EmitTakeCycles(X64Emitter x)
        {
            x.Mov64(RAX, R10, NEeCount);
            x.Mov32(RAX, RAX, 0);
            x.MovReg32Reg32(RCX, RAX);
            x.Sub32(RCX, R10, NLast);
            x.MovMem32(R10, NLast, RAX);
        }

        // CanCount with MODE in mode: falls through when timer t counts, otherwise jumps to
        // one of cannot. scratch clobbered.
        private static void EmitCanCount(X64Emitter x, int t, X64Reg mode, X64Reg scratch, List<int> cannot)
        {
            x.Test32Imm(mode, ModeCue);
            cannot.Add(x.JzRel32Placeholder());
            x.Test32Imm(mode, ModeGate);
            int can = x.JzRel32Placeholder();
            x.Test32Imm(mode, ModeGateVBlank);
            int vblankGate = x.JnzRel32Placeholder();
            x.MovReg32Reg32(scratch, mode);
            x.And32Imm(scratch, 3);
            x.Cmp32Imm(scratch, 3);
            cannot.Add(x.JeRel32Placeholder());                          // H-blank clock, H-blank gate
            x.Test32Imm(mode, 0x30);
            int can2 = x.JnzRel32Placeholder();                          // gate mode != 0
            x.CmpMem8Imm8(R10, NHBlank, 0);
            cannot.Add(x.JnzRel32Placeholder());
            int can3 = x.JmpRel32Placeholder();
            x.PatchRel32(vblankGate, x.Position);
            x.Test32Imm(mode, 0x30);
            int can4 = x.JnzRel32Placeholder();
            x.CmpMem8Imm8(R10, NVBlank, 0);
            cannot.Add(x.JnzRel32Placeholder());
            x.PatchRel32(can, x.Position);
            x.PatchRel32(can2, x.Position);
            x.PatchRel32(can3, x.Position);
            x.PatchRel32(can4, x.Position);
        }

        // SetTimerActive(t, CanCount()) for MODE in EAX. RCX clobbered.
        private static void EmitSetActive(X64Emitter x, int t)
        {
            var off = new List<int>();
            EmitCanCount(x, t, RAX, RCX, off);
            x.OrMem32Imm32(R10, NActive, 1 << t);
            int done = x.JmpRel32Placeholder();
            foreach (int j in off) x.PatchRel32(j, x.Position);
            x.AndMem32Imm32(R10, NActive, ~(1 << t));
            x.PatchRel32(done, x.Position);
        }

        // ECX = the prescaler shift (clock source 0/1/2 -> 1/5/9) for MODE in mode.
        private static void EmitShift(X64Emitter x, X64Reg mode)
        {
            x.MovReg32Reg32(RCX, mode);
            x.And32Imm(RCX, 3);
            x.Shl32Imm(RCX, 2);
            x.Add32Imm(RCX, 1);
        }

        // LatchEvents for the hits in EDX (bit 0 compare, bit 1 overflow), then COUNT (EAX)
        // committed; an interrupt raised when a flag latched. All volatile registers clobbered.
        private static void EmitLatchAndCommit(X64Emitter x, int t)
        {
            x.MovMem32(R11, Count(t), RAX);
            x.Mov32(R8, R11, Mode(t));
            x.Xor32RegReg(R9, R9);
            x.Test32Imm(RDX, 1);
            int noCompare = x.JzRel32Placeholder();
            x.MovReg32Reg32(RCX, R8);
            x.And32Imm(RCX, ModeCmpe | ModeEquf);
            x.Cmp32Imm(RCX, ModeCmpe);
            int noCompare2 = x.JnzRel32Placeholder();
            x.Or32Imm(R9, ModeEquf);
            x.PatchRel32(noCompare, x.Position);
            x.PatchRel32(noCompare2, x.Position);
            x.Test32Imm(RDX, 2);
            int noOverflow = x.JzRel32Placeholder();
            x.MovReg32Reg32(RCX, R8);
            x.And32Imm(RCX, ModeOvfe | ModeOvff);
            x.Cmp32Imm(RCX, ModeOvfe);
            int noOverflow2 = x.JnzRel32Placeholder();
            x.Or32Imm(R9, ModeOvff);
            x.PatchRel32(noOverflow, x.Position);
            x.PatchRel32(noOverflow2, x.Position);
            x.Test32RegReg(R9, R9);
            int none = x.JzRel32Placeholder();
            x.Or32RegReg(R8, R9);
            x.MovMem32(R11, Mode(t), R8);
            x.MovReg32Imm32(RCX, 1 << IrqBit(t));
            x.MovReg64Imm64(RAX, IntcNative.RaiseEntry);
            x.CallReg(RAX);
            x.MovReg64Imm64(R10, (long)Ptr);                             // restore the bases
            x.MovReg64Imm64(R11, (long)regsPin.AddrOfPinnedObject());
            x.PatchRel32(none, x.Position);
        }

        // TimerUnit.Advance(ScratchTotal) for timer t (counting, so in ActiveMask).
        private static void EmitAdvanceTimer(X64Emitter x, int t)
        {
            var skip = new List<int>();
            x.Mov32(RAX, R11, Mode(t));
            EmitCanCount(x, t, RAX, RCX, skip);
            x.MovReg32Reg32(RCX, RAX);
            x.And32Imm(RCX, 3);
            x.Cmp32Imm(RCX, 3);
            skip.Add(x.JeRel32Placeholder());                            // H-blank clock
            EmitShift(x, RAX);
            x.Mov32(R8, R10, NPrescale + t * 4);
            x.Mov32(RDX, R10, NTotal);
            x.Add64RegReg(R8, RDX);
            x.MovReg32Imm32(R9, 1);
            x.Shl32Cl(R9);
            x.Sub32Imm(R9, 1);
            x.MovReg32Reg32(RDX, R8);
            x.And32RegReg(RDX, R9);
            x.MovMem32(R10, NPrescale + t * 4, RDX);
            x.Shr64Cl(R8);                                               // R8 = ticks
            x.Test64RegReg(R8, R8);
            skip.Add(x.JzRel32Placeholder());

            x.Mov32(RAX, R11, Count(t));
            x.And32Imm(RAX, 0xFFFF);                                     // the old count
            x.MovMem32(R10, NOrig, RAX);
            x.Mov32(RCX, R11, Comp(t));
            x.And32Imm(RCX, 0xFFFF);                                     // the target
            x.Xor32RegReg(RDX, RDX);                                     // hits
            var latch = new List<int>();
            x.Mov32(R9, R11, Mode(t));
            x.Test32Imm(R9, ModeZret);
            int free = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R11, Comp(t), 0);
            int free2 = x.JeRel32Placeholder();
            // Reset on compare: the distance to the first compare.
            x.Cmp32RegReg(RAX, RCX);
            int wrapped = x.JaeRel32Placeholder();
            x.MovReg64Reg64(R9, RCX);
            x.Sub64RegReg(R9, RAX);
            int haveDistance = x.JmpRel32Placeholder();
            x.PatchRel32(wrapped, x.Position);
            x.MovReg32Imm32(R9, 0x10000);
            x.Sub64RegReg(R9, RAX);
            x.Add64RegReg(R9, RCX);
            x.PatchRel32(haveDistance, x.Position);
            x.Cmp64RegReg(R8, R9);
            int hit = x.JaeRel32Placeholder();
            x.Add64RegReg(RAX, R8);
            x.MovReg32Imm32(R9, 0xFFFF);
            x.Cmp64RegReg(RAX, R9);
            int noOverflow = x.JbeRel32Placeholder();
            x.Or32Imm(RDX, 2);
            x.PatchRel32(noOverflow, x.Position);
            x.And32Imm(RAX, 0xFFFF);
            latch.Add(x.JmpRel32Placeholder());
            x.PatchRel32(hit, x.Position);
            x.Or32Imm(RDX, 1);
            x.Cmp32RegReg(RAX, RCX);
            int noOverflow2 = x.JbRel32Placeholder();
            x.Or32Imm(RDX, 2);                                           // old count >= target
            x.PatchRel32(noOverflow2, x.Position);
            x.MovMem32(R10, NValue, RDX);
            x.MovReg64Reg64(RAX, R8);
            x.Sub64RegReg(RAX, R9);
            x.Xor32RegReg(RDX, RDX);
            x.Idiv64Reg(RCX);
            x.MovReg32Reg32(RAX, RDX);                                   // (ticks - distance) % target
            x.Mov32(RDX, R10, NValue);
            latch.Add(x.JmpRel32Placeholder());

            // Free running.
            x.PatchRel32(free, x.Position);
            x.PatchRel32(free2, x.Position);
            x.Add64RegReg(RAX, R8);
            x.MovReg32Imm32(R9, 0xFFFF);
            x.Cmp64RegReg(RAX, R9);
            int noOverflow3 = x.JbeRel32Placeholder();
            x.Or32Imm(RDX, 2);
            x.PatchRel32(noOverflow3, x.Position);
            x.And32Imm(RAX, 0xFFFF);
            x.Cmp64Imm(R8, 0x10000);
            int partial = x.JbRel32Placeholder();
            x.Or32Imm(RDX, 1);
            latch.Add(x.JmpRel32Placeholder());
            x.PatchRel32(partial, x.Position);
            x.Mov32(R9, R10, NOrig);
            x.Cmp32RegReg(R9, RAX);
            int wrap = x.JaRel32Placeholder();
            x.Cmp32RegReg(RCX, R9);
            latch.Add(x.JbeRel32Placeholder());                          // target <= old
            x.Cmp32RegReg(RCX, RAX);
            latch.Add(x.JaRel32Placeholder());                           // target > count
            x.Or32Imm(RDX, 1);
            latch.Add(x.JmpRel32Placeholder());
            x.PatchRel32(wrap, x.Position);
            x.Cmp32RegReg(RCX, R9);
            int setCompare = x.JaRel32Placeholder();
            x.Cmp32RegReg(RCX, RAX);
            latch.Add(x.JaRel32Placeholder());
            x.PatchRel32(setCompare, x.Position);
            x.Or32Imm(RDX, 1);

            foreach (int j in latch) x.PatchRel32(j, x.Position);
            EmitLatchAndCommit(x, t);
            foreach (int j in skip) x.PatchRel32(j, x.Position);
        }

        // AdvanceHBlank: a counting timer on the H-blank clock takes one count (Increment).
        private static void EmitAdvanceHBlank(X64Emitter x, int t)
        {
            var skip = new List<int>();
            x.Mov32(RAX, R11, Mode(t));
            EmitCanCount(x, t, RAX, RCX, skip);
            x.MovReg32Reg32(RCX, RAX);
            x.And32Imm(RCX, 3);
            x.Cmp32Imm(RCX, 3);
            skip.Add(x.JnzRel32Placeholder());
            x.MovReg32Reg32(R9, RAX);                                    // MODE
            x.Mov32(RCX, R11, Count(t));                                 // old
            x.Lea32(RAX, RCX, 1);
            x.And32Imm(RAX, 0xFFFF);                                     // count
            x.Xor32RegReg(RDX, RDX);
            x.Cmp32Imm(RCX, 0xFFFF);
            int noOverflow = x.JnzRel32Placeholder();
            x.Or32Imm(RDX, 2);
            x.PatchRel32(noOverflow, x.Position);
            x.Cmp32(RAX, R11, Comp(t));
            int noCompare = x.JnzRel32Placeholder();
            x.Or32Imm(RDX, 1);
            x.Test32Imm(R9, ModeZret);
            int noReset = x.JzRel32Placeholder();
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(noReset, x.Position);
            x.PatchRel32(noCompare, x.Position);
            EmitLatchAndCommit(x, t);
            foreach (int j in skip) x.PatchRel32(j, x.Position);
        }

        // StartGate / EndGate for the gate source vblank: a gate mode that restarts on this
        // edge (start: 1 / 3, end: 2 / 3) clears COUNT and the prescaler; then
        // SetTimerActive(CanCount()).
        private static void EmitGate(X64Emitter x, int t, bool vblank, bool start)
        {
            x.Mov32(RAX, R11, Mode(t));
            x.Test32Imm(RAX, ModeGate);
            int off = x.JzRel32Placeholder();
            x.Test32Imm(RAX, ModeGateVBlank);
            int off2 = vblank ? x.JzRel32Placeholder() : x.JnzRel32Placeholder();
            x.MovReg32Reg32(RCX, RAX);
            x.And32Imm(RCX, 0x30);
            int noRestart;
            if (start)
            {
                x.Test32Imm(RCX, 0x10);                                  // gate mode 1 / 3
                noRestart = x.JzRel32Placeholder();
            }
            else
            {
                x.Test32Imm(RCX, 0x20);                                  // gate mode 2 / 3
                noRestart = x.JzRel32Placeholder();
            }
            x.MovMem32Imm32(R11, Count(t), 0);
            x.MovMem32Imm32(R10, NPrescale + t * 4, 0);
            x.PatchRel32(noRestart, x.Position);
            EmitSetActive(x, t);
            x.PatchRel32(off, x.Position);
            x.PatchRel32(off2, x.Position);
        }

        // DeferLimit -> EAX: the EE cycles the counting timers can take without one reaching
        // its compare value or passing 0xFFFF (CyclesToEvent); 0 when one of them is gated.
        private static void EmitDeferLimit(X64Emitter x)
        {
            x.MovReg32Imm32(R9, -1);
            var zero = new List<int>();
            for (int t = 0; t < 4; t++)
            {
                x.TestMem8Imm8(R10, NActive, (byte)(1 << t));
                int next = x.JzRel32Placeholder();
                x.Mov32(RAX, R11, Mode(t));
                x.Test32Imm(RAX, ModeGate);
                zero.Add(x.JnzRel32Placeholder());
                x.Test32Imm(RAX, ModeCue);
                int next2 = x.JzRel32Placeholder();
                x.MovReg32Reg32(RCX, RAX);
                x.And32Imm(RCX, 3);
                x.Cmp32Imm(RCX, 3);
                int next3 = x.JeRel32Placeholder();
                EmitShift(x, RAX);
                x.Mov32(RDX, R11, Count(t));
                x.And32Imm(RDX, 0xFFFF);
                x.Mov32(R8, R11, Comp(t));
                x.And32Imm(R8, 0xFFFF);
                x.MovReg32Imm32(RAX, 0x10000);
                x.Sub64RegReg(RAX, RDX);                                 // to the overflow
                x.Cmp32RegReg(RDX, R8);
                int wrap = x.JaeRel32Placeholder();
                x.Sub64RegReg(R8, RDX);
                int have = x.JmpRel32Placeholder();
                x.PatchRel32(wrap, x.Position);
                x.Add64RegReg(R8, RAX);
                x.PatchRel32(have, x.Position);
                x.Cmp64RegReg(R8, RAX);
                int keep = x.JaeRel32Placeholder();
                x.MovReg64Reg64(RAX, R8);
                x.PatchRel32(keep, x.Position);
                x.Shl64Cl(RAX);
                x.Mov32(RDX, R10, NPrescale + t * 4);
                x.Sub64RegReg(RAX, RDX);
                x.Cmp64RegReg(RAX, R9);
                int notLower = x.JaeRel32Placeholder();
                x.MovReg64Reg64(R9, RAX);
                x.PatchRel32(notLower, x.Position);
                x.PatchRel32(next, x.Position);
                x.PatchRel32(next2, x.Position);
                x.PatchRel32(next3, x.Position);
            }
            x.MovReg32Reg32(RAX, R9);
            x.Ret();
            foreach (int j in zero) x.PatchRel32(j, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();
        }

        // Read(t, reg) -> EAX: while the owed cycles reach no event, COUNT reads as the
        // advance would leave it (PeekCount) and the rest as stored, with the cycles kept
        // owed; otherwise the timers advance first and the defer limit is worked out again.
        private static void EmitRead(X64Emitter x, int t, int reg, Action<string> call)
        {
            int regOff = t * 0x800 + reg * 0x10;
            x.Mov64(RAX, R10, NEeCount);
            x.Mov32(R9, RAX, 0);
            x.MovReg32Reg32(RCX, R9);
            x.Sub32(RCX, R10, NLast);
            x.Add32(RCX, R10, NDeferred);                                // total
            x.Cmp32(RCX, R10, NLimit);
            int slow = x.JaeRel32Placeholder();
            x.MovMem32(R10, NLast, R9);
            x.MovMem32(R10, NDeferred, RCX);
            x.Mov32(RAX, R11, regOff);
            if (reg == 0)
            {
                x.And32Imm(RAX, 0xFFFF);
                x.TestMem8Imm8(R10, NActive, (byte)(1 << t));
                int done = x.JzRel32Placeholder();
                x.Test32RegReg(RCX, RCX);
                int done2 = x.JzRel32Placeholder();
                x.MovReg32Reg32(R9, RCX);
                x.Mov32(RDX, R11, Mode(t));
                x.Test32Imm(RDX, ModeCue);
                int done3 = x.JzRel32Placeholder();
                x.MovReg32Reg32(R8, RDX);
                x.And32Imm(R8, 3);
                x.Cmp32Imm(R8, 3);
                int done4 = x.JeRel32Placeholder();
                EmitShift(x, RDX);
                x.Mov32(R8, R10, NPrescale + t * 4);
                x.Add64RegReg(R8, R9);
                x.Shr64Cl(R8);
                x.Add32RegReg(RAX, R8);
                x.And32Imm(RAX, 0xFFFF);
                x.PatchRel32(done, x.Position);
                x.PatchRel32(done2, x.Position);
                x.PatchRel32(done3, x.Position);
                x.PatchRel32(done4, x.Position);
            }
            x.Ret();
            x.PatchRel32(slow, x.Position);
            call("advance");
            x.Mov32(RAX, R11, regOff);
            if (reg == 0)
                x.And32Imm(RAX, 0xFFFF);
            x.MovMem32(R10, NValue, RAX);
            call("deferLimit");
            x.MovMem32(R10, NLimit, RAX);
            x.Mov32(RAX, R10, NValue);
            x.Ret();
        }

        // Write(t, reg, EDX value): the timers advance first (the time before the write
        // belongs to the old values); COUNT stores and clears the prescaler, MODE keeps the
        // flags not written as 1 and re-decides whether the timer counts, COMP / HOLD store;
        // then the defer limit again.
        private static void EmitWrite(X64Emitter x, int t, int reg, Action<string> call)
        {
            int regOff = t * 0x800 + reg * 0x10;
            x.MovMem32(R10, NWrite, RDX);
            call("advance");
            x.Mov32(RDX, R10, NWrite);
            switch (reg)
            {
                case 0:
                    x.And32Imm(RDX, 0xFFFF);
                    x.MovMem32(R11, regOff, RDX);
                    x.MovMem32Imm32(R10, NPrescale + t * 4, 0);
                    break;
                case 1:
                    x.Mov32(RAX, R11, regOff);
                    x.MovReg32Reg32(RCX, RDX);
                    x.And32Imm(RCX, ModeEquf | ModeOvff);
                    x.Not32(RCX);
                    x.And32RegReg(RAX, RCX);
                    x.And32Imm(RAX, ModeEquf | ModeOvff);                // the flags kept
                    x.And32Imm(RDX, 0x3FF);
                    x.Or32RegReg(RAX, RDX);
                    x.MovMem32(R11, regOff, RAX);
                    x.MovMem32Imm32(R10, NPrescale + t * 4, 0);
                    EmitSetActive(x, t);
                    break;
                default:
                    x.And32Imm(RDX, 0xFFFF);
                    x.MovMem32(R11, regOff, RDX);
                    break;
            }
            call("deferLimit");
            x.MovMem32(R10, NLimit, RAX);
            x.Ret();
        }
    }
}
