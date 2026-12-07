using System;
using O = PX86.DSP16.OpIndexes;
using ICacheEntry = PX86.DSP16.ICacheEntry;

namespace PX86.GCEmulator.DSP
{
    public sealed unsafe partial class X64DspEmitter
    {
        // True is exactly the DSP16 interpreter's 16-condition evaluation;
        // returns the patch site for the *untaken* edge, or -1 for always.
        private int EmitDSPConditionFalse(uint condition)
        {
            if (condition >= 15) return -1;
            GuestRead(0, DSP.SR);
            switch (condition)
            {
                case 0: case 1: case 2: case 3:
                    Mov32(2, 0); ShrImm(2, 2); Xor32(2, 0);
                    if (condition >= 2)
                    {
                        AndImm(2, 2);
                        AndImm(0, 4);
                        Or32(2, 0);
                        Test32(2, 2);
                    }
                    else TestImm(2, 2); // compare SR bits 1 and 3 without an extra AND
                    return Jcc((condition & 1) == 0 ? 5 : 4);
                case 4: case 5: return EmitSimpleDSPCondition(0, 4, (condition & 1) != 0);
                case 6: case 7: return EmitSimpleDSPCondition(0, 1, (condition & 1) != 0);
                case 8: case 9: return EmitSimpleDSPCondition(0, 16, (condition & 1) != 0);
                case 10:
                {
                    // Taken only when OV/TB is set and Z is clear.
                    // Join both failing predicates at a single untaken edge.
                    TestImm(0, 48);
                    int noOV = Jcc(4); // JZ: branch not taken
                    TestImm(0, 4);
                    int hasZ = Jcc(5); // JNZ: branch not taken
                    int taken = Jmp();
                    int notTaken = Length;
                    Patch(noOV, notTaken); Patch(hasZ, notTaken);
                    int result = Jmp(); // patched by branch emitter at guest fallthrough
                    Patch(taken, Length);
                    return result;
                }
                case 11:
                {
                    // Logical complement of condition 10.
                    TestImm(0, 48);
                    int takenNoOV = Jcc(4);
                    TestImm(0, 4);
                    int takenZ = Jcc(5);
                    int notTaken = Jmp();
                    Patch(takenNoOV, Length); Patch(takenZ, Length);
                    return notTaken;
                }
                case 12: case 13: return EmitSimpleDSPCondition(0, 64, (condition & 1) != 0);
                default: return EmitSimpleDSPCondition(0, 2, true);
            }
        }
        private int EmitSimpleDSPCondition(int reg, int mask, bool requireSet)
        {
            TestImm(reg, mask);
            return Jcc(requireSet ? 4 : 5);
        }

        // Input EAX = absolute word address; returns EAX = width of that word.
        // Width is derived from the original byte-chain DSP16 opcode table.
        // This is native table lookup, not a call into the decoder/interpreter.
        private void EmitDSPWordWidth()
        {
            ReadDSPWord(true);
            Load64(11, 3, JITx86_DSP.OffsetWidthTable);
            Load8Indexed(0, 11, 0, 0);
            Test32(0, 0);
            int exists = Jcc(5);
            Error(DSP.UnknownInstruction);
            Patch(exists, Length);
        }

        private void EmitDSPCheckLoopStackRoom()
        {
            Load64(8, 3, JITx86_DSP.OffsetStackDepth);
            Cmp8ImmMemory(8, 0, 8);
            stackFaultBranches.Add(Jcc(3)); // JAE: stack 0 full
            Cmp8ImmMemory(8, 2, 4);
            stackFaultBranches.Add(Jcc(3)); // JAE: stack 2 full
            Cmp8ImmMemory(8, 3, 4);
            stackFaultBranches.Add(Jcc(3)); // JAE: stack 3 full
            // Fault-only exit is already emitted once by EmitSharedStackFault.
            // The ordinary case falls directly into the three word stores.
        }

        // DSP word-width lookahead is immutable for this native head: the
        // referenced IRAM/IROM word is registered as a reverse cache owner.
        // A zero width uses the existing dynamic decoder and fault path.
        internal int AheadWordWidth;

