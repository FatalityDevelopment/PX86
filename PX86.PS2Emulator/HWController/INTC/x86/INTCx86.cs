using System;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  The EE interrupt controller, as native code: INTC_STAT raises and acknowledges,
    //  INTC_MASK writes, and the EE CPU's interrupt lines (Cause.IP2 from STAT & MASK,
    //  Cause.IP3 from the DMAC, the DMAC's CPCOND0) with the interrupt arm -- set once
    //  while a line is up (InterruptExecCount = COUNT + 5), dropped when none is. Raisers on
    //  other threads (VU1 on its own thread) and the EE thread meet in a spin lock that is
    //  only ever taken inside these entries, so no holder can be suspended in it.
    //
    //  Entries (Win64 leaf, volatile registers only):
    //    Raise(uint bits)        STAT |= bits (atomic), IP2
    //    Clear(uint bits)        STAT &= ~bits (atomic), IP2      (also a STAT write's ack)
    //    WriteMask(uint value)   MASK ^= value & 0xFFFF, IP2
    //    Check()                 IP2
    //    DmacLine(int active)    IP3
    //    DmacState(int cpcond0, int active)   Cause bit 23 and IP3
    // ======================================================================================
    internal static unsafe class IntcNative
    {
        [StructLayout(LayoutKind.Explicit)]
        internal struct State
        {
            [FieldOffset(0x00)] public uint Lock;
            [FieldOffset(0x08)] public ulong Cpr;       // uint*: the EE's COP0 registers
            [FieldOffset(0x10)] public ulong EeRun;     // the EE run state (pendingInterrupt, InterruptExecCount)
        }

        private const int NLock = 0x00, NCpr = 0x08, NEeRun = 0x10;
        private const int Cause = 13 * 4, Count = 9 * 4;
        private const int PendingInterrupt = 0x00, InterruptExecCount = 0x48;
        private const int Stat = 0xF000, Mask = 0xF010;

        internal static readonly State* Ptr = (State*)NativeMemory.AllocZeroed((nuint)sizeof(State));

        internal static delegate* unmanaged[SuppressGCTransition]<uint, void> Raise;
        internal static delegate* unmanaged[SuppressGCTransition]<uint, void> Clear;
        internal static delegate* unmanaged[SuppressGCTransition]<uint, void> WriteMask;
        internal static delegate* unmanaged[SuppressGCTransition]<void> Check;
        internal static delegate* unmanaged[SuppressGCTransition]<int, void> DmacLine;
        internal static delegate* unmanaged[SuppressGCTransition]<int, int, void> DmacState;
        // For emitted callers.
        internal static long RaiseEntry, ClearEntry, WriteMaskEntry, DmacStateEntry;

        private static GCHandle regsPin;
        private static bool built;

        internal static void Install(EE.EE ee)
        {
            Build();
            Ptr->Cpr = ee != null ? (ulong)ee.CPr : 0;
            Ptr->EeRun = ee != null ? (ulong)ee.runState : 0;
        }

        internal static void Build()
        {
            if (built)
                return;
            built = true;
            if (!regsPin.IsAllocated)
                regsPin = GCHandle.Alloc(PX86.PS2Emulator.Memory.RAM.HW_REGS, GCHandleType.Pinned);
            long regs = (long)regsPin.AddrOfPinnedObject();
            var x = new X64Emitter();

            // R9 = State, R11 = the register file, both loaded by every entry.
            void Bases()
            {
                x.MovReg64Imm64(R9, (long)Ptr);
                x.MovReg64Imm64(R11, regs);
            }
            void Acquire()
            {
                int spin = x.Position;
                x.MovReg32Imm32(RAX, 1);
                x.U8(0x41); x.U8(0x87); x.U8(0x01);                      // xchg [r9], eax
                x.Test32RegReg(RAX, RAX);
                int got = x.JzRel32Placeholder();
                x.U8(0xF3); x.U8(0x90);                                  // pause
                x.PatchRel32(x.JmpRel32Placeholder(), spin);
                x.PatchRel32(got, x.Position);
            }
            // ECX = Cause as it should be: stored, then the arm set or dropped.
            void StoreCauseAndArm()
            {
                x.Mov64(R8, R9, NCpr);
                x.MovMem32(R8, Cause, RCX);
                x.Mov64(R10, R9, NEeRun);
                x.Test32Imm(RCX, 0xC00);
                int noLine = x.JzRel32Placeholder();
                x.CmpMem8Imm8(R10, PendingInterrupt, 0);
                int armed = x.JnzRel32Placeholder();
                x.MovMem8Imm8(R10, PendingInterrupt, 1);
                x.Mov32(RDX, R8, Count);
                x.Add32Imm(RDX, 5);
                x.MovMem32(R10, InterruptExecCount, RDX);
                int done = x.JmpRel32Placeholder();
                x.PatchRel32(noLine, x.Position);
                x.MovMem8Imm8(R10, PendingInterrupt, 0);
                x.PatchRel32(armed, x.Position);
                x.PatchRel32(done, x.Position);
            }
            // IP2 from STAT & MASK, under the lock; then the lock released.
            void Ip2AndRelease()
            {
                x.CmpMem64Imm8(R9, NCpr, 0);
                int skip = x.JeRel32Placeholder();
                x.Mov32(RDX, R11, Stat);
                x.Mov32(RAX, R11, Mask);
                x.And32RegReg(RDX, RAX);
                x.And32Imm(RDX, 0x7FFF);
                x.Mov64(R8, R9, NCpr);
                x.Mov32(RCX, R8, Cause);
                x.And32Imm(RCX, ~0x400);
                x.Test32RegReg(RDX, RDX);
                int off = x.JzRel32Placeholder();
                x.Or32Imm(RCX, 0x400);
                x.PatchRel32(off, x.Position);
                StoreCauseAndArm();
                x.PatchRel32(skip, x.Position);
                x.MovMem32Imm32(R9, NLock, 0);
                x.Ret();
            }

            int eRaise = x.Position;
            Bases();
            x.U8(0xF0); x.U8(0x41); x.U8(0x09); x.U8(0x8B); x.I32(Stat); // lock or [r11+Stat], ecx
            Acquire();
            Ip2AndRelease();

            int eClear = x.Position;
            Bases();
            x.Not32(RCX);
            x.U8(0xF0); x.U8(0x41); x.U8(0x21); x.U8(0x8B); x.I32(Stat); // lock and [r11+Stat], ecx
            Acquire();
            Ip2AndRelease();

            int eWriteMask = x.Position;
            Bases();
            x.And32Imm(RCX, 0xFFFF);
            x.MovReg32Reg32(R10, RCX);
            Acquire();
            x.Mov32(RAX, R11, Mask);
            x.Xor32RegReg(RAX, R10);
            x.MovMem32(R11, Mask, RAX);
            Ip2AndRelease();

            int eCheck = x.Position;
            Bases();
            Acquire();
            Ip2AndRelease();

            int eDmacLine = x.Position;
            Bases();
            x.MovReg32Reg32(R10, RCX);
            Acquire();
            {
                x.CmpMem64Imm8(R9, NCpr, 0);
                int skip = x.JeRel32Placeholder();
                x.Mov64(R8, R9, NCpr);
                x.Mov32(RCX, R8, Cause);
                x.And32Imm(RCX, ~0x800);
                x.Test32RegReg(R10, R10);
                int off = x.JzRel32Placeholder();
                x.Or32Imm(RCX, 0x800);
                x.PatchRel32(off, x.Position);
                StoreCauseAndArm();
                x.PatchRel32(skip, x.Position);
                x.MovMem32Imm32(R9, NLock, 0);
                x.Ret();
            }

            int eDmacState = x.Position;
            Bases();
            x.MovReg32Reg32(R10, RCX);
            x.MovReg32Reg32(R11, RDX);
            Acquire();
            {
                x.CmpMem64Imm8(R9, NCpr, 0);
                int skip = x.JeRel32Placeholder();
                x.Mov64(R8, R9, NCpr);
                x.Mov32(RCX, R8, Cause);
                x.And32Imm(RCX, ~((1 << 23) | 0x800));
                x.Test32RegReg(R10, R10);
                int noCond = x.JzRel32Placeholder();
                x.Or32Imm(RCX, 1 << 23);
                x.PatchRel32(noCond, x.Position);
                x.Test32RegReg(R11, R11);
                int off = x.JzRel32Placeholder();
                x.Or32Imm(RCX, 0x800);
                x.PatchRel32(off, x.Position);
                StoreCauseAndArm();
                x.PatchRel32(skip, x.Position);
                x.MovMem32Imm32(R9, NLock, 0);
                x.Ret();
            }

            IntPtr code = JITx86ExecutableMemory.Allocate(x, x.Code.Count);
            JITx86ExecutableMemory.NameRegionLabels(code, "EE INTC",
                new[] { "raise", "clear", "write mask", "check", "dmac line", "dmac state" },
                new[] { eRaise, eClear, eWriteMask, eCheck, eDmacLine, eDmacState });
            long b = (long)code;
            Raise = (delegate* unmanaged[SuppressGCTransition]<uint, void>)(b + eRaise);
            Clear = (delegate* unmanaged[SuppressGCTransition]<uint, void>)(b + eClear);
            WriteMask = (delegate* unmanaged[SuppressGCTransition]<uint, void>)(b + eWriteMask);
            Check = (delegate* unmanaged[SuppressGCTransition]<void>)(b + eCheck);
            DmacLine = (delegate* unmanaged[SuppressGCTransition]<int, void>)(b + eDmacLine);
            DmacState = (delegate* unmanaged[SuppressGCTransition]<int, int, void>)(b + eDmacState);
            RaiseEntry = b + eRaise;
            ClearEntry = b + eClear;
            WriteMaskEntry = b + eWriteMask;
            DmacStateEntry = b + eDmacState;
        }
    }
}
