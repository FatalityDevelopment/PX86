using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  The IOP timers (root counters 0-5), as native code: register reads and writes at
    //  every width, the time advance (the slice advance with its held-back cycles, the
    //  advance a register access or the cycle clock does, the settle before a blanking
    //  edge or a save), the counters' prescalers, target / overflow events with their
    //  IRQs, gates and the H/V blanking edges. COUNT / MODE / TARGET live in the IOP
    //  register file; everything else in State. IOPTimers only constructs, resets and
    //  save/loads this state and calls the entries.
    //
    //  Entries (Win64, no stack frame; internal calls only):
    //    uint Read(uint cls)                     the register's value (before the width cut)
    //    void Write(uint cls, uint value, int sz) sz 0 byte / 1 halfword / 2 word, lane 0
    //    void AdvanceSlice(), Advance(), Settle(), RefreshActive()
    //    void HBlankStart(), HBlankEnd(), VBlankStart(), VBlankEnd()
    //  cls = 0x20 + timer * 4 + register (COUNT 0, MODE 1, TARGET 2), as the TLB's IOP
    //  register class tables carry it.
    // ======================================================================================
    internal static unsafe class IopTimerNative
    {
        [StructLayout(LayoutKind.Explicit)]
        internal struct State
        {
            [FieldOffset(0x00)] public uint Ready;
            [FieldOffset(0x04)] public uint Deferred;
            [FieldOffset(0x08)] public uint DeferLimit;
            [FieldOffset(0x0C)] public uint LastCount;
            [FieldOffset(0x10)] public fixed uint Divider[6];
            [FieldOffset(0x28)] public ulong CycleClock;
            [FieldOffset(0x30)] public ulong IopCount;      // uint*: the IOP's COP0 COUNT
            [FieldOffset(0x38)] public uint ActiveMask;
            [FieldOffset(0x3C)] public byte HBlanking;
            [FieldOffset(0x3D)] public byte VBlanking;
            [FieldOffset(0x40)] public fixed byte Repeat[8];
            [FieldOffset(0x48)] public fixed byte Toggle[8];
            [FieldOffset(0x50)] public fixed byte Stopped[8];
            [FieldOffset(0x58)] public uint ScratchTotal;
            [FieldOffset(0x5C)] public uint ScratchMask;
            [FieldOffset(0x60)] public uint ScratchOrig;
            [FieldOffset(0x64)] public uint ScratchMode;
            [FieldOffset(0x68)] public uint ScratchValue;
            [FieldOffset(0x6C)] public uint ScratchSize;
        }

        private const int NDeferred = 0x04, NLimit = 0x08, NLast = 0x0C, NDivider = 0x10, NClock = 0x28,
            NIopCount = 0x30, NActive = 0x38, NHBlank = 0x3C, NVBlank = 0x3D, NRepeat = 0x40, NToggle = 0x48,
            NStopped = 0x50, NTotal = 0x58, NMask = 0x5C, NOrig = 0x60, NMode = 0x64, NValue = 0x68, NSize = 0x6C;

        internal static readonly State* Ptr = (State*)NativeMemory.AllocZeroed((nuint)sizeof(State));

        private static readonly int[] CountOff = { 0x100, 0x110, 0x120, 0x480, 0x490, 0x4A0 };
        private static readonly int[] IrqBit =
        {
            (int)IOP_Intc.IRQBit.RTC0, (int)IOP_Intc.IRQBit.RTC1, (int)IOP_Intc.IRQBit.RTC2,
            (int)IOP_Intc.IRQBit.RTC3, (int)IOP_Intc.IRQBit.RTC4, (int)IOP_Intc.IRQBit.RTC5
        };

        private const uint ModeEnableGate = 0x0001, ModeResetOnTarget = 0x0008, ModeIrqOnTarget = 0x0010,
            ModeIrqOnOverflow = 0x0020, ModeIrqRepeat = 0x0040, ModeIrqToggle = 0x0080, ModeAltSource = 0x0100,
            ModeIrqFlag = 0x0400, ModeTargetReached = 0x0800, ModeOverflowReached = 0x1000;

        private static bool Is32(int t) => t >= 3;
        private static uint Max(int t) => Is32(t) ? 0xFFFFFFFFu : 0xFFFFu;
        private static int ReadMask(int t) => Is32(t) ? 0x7FFF : 0x1FFF;
        private static int WritableMask(int t) => Is32(t) ? 0x63FF : 0x03FF;

        internal static delegate* unmanaged[SuppressGCTransition]<uint, uint> Read;
        internal static delegate* unmanaged[SuppressGCTransition]<uint, uint, int, void> Write;
        internal static delegate* unmanaged[SuppressGCTransition]<void> AdvanceSlice;
        internal static delegate* unmanaged[SuppressGCTransition]<void> Advance;
        internal static delegate* unmanaged[SuppressGCTransition]<void> Settle;
        internal static delegate* unmanaged[SuppressGCTransition]<void> RefreshActive;
        internal static delegate* unmanaged[SuppressGCTransition]<void> HBlankStart;
        internal static delegate* unmanaged[SuppressGCTransition]<void> HBlankEnd;
        internal static delegate* unmanaged[SuppressGCTransition]<void> VBlankStart;
        internal static delegate* unmanaged[SuppressGCTransition]<void> VBlankEnd;
        // For emitted callers: the entries' addresses.
        internal static long ReadEntry, WriteEntry;

        private static GCHandle regsPin;
        private static bool built;

        internal static void Build()
        {
            if (built)
                return;
            built = true;
            if (!regsPin.IsAllocated)
                regsPin = GCHandle.Alloc(PX86.PS2Emulator.Memory.RAM.IOP_HW_REGS, GCHandleType.Pinned);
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
            labels["tickActive"] = x.Position;
            for (int t = 0; t < 6; t++)
            {
                x.TestMem8Imm8(R10, NMask, (byte)(1 << t));
                int skip = x.JzRel32Placeholder();
                EmitTickTimer(x, t);
                x.PatchRel32(skip, x.Position);
            }
            x.Ret();

            labels["deferLimit"] = x.Position;
            EmitDeferLimit(x);

            // Advance: the timers brought up to the IOP's COUNT.
            labels["advance"] = x.Position;
            EmitTakeCycles(x);                                           // ECX = cycles
            x.Mov32(RAX, R10, NDeferred);
            x.Add32RegReg(RAX, RCX);
            x.MovMem32Imm32(R10, NDeferred, 0);
            x.MovMem32Imm32(R10, NLimit, 0);
            x.Mov32(RCX, R10, NActive);
            var advanceDone = new List<int>();
            x.Test32RegReg(RAX, RAX); advanceDone.Add(x.JzRel32Placeholder());
            x.Test32RegReg(RCX, RCX); advanceDone.Add(x.JzRel32Placeholder());
            x.MovMem32(R10, NTotal, RAX);
            x.MovMem32(R10, NMask, RCX);
            Call("tickActive");
            foreach (int j in advanceDone) x.PatchRel32(j, x.Position);
            x.Ret();

            // Settle: the held-back cycles applied.
            labels["settle"] = x.Position;
            x.Mov32(RAX, R10, NDeferred);
            x.MovMem32Imm32(R10, NDeferred, 0);
            x.MovMem32Imm32(R10, NLimit, 0);
            x.Mov32(RCX, R10, NActive);
            var settleDone = new List<int>();
            x.Test32RegReg(RAX, RAX); settleDone.Add(x.JzRel32Placeholder());
            x.Test32RegReg(RCX, RCX); settleDone.Add(x.JzRel32Placeholder());
            x.MovMem32(R10, NTotal, RAX);
            x.MovMem32(R10, NMask, RCX);
            Call("tickActive");
            foreach (int j in settleDone) x.PatchRel32(j, x.Position);
            x.Ret();

            // ---------------- entries ----------------
            int eAdvanceSlice = x.Position;
            Bases();
            EmitTakeCycles(x);
            x.Mov32(RDX, R10, NActive);
            var sliceDone = new List<int>();
            x.Test32RegReg(RCX, RCX); sliceDone.Add(x.JzRel32Placeholder());
            x.Test32RegReg(RDX, RDX); sliceDone.Add(x.JzRel32Placeholder());
            x.Mov32(RAX, R10, NDeferred);
            x.Add32RegReg(RAX, RCX);
            x.Cmp32(RAX, R10, NLimit);
            int tick = x.JaeRel32Placeholder();
            x.MovMem32(R10, NDeferred, RAX);                             // held back: no event in it
            x.Ret();
            x.PatchRel32(tick, x.Position);
            x.MovMem32Imm32(R10, NDeferred, 0);
            x.MovMem32(R10, NTotal, RAX);
            x.MovMem32(R10, NMask, RDX);
            Call("tickActive");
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

            int eRefresh = x.Position;
            Bases();
            x.MovMem32Imm32(R10, NActive, 0);
            for (int t = 0; t < 6; t++)
                EmitRefreshActiveBit(x, t);
            x.Ret();

            int eHBlankStart = x.Position;
            Bases();
            Call("settle");
            EmitStepHBlankCounter(x, 1);
            EmitStepHBlankCounter(x, 3);
            EmitCheckGate(x, 0, start: true);
            x.MovMem8Imm8(R10, NHBlank, 1);
            EmitRefreshActiveBit(x, 0);
            x.Ret();

            int eHBlankEnd = x.Position;
            Bases();
            Call("settle");
            EmitCheckGate(x, 0, start: false);
            x.MovMem8Imm8(R10, NHBlank, 0);
            EmitRefreshActiveBit(x, 0);
            x.Ret();

            int eVBlankStart = x.Position;
            Bases();
            Call("settle");
            EmitCheckGate(x, 1, start: true);
            EmitCheckGate(x, 3, start: true);
            x.MovMem8Imm8(R10, NVBlank, 1);
            EmitRefreshActiveBit(x, 1);
            EmitRefreshActiveBit(x, 3);
            x.Ret();

            int eVBlankEnd = x.Position;
            Bases();
            Call("settle");
            EmitCheckGate(x, 1, start: false);
            EmitCheckGate(x, 3, start: false);
            x.MovMem8Imm8(R10, NVBlank, 0);
            EmitRefreshActiveBit(x, 1);
            EmitRefreshActiveBit(x, 3);
            x.Ret();

            // Read / Write: dispatched on the class through a table of per-register code.
            long* readTable = (long*)NativeMemory.AllocZeroed(24 * 8);
            long* writeTable = (long*)NativeMemory.AllocZeroed(24 * 8);
            int eRead = x.Position;
            x.MovReg32Reg32(RAX, RCX);
            x.And32Imm(RAX, 0x1F);
            x.MovReg64Imm64(RDX, (long)readTable);
            x.Mov64BaseIndexScale8Disp32(RAX, RDX, RAX, 0);
            x.JmpReg(RAX);
            int eWrite = x.Position;
            x.MovReg32Reg32(RAX, RCX);
            x.And32Imm(RAX, 0x1F);
            x.MovReg64Imm64(R9, (long)writeTable);
            x.Mov64BaseIndexScale8Disp32(RAX, R9, RAX, 0);
            x.JmpReg(RAX);

            var readAt = new int[24];
            var writeAt = new int[24];
            for (int t = 0; t < 6; t++)
            {
                for (int reg = 0; reg < 3; reg++)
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
            JITx86ExecutableMemory.NameRegionLabels(code, "IOP timers",
                new[] { "slice", "advance", "settle", "read", "write", "hblank start", "hblank end", "vblank start", "vblank end" },
                new[] { eAdvanceSlice, eAdvance, eSettle, eRead, eWrite, eHBlankStart, eHBlankEnd, eVBlankStart, eVBlankEnd });
            long b = (long)code;
            for (int i = 0; i < 24; i++)
            {
                if ((i & 3) == 3 || i >= 24)
                    continue;
                readTable[i] = b + readAt[i];
                writeTable[i] = b + writeAt[i];
            }
            AdvanceSlice = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eAdvanceSlice);
            Advance = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eAdvance);
            Settle = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eSettle);
            RefreshActive = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eRefresh);
            HBlankStart = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eHBlankStart);
            HBlankEnd = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eHBlankEnd);
            VBlankStart = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eVBlankStart);
            VBlankEnd = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eVBlankEnd);
            Read = (delegate* unmanaged[SuppressGCTransition]<uint, uint>)(b + eRead);
            Write = (delegate* unmanaged[SuppressGCTransition]<uint, uint, int, void>)(b + eWrite);
            ReadEntry = b + eRead;
            WriteEntry = b + eWrite;
        }

        // ECX = IOP COUNT - LastCount, LastCount = COUNT, the cycle clock moved by it.
        private static void EmitTakeCycles(X64Emitter x)
        {
            x.Mov64(RAX, R10, NIopCount);
            x.Mov32(RAX, RAX, 0);
            x.MovReg32Reg32(RCX, RAX);
            x.Sub32(RCX, R10, NLast);
            x.MovMem32(R10, NLast, RAX);
            x.Mov64(RDX, R10, NClock);
            x.Add64RegReg(RDX, RCX);
            x.MovMem64(R10, NClock, RDX);
        }

        // Falls through when timer t can count (CanCount) with MODE in mode; jumps to one of
        // cannot otherwise. scratch is clobbered.
        private static void EmitCanCount(X64Emitter x, int t, X64Reg mode, X64Reg scratch, List<int> cannot)
        {
            x.CmpMem8Imm8(R10, NStopped + t, 0);
            cannot.Add(x.JnzRel32Placeholder());
            x.Test32Imm(mode, (int)ModeEnableGate);
            int can = x.JzRel32Placeholder();
            if (t == 2 || t == 4 || t == 5)
            {
                x.Test32Imm(mode, 0x2);                                  // gate mode bit 0
                cannot.Add(x.JzRel32Placeholder());
            }
            else
            {
                int blank = t == 0 ? NHBlank : NVBlank;
                x.MovReg32Reg32(scratch, mode);
                x.And32Imm(scratch, 0x6);                                // gate mode << 1
                int notZero = x.JnzRel32Placeholder();
                x.CmpMem8Imm8(R10, blank, 0);
                cannot.Add(x.JnzRel32Placeholder());
                int done = x.JmpRel32Placeholder();
                x.PatchRel32(notZero, x.Position);
                x.Cmp32Imm(scratch, 4);
                int notTwo = x.JnzRel32Placeholder();
                x.CmpMem8Imm8(R10, blank, 0);
                cannot.Add(x.JzRel32Placeholder());
                x.PatchRel32(notTwo, x.Position);
                x.PatchRel32(done, x.Position);
            }
            x.PatchRel32(can, x.Position);
        }

        // RefreshCycleActiveBit: counted by IOP cycles when it can count and is not stepped by
        // H-blank (timers 1 / 3 on their alternate source). RAX, RCX clobbered.
        private static void EmitRefreshActiveBit(X64Emitter x, int t)
        {
            var clear = new List<int>();
            x.Mov32(RAX, R11, CountOff[t] + 4);
            if (t == 1 || t == 3)
            {
                x.Test32Imm(RAX, (int)ModeAltSource);
                clear.Add(x.JnzRel32Placeholder());
            }
            EmitCanCount(x, t, RAX, RCX, clear);
            x.OrMem32Imm32(R10, NActive, 1 << t);
            int done = x.JmpRel32Placeholder();
            foreach (int j in clear) x.PatchRel32(j, x.Position);
            x.AndMem32Imm32(R10, NActive, ~(1 << t));
            x.PatchRel32(done, x.Position);
        }

        // ECX = the prescaler shift of timer t for MODE in mode (DecodeClockDiv's dividers
        // but the pixel clock's 3 are powers of two). RDX clobbered for timers 4 / 5.
        private static void EmitShift(X64Emitter x, int t, X64Reg mode)
        {
            x.Xor32RegReg(RCX, RCX);
            if (t == 2)
            {
                x.Test32Imm(mode, 0x200);
                int none = x.JzRel32Placeholder();
                x.MovReg32Imm32(RCX, 3);
                x.PatchRel32(none, x.Position);
            }
            else if (t >= 4)
            {
                x.MovReg32Reg32(RCX, mode);
                x.Shr32Imm(RCX, 13);
                x.And32Imm(RCX, 3);
                x.Shl32Imm(RCX, 3);
                x.MovReg32Imm32(RDX, 0x08040300);
                x.Shr32Cl(RDX);
                x.MovReg32Reg32(RCX, RDX);
                x.And32Imm(RCX, 0xFF);
            }
        }

        // TickTimer(t, ScratchTotal): the prescaler takes the cycles, the counter the ticks.
        private static void EmitTickTimer(X64Emitter x, int t)
        {
            var skip = new List<int>();
            x.Mov32(RAX, R11, CountOff[t] + 4);                          // MODE
            EmitCanCount(x, t, RAX, RCX, skip);
            if (t == 1 || t == 3)
            {
                x.Test32Imm(RAX, (int)ModeAltSource);
                skip.Add(x.JnzRel32Placeholder());
            }
            x.Mov32(R8, R10, NDivider + t * 4);
            x.Mov32(RCX, R10, NTotal);
            x.Add64RegReg(R8, RCX);                                      // R8 = remainder + cycles
            int haveTicks = -1;
            if (t == 0)
            {
                x.Test32Imm(RAX, (int)ModeAltSource);
                int direct = x.JzRel32Placeholder();
                x.MovReg64Reg64(RAX, R8);
                x.Xor32RegReg(RDX, RDX);
                x.MovReg32Imm32(R9, 3);
                x.Idiv64Reg(R9);
                x.MovMem32(R10, NDivider, RDX);
                x.MovReg64Reg64(RCX, RAX);
                haveTicks = x.JmpRel32Placeholder();
                x.PatchRel32(direct, x.Position);
            }
            EmitShift(x, t, RAX);
            x.MovReg32Imm32(R9, 1);
            x.Shl32Cl(R9);
            x.Sub32Imm(R9, 1);
            x.MovReg32Reg32(RDX, R8);
            x.And32RegReg(RDX, R9);
            x.MovMem32(R10, NDivider + t * 4, RDX);
            x.Shr64Cl(R8);
            x.MovReg64Reg64(RCX, R8);
            if (haveTicks >= 0)
                x.PatchRel32(haveTicks, x.Position);
            x.Test64RegReg(RCX, RCX);
            skip.Add(x.JzRel32Placeholder());
            EmitAdvanceCounter(x, t);
            foreach (int j in skip) x.PatchRel32(j, x.Position);
        }

        // AdvanceCounter(t, RCX ticks > 0): COUNT moved, the overflow and target events with
        // their IRQs (FireTimerIRQ), the reached flags. Bits 16 / 17 of EDX carry the
        // overflow / target hits while MODE is worked on.
        private static void EmitAdvanceCounter(X64Emitter x, int t)
        {
            int countOff = CountOff[t], modeOff = countOff + 4, targetOff = countOff + 8;
            uint max = Max(t);
            long period = (long)max + 1;
            x.Mov32(RAX, R11, countOff);
            if (!Is32(t)) x.And32Imm(RAX, 0xFFFF);
            x.MovMem32(R10, NOrig, RAX);
            x.Mov32(RDX, R11, modeOff);
            x.And32Imm(RDX, ReadMask(t));
            x.Mov32(R8, R11, targetOff);
            if (!Is32(t)) x.And32Imm(R8, 0xFFFF);
            // A repeat pulse re-arms before an event is tested.
            x.CmpMem8Imm8(R10, NRepeat + t, 0);
            int noRearm = x.JzRel32Placeholder();
            x.CmpMem8Imm8(R10, NToggle + t, 0);
            int noRearm2 = x.JnzRel32Placeholder();
            x.Or32Imm(RDX, (int)ModeIrqFlag);
            x.PatchRel32(noRearm, x.Position);
            x.PatchRel32(noRearm2, x.Position);

            var events = new List<int>();
            x.Test32Imm(RDX, (int)ModeResetOnTarget);
            int plain = x.JzRel32Placeholder();
            x.Test32RegReg(R8, R8);
            int plain2 = x.JzRel32Placeholder();
            // Reset on target: the distance to the first target.
            x.Cmp32RegReg(RAX, R8);
            int wrapped = x.JaeRel32Placeholder();
            x.MovReg64Reg64(R9, R8);
            x.Sub64RegReg(R9, RAX);
            int haveDistance = x.JmpRel32Placeholder();
            x.PatchRel32(wrapped, x.Position);
            x.MovReg64Imm64(R9, period);
            x.Sub64RegReg(R9, RAX);
            x.Add64RegReg(R9, R8);
            x.PatchRel32(haveDistance, x.Position);
            x.Cmp64RegReg(RCX, R9);
            int hit = x.JaeRel32Placeholder();
            x.Add64RegReg(RAX, RCX);
            x.MovReg64Imm64(R9, max);
            x.Cmp64RegReg(RAX, R9);
            int noOverflow = x.JbeRel32Placeholder();
            x.Or32Imm(RDX, 0x10000);
            x.PatchRel32(noOverflow, x.Position);
            x.And64RegReg(RAX, R9);
            events.Add(x.JmpRel32Placeholder());
            x.PatchRel32(hit, x.Position);
            x.Or32Imm(RDX, 0x20000);
            x.Cmp32RegReg(RAX, R8);
            int noOverflow2 = x.JbRel32Placeholder();
            x.Or32Imm(RDX, 0x10000);                                     // count >= target
            x.PatchRel32(noOverflow2, x.Position);
            x.MovMem32(R10, NMode, RDX);
            x.MovReg64Reg64(RAX, RCX);
            x.Sub64RegReg(RAX, R9);
            x.Xor32RegReg(RDX, RDX);
            x.Idiv64Reg(R8);
            x.MovReg64Reg64(RAX, RDX);                                   // (ticks - distance) % target
            x.Mov32(RDX, R10, NMode);
            events.Add(x.JmpRel32Placeholder());

            // Free running: next = count + ticks.
            x.PatchRel32(plain, x.Position);
            x.PatchRel32(plain2, x.Position);
            x.Add64RegReg(RAX, RCX);
            x.MovReg64Imm64(R9, max);
            x.Cmp64RegReg(RAX, R9);
            int noOverflow3 = x.JbeRel32Placeholder();
            x.Or32Imm(RDX, 0x10000);
            x.PatchRel32(noOverflow3, x.Position);
            x.And64RegReg(RAX, R9);
            x.MovReg64Imm64(R9, period);
            x.Cmp64RegReg(RCX, R9);
            int notFull = x.JbRel32Placeholder();
            x.Or32Imm(RDX, 0x20000);
            events.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notFull, x.Position);
            x.Mov32(R9, R10, NOrig);
            x.Cmp32RegReg(R9, RAX);
            int wrap = x.JaRel32Placeholder();
            // target > original && target <= count
            x.Cmp32RegReg(R8, R9);
            events.Add(x.JbeRel32Placeholder());
            x.Cmp32RegReg(R8, RAX);
            events.Add(x.JaRel32Placeholder());
            x.Or32Imm(RDX, 0x20000);
            events.Add(x.JmpRel32Placeholder());
            x.PatchRel32(wrap, x.Position);
            // target > original || target <= count
            x.Cmp32RegReg(R8, R9);
            int setTarget = x.JaRel32Placeholder();
            x.Cmp32RegReg(R8, RAX);
            events.Add(x.JaRel32Placeholder());
            x.PatchRel32(setTarget, x.Position);
            x.Or32Imm(RDX, 0x20000);

            // Overflow is decided before target, each IRQ before its own flag is set.
            foreach (int j in events) x.PatchRel32(j, x.Position);
            x.Test32Imm(RDX, 0x10000);
            int noOverflowEvent = x.JzRel32Placeholder();
            x.Test32Imm(RDX, (int)ModeIrqOnOverflow);
            int noOverflowIrq = x.JzRel32Placeholder();
            EmitFireIrq(x, t, ModeOverflowReached);
            x.PatchRel32(noOverflowIrq, x.Position);
            x.Or32Imm(RDX, (int)ModeOverflowReached);
            x.PatchRel32(noOverflowEvent, x.Position);
            x.Test32Imm(RDX, 0x20000);
            int noTargetEvent = x.JzRel32Placeholder();
            x.Test32Imm(RDX, (int)ModeIrqOnTarget);
            int noTargetIrq = x.JzRel32Placeholder();
            EmitFireIrq(x, t, ModeTargetReached);
            x.PatchRel32(noTargetIrq, x.Position);
            x.Or32Imm(RDX, (int)ModeTargetReached);
            x.PatchRel32(noTargetEvent, x.Position);
            x.MovMem32(R11, countOff, RAX);
            x.And32Imm(RDX, ReadMask(t));
            x.MovMem32(R11, modeOff, RDX);
        }

        // FireTimerIRQ on MODE in EDX: armed, a repeat IRQ always fires and a one-shot only
        // while eventFlag is clear (I_STAT, IOP_Intc.SetInterrupt); then a toggle IRQ flips
        // the IRQ flag, a repeat pulse drops it.
        private static void EmitFireIrq(X64Emitter x, int t, uint eventFlag)
        {
            var update = new List<int>();
            var done = new List<int>();
            x.Test32Imm(RDX, (int)ModeIrqFlag);
            int notArmed = x.JzRel32Placeholder();
            x.CmpMem8Imm8(R10, NRepeat + t, 0);
            int fire = x.JnzRel32Placeholder();
            x.Test32Imm(RDX, (int)eventFlag);
            int noFire = x.JnzRel32Placeholder();
            x.PatchRel32(fire, x.Position);
            x.OrMem32Imm32(R11, 0x70, 1 << IrqBit[t]);
            x.PatchRel32(noFire, x.Position);
            x.CmpMem8Imm8(R10, NRepeat + t, 0);
            update.Add(x.JnzRel32Placeholder());
            x.CmpMem8Imm8(R10, NToggle + t, 0);
            update.Add(x.JnzRel32Placeholder());
            done.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notArmed, x.Position);
            x.CmpMem8Imm8(R10, NRepeat + t, 0);
            done.Add(x.JzRel32Placeholder());
            foreach (int j in update) x.PatchRel32(j, x.Position);
            x.CmpMem8Imm8(R10, NToggle + t, 0);
            int clear = x.JzRel32Placeholder();
            x.Xor32Imm(RDX, (int)ModeIrqFlag);
            done.Add(x.JmpRel32Placeholder());
            x.PatchRel32(clear, x.Position);
            x.And32Imm(RDX, ~(int)ModeIrqFlag);
            foreach (int j in done) x.PatchRel32(j, x.Position);
        }

        // DeferLimit(ActiveMask) -> EAX: the IOP cycles the counting timers can take without
        // one reaching its target or overflowing; 0 when any of them is gated or stopped.
        private static void EmitDeferLimit(X64Emitter x)
        {
            x.MovReg32Imm32(R9, -1);                                     // uint.MaxValue, zero-extended
            var zero = new List<int>();
            for (int t = 0; t < 6; t++)
            {
                int countOff = CountOff[t];
                long period = (long)Max(t) + 1;
                x.TestMem8Imm8(R10, NActive, (byte)(1 << t));
                int next = x.JzRel32Placeholder();
                x.Mov32(RAX, R11, countOff + 4);
                x.And32Imm(RAX, ReadMask(t));
                x.Test32Imm(RAX, (int)ModeEnableGate);
                zero.Add(x.JnzRel32Placeholder());
                x.CmpMem8Imm8(R10, NStopped + t, 0);
                zero.Add(x.JnzRel32Placeholder());
                // RCX = the divider.
                int haveDivider = -1;
                if (t == 0)
                {
                    x.MovReg32Imm32(RCX, 3);
                    x.Test32Imm(RAX, (int)ModeAltSource);
                    haveDivider = x.JnzRel32Placeholder();
                }
                EmitShift(x, t, RAX);
                x.MovReg32Imm32(RAX, 1);
                x.Shl32Cl(RAX);
                x.MovReg32Reg32(RCX, RAX);
                if (haveDivider >= 0)
                    x.PatchRel32(haveDivider, x.Position);
                x.Mov32(RDX, R11, countOff);
                x.Mov32(R8, R11, countOff + 8);
                if (!Is32(t)) { x.And32Imm(RDX, 0xFFFF); x.And32Imm(R8, 0xFFFF); }
                x.MovReg64Imm64(RAX, period);
                x.Sub64RegReg(RAX, RDX);                                 // to the overflow
                x.Cmp32RegReg(RDX, R8);
                int wrap = x.JaeRel32Placeholder();
                x.Sub64RegReg(R8, RDX);
                int have = x.JmpRel32Placeholder();
                x.PatchRel32(wrap, x.Position);
                x.Add64RegReg(R8, RAX);                                  // period - count + target
                x.PatchRel32(have, x.Position);
                x.Cmp64RegReg(R8, RAX);
                int keep = x.JaeRel32Placeholder();
                x.MovReg64Reg64(RAX, R8);
                x.PatchRel32(keep, x.Position);
                x.Imul64RegReg(RAX, RCX);
                x.Mov32(RDX, R10, NDivider + t * 4);
                x.Sub64RegReg(RAX, RDX);
                x.Cmp64RegReg(RAX, R9);
                int notLower = x.JaeRel32Placeholder();
                x.MovReg64Reg64(R9, RAX);
                x.PatchRel32(notLower, x.Position);
                x.PatchRel32(next, x.Position);
            }
            x.MovReg32Reg32(RAX, R9);
            x.Ret();
            foreach (int j in zero) x.PatchRel32(j, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();
        }

        // StepHBlankCounter: a timer on its H-blank source that can count takes one tick.
        private static void EmitStepHBlankCounter(X64Emitter x, int t)
        {
            var skip = new List<int>();
            x.Mov32(RAX, R11, CountOff[t] + 4);
            x.Test32Imm(RAX, (int)ModeAltSource);
            skip.Add(x.JzRel32Placeholder());
            EmitCanCount(x, t, RAX, RCX, skip);
            x.MovReg32Imm32(RCX, 1);
            EmitAdvanceCounter(x, t);
            foreach (int j in skip) x.PatchRel32(j, x.Position);
        }

        // CheckStartGate / CheckEndGate.
        private static void EmitCheckGate(X64Emitter x, int t, bool start)
        {
            x.Mov32(RAX, R11, CountOff[t] + 4);
            x.Test32Imm(RAX, (int)ModeEnableGate);
            int off = x.JzRel32Placeholder();
            x.And32Imm(RAX, 0x6);                                        // gate mode << 1
            var reset = new List<int>();
            var refresh = new List<int>();
            if (start)
            {
                x.Cmp32Imm(RAX, 4);
                refresh.Add(x.JnzRel32Placeholder());
                x.MovMem8Imm8(R10, NStopped + t, 0);
                reset.Add(x.JmpRel32Placeholder());
            }
            else
            {
                x.Cmp32Imm(RAX, 2);
                reset.Add(x.JeRel32Placeholder());
                x.Cmp32Imm(RAX, 4);
                reset.Add(x.JeRel32Placeholder());
                x.Cmp32Imm(RAX, 6);
                refresh.Add(x.JnzRel32Placeholder());
                x.MovMem8Imm8(R10, NStopped + t, 0);
                refresh.Add(x.JmpRel32Placeholder());
            }
            foreach (int j in reset) x.PatchRel32(j, x.Position);
            x.MovMem32Imm32(R11, CountOff[t], 0);
            x.MovMem32Imm32(R10, NDivider + t * 4, 0);
            foreach (int j in refresh) x.PatchRel32(j, x.Position);
            EmitRefreshActiveBit(x, t);
            x.PatchRel32(off, x.Position);
        }

        // SetNewIntrMode: the event flags cleared, the IRQ flag re-armed, repeat / toggle
        // latched from MODE.
        private static void EmitSetNewIntrMode(X64Emitter x, int t)
        {
            int modeOff = CountOff[t] + 4;
            x.Mov32(RCX, R11, modeOff);
            x.And32Imm(RCX, ~(int)(ModeTargetReached | ModeOverflowReached));
            x.Or32Imm(RCX, (int)ModeIrqFlag);
            x.MovMem32(R11, modeOff, RCX);
            x.MovMem8Imm8(R10, NRepeat + t, 0);
            x.Test32Imm(RCX, (int)ModeIrqRepeat);
            int noRepeat = x.JzRel32Placeholder();
            x.MovMem8Imm8(R10, NRepeat + t, 1);
            x.PatchRel32(noRepeat, x.Position);
            x.MovMem8Imm8(R10, NToggle + t, 0);
            x.Test32Imm(RCX, (int)ModeIrqToggle);
            int noToggle = x.JzRel32Placeholder();
            x.MovMem8Imm8(R10, NToggle + t, 1);
            x.PatchRel32(noToggle, x.Position);
        }

        // Read(t, reg) -> EAX. COUNT and TARGET while the owed cycles reach no event: the
        // cycles stay owed and COUNT reads as the advance would leave it. Otherwise the
        // timers advance; a MODE read acknowledges (SetNewIntrMode); the defer limit is
        // worked out again for the timers as they now stand.
        private static void EmitRead(X64Emitter x, int t, int reg, Action<string> call)
        {
            int countOff = CountOff[t], regOff = countOff + reg * 4;
            if (reg != 1)
            {
                x.Mov64(RAX, R10, NIopCount);
                x.Mov32(R9, RAX, 0);                                     // now
                x.MovReg32Reg32(R8, R9);
                x.Sub32(R8, R10, NLast);                                 // cycles
                x.MovReg32Reg32(RCX, R8);
                x.Add32(RCX, R10, NDeferred);                            // total
                x.Cmp32(RCX, R10, NLimit);
                int slow = x.JaeRel32Placeholder();
                x.MovMem32(R10, NLast, R9);
                x.Mov64(RDX, R10, NClock);
                x.Add64RegReg(RDX, R8);
                x.MovMem64(R10, NClock, RDX);
                x.MovMem32(R10, NDeferred, RCX);
                x.Mov32(RAX, R11, regOff);
                if (reg == 0)
                {
                    x.TestMem8Imm8(R10, NActive, (byte)(1 << t));
                    int notCounting = x.JzRel32Placeholder();
                    x.Mov32(R9, R10, NDivider + t * 4);
                    x.Add64RegReg(R9, RCX);                              // remainder + total
                    x.Mov32(R8, R11, countOff + 4);
                    int ticksReady = -1;
                    if (t == 0)
                    {
                        x.Test32Imm(R8, (int)ModeAltSource);
                        int direct = x.JzRel32Placeholder();
                        x.MovReg32Reg32(R8, RAX);
                        x.MovReg64Reg64(RAX, R9);
                        x.Xor32RegReg(RDX, RDX);
                        x.MovReg32Imm32(R9, 3);
                        x.Idiv64Reg(R9);
                        x.Add32RegReg(RAX, R8);
                        ticksReady = x.JmpRel32Placeholder();
                        x.PatchRel32(direct, x.Position);
                    }
                    EmitShift(x, t, R8);
                    x.Shr64Cl(R9);
                    x.Add32RegReg(RAX, R9);
                    if (ticksReady >= 0)
                        x.PatchRel32(ticksReady, x.Position);
                    x.PatchRel32(notCounting, x.Position);
                }
                if (!Is32(t)) x.And32Imm(RAX, 0xFFFF);
                x.Ret();
                x.PatchRel32(slow, x.Position);
            }
            call("advance");
            x.Mov32(RAX, R11, regOff);
            if (reg == 1)
            {
                x.And32Imm(RAX, ReadMask(t));
                x.MovMem32(R10, NValue, RAX);
                EmitSetNewIntrMode(x, t);
            }
            else
            {
                if (!Is32(t)) x.And32Imm(RAX, 0xFFFF);
                x.MovMem32(R10, NValue, RAX);
            }
            call("deferLimit");
            x.MovMem32(R10, NLimit, RAX);
            x.Mov32(RAX, R10, NValue);
            x.Ret();
        }

        // Write(t, reg, EDX value, R8D size): the timers advance first (the time before the
        // write belongs to the old values); the value merges into the register's low lane;
        // COUNT / TARGET store, MODE goes through WriteMode; then the defer limit again.
        private static void EmitWrite(X64Emitter x, int t, int reg, Action<string> call)
        {
            int countOff = CountOff[t], modeOff = countOff + 4, regOff = countOff + reg * 4;
            x.MovMem32(R10, NValue, RDX);
            x.MovMem32(R10, NSize, R8);
            call("advance");
            // MergeValue at lane 0.
            x.Mov32(RDX, R10, NValue);
            x.Mov32(RAX, R11, regOff);
            x.Mov32(R8, R10, NSize);
            x.Cmp32Imm(R8, 2);
            int word = x.JeRel32Placeholder();
            x.MovReg32Imm32(R9, 0xFF);
            x.Cmp32Imm(R8, 0);
            int isByte = x.JeRel32Placeholder();
            x.MovReg32Imm32(R9, 0xFFFF);
            x.PatchRel32(isByte, x.Position);
            x.And32RegReg(RDX, R9);
            x.Not32(R9);
            x.And32RegReg(RAX, R9);
            x.Or32RegReg(RDX, RAX);
            x.PatchRel32(word, x.Position);                              // EDX = merged
            if (reg != 1)
            {
                if (!Is32(t)) x.And32Imm(RDX, 0xFFFF);
                x.MovMem32(R11, regOff, RDX);
            }
            else
            {
                // WriteMode: COUNT reset, the flags carried; acknowledged unless an enabled
                // target / overflow condition is still pending.
                x.Mov32(RAX, R11, modeOff);                              // old
                x.And32Imm(RDX, WritableMask(t));
                x.MovReg32Reg32(RCX, RAX);
                x.And32Imm(RCX, 0x1C00);
                x.Or32RegReg(RDX, RCX);                                  // the new MODE
                x.MovMem32Imm32(R11, countOff, 0);
                x.MovMem32(R11, modeOff, RDX);
                x.Test32Imm(RAX, (int)(ModeTargetReached | ModeOverflowReached));
                int acknowledge = x.JzRel32Placeholder();
                x.Test32Imm(RAX, (int)(ModeIrqOnTarget | ModeIrqOnOverflow));
                int pending = x.JnzRel32Placeholder();
                x.PatchRel32(acknowledge, x.Position);
                EmitSetNewIntrMode(x, t);
                x.PatchRel32(pending, x.Position);
                x.MovMem32Imm32(R10, NDivider + t * 4, 0);
                // ShouldStartStopped.
                x.Mov32(RAX, R11, modeOff);
                x.MovMem8Imm8(R10, NStopped + t, 0);
                x.Test32Imm(RAX, (int)ModeEnableGate);
                int running = x.JzRel32Placeholder();
                x.And32Imm(RAX, 0x6);
                int running2;
                if (t == 2 || t == 4 || t == 5)
                {
                    x.Test32Imm(RAX, 0x2);                               // (gate & 1) == 0 stops
                    running2 = x.JnzRel32Placeholder();
                }
                else
                {
                    x.Cmp32Imm(RAX, 4);                                  // gate >= 2 stops
                    running2 = x.JbRel32Placeholder();
                }
                x.MovMem8Imm8(R10, NStopped + t, 1);
                x.PatchRel32(running, x.Position);
                x.PatchRel32(running2, x.Position);
                EmitRefreshActiveBit(x, t);
            }
            call("deferLimit");
            x.MovMem32(R10, NLimit, RAX);
            x.Ret();
        }
    }
}
