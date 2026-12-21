using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class SCSP
    {
        private const int DSPNoFloat = 0x0100;
        // MIXS: 20-bit slot sums for the DSP, accumulated during the previous sample.
        private readonly int[] mixInputs = new int[16];
        private bool dspRunning;
        private int dspCounter, dspAccumulator, dspFraction, dspY, dspAddress, dspMemory;
        private int dspBusAddress, dspBusWord, dspInputLatch;
        private bool dspReadPending, dspWritePending, dspReadLinear;

        private void ResetEffects()
        {
            Array.Clear(mixInputs);
            dspRunning = false;
            dspCounter = dspAccumulator = dspFraction = dspY = dspAddress = dspMemory = dspBusAddress = dspBusWord = dspInputLatch = 0;
            dspReadPending = dspWritePending = dspReadLinear = false;
        }

        private void RunEffects()
        {
            // Complete the effects program against the previous sample's MIXS bank
            // before generating the next slot bank.
            // TEMP and MEMS use the hardware's two-word CPU-visible register layout.
            int ring = registers[0x402 / 2];
            int ringMask = (8192 << ((ring >> 7) & 3)) - 1;
            int ringBase = (ring & 0x7F) << 12;
            for (int step = 0; step < 128; step++)
            {
                int m = 0x400 + step * 4;
                int a = registers[m], b = registers[m + 1], c = registers[m + 2], d = registers[m + 3];
                int inputAddress = (b >> 6) & 63;
                int input = dspInputLatch;
                if (inputAddress < 32)
                {
                    int index = 0x700 + inputAddress * 2;
                    input = ((short)registers[index + 1] << 8) | (registers[index] & 255);
                }
                else if (inputAddress < 48)
                    input = (mixInputs[inputAddress - 32] << 12 >> 12) << 4;
                else if (inputAddress == 48) input = externalLeft << 8;
                else if (inputAddress == 49) input = externalRight << 8;
                dspInputLatch = input;
                int tempAddress = (((a >> 8) & 127) + dspCounter) & 127;
                int tempIndex = 0x600 + tempAddress * 2;
                int temporary = ((short)registers[tempIndex + 1] << 8) | (registers[tempIndex] & 255);
                int x = (b & 0x8000) != 0 ? input : temporary;
                int y = ((b >> 13) & 3) switch
                {
                    0 => dspFraction,
                    1 => (short)registers[0x380 + ((d >> 9) & 63)] >> 3,
                    2 => dspY >> 11,
                    _ => (dspY >> 4) & 4095
                };
                y = (y << 19) >> 19;
                int add = (c & 2) != 0 ? 0 : (c & 1) != 0 ? dspAccumulator : temporary;
                if ((c & 4) != 0) add = -add;
                int shift = (c >> 4) & 3;
                int shifted = shift is 1 or 2 ? dspAccumulator << 1 : dspAccumulator;
                shifted = shift < 2 ? Math.Clamp(shifted, -0x800000, 0x7FFFFF) : (shifted << 8) >> 8;
                dspAccumulator = (int)(((long)x * y >> 12) + add);
                dspAccumulator = (dspAccumulator << 6) >> 6;
                if ((c & 8) != 0) dspY = input;
                if ((a & 0x80) != 0)
                {
                    int index = 0x600 + (((a & 127) + dspCounter) & 127) * 2;
                    registers[index] = (ushort)(shifted & 255);
                    registers[index + 1] = (ushort)(shifted >> 8);
                }
                if ((c & 0x40) != 0) dspFraction = shift == 3 ? shifted & 4095 : shifted >> 11;
                if ((c & 0x1000) != 0)
                {
                    int index = 0x760 + ((c >> 8) & 15);
                    // EFREG is a retained output latch, not an accumulator.
                    registers[index] = unchecked((ushort)(shifted >> 8));
                }
                // The input mux reads the pre-write MEMS value for this instruction.
                if ((b & 0x20) != 0)
                {
                    int index = 0x700 + (b & 31) * 2;
                    registers[index] = (ushort)(dspMemory & 255);
                    registers[index + 1] = (ushort)(dspMemory >> 8);
                }
                // Memory completes after the next microinstruction has consumed its inputs.
                // Keep the request across sample boundaries (including step 127).
                if (dspReadPending)
                {
                    int readAddress = dspBusAddress;
                    int word = readAddress < RAM.SIZE_SCSP_RAM ? RAM.SCSP_RAM[readAddress] << 8 | RAM.SCSP_RAM[readAddress + 1] : 0;
                    if (dspReadLinear) dspMemory = (short)word << 8;
                    else
                    {
                        int exponent = (word >> 11) & 15;
                        int sign = word >> 15;
                        int mantissa = (word & 2047) << 11;
                        if (exponent < 12) mantissa |= (sign ^ 1) << 22;
                        else { exponent = 11; mantissa |= sign << 22; }
                        mantissa |= sign << 23;
                        dspMemory = ((mantissa << 8) >> 8) >> exponent;
                    }
                }
                else if (dspWritePending)
                {
                    // The DSP has a single memory port. Read wins if both strobes are set.
                    int writeAddress = dspBusAddress;
                    if (writeAddress < RAM.SIZE_SCSP_RAM)
                    {
                        RAM.SCSP_RAM[writeAddress] = (byte)(dspBusWord >> 8);
                        RAM.SCSP_RAM[writeAddress + 1] = (byte)dspBusWord;
                    }
                }
                // MRT/MWT are instruction strobes, including on even steps.
                // An even-step strobe must not be silently discarded.
                dspReadPending = (c & 0x2000) != 0;
                dspWritePending = (c & 0x4000) != 0;
                if (dspReadPending || dspWritePending)
                {
                    int address = registers[0x3C0 + ((d >> 2) & 31)];
                    // The twelve-bit ADRS displacement is signed in word units.
                    if ((d & 2) != 0) address += (dspAddress & 0x7FF) - (dspAddress & 0x800);
                    if ((d & 1) != 0) address++;
                    address &= 65535;
                    if ((c & 0x8000) == 0) address = (address + dspCounter) & ringMask;
                    // RBP is a word address, added after the ring/table mask. The
                    // 1 MiB bus reads zero and ignores writes past sound RAM.
                    dspBusAddress = ((ringBase + address) & 0x7FFFF) << 1;
                    dspReadLinear = (d & DSPNoFloat) != 0;
                    if (dspWritePending)
                    {
                        if (dspReadLinear) dspBusWord = shifted >> 8;
                        else
                        {
                            int sign = (shifted >> 23) & 1;
                            int normal = shifted & 0xFFFFFF;
                            int exponent = 0;
                            while (exponent < 12 && ((normal >> 23) & 1) == ((normal >> 22) & 1))
                            {
                                normal <<= 1;
                                exponent++;
                            }
                            if (exponent == 12) normal = shifted << 11;
                            dspBusWord = (sign << 15) | (exponent << 11) | ((normal >> 11) & 2047);
                        }
                    }
                }
                // A simultaneous ADREG load cannot replace the address used by
                // this step's memory access. Latch it for the subsequent step.
                if ((c & 0x80) != 0)
                    dspAddress = (shift == 3 ? shifted >> 12 : input >> 16) & 0xFFF;
            }
            dspCounter = (dspCounter - 1) & ringMask;
        }
    }
}
