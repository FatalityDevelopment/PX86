using PX86;
using System;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class SPU2Core
    {
        // SPU2 half-band filter; the native emitter omits zero coefficients.
        internal static readonly short[] ReverbCoefficients = {
            -1, 0, 2, 0, -10, 0, 35, 0, -103, 0, 266, 0, -616, 0,
            1332, 0, -2960, 0, 10246, 16384, 10246, 0, -2960, 0,
            1332, 0, -616, 0, 266, 0, -103, 0, 35, 0, -10, 0, 2, 0, -1
        };

        internal void ProcessReverb(int left, int right, out int resultLeft, out int resultRight)
        {
            uint cycles = ++state->ReverbCycles;
            ushort* regs = spu.REGS16 + CoreId * 0x200;
            uint start = (((uint)regs[0x2E0 / 2] << 16) | regs[0x2E2 / 2]) & 0x3FFFFF;
            uint end = (((uint)regs[0x33C / 2] << 16) & 0x3FFFFF) | 0xFFFF;
            resultLeft = resultRight = 0;
            if (start >= end) return;
            uint length = end - start + 1;
            int pos = (int)state->ReverbPosition;
            short* history = state->ReverbHistory;
            history[pos] = history[pos + 64] = (short)Math.Clamp(left, -32768, 32767);
            history[128 + pos] = history[192 + pos] = (short)Math.Clamp(right, -32768, 32767);
            int channel = (int)(cycles & 1);
            int side = channel * 4;
            Span<uint> addresses = stackalloc uint[14];
            Span<int> samples = stackalloc int[14];
            for (int tap = 0; tap < 14; tap++)
            {
                int reg = tap switch {
                    0 => 0x304 + side, 1 or 2 => 0x2EC + side,
                    3 => 0x328 - side, 4 or 5 => 0x30C + side,
                    6 => 0x2F4 + side, 7 => 0x2FC + side,
                    8 => 0x314 + side, 9 => 0x31C + side,
                    10 or 11 => 0x32C + side, _ => 0x334 + side
                };
                uint displacement = ((uint)regs[reg / 2] << 16) | regs[reg / 2 + 1];
                if (tap == 2 || tap == 5) displacement--;
                if (tap == 10 || tap == 12)
                {
                    int sizeReg = tap == 10 ? 0x2E4 : 0x2E8;
                    displacement -= ((uint)regs[sizeReg / 2] << 16) | regs[sizeReg / 2 + 1];
                }
                uint address = (start + unchecked((cycles >> 1) + displacement) % length) & 0xFFFFF;
                addresses[tap] = address;
                samples[tap] = ((short*)spu.SPU_RAM8)[address];
                if (FxEnable) spu.CheckIrqAddress(address);
            }
            int input = 0;
            int index = (pos - 39) & 63;
            for (int tap = 0; tap < 39; tap++)
                input += history[channel * 128 + index + tap] * ReverbCoefficients[tap];
            short* coefficients = (short*)(spu.REGS16 + (0x774 + CoreId * 0x28) / 2);
            input = (Math.Clamp(input >> 15, -32768, 32767) * coefficients[8 + channel]) >> 15;
            int same = (((input + ((samples[0] * coefficients[5]) >> 15) - samples[2]) * coefficients[0]) >> 15) + samples[2];
            int diff = (((input + ((samples[3] * coefficients[5]) >> 15) - samples[5]) * coefficients[0]) >> 15) + samples[5];
            int mixed = 0;
            for (int tap = 0; tap < 4; tap++) mixed += (samples[6 + tap] * coefficients[1 + tap]) >> 15;
            int apf1 = mixed - ((samples[10] * coefficients[6]) >> 15);
            mixed = samples[10] + ((apf1 * coefficients[6]) >> 15);
            int apf2 = mixed - ((samples[12] * coefficients[7]) >> 15);
            mixed = samples[12] + ((apf2 * coefficients[7]) >> 15);
            if (FxEnable)
            {
                short* ram = (short*)spu.SPU_RAM8;
                ram[addresses[1]] = (short)Math.Clamp(same, -32768, 32767);
                ram[addresses[4]] = (short)Math.Clamp(diff, -32768, 32767);
                ram[addresses[11]] = (short)Math.Clamp(apf1, -32768, 32767);
                ram[addresses[13]] = (short)Math.Clamp(apf2, -32768, 32767);
            }
            int active = 256 + channel * 128;
            int inactive = 256 + (1 - channel) * 128;
            history[active + pos] = history[active + pos + 64] = (short)Math.Clamp(mixed, -32768, 32767);
            history[inactive + pos] = history[inactive + pos + 64] = 0;
            pos = (pos + 1) & 63;
            state->ReverbPosition = (uint)pos;
            index = (pos - 39) & 63;
            for (int tap = 0; tap < 39; tap++)
            {
                int coefficient = Math.Min(32767, ReverbCoefficients[tap] * 2);
                resultLeft += history[256 + index + tap] * coefficient;
                resultRight += history[384 + index + tap] * coefficient;
            }
            resultLeft = Math.Clamp(resultLeft >> 15, -32768, 32767);
            resultRight = Math.Clamp(resultRight >> 15, -32768, 32767);
        }
    }
}
