using PX86;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    internal static unsafe partial class SPU2x86
    {
        // Private slab ABI: wet input EDI/R12D, result EAX/EDX. All mixer bases
        // and accumulators survive. Address/FIR arithmetic never leaves native code.
        private static void EmitReverb(X64Emitter x, SPU2 spu, int core)
        {
            const int history = 0x60, addresses = 0x460, samples = 0x498, writes = 0x4D0;
            // The 39 samples at R10 + samplesAt by the coefficients at R11 + coefficientsAt, as
            // four partial sums in `sum` (32-bit, wrapping as the scalar sum does). The 40th
            // sample is inside the mirrored history and its coefficient is zero.
            void Fir(byte sum, int samplesAt, int coefficientsAt)
            {
                for (int at = 0; at < 80; at += 16)
                {
                    byte part = at == 0 ? sum : (byte)1;
                    x.MovdquLoad(part, R10, samplesAt + at);
                    x.MovdquLoad(2, R11, coefficientsAt + at);
                    x.Pmaddwd(part, 2);
                    if (at != 0) x.Paddd(sum, 1);
                }
            }
            void Sum(X64Reg target, byte sum)
            {
                x.Pshufd(1, sum, 0x4E); x.Paddd(sum, 1);
                x.Pshufd(1, sum, 0xB1); x.Paddd(sum, 1);
                x.MovdReg32FromXmm(target, sum);
            }
            foreach (var reg in new[] { RBP, RBX, RSI, RDI, R12, R13, R14, R15 }) x.Push(reg);
            x.MovReg64Imm64(R14, (long)(spu.CoreStates + core));
            x.MovReg64Imm64(R15, (long)spu.REGS8 + core * 0x400);
            x.MovReg64Imm64(R13, (long)spu.SPU_RAM8);
            x.Mov32(RAX, R14, 0x58); x.Add32Imm(RAX, 1); x.MovMem32(R14, 0x58, RAX);
            x.MovReg32Reg32(RBP, RAX); x.And32Imm(RBP, 1);
            x.Movzx32FromMem16(RBX, R15, 0x2E0); x.Shl32Imm(RBX, 16);
            x.Movzx32FromMem16(R8, R15, 0x2E2); x.Or32RegReg(RBX, R8); x.And32Imm(RBX, 0x3FFFFF);
            x.Movzx32FromMem16(RSI, R15, 0x33C); x.Shl32Imm(RSI, 16);
            x.And32Imm(RSI, 0x3FFFFF); x.Or32Imm(RSI, 0xFFFF);
            x.Cmp32RegReg(RBX, RSI); int invalid = x.JgeRel32Placeholder();
            x.Sub32RegReg(RSI, RBX); x.Add32Imm(RSI, 1);

            x.Mov32(R8, R14, 0x5C); x.Shl32Imm(R8, 1);
            x.MovReg64Reg64(R10, R14); x.Add64RegReg(R10, R8);
            EmitClamp16(x, RDI, R11); EmitClamp16(x, R12, R11);
            x.MovMem16FromReg16(R10, history, RDI); x.MovMem16FromReg16(R10, history + 128, RDI);
            x.MovMem16FromReg16(R10, history + 256, R12); x.MovMem16FromReg16(R10, history + 384, R12);
            x.Mov32(RDI, R14, 0x58); x.Shr32Imm(RDI, 1);
            x.Mov32(R12, R14, 0x5C);

            // Every tap is (cycles / 2 + displacement) mod size: the position's remainder once,
            // then one subtraction for a displacement inside the buffer.
            x.MovReg32Reg32(RAX, RDI); x.Xor32RegReg(RDX, RDX); x.Div32Reg(RSI);
            x.MovReg32Reg32(R9, RDX);
            x.MovReg32Reg32(R8, RBP); x.Shl32Imm(R8, 2);
            x.MovReg64Reg64(R10, R15); x.Add64RegReg(R10, R8);
            x.MovReg64Reg64(R11, R15); x.Sub64RegReg(R11, R8);
            var outside = new int[14];
            var reduced = new int[14];
            for (int tap = 0; tap < 14; tap++)
            {
                int reg = tap switch {
                    0 => 0x304, 1 or 2 => 0x2EC, 3 => 0x328, 4 or 5 => 0x30C,
                    6 => 0x2F4, 7 => 0x2FC, 8 => 0x314, 9 => 0x31C,
                    10 or 11 => 0x32C, _ => 0x334
                };
                x.Mov32(RAX, tap == 3 ? R11 : R10, reg); x.Rol32Imm(RAX, 16);
                if (tap == 2 || tap == 5) x.Sub32Imm(RAX, 1);
                if (tap == 10 || tap == 12)
                {
                    x.Mov32(R8, R15, tap == 10 ? 0x2E4 : 0x2E8); x.Rol32Imm(R8, 16);
                    x.Sub32RegReg(RAX, R8);
                }
                x.Cmp32RegReg(RAX, RSI); outside[tap] = x.JaeRel32Placeholder();
                x.Add32RegReg(RAX, R9);
                x.MovReg32Reg32(RDX, RAX); x.Sub32RegReg(RDX, RSI);
                x.Cmovae32RegReg(RAX, RDX);
                reduced[tap] = x.Position;
                x.Add32RegReg(RAX, RBX); x.And32Imm(RAX, 0xFFFFF);
                x.MovMem32(R14, addresses + tap * 4, RAX);
                x.Movsx32FromMem16BaseIndexScale2Disp32(RAX, R13, RAX, 0);
                x.MovMem32(R14, samples + tap * 4, RAX);
            }
            x.CmpMem32Imm8(R14, CoreFxEnable, 0);
            int noIrqs = x.JzRel32Placeholder();
            x.MovReg64Imm64(R10, (long)spu.REGS8);
            for (int irqCore = 0; irqCore < 2; irqCore++)
            {
                x.TestMem8Imm8(R10, irqCore == 0 ? Core0Attr : Core1Attr, 0x40);
                int disabled = x.JzRel32Placeholder();
                x.Mov32(RAX, R10, irqCore == 0 ? Core0IrqAddr : Core1IrqAddr);
                x.Rol32Imm(RAX, 16); x.And32Imm(RAX, (int)SpuAddrMask);
                x.MovdXmmFromReg32(0, RAX); x.Pshufd(0, 0, 0);
                x.MovdquLoad(1, R14, addresses); x.Pcmpeqd(1, 0);
                for (int at = 16; at < 56; at += 16)
                {
                    // The last two addresses twice over.
                    if (at == 48) { x.MovqLoad(2, R14, addresses + at); x.Pshufd(2, 2, 0x44); }
                    else x.MovdquLoad(2, R14, addresses + at);
                    x.Pcmpeqd(2, 0); x.PorXmm(1, 2);
                }
                x.Movmskps(RAX, 1); x.Test32RegReg(RAX, RAX);
                int noHit = x.JzRel32Placeholder();
                x.MovReg64Imm64(R11, (long)spu.RuntimeState);
                x.OrMem32Imm32(R11, XR_EventFlags, 1 << irqCore);
                x.PatchRel32(noHit, x.Position);
                x.PatchRel32(disabled, x.Position);
            }
            x.PatchRel32(noIrqs, x.Position);

            // Downsample the selected channel.
            x.MovReg32Reg32(RAX, R12); x.Sub32Imm(RAX, 39); x.And32Imm(RAX, 63); x.Shl32Imm(RAX, 1);
            x.MovReg32Reg32(R8, RBP); x.Shl32Imm(R8, 8); x.Add32RegReg(RAX, R8);
            x.MovReg64Reg64(R10, R14); x.Add64RegReg(R10, RAX);
            x.MovReg64Imm64(R11, (long)_reverbFirNative);
            Fir(0, history, 0);
            Sum(RDI, 0);
            x.Sar32Imm(RDI, 15); EmitClamp16(x, RDI, R11);
            x.MovReg64Imm64(R15, (long)spu.REGS8 + 0x774 + core * 0x28);
            x.MovReg32Reg32(RAX, RBP); x.Shl32Imm(RAX, 1);
            x.MovReg64Reg64(R10, R15); x.Add64RegReg(R10, RAX);
            x.Movsx32FromMem16(RAX, R10, 16); x.Imul32RegReg(RDI, RAX); x.Sar32Imm(RDI, 15);

            // These are emission-time routines, not runtime helper calls.
            void Multiply(X64Reg value, int coefficient)
            {
                x.Movsx32FromMem16(R10, R15, coefficient * 2);
                x.Imul32RegReg(value, R10); x.Sar32Imm(value, 15);
            }
            for (int branch = 0; branch < 2; branch++)
            {
                int source = branch == 0 ? 0 : 3, previous = branch == 0 ? 2 : 5;
                x.Mov32(RAX, R14, samples + source * 4); Multiply(RAX, 5);
                x.Add32RegReg(RAX, RDI); x.Mov32(R9, R14, samples + previous * 4);
                x.Sub32RegReg(RAX, R9); Multiply(RAX, 0); x.Add32RegReg(RAX, R9);
                x.MovMem32(R14, writes + branch * 4, RAX);
            }
            x.Xor32RegReg(R8, R8);
            for (int tap = 0; tap < 4; tap++)
            {
                x.Mov32(RAX, R14, samples + (6 + tap) * 4); Multiply(RAX, 1 + tap);
                x.Add32RegReg(R8, RAX);
            }
            for (int stage = 0; stage < 2; stage++)
            {
                x.Mov32(R9, R14, samples + (10 + stage * 2) * 4);
                x.MovReg32Reg32(RAX, R9); Multiply(RAX, 6 + stage);
                x.Sub32RegReg(R8, RAX); x.MovMem32(R14, writes + (2 + stage) * 4, R8);
                Multiply(R8, 6 + stage); x.Add32RegReg(R8, R9);
            }
            x.MovReg32Reg32(RDI, R8); EmitClamp16(x, RDI, R11);
            x.Mov32(RAX, R14, CoreFxEnable); x.Cmp32Imm(RAX, 0);
            int noWrites = x.JzRel32Placeholder();
            int[] destinations = { 1, 4, 11, 13 };
            for (int write = 0; write < 4; write++)
            {
                x.Mov32(RAX, R14, writes + write * 4); EmitClamp16(x, RAX, R11);
                x.Mov32(R8, R14, addresses + destinations[write] * 4);
                x.MovMem16BaseIndexScale2Disp32(R13, R8, 0, RAX);
            }
            x.PatchRel32(noWrites, x.Position);

            for (int channel = 0; channel < 2; channel++)
            {
                x.Xor32RegReg(RAX, RAX); x.Cmp32Imm(RBP, channel);
                x.Cmove32RegReg(RAX, RDI);
                x.MovReg32Reg32(R8, R12); x.Shl32Imm(R8, 1);
                x.MovReg64Reg64(R10, R14); x.Add64RegReg(R10, R8);
                x.MovMem16FromReg16(R10, history + 512 + channel * 256, RAX);
                x.MovMem16FromReg16(R10, history + 640 + channel * 256, RAX);
            }
            x.Add32Imm(R12, 1); x.And32Imm(R12, 63); x.MovMem32(R14, 0x5C, R12);
            x.Sub32Imm(R12, 39); x.And32Imm(R12, 63); x.Shl32Imm(R12, 1);
            x.MovReg64Reg64(R10, R14); x.Add64RegReg(R10, R12);
            x.MovReg64Imm64(R11, (long)_reverbFirNative);
            Fir(0, history + 512, 80);
            Fir(3, history + 768, 80);
            Sum(R8, 0);
            Sum(R9, 3);
            x.Sar32Imm(R8, 15); x.Sar32Imm(R9, 15);
            EmitClamp16(x, R8, R11); EmitClamp16(x, R9, R11);
            x.MovReg32Reg32(RAX, R8); x.MovReg32Reg32(RDX, R9);
            int done = x.JmpRel32Placeholder();
            x.PatchRel32(invalid, x.Position); x.Xor32RegReg(RAX, RAX); x.Xor32RegReg(RDX, RDX);
            x.PatchRel32(done, x.Position);
            foreach (var reg in new[] { R15, R14, R13, R12, RDI, RSI, RBX, RBP }) x.Pop(reg);
            x.Ret();
            for (int tap = 0; tap < 14; tap++)
            {
                x.PatchRel32(outside[tap], x.Position);
                x.Add32RegReg(RAX, RDI);
                x.Xor32RegReg(RDX, RDX); x.Div32Reg(RSI); x.MovReg32Reg32(RAX, RDX);
                x.PatchRel32(x.JmpRel32Placeholder(), reduced[tap]);
            }
        }
    }
}
