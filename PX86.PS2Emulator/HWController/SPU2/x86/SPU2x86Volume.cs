using PX86;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  A voice's volume sweep, emitted.
    //
    //  One sweep per channel, stepped once per sample for every voice whether or not the
    //  voice is audible. The register decides everything -- direction, linear or
    //  exponential, rate -- and all three words it steps live in the voice's state block,
    //  so the whole thing runs here.
    //
    //  The shift field indexes the same two tables the envelope uses, so there is no
    //  variable shift and the state pointer never has to leave RCX.
    // ======================================================================================
    internal static unsafe partial class SPU2x86
    {
        // RCX state, RDX regs. Scratch: volatile RAX, R8, R9, R10, R11 only.
        private static void EmitVolumeSlide(X64Emitter x, int regOffset, int counterOffset,
            int valueOffset)
        {
            var toDone = new System.Collections.Generic.List<int>();

            // Entire sweep uses volatile GPRs only. This is called twice for every voice
            // every sample, so touching R12-R14 here would force six save/restore
            // instructions around every SampleVoice call.
            x.TestMem8Imm8(RCX, regOffset + 1, 0x80);
            toDone.Add(x.JzRel32Placeholder());
            x.Movzx32FromMem16(RAX, RCX, regOffset);

            // R10=shift, R11=signed step seed, R8=counter increment, R9=level step.
            x.MovReg32Reg32(R10, RAX);
            x.Shr32Imm(R10, 2);
            x.And32Imm(R10, 0x1F);

            x.MovReg32Reg32(R11, RAX);
            x.And32Imm(R11, 0x3);
            x.Neg32(R11);
            x.Add32Imm(R11, 7);
            x.Test32Imm(RAX, 0x2000);
            int notDecreasing = x.JzRel32Placeholder();
            x.Not32(R11);
            x.PatchRel32(notDecreasing, x.Position);

            x.MovReg64Imm64(R8, counterIncBase);
            x.Mov32BaseIndexScale4(R8, R8, R10);

            x.MovReg64Imm64(R9, levelShiftBase);
            x.Mov32BaseIndexScale4(R9, R9, R10);
            x.Imul32RegReg(R9, R11);

            x.Test32Imm(RAX, 0x4000);
            int notExponential = x.JzRel32Placeholder();
            {
                x.Test32Imm(RAX, 0x2000);
                int decreasing = x.JnzRel32Placeholder();
                {
                    x.Mov32(R11, RCX, valueOffset);
                    x.Cmp32Imm(R11, 0x6000);
                    int notHigh = x.JleRel32Placeholder();
                    x.Shr32Imm(R8, 2);
                    x.PatchRel32(notHigh, x.Position);
                }
                int afterExponential = x.JmpRel32Placeholder();
                x.PatchRel32(decreasing, x.Position);
                {
                    x.Mov32(R11, RCX, valueOffset);
                    x.Imul32RegReg(R9, R11);
                    x.Sar32Imm(R9, 15);
                    x.Shl32Imm(R9, 16);
                    x.Sar32Imm(R9, 16);
                }
                x.PatchRel32(afterExponential, x.Position);
            }
            x.PatchRel32(notExponential, x.Position);

            // Slowest setting (step==3 && shift==31) is the only legal complete stall.
            x.MovReg32Reg32(R11, RAX);
            x.And32Imm(R11, 0x3);
            x.Cmp32Imm(R11, 3);
            int mayStall = x.JzRel32Placeholder();
            int forceRate = x.JmpRel32Placeholder();
            x.PatchRel32(mayStall, x.Position);
            x.Cmp32Imm(R10, 0x1F);
            int rateOk = x.JzRel32Placeholder();
            x.PatchRel32(forceRate, x.Position);
            x.Cmp32Imm(R8, 1);
            int alreadyFast = x.JgeRel32Placeholder();
            x.MovReg32Imm32(R8, 1);
            x.PatchRel32(alreadyFast, x.Position);
            x.PatchRel32(rateOk, x.Position);

            x.Mov32(R10, RCX, counterOffset);
            x.Add32RegReg(R10, R8);

            // An exponential decrease already carries its sign; everything else takes it
            // from the phase bit.
            x.Test32Imm(RAX, 0x4000);
            int notExpForPhase = x.JzRel32Placeholder();
            x.Test32Imm(RAX, 0x2000);
            int skipPhase = x.JnzRel32Placeholder();
            x.PatchRel32(notExpForPhase, x.Position);
            x.Test32Imm(RAX, 0x1000);
            int noPhase = x.JzRel32Placeholder();
            x.Neg32(R9);
            x.PatchRel32(noPhase, x.Position);
            x.PatchRel32(skipPhase, x.Position);

            x.Cmp32Imm(R10, unchecked((int)0x8000));
            int stepNow = x.JaeRel32Placeholder();
            x.MovMem32(RCX, counterOffset, R10);
            toDone.Add(x.JmpRel32Placeholder());
            x.PatchRel32(stepNow, x.Position);

            x.MovMem32Imm32(RCX, counterOffset, 0);
            x.Mov32(R10, RCX, valueOffset);
            x.Add32RegReg(R10, R9);

            x.Test32Imm(RAX, 0x2000);
            int decreasingClamp = x.JnzRel32Placeholder();
            {
                x.MovReg32Imm32(R8, -32768);
                x.MovReg32Imm32(R11, 32767);
                int haveRange = x.JmpRel32Placeholder();
                x.PatchRel32(decreasingClamp, x.Position);
                {
                    x.Xor32RegReg(R8, R8);
                    x.MovReg32Imm32(R11, 32767);
                    x.Test32Imm(RAX, 0x4000);
                    int exponentialRange = x.JnzRel32Placeholder();
                    x.Test32Imm(RAX, 0x1000);
                    int positiveRange = x.JzRel32Placeholder();
                    x.MovReg32Imm32(R8, -32768);
                    x.Xor32RegReg(R11, R11);
                    x.PatchRel32(exponentialRange, x.Position);
                    x.PatchRel32(positiveRange, x.Position);
                }
                x.PatchRel32(haveRange, x.Position);
            }

            x.Cmp32RegReg(R10, R8);
            x.Cmovl32RegReg(R10, R8);
            x.Cmp32RegReg(R10, R11);
            x.Cmovg32RegReg(R10, R11);
            x.MovMem32(RCX, valueOffset, R10);

            int done = x.Position;
            foreach (int site in toDone)
                x.PatchRel32(site, done);
        }
    }
}
