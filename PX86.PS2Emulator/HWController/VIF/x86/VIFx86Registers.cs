using PX86;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  The VIF register file, as native code.
    //
    //  A guest read of VIF1_STAT used to travel: emitted EE block -> managed reverse-pinvoke
    //  thunk -> HW_Read32U_EE's address switch -> Vif.Read32 -> ReadRegister's range test ->
    //  VifUnit.Read32's switch -> BuildStat. Games spin on that register, so the whole chain
    //  ran per poll. Now the state is blittable, so the same answer is a handful of loads,
    //  shifts and ORs with the unit's state address baked in as an immediate.
    //
    //  Two copies of every routine are built, one per unit, so `id` and the unit's HW_REGS
    //  base are compile-time constants and no routine ever tests which unit it is.
    //
    //  These are the only implementation of what they do for every case they accept. The
    //  managed switch in Unit/Registers.cs remains as the fallback for the two cases worth
    //  leaving alone -- FBRST, which resets the engine, and anything touching STAT while
    //  VIF1 is in reverse-FIFO mode, where FQC is owned by a GS image download. A routine
    //  says so by returning 1, and the caller runs the managed path for that access only.
    // ======================================================================================
    internal static unsafe partial class VIFx86
    {
        // VIF register offsets within a unit, from Vif's own constants.
        private const int REG_STAT = 0x00;
        private const int REG_FBRST = 0x10;
        private const int REG_ERR = 0x20;
        private const int REG_MARK = 0x30;
        private const int REG_CYCLE = 0x40;
        private const int REG_MODE = 0x50;
        private const int REG_NUM = 0x60;
        private const int REG_MASK = 0x70;
        private const int REG_CODE = 0x80;
        private const int REG_ITOPS = 0x90;
        private const int REG_BASE = 0xA0;
        private const int REG_OFST = 0xB0;
        private const int REG_TOPS = 0xC0;
        private const int REG_ITOP = 0xD0;
        private const int REG_TOP = 0xE0;
        private const int REG_R0 = 0x100;
        private const int REG_C0 = 0x140;

        private const int STAT_VEW_BIT = 2;
        private const int STAT_VGW_BIT = 3;
        private const int STAT_MRK_BIT = 6;
        private const int STAT_DBF_BIT = 7;
        private const int STAT_VSS_BIT = 8;
        private const int STAT_VFS_BIT = 9;
        private const int STAT_VIS_BIT = 10;
        private const int STAT_INT_BIT = 11;
        private const int STAT_ER0_BIT = 12;
        private const int STAT_ER1_BIT = 13;
        private const int STAT_FDR_BIT = 23;
        private const int STAT_FQC_SHIFT = 24;

        // ==================================================================================
        //  STAT, assembled from the latches. Leaves the register in EAX.
        //
        //  Every latch is stored as 0 or 1, so folding one into its bit is a load, a shift
        //  and an OR -- no branches, no comparisons, in the exact order BuildStat uses.
        // ==================================================================================
        private static void EmitBuildStat(X64Emitter x, VifRuntimeState* state, int id, int maxFqc)
        {
            x.Mov32(RAX, R11, St.Vps);
            x.And32Imm(RAX, 0x3);

            EmitFoldFlag(x, St.VuExecuting, STAT_VEW_BIT);
            if (id == 1)
                EmitFoldFlag(x, St.GifWait, STAT_VGW_BIT);
            EmitFoldFlag(x, St.MarkDetected, STAT_MRK_BIT);
            if (id == 1)
                EmitFoldFlag(x, St.DoubleBufferFlag, STAT_DBF_BIT);
            EmitFoldFlag(x, St.StalledStop, STAT_VSS_BIT);
            EmitFoldFlag(x, St.StalledForceBreak, STAT_VFS_BIT);
            EmitFoldFlag(x, St.StalledInterrupt, STAT_VIS_BIT);
            EmitFoldFlag(x, St.InterruptDetected, STAT_INT_BIT);
            EmitFoldFlag(x, St.StatErr0, STAT_ER0_BIT);
            EmitFoldFlag(x, St.StatErr1, STAT_ER1_BIT);
            if (id == 1)
                EmitFoldFlag(x, St.FifoDirectionRead, STAT_FDR_BIT);

            // FQC, clamped to [0, maxFqc] and then to five bits. Both clamps are cmov, so
            // the common in-range case costs the same as the out-of-range one.
            x.Mov32(R8, R11, St.Fqc);
            x.Xor32RegReg(R9, R9);
            x.Cmp32Imm(R8, 0);
            x.Cmovl32RegReg(R8, R9);
            x.MovReg32Imm32(R9, maxFqc);
            x.Cmp32RegReg(R8, R9);
            x.Cmovg32RegReg(R8, R9);
            x.And32Imm(R8, 0x1F);
            x.Shl32Imm(R8, STAT_FQC_SHIFT);
            x.Or32RegReg(RAX, R8);
        }

        private static void EmitFoldFlag(X64Emitter x, int stateOffset, int bit)
        {
            x.Mov32(R8, R11, stateOffset);
            x.Shl32Imm(R8, (byte)bit);
            x.Or32RegReg(RAX, R8);
        }

        // ==================================================================================
        //  uint ReadRegister(uint reg, uint* result)
        //
        //  RCX = register offset within the unit, RDX = where to put the value.
        //  Returns 0 when it answered, 1 when the caller must run the managed switch.
        // ==================================================================================
        private static void EmitReadRegister(X64Emitter x, VifRuntimeState* state, int id,
            int maxFqc, uint hwRegsUnitBase)
        {
            x.MovReg64Imm64(R11, (long)state);
            x.And32Imm(RCX, 0x1FF);

            // STAT first: it is the register games poll, so it costs one comparison.
            x.Cmp32Imm(RCX, REG_STAT);
            int notStat = x.JnzRel32Placeholder();
            {
                if (id == 1)
                {
                    // Reverse FIFO: FQC reports the GS image download's backlog, which
                    // only the managed path can see.
                    x.Mov32(RAX, R11, St.FifoDirectionRead);
                    x.Cmp32Imm(RAX, 0);
                    int notDownloading = x.JzRel32Placeholder();
                    x.MovReg32Imm32(RAX, 1);
                    x.Ret();
                    x.PatchRel32(notDownloading, x.Position);
                }

                EmitBuildStat(x, state, id, maxFqc);
                x.MovMem32(RDX, 0, RAX);
                x.Xor32RegReg(RAX, RAX);
                x.Ret();
            }
            x.PatchRel32(notStat, x.Position);

            EmitReadCase(x, REG_MARK, St.Mark, 0xFFFF);
            EmitReadCase(x, REG_ERR, St.Err, -1);
            EmitReadCase(x, REG_CYCLE, St.Cycle, 0xFFFF);
            EmitReadCase(x, REG_MODE, St.Mode, 0x3);
            EmitReadCase(x, REG_NUM, St.Num, 0xFF);
            EmitReadCase(x, REG_MASK, St.Mask, -1);
            EmitReadCase(x, REG_CODE, St.Code, -1);
            EmitReadCase(x, REG_ITOPS, St.Itops, 0x3FF);
            EmitReadCase(x, REG_ITOP, St.Itop, 0x3FF);
            if (id == 1)
            {
                EmitReadCase(x, REG_BASE, St.BaseReg, 0x3FF);
                EmitReadCase(x, REG_OFST, St.Ofst, 0x3FF);
                EmitReadCase(x, REG_TOPS, St.Tops, 0x3FF);
                EmitReadCase(x, REG_TOP, St.Top, 0x3FF);
            }
            for (int i = 0; i < 4; i++)
                EmitReadCase(x, REG_R0 + (i << 4), St.Row + (i << 2), -1);
            for (int i = 0; i < 4; i++)
                EmitReadCase(x, REG_C0 + (i << 4), St.Col + (i << 2), -1);

            // FBRST reads back as zero on hardware.
            x.Cmp32Imm(RCX, REG_FBRST);
            int notFbrst = x.JnzRel32Placeholder();
            x.MovMem32Imm32(RDX, 0, 0);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();
            x.PatchRel32(notFbrst, x.Position);

            // Anything else is plain storage in the EE hardware register file. The unit's
            // base is folded into the pointer, so this is one add and one load.
            x.MovReg64Imm64(R10, (long)(NativeHwRegsBase + hwRegsUnitBase));
            x.Movsxd32To64(RAX, RCX);
            x.Add64RegReg(R10, RAX);
            x.Mov32(RAX, R10, 0);
            x.MovMem32(RDX, 0, RAX);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();
        }

        private static void EmitReadCase(X64Emitter x, int reg, int stateOffset, int mask)
        {
            x.Cmp32Imm(RCX, reg);
            int notThis = x.JnzRel32Placeholder();
            x.Mov32(RAX, R11, stateOffset);
            if (mask != -1)
                x.And32Imm(RAX, mask);
            x.MovMem32(RDX, 0, RAX);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();
            x.PatchRel32(notThis, x.Position);
        }

        // ==================================================================================
        //  int WriteRegister(uint reg, uint value)
        //
        //  RCX = register offset within the unit, RDX = value.
        //  Returns 0 when it handled the write (and committed), 1 when the caller must run
        //  the managed switch. FBRST resets the engine and STAT owns the FIFO direction, so
        //  both stay managed; everything else lands here and falls straight into Commit.
        // ==================================================================================
        private static void EmitWriteRegister(X64Emitter x, VifRuntimeState* state, int id,
            int maxFqc, uint hwRegsUnitBase, out int commitEntryPatchSite)
        {
            x.MovReg64Imm64(R11, (long)state);
            x.And32Imm(RCX, 0x1FF);

            x.Cmp32Imm(RCX, REG_FBRST);
            int notFbrst = x.JnzRel32Placeholder();
            x.MovReg32Imm32(RAX, 1);
            x.Ret();
            x.PatchRel32(notFbrst, x.Position);

            x.Cmp32Imm(RCX, REG_STAT);
            int notStat = x.JnzRel32Placeholder();
            x.MovReg32Imm32(RAX, 1);
            x.Ret();
            x.PatchRel32(notStat, x.Position);

            // Every accepted case ends by jumping to the shared commit tail.
            var toCommit = new System.Collections.Generic.List<int>();

            EmitWriteCase(x, toCommit, REG_ERR, St.Err, 0x7, -1);
            EmitWriteCase(x, toCommit, REG_MARK, St.Mark, 0xFFFF, St.MarkDetected);
            EmitWriteCase(x, toCommit, REG_CYCLE, St.Cycle, 0xFFFF, -1);
            EmitWriteCase(x, toCommit, REG_MODE, St.Mode, 0x3, -1);
            EmitWriteCase(x, toCommit, REG_MASK, St.Mask, -1, -1);
            EmitWriteCase(x, toCommit, REG_ITOPS, St.Itops, 0x3FF, -1);
            EmitWriteCase(x, toCommit, REG_ITOP, St.Itop, 0x3FF, -1);
            if (id == 1)
            {
                EmitWriteCase(x, toCommit, REG_BASE, St.BaseReg, 0x3FF, -1);
                EmitWriteCase(x, toCommit, REG_OFST, St.Ofst, 0x3FF, -1);
                EmitWriteCase(x, toCommit, REG_TOPS, St.Tops, 0x3FF, -1);
                EmitWriteCase(x, toCommit, REG_TOP, St.Top, 0x3FF, -1);
            }
            for (int i = 0; i < 4; i++)
                EmitWriteCase(x, toCommit, REG_R0 + (i << 4), St.Row + (i << 2), -1, -1);
            for (int i = 0; i < 4; i++)
                EmitWriteCase(x, toCommit, REG_C0 + (i << 4), St.Col + (i << 2), -1, -1);

            // NUM and CODE are command-owned shadows: the write is swallowed, but the
            // commit still runs, exactly as the managed switch does.
            x.Cmp32Imm(RCX, REG_NUM);
            int notNum = x.JnzRel32Placeholder();
            toCommit.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notNum, x.Position);

            x.Cmp32Imm(RCX, REG_CODE);
            int notCode = x.JnzRel32Placeholder();
            toCommit.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notCode, x.Position);

            // Plain storage in the EE hardware register file.
            x.MovReg64Imm64(R10, (long)(NativeHwRegsBase + hwRegsUnitBase));
            x.Movsxd32To64(RAX, RCX);
            x.Add64RegReg(R10, RAX);
            x.MovMem32(R10, 0, RDX);

            int commitEntry = x.Position;
            foreach (int site in toCommit)
                x.PatchRel32(site, commitEntry);

            commitEntryPatchSite = commitEntry;
        }

        private static void EmitWriteCase(X64Emitter x, System.Collections.Generic.List<int> toCommit,
            int reg, int stateOffset, int mask, int clearFlagOffset)
        {
            x.Cmp32Imm(RCX, reg);
            int notThis = x.JnzRel32Placeholder();
            if (mask != -1)
                x.And32Imm(RDX, mask);
            x.MovMem32(R11, stateOffset, RDX);
            if (clearFlagOffset != -1)
                x.MovMem32Imm32(R11, clearFlagOffset, 0);
            toCommit.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notThis, x.Position);
        }

        // ==================================================================================
        //  Commit: rebuild STAT and mirror the register file into RAM.HW_REGS.
        //
        //  This runs on every parser tick, so the "nothing changed since last time" test
        //  comes first and is the common answer. ROW and COL are compared and copied as one
        //  16-byte SSE operation each rather than eight scalar ones.
        //
        //  Leaves 0 in EAX, so a write routine can fall straight into it and return.
        // ==================================================================================

        private static void EmitCommit(X64Emitter x, VifRuntimeState* state, int id, int maxFqc,
            uint hwRegsUnitBase, bool entryLoadsState)
        {
            if (entryLoadsState)
                x.MovReg64Imm64(R11, (long)state);

            EmitBuildStat(x, state, id, maxFqc);
            x.MovMem32(R11, St.Stat, RAX);

            var toRewrite = new System.Collections.Generic.List<int>();

            x.CmpMem32Imm8(R11, St.LastCommitValid, 0);
            toRewrite.Add(x.JeRel32Placeholder());

            // The cache holds what RAM.HW_REGS holds: each register that moved is mirrored
            // and cached on its own; the others are left as they are.
            x.MovReg64Imm64(R10, (long)(NativeHwRegsBase + hwRegsUnitBase));
            x.Cmp32(RAX, R11, St.LastCommitStat);
            int statSame = x.JeRel32Placeholder();
            x.MovMem32(R10, REG_STAT, RAX);
            x.MovMem32(R11, St.LastCommitStat, RAX);
            x.PatchRel32(statSame, x.Position);
            void Field(int live, int cache, int reg)
            {
                x.Mov32(R8, R11, live);
                x.Cmp32(R8, R11, cache);
                int same = x.JeRel32Placeholder();
                x.MovMem32(R10, reg, R8);
                x.MovMem32(R11, cache, R8);
                x.PatchRel32(same, x.Position);
            }
            Field(St.Err, St.LastCommitErr, REG_ERR);
            Field(St.Mark, St.LastCommitMark, REG_MARK);
            Field(St.Cycle, St.LastCommitCycle, REG_CYCLE);
            Field(St.Mode, St.LastCommitMode, REG_MODE);
            Field(St.Num, St.LastCommitNum, REG_NUM);
            Field(St.Mask, St.LastCommitMask, REG_MASK);
            Field(St.Code, St.LastCommitCode, REG_CODE);
            Field(St.Itops, St.LastCommitItops, REG_ITOPS);
            Field(St.Itop, St.LastCommitItop, REG_ITOP);
            if (id == 1)
            {
                Field(St.BaseReg, St.LastCommitBaseReg, REG_BASE);
                Field(St.Ofst, St.LastCommitOfst, REG_OFST);
                Field(St.Tops, St.LastCommitTops, REG_TOPS);
                Field(St.Top, St.LastCommitTop, REG_TOP);
            }
            foreach ((int live, int cache, int reg) in new[] { (St.Row, St.LastCommitRow, REG_R0), (St.Col, St.LastCommitCol, REG_C0) })
            {
                x.MovdquLoad(0, R11, live);
                x.MovdquLoad(1, R11, cache);
                x.Pcmpeqd(1, 0);
                x.Movmskps(R8, 1);
                x.Cmp32Imm(R8, 0xF);
                int same = x.JeRel32Placeholder();
                for (int i = 0; i < 4; i++)
                    EmitMirror(x, live + (i << 2), reg + (i << 4));
                x.MovdquStore(R11, cache, 0);
                x.PatchRel32(same, x.Position);
            }
            x.Xor32RegReg(RAX, RAX);
            x.Ret();

            int rewrite = x.Position;
            foreach (int site in toRewrite)
                x.PatchRel32(site, rewrite);

            x.MovReg64Imm64(R10, (long)(NativeHwRegsBase + hwRegsUnitBase));

            EmitMirror(x, St.Stat, REG_STAT);
            EmitMirror(x, St.Err, REG_ERR);
            EmitMirror(x, St.Mark, REG_MARK);
            EmitMirror(x, St.Cycle, REG_CYCLE);
            EmitMirror(x, St.Mode, REG_MODE);
            EmitMirror(x, St.Num, REG_NUM);
            EmitMirror(x, St.Mask, REG_MASK);
            EmitMirror(x, St.Code, REG_CODE);
            EmitMirror(x, St.Itops, REG_ITOPS);
            EmitMirror(x, St.Itop, REG_ITOP);
            if (id == 1)
            {
                EmitMirror(x, St.BaseReg, REG_BASE);
                EmitMirror(x, St.Ofst, REG_OFST);
                EmitMirror(x, St.Tops, REG_TOPS);
                EmitMirror(x, St.Top, REG_TOP);
            }
            for (int i = 0; i < 4; i++)
                EmitMirror(x, St.Row + (i << 2), REG_R0 + (i << 4));
            for (int i = 0; i < 4; i++)
                EmitMirror(x, St.Col + (i << 2), REG_C0 + (i << 4));

            // Refresh the cache the next call compares against.
            x.MovMem32Imm32(R11, St.LastCommitValid, 1);
            EmitCacheStore(x, St.Stat, St.LastCommitStat);
            EmitCacheStore(x, St.Err, St.LastCommitErr);
            EmitCacheStore(x, St.Mark, St.LastCommitMark);
            EmitCacheStore(x, St.Cycle, St.LastCommitCycle);
            EmitCacheStore(x, St.Mode, St.LastCommitMode);
            EmitCacheStore(x, St.Num, St.LastCommitNum);
            EmitCacheStore(x, St.Mask, St.LastCommitMask);
            EmitCacheStore(x, St.Code, St.LastCommitCode);
            EmitCacheStore(x, St.Itops, St.LastCommitItops);
            EmitCacheStore(x, St.Itop, St.LastCommitItop);
            if (id == 1)
            {
                EmitCacheStore(x, St.BaseReg, St.LastCommitBaseReg);
                EmitCacheStore(x, St.Ofst, St.LastCommitOfst);
                EmitCacheStore(x, St.Tops, St.LastCommitTops);
                EmitCacheStore(x, St.Top, St.LastCommitTop);
            }
            x.MovdquLoad(0, R11, St.Row);
            x.MovdquStore(R11, St.LastCommitRow, 0);
            x.MovdquLoad(0, R11, St.Col);
            x.MovdquStore(R11, St.LastCommitCol, 0);

            x.Xor32RegReg(RAX, RAX);
            x.Ret();
        }

        private static void EmitCompare(X64Emitter x, System.Collections.Generic.List<int> toRewrite,
            int liveOffset, int cacheOffset)
        {
            x.Mov32(R8, R11, liveOffset);
            x.Cmp32(R8, R11, cacheOffset);
            toRewrite.Add(x.JnzRel32Placeholder());
        }

        private static void EmitCompareVector(X64Emitter x, System.Collections.Generic.List<int> toRewrite,
            int liveOffset, int cacheOffset)
        {
            x.MovdquLoad(0, R11, liveOffset);
            x.MovdquLoad(1, R11, cacheOffset);
            x.Pcmpeqd(0, 1);
            x.Movmskps(R8, 0);
            x.Cmp32Imm(R8, 0xF);
            toRewrite.Add(x.JnzRel32Placeholder());
        }

        private static void EmitMirror(X64Emitter x, int stateOffset, int registerOffset)
        {
            x.Mov32(RAX, R11, stateOffset);
            x.MovMem32(R10, registerOffset, RAX);
        }

        private static void EmitCacheStore(X64Emitter x, int liveOffset, int cacheOffset)
        {
            x.Mov32(RAX, R11, liveOffset);
            x.MovMem32(R11, cacheOffset, RAX);
        }
    }
}
