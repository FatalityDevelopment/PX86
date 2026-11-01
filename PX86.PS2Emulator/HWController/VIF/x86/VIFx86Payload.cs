using PX86;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  The UNPACK payload feed, as native code.
    //
    //  Geometry arrives as UNPACK commands whose payload is hundreds or thousands of
    //  32-bit words. Every one of those words used to travel through ProcessWord's six
    //  guards, ProcessPayloadWord's switch, and a recomputation of NUM that divides -- per
    //  word. None of those guards can change their answer while a payload is being
    //  consumed: a stall, a synchronized-command latch and a VU launch can only arise in
    //  ProcessCommand, which does not run until the payload ends.
    //
    //  So the run is emitted as one loop: read the word and its qword slot out of the
    //  retained input ring, store it in the payload buffer, advance five counters, repeat.
    //
    //  The loop deliberately stops one word short of completing the command. That last
    //  word goes through the managed ProcessPayloadWord exactly as before, which is what
    //  runs the completion -- DecodeAndWriteUnpack, the microprogram upload, the state
    //  teardown. Nothing about finishing a command is duplicated here.
    //
    //  NUM is not recomputed per word either. It is only observable through RAM.HW_REGS,
    //  which Commit writes after the drain pass, so the caller computes it once when the
    //  run ends -- the same value the guest would have read.
    // ======================================================================================
    internal static unsafe partial class VIFx86
    {
        // int DrainUnpackPayload(int maxWords) -- returns how many words it consumed.
        //
        // The caller has already established that the unit is not stalled, has no latched
        // synchronized command, is not mid-DIRECT, and is more than one word from the end
        // of an UNPACK payload.
        private static void EmitDrainUnpackPayload(X64Emitter x, VifRuntimeState* state)
        {
            // Keep cursors in registers, but also collapse all invariant loop guards into
            // one run-length calculation.  The old native loop still tested maxWords,
            // command-end, source-end and UnpackWordsRemaining on every source word.
            x.Push(RBX);
            x.Push(R12);
            x.Push(RSI);
            x.Push(RDI);

            x.MovReg64Imm64(R11, (long)state);
            x.Xor32RegReg(RAX, RAX);                    // consumed / return value
            x.Mov32(R8, R11, St.PendingCommandWords);  // command words left
            x.Mov32(R9, R11, St.DeferredInputRead);    // source word index
            x.Mov32(R10, R11, St.UnpackWordsRemaining);// unpack words left
            x.Mov32(RDX, R11, St.UnpackPayloadOffset); // payload WORD index
            x.Shr32Imm(RDX, 2);
            x.Mov32(R12, R11, St.UnpackPayloadBytes);  // payload WORD capacity
            x.Shr32Imm(R12, 2);

            // ECX = min(maxWords, PendingCommandWords-1,
            //           DeferredInputCount-DeferredInputRead, UnpackWordsRemaining).
            x.MovReg32Reg32(RBX, R8);
            x.Add32Imm(RBX, -1);
            x.Cmp32RegReg(RCX, RBX);
            x.Cmovg32RegReg(RCX, RBX);
            x.Mov32(RBX, R11, St.DeferredInputCount);
            x.Sub32RegReg(RBX, R9);
            x.Cmp32RegReg(RCX, RBX);
            x.Cmovg32RegReg(RCX, RBX);
            x.Cmp32RegReg(RCX, R10);
            x.Cmovg32RegReg(RCX, R10);
            x.Cmp32Imm(RCX, 0);
            int noRun = x.JleRel32Placeholder();

            // R12D keeps the whole run length. RBX is only the prefix which still
            // fits in the staging buffer. The old emitter copied ONE DWORD per loop
            // iteration and paid seven cursor/branch instructions around every word.
            // REP MOVSD is exactly this contiguous copy and lets the CPU's string-copy
            // engine consume the whole prefix while we update the VIF cursors once.
            x.MovReg32Reg32(R12, RCX);
            x.Mov32(RBX, R11, St.UnpackPayloadBytes);
            x.Shr32Imm(RBX, 2);
            x.Sub32RegReg(RBX, RDX);
            x.Cmp32Imm(RBX, 0);
            int noCopy = x.JleRel32Placeholder();
            x.Cmp32RegReg(RBX, R12);
            x.Cmovg32RegReg(RBX, R12);
            x.Cmp32Imm(RBX, 0);
            int noCopy2 = x.JleRel32Placeholder();

            // RSI = &DeferredInputWords[sourceIndex]
            x.Lea64(RSI, R11, St.DeferredInputWords);
            x.MovReg32Reg32(RAX, R9);
            x.Shl64Imm(RAX, 2);
            x.Add64RegReg(RSI, RAX);
            // RDI = &UnpackPayload[payloadWordIndex]
            x.Lea64(RDI, R11, St.UnpackPayload);
            x.MovReg32Reg32(RAX, RDX);
            x.Shl64Imm(RAX, 2);
            x.Add64RegReg(RDI, RAX);
            x.MovReg32Reg32(RCX, RBX);
            // rep movsd
            x.Code.Add(0xF3);
            x.Code.Add(0xA5);
            x.Add32RegReg(RDX, RBX);

            x.PatchRel32(noCopy, x.Position);
            x.PatchRel32(noCopy2, x.Position);

            // Every source word in the run is consumed even if staging filled; only
            // the prefix represented by RBX advances UnpackPayloadOffset.
            x.Sub32RegReg(R8, R12);
            x.Sub32RegReg(R10, R12);
            x.Add32RegReg(R9, R12);
            x.MovReg32Reg32(RAX, R12);

            int done = x.Position;
            x.PatchRel32(noRun, done);

            x.MovMem32(R11, St.PendingCommandWords, R8);
            x.MovMem32(R11, St.UnpackWordsRemaining, R10);
            x.MovMem32(R11, St.DeferredInputRead, R9);

            x.Mov32(RBX, R11, St.PayloadIndex);
            x.Add32RegReg(RBX, RAX);
            x.MovMem32(R11, St.PayloadIndex, RBX);

            x.Shl32Imm(RDX, 2);
            x.MovMem32(R11, St.UnpackPayloadOffset, RDX);

            // Slot/stream state is only observable after this routine returns.
            x.Cmp32Imm(RAX, 0);
            int noWords = x.JzRel32Placeholder();
            x.MovReg32Reg32(RBX, R9);
            x.Add32Imm(RBX, -1);
            x.Lea64(R10, R11, St.DeferredInputSlots);
            x.Add64RegReg(R10, RBX);
            x.Movzx32FromMem8(RBX, R10, 0);
            x.And32Imm(RBX, 0x3);
            x.MovMem32(R11, St.ActiveWordInQword, RBX);
            x.Add32Imm(RBX, 1);
            x.And32Imm(RBX, 0x3);
            x.MovMem32(R11, St.StreamWordOffset, RBX);
            x.PatchRel32(noWords, x.Position);

            x.Pop(RDI);
            x.Pop(RSI);
            x.Pop(R12);
            x.Pop(RBX);
            x.Ret();
        }

        // ==================================================================================
        //  int DrainDirectWords(int maxWords)
        //
        //  DIRECT and DIRECTHL stream raw qwords to GIF PATH2. Three of every four words
        //  are nothing but a store into the staging qword and two cursor bumps; only the
        //  fourth reaches the GIF. All four used to be a managed ProcessWord call.
        //
        //  This consumes words while the staging qword is still incomplete, so the word
        //  that completes it -- and only that word -- takes the managed path that owns the
        //  PATH2 hand-off. Nothing about sending a qword is duplicated here.
        //
        //  The caller has established that the unit is mid-DIRECT, is not stalled, has no
        //  latched synchronized command, and that the GIF is not holding PATH2 off.
        // ==================================================================================
        private static void EmitDrainDirectWords(X64Emitter x, VifRuntimeState* state)
        {
            x.Push(RBX);

            x.MovReg64Imm64(R11, (long)state);
            x.Xor32RegReg(RAX, RAX);                 // consumed
            x.Mov32(RBX, R11, St.DirectWordCount);   // 0..2 here
            x.Mov32(R9, R11, St.DeferredInputRead);  // source word index

            // ECX = min(maxWords, 3-DirectWordCount,
            //           DeferredInputCount-DeferredInputRead).
            x.MovReg32Imm32(R8, 3);
            x.Sub32RegReg(R8, RBX);
            x.Cmp32RegReg(RCX, R8);
            x.Cmovg32RegReg(RCX, R8);
            x.Mov32(R8, R11, St.DeferredInputCount);
            x.Sub32RegReg(R8, R9);
            x.Cmp32RegReg(RCX, R8);
            x.Cmovg32RegReg(RCX, R8);
            x.Cmp32Imm(RCX, 0);
            int noRun = x.JleRel32Placeholder();

            int loop = x.Position;
            x.Mov32BaseIndexScale4Disp32(RDX, R11, R9, St.DeferredInputWords);
            x.MovMem32BaseIndexScale4Disp32(R11, RBX, St.DirectWords, RDX);
            x.Add32Imm(RBX, 1);
            x.Add32Imm(R9, 1);
            x.Add32Imm(RAX, 1);
            x.Add32Imm(RCX, -1);
            x.Cmp32Imm(RCX, 0);
            int again = x.JgRel32Placeholder();
            x.PatchRel32(again, loop);

            x.PatchRel32(noRun, x.Position);
            x.MovMem32(R11, St.DirectWordCount, RBX);
            x.MovMem32(R11, St.DeferredInputRead, R9);

            x.Cmp32Imm(RAX, 0);
            int noWords = x.JzRel32Placeholder();
            x.MovReg32Reg32(R10, R9);
            x.Add32Imm(R10, -1);
            x.Lea64(RDX, R11, St.DeferredInputSlots);
            x.Add64RegReg(RDX, R10);
            x.Movzx32FromMem8(R10, RDX, 0);
            x.And32Imm(R10, 0x3);
            x.MovMem32(R11, St.ActiveWordInQword, R10);
            x.Add32Imm(R10, 1);
            x.And32Imm(R10, 0x3);
            x.MovMem32(R11, St.StreamWordOffset, R10);
            x.PatchRel32(noWords, x.Position);

            x.Pop(RBX);
            x.Ret();
        }
    }
}
