using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class DSPInterface
    {
        public static int ReadAccelerator(bool raw, out ushort value)
        {
            value = 0;
            if (!raw && AcceleratorStopped != 0)
                return 0;

            ushort[] registers = RAM.DSP_HW_REGS;
            uint address = ((uint)registers[ACCAH] << 16) | registers[ACCAL];
            uint end = ((uint)registers[ACEAH] << 16) | registers[ACEAL];
            uint start = ((uint)registers[ACSAH] << 16) | registers[ACSAL];
            uint format = registers[FORMAT];
            uint decode = (format >> 2) & 3;
            int sample;
            if (!raw && (decode & 1) != 0)
                sample = (short)registers[ACIN];
            else
            {
                // ARAM stores host-numeric big-endian words. Accelerator address
                // units depend on FORMAT; the installed 16 MiB backing wraps on
                // the accelerator bus independently of the CPU translation map.
                switch (format & 3)
                {
                    case 0:
                        sample = (int)((RAM.ARAM[(address >> 3) & 0x3FFFFF] >> (28 - (int)(address & 7) * 4)) & 15);
                        break;
                    case 1:
                        sample = (int)((RAM.ARAM[(address >> 2) & 0x3FFFFF] >> (24 - (int)(address & 3) * 8)) & 255);
                        break;
                    case 2:
                        sample = (short)(RAM.ARAM[(address >> 1) & 0x3FFFFF] >> (16 - (int)(address & 1) * 16));
                        break;
                    default:
                        HWController.Dsp.LastError = "Reserved DSP accelerator access size.";
                        return DSP.DSP.HardwareUnavailable;
                }
            }

            if (raw)
            {
                value = (ushort)sample;
                if (address == end)
                {
                    address = start;
                    HWController.Dsp.runState->PendingExceptions |= 1u << (DSP.DSP.EXC_AcceleratorRawRead / 2);
                }
                else address++;
            }
            else
            {
                int predictor = registers[PRED_SCALE];
                int pair = (predictor >> 4) * 2;
                int first = (short)registers[COEF + pair];
                int second = (short)registers[COEF + pair + 1];
                int previous = (short)registers[YN1];
                int older = (short)registers[YN2];
                uint endStep = 1;
                if (decode == 0)
                {
                    int nibble = (sample & 7) - (sample & 8);
                    int scale = predictor & 15;
                    long predicted = ((long)first * previous + (long)second * older + 1024) >> 11;
                    value = (ushort)(short)Math.Clamp(predicted + (nibble << scale), short.MinValue, short.MaxValue);
                    address++;

                    // ADPCM frames contain two header nibbles and fourteen
                    // samples. Endpoints in a header loop without an ACSOV.
                    if ((end & 15) == 0 && address == end)
                        address = start + 1;
                    else if ((end & 15) == 1 && address == end - 1)
                        address = start;
                    else if ((address & 15) == 0)
                    {
                        uint header = (address >> 1) & 0xFFFFFF;
                        registers[PRED_SCALE] = (ushort)((RAM.ARAM[header >> 2] >> (24 - (int)(header & 3) * 8)) & 0x7F);
                        address += 2;
                        endStep = 3;
                    }
                }
                else
                {
                    int shift;
                    switch ((format >> 4) & 3)
                    {
                        case 0: shift = 11; break;
                        case 1: shift = 0; break;
                        case 2: shift = 16; break;
                        default:
                            HWController.Dsp.LastError = "Reserved DSP accelerator gain scale.";
                            return DSP.DSP.HardwareUnavailable;
                    }
                    // PCM truncates to 16 bits; each coefficient product is
                    // scaled independently before the three terms are added.
                    // Each signed 16-bit product fits in 32 bits. The output
                    // keeps the low word even if the sum wraps.
                    int output = unchecked(((short)registers[GAIN] * sample >> shift) +
                        (first * previous >> shift) + (second * older >> shift));
                    value = unchecked((ushort)output);
                    if (decode != 1) address++;
                }

                registers[YN2] = (ushort)previous;
                registers[YN1] = value;
                if (address == end + endStep)
                {
                    address = start;
                    AcceleratorStopped = 1;
                    HWController.Dsp.runState->PendingExceptions |= 1u << (DSP.DSP.EXC_AcceleratorSample / 2);
                }
            }

            address &= 0xBFFFFFFF;
            registers[ACCAH] = (ushort)(address >> 16);
            registers[ACCAL] = (ushort)address;
            return 0;
        }

        public static void WriteAccelerator(ushort value)
        {
            uint address = ((uint)RAM.DSP_HW_REGS[ACCAH] << 16) | RAM.DSP_HW_REGS[ACCAL];
            if ((address & 0x80000000) == 0) return;

            // Raw stores always write a 16-bit word, irrespective of FORMAT.
            int index = (int)((address >> 1) & 0x3FFFFF);
            int shift = (address & 1) == 0 ? 16 : 0;
            RAM.ARAM[index] = (RAM.ARAM[index] & ~(0xFFFFu << shift)) | ((uint)value << shift);
            address = (address + 1) & 0xBFFFFFFF;
            RAM.DSP_HW_REGS[ACCAH] = (ushort)(address >> 16);
            RAM.DSP_HW_REGS[ACCAL] = (ushort)address;
            // The write-enable address bit asserts ACRWOV on a raw store.
            HWController.Dsp.runState->PendingExceptions |= 1u << (DSP.DSP.EXC_AcceleratorRawWrite / 2);
        }
    }
}