        private bool EmitPrimaryBranches(ref ICacheEntry op, ushort pc, out bool terminal)
        {
            terminal = true;
            ushort nextPC = unchecked((ushort)(pc + op.Width));
            int nextBankIndex = (pc & 0x8000) != 0 ? (nextPC - 0x8000) & 0xFFFF : nextPC;
            int d = Register(op.Reg0);
            switch (op.Index)
            {
                case O.ASM_JMP: case O.ASM_JR:
                case O.ASM_CALL: case O.ASM_CALLR:
                case O.ASM_RET: case O.ASM_RTI:
                {
                    Store16Imm(13, JITx86_DSP.OffsetGlobalIndex, nextBankIndex);
                    int skip = EmitDSPConditionFalse(op.Flags);
                    int targetWord = (ushort)(op.Immediate - (pc & 0x8000));
                    bool constantBankTarget = (op.Index is O.ASM_JMP or O.ASM_CALL) &&
                        targetWord < 4096;
                    // CALL/RET/RTI hold a 16-bit target in EDX across the
                    // stack operation (push/pop use EAX, R8, R9 only).
                    int targetReg = 0;
                    if (op.Index is O.ASM_CALL or O.ASM_CALLR)
                    {
                        // A statically decoded same-bank CALL does not need
                        // its immediate target held across the ST0 stack push.
                        // The push still faults/updates its stack exactly as
                        // before, and the target is committed immediately
                        // afterward as a literal guest word index.
                        if (!constantBankTarget)
                        {
                            if (op.Index == O.ASM_CALLR) GuestRead(2, d);
                            else Mov32Imm(2, (ushort)op.Immediate);
                            targetReg = 2;
                        }
                        GuestRead(0, 12);
                        PushDSPStack(0);
                        GuestWriteImmediate(12, nextPC);
                    }
                    else if (op.Index is O.ASM_RET or O.ASM_RTI)
                    {
                        if (op.Index == O.ASM_RTI)
                        {
                            Load64(8, 3, JITx86_DSP.OffsetStackDepth);
                            Load8(9, 8, 1); Test32(9, 9);
                            int room = Jcc(5); Error(DSP.StackFault); Patch(room, Length);
                        }
                        GuestRead(2, 12);
                        targetReg = 2;
                        PopDSPStack(0);
                        GuestWrite(12, 0);
                        if (op.Index == O.ASM_RTI)
                        {
                            GuestRead(0, 13); GuestWrite(DSP.SR, 0); ModeKnown = 0;
                            PopDSPStack(1); GuestWrite(13, 0);
                        }
                    }
                    else if (op.Index == O.ASM_JR) GuestRead(0, d);
                    else if (!constantBankTarget) Mov32Imm(0, op.Immediate);
                    // When JMP/CALL remains in the decoded physical bank,
                    // write the constant target directly. No temporary EAX
                    // immediate or cold-address store/load is required.
                    // Dynamic targets still use the existing native decoder.
                    if (constantBankTarget)
                        Store16Imm(13, JITx86_DSP.OffsetGlobalIndex, targetWord);
                    else if (targetReg == 2)
                        EmitDynamicTarget(2, word16: true);
                    else
                        EmitDynamicTarget(0);
                    if (skip >= 0 && op.ExtIndex == 0)
                    {
                        // A conditional branch that is NOT taken continues
                        // compiling straight-line guest instructions. Its
                        // taken edge retires and links directly, with exactly
                        // the same loop-end and cycle semantics.
                        EmitRetireTakenBranch(pc, op.Width);
                        Patch(skip, Length);
                        terminal = false;
                    }
                    else if (skip >= 0) Patch(skip, Length);
                    return true;
                }
                case O.ASM_IF:
                {
                    Store16Imm(13, JITx86_DSP.OffsetGlobalIndex, nextBankIndex);
                    int conditionFalse = EmitDSPConditionFalse(op.Flags);
                    // IF skips the next FULL instruction only when false.
                    int conditionTrue = Jmp();
                    if (conditionFalse >= 0) Patch(conditionFalse, Length);
                    if (AheadWordWidth != 0)
                    {
                        ushort skipTarget = unchecked((ushort)(nextPC + AheadWordWidth));
                        int sameBankTarget = skipTarget - (pc & 0x8000);
                        if ((uint)sameBankTarget < 4096)
                            Store16Imm(13, JITx86_DSP.OffsetGlobalIndex, sameBankTarget);
                        else
                        {
                            Mov32Imm(0, skipTarget);
                            EmitDynamicTarget(0);
                        }
                    }
                    else
                    {
                        Mov32Imm(0, nextPC);
                        EmitDSPWordWidth();
                        AddImm(0, nextPC);
                        AndImm(0, 0xFFFF);
                        EmitDynamicTarget(0);
                    }
                    if (op.ExtIndex == 0)
                    {
                        EmitRetireTakenBranch(pc, op.Width);
                        terminal = false;
                    }
                    Patch(conditionTrue, Length);
                    return true;
                }
                case O.ASM_LOOP: case O.ASM_LOOPI:
                case O.ASM_BLOOP: case O.ASM_BLOOPI:
                {
                    Store16Imm(13, JITx86_DSP.OffsetGlobalIndex, nextBankIndex);
                    bool registerCount = op.Index is O.ASM_LOOP or O.ASM_BLOOP;
                    bool fixedZero = !registerCount && op.Reserved == 0;
                    bool fixedActive = !registerCount && op.Reserved != 0;
                    int complete = -1;
                    if (fixedActive)
                    {
                        // LOOPI/BLOOPI carry a decoded, immutable count.
                        // Emit only the active path, not a runtime test and
                        // a dead zero-count dynamic width/branch decoder.
                        Store32Imm(3, JITx86_DSP.OffsetColdValue, (ushort)op.Reserved);
                    }
                    else
                    {
                        if (registerCount) ReadDSPRegister(d);
                        else Mov32Imm(0, (ushort)op.Reserved);
                        if (!fixedZero)
                        {
                            Store32(3, JITx86_DSP.OffsetColdValue, 0);
                            Test32(0, 0);
                            int active = Jcc(5);
                            // Register-controlled count zero skips the body.
                            ushort skipPC = op.Index is O.ASM_BLOOP or O.ASM_BLOOPI ? op.Immediate : nextPC;
                            if (AheadWordWidth != 0)
                                Mov32Imm(0, unchecked((ushort)(skipPC + AheadWordWidth)));
                            else
                            {
                                Mov32Imm(0, skipPC);
                                Store32(3, JITx86_DSP.OffsetColdAddress, 0);
                                EmitDSPWordWidth();
                                Load32(2, 3, JITx86_DSP.OffsetColdAddress);
                                Add32(0, 2); AndImm(0, 0xFFFF);
                            }
                            ushort skipDestination = unchecked((ushort)(skipPC + AheadWordWidth));
                            int localSkip = skipDestination - (pc & 0x8000);
                            if (AheadWordWidth != 0 && (uint)localSkip < 4096)
                                Store16Imm(13, JITx86_DSP.OffsetGlobalIndex, localSkip);
                            else EmitDynamicTarget(0);
                            if (op.ExtIndex == 0) EmitRetireTakenBranch(pc, op.Width);
                            complete = Jmp();
                            Patch(active, Length);
                        }
                        else
                        {
                            // Immediate count zero has no active loop path.
                            // Its normal instruction retirement follows this
                            // static skip and returns through the native link.
                            ushort skipPC = op.Index is O.ASM_BLOOP or O.ASM_BLOOPI ? op.Immediate : nextPC;
                            if (AheadWordWidth != 0)
                                Mov32Imm(0, unchecked((ushort)(skipPC + AheadWordWidth)));
                            else
                            {
                                Mov32Imm(0, skipPC);
                                Store32(3, JITx86_DSP.OffsetColdAddress, 0);
                                EmitDSPWordWidth();
                                Load32(2, 3, JITx86_DSP.OffsetColdAddress);
                                Add32(0, 2); AndImm(0, 0xFFFF);
                            }
                            ushort skipDestination = unchecked((ushort)(skipPC + AheadWordWidth));
                            int localSkip = skipDestination - (pc & 0x8000);
                            if (AheadWordWidth != 0 && (uint)localSkip < 4096)
                                Store16Imm(13, JITx86_DSP.OffsetGlobalIndex, localSkip);
                            else EmitDynamicTarget(0);
                            terminal = true;
                            return true;
                        }
                    }
                    EmitDSPCheckLoopStackRoom();
                    if (op.Index is O.ASM_LOOP or O.ASM_LOOPI)
                    {
                        if (AheadWordWidth != 0)
                            Store32Imm(3, JITx86_DSP.OffsetColdAddress,
                                unchecked((ushort)(nextPC + AheadWordWidth - 1)));
                        else
                        {
                            Mov32Imm(0, nextPC);
                            Store32(3, JITx86_DSP.OffsetColdAddress, 0);
                            EmitDSPWordWidth();
                            Load32(2, 3, JITx86_DSP.OffsetColdAddress);
                            Add32(0, 2); SubImm(0, 1); AndImm(0, 0xFFFF);
                            Store32(3, JITx86_DSP.OffsetColdAddress, 0);
                        }
                    }
                    else Store32Imm(3, JITx86_DSP.OffsetColdAddress, op.Immediate);
                    // A dynamic instruction-width lookup may invoke hardware
                    // callbacks after the initial precheck, so retain the
                    // individual fault checks in that uncommon path. With a
                    // statically known width (or BLOOP immediate endpoint),
                    // the checked depths cannot change between the pushes.
                    if (AheadWordWidth == 0 && (op.Index is O.ASM_LOOP or O.ASM_LOOPI))
                    {
                        GuestRead(0, 12); PushDSPStack(0);
                        GuestRead(0, 14); PushDSPStack(2);
                        GuestRead(0, 15); PushDSPStack(3);
                    }
                    else
                    {
                        // The depth pointer R8 from the precheck remains live.
                        GuestRead(0, 12); StoreDSPValidatedLoopStack(0);
                        GuestRead(0, 14); StoreDSPValidatedLoopStack(2);
                        GuestRead(0, 15); StoreDSPValidatedLoopStack(3);
                        // Depth bytes [0,2,3] each increase by exactly one.
                        // The precheck guarantees no byte carry between them.
                        Add32ImmediateMemory(8, 0, 0x01010001);
                    }
                    GuestWriteImmediate(12, nextPC);
                    Load32(0, 3, JITx86_DSP.OffsetColdAddress);
                    GuestWrite(14, 0);
                    Load32(0, 3, JITx86_DSP.OffsetColdValue);
                    GuestWrite(15, 0);
                    if (complete >= 0) Patch(complete, Length);
                    // An active hardware loop falls into its first body word.
                    // The zero register-count path retired and linked above.
                    terminal = op.ExtIndex != 0;
                    return true;
                }
                default:
                    terminal = false;
                    return false;
            }
        }
    }
}
