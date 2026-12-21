using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.HWController
{
    // AICA effects DSP: the YMF292 microprogram engine with the AICA register map
    // (COEF 0x3000, MADRS 0x3200, MPRO 0x3400, TEMP 0x4000, MEMS 0x4400, EFREG 0x4580)
    // and its ring buffer in wave memory (RBP/RBL at 0x2804, little-endian words).
    // AICA shifts the TEMP and MEMS fields up one bit from the SCSP layout.
    // The last word selects one of 64 MADRS entries. COEF is indexed by step.
    public sealed unsafe partial class AICA
    {
        // MIXS: 20-bit slot sums for the DSP, accumulated during the previous sample.
        private readonly int[] mixInputs = new int[16];
        private bool dspRunning;
        private int dspCounter, dspAccumulator, dspFraction, dspY, dspAddress, dspMemory;
        private int dspBusAddress, dspBusWord, dspInputLatch;
        private bool dspReadPending, dspWritePending, dspReadLinear;

        // One microinstruction, decoded from MPRO, COEF and MADRS when those are written.
        private const ushort StepTemporaryX = 1, StepNegate = 2, StepAddNothing = 4, StepAddAccumulator = 8;
        private const ushort StepLoadY = 0x10, StepWriteTemp = 0x20, StepLoadFraction = 0x40, StepWriteEffect = 0x80;
        private const ushort StepWriteInput = 0x100, StepRead = 0x200, StepWrite = 0x400, StepTable = 0x800;
        private const ushort StepAddAddress = 0x1000, StepNextAddress = 0x2000, StepLinear = 0x4000, StepLoadAddress = 0x8000;
        private struct Step
        {
            public ushort Flags;
            public byte Input;              // 0-31 MEMS, 32-47 MIXS, 48/49 EXTS, 50+ the latch
            public byte TempRead, TempWrite, InputWrite, Effect;
            public byte Multiplier, Shift;
            public short Coefficient;
            public int Address;
        }

        private readonly Step[] program = new Step[128];
        private int programLength;          // steps up to the last one that is not all zero, and one more
        private bool programStale = true;
        // TEMP and MEMS as 24-bit values while the DSP runs; the registers hold them again as
        // soon as a processor looks (StoreEffects).
        private readonly int[] dspTemporary = new int[128], dspInputs = new int[32];
        private bool effectsLoaded;

        private void ResetEffects()
        {
            Array.Clear(mixInputs);
            dspRunning = false;
            dspCounter = dspAccumulator = dspFraction = dspY = dspAddress = dspMemory = dspBusAddress = dspBusWord = dspInputLatch = 0;
            dspReadPending = dspWritePending = dspReadLinear = false;
            programStale = true;
            effectsLoaded = false;
        }

        // Back to the registers: before a processor reads or writes TEMP or MEMS, or a save state.
        private void StoreEffects()
        {
            if (!effectsLoaded) return;
            effectsLoaded = false;
            for (int n = 0; n < 128; n++) StoreEffect(0x4000 + n * 8, dspTemporary[n]);
            for (int n = 0; n < 32; n++) StoreEffect(0x4400 + n * 8, dspInputs[n]);
        }

        private void StoreEffect(int at, int value)
        {
            byte[] r = registers;
            if (value == LoadEffect(at)) return;
            r[at] = (byte)value; r[at + 1] = 0;
            r[at + 4] = (byte)(value >> 8); r[at + 5] = (byte)(value >> 16);
        }

        private int LoadEffect(int at) => (short)(registers[at + 4] | registers[at + 5] << 8) << 8 | registers[at];

        private void DecodeProgram()
        {
            byte[] r = registers;
            programStale = false;
            programLength = 1;
            for (int n = 0; n < 128; n++)
            {
                int m = 0x3400 + n * 16;
                int a = r[m] | r[m + 1] << 8, b = r[m + 4] | r[m + 5] << 8, c = r[m + 8] | r[m + 9] << 8, d = r[m + 12] | r[m + 13] << 8;
                if ((a | b | c | d) != 0) programLength = Math.Min(128, n + 2);
                ref Step s = ref program[n];
                int flags = 0;
                if ((b & 0x8000) == 0) flags |= StepTemporaryX;
                if ((c & 2) != 0) flags |= StepAddNothing;
                else if ((c & 1) != 0) flags |= StepAddAccumulator;
                if ((c & 4) != 0) flags |= StepNegate;
                if ((c & 8) != 0) flags |= StepLoadY;
                if ((a & 0x100) != 0) flags |= StepWriteTemp;
                if ((c & 0x40) != 0) flags |= StepLoadFraction;
                if ((c & 0x1000) != 0) flags |= StepWriteEffect;
                if ((b & 0x40) != 0) flags |= StepWriteInput;
                if ((c & 0x2000) != 0) flags |= StepRead;
                if ((c & 0x4000) != 0) flags |= StepWrite;
                if ((c & 0x8000) != 0) flags |= StepTable;
                if ((d & 0x100) != 0) flags |= StepAddAddress;
                if ((d & 0x80) != 0) flags |= StepNextAddress;
                if ((d & 0x8000) != 0) flags |= StepLinear;
                if ((c & 0x80) != 0) flags |= StepLoadAddress;
                s.Flags = (ushort)flags;
                s.Input = (byte)((b >> 7) & 63);
                s.TempRead = (byte)(a >> 9);
                s.TempWrite = (byte)((a >> 1) & 127);
                s.InputWrite = (byte)((b >> 1) & 31);
                s.Effect = (byte)((c >> 8) & 15);
                s.Multiplier = (byte)((b >> 13) & 3);
                s.Shift = (byte)((c >> 4) & 3);
                int coefficient = 0x3000 + n * 4, madrs = 0x3200 + ((d >> 9) & 63) * 4;
                s.Coefficient = (short)((short)(r[coefficient] | r[coefficient + 1] << 8) >> 3);
                s.Address = r[madrs] | r[madrs + 1] << 8;
            }
        }

        // One sample of the program against the previous sample's MIXS bank. The steps past
        // programLength are all zero: each gives the same result as the first of them.
        private void RunEffects(short externalLeft, short externalRight)
        {
            if (programStale) DecodeProgram();
            if (!effectsLoaded)
            {
                effectsLoaded = true;
                for (int n = 0; n < 128; n++) dspTemporary[n] = LoadEffect(0x4000 + n * 8);
                for (int n = 0; n < 32; n++) dspInputs[n] = LoadEffect(0x4400 + n * 8);
            }
            byte[] r = registers;
            int ring = r[0x2804] | r[0x2805] << 8;
            int ringMask = (8192 << ((ring >> 13) & 3)) - 1;
            int ringBase = (ring & 0xFFF) * 2048;
            int counter = dspCounter, accumulator = dspAccumulator, fraction = dspFraction, latchY = dspY;
            int input = dspInputLatch, memory = dspMemory;
            int[] temporaries = dspTemporary, inputs = dspInputs;
            ref Step s = ref program[0];
            for (int n = programLength; n != 0; n--, s = ref System.Runtime.CompilerServices.Unsafe.Add(ref s, 1))
            {
                int flags = s.Flags;
                int from = s.Input;
                if (from < 32) input = inputs[from];
                else if (from < 48) input = (mixInputs[from - 32] << 12 >> 12) << 4;
                else if (from == 48) input = externalLeft << 8;
                else if (from == 49) input = externalRight << 8;
                int temporary = temporaries[(s.TempRead + counter) & 127];
                int y = s.Multiplier switch
                {
                    0 => (fraction << 19) >> 19,
                    1 => s.Coefficient,
                    2 => ((latchY >> 11) << 19) >> 19,
                    _ => (latchY >> 4) & 4095
                };
                int add = (flags & StepAddNothing) != 0 ? 0 : (flags & StepAddAccumulator) != 0 ? accumulator : temporary;
                if ((flags & StepNegate) != 0) add = -add;
                int shift = s.Shift;
                int shifted = shift is 1 or 2 ? accumulator << 1 : accumulator;
                shifted = shift < 2 ? Math.Clamp(shifted, -0x800000, 0x7FFFFF) : (shifted << 8) >> 8;
                accumulator = (int)(((long)((flags & StepTemporaryX) != 0 ? temporary : input) * y >> 12) + add);
                accumulator = (accumulator << 6) >> 6;
                if ((flags & ~(StepTemporaryX | StepNegate | StepAddNothing | StepAddAccumulator)) == 0 && !dspReadPending && !dspWritePending)
                    continue;

                if ((flags & StepLoadY) != 0) latchY = input;
                if ((flags & StepWriteTemp) != 0) temporaries[(s.TempWrite + counter) & 127] = (shifted << 8) >> 8;
                if ((flags & StepLoadFraction) != 0) fraction = shift == 3 ? shifted & 4095 : shifted >> 11;
                if ((flags & StepWriteEffect) != 0)
                {
                    // EFREG is a retained output latch.
                    int index = 0x4580 + s.Effect * 4;
                    r[index] = (byte)(shifted >> 8);
                    r[index + 1] = (byte)(shifted >> 16);
                }
                // The input mux reads the pre-write MEMS value for this instruction.
                if ((flags & StepWriteInput) != 0) inputs[s.InputWrite] = (memory << 8) >> 8;
                // Memory completes after the next microinstruction has consumed its inputs.
                if (dspReadPending)
                {
                    int word = WaveRam[dspBusAddress] | WaveRam[dspBusAddress + 1] << 8;
                    if (dspReadLinear) memory = (short)word << 8;
                    else
                    {
                        int exponent = (word >> 11) & 15;
                        int sign = word >> 15;
                        int mantissa = (word & 2047) << 11;
                        if (exponent < 12) mantissa |= (sign ^ 1) << 22;
                        else { exponent = 11; mantissa |= sign << 22; }
                        mantissa |= sign << 23;
                        memory = ((mantissa << 8) >> 8) >> exponent;
                    }
                }
                else if (dspWritePending)
                {
                    // A single memory port: read wins if both strobes are set.
                    if (ARM7.Recompiler.JITx86_ARM7.CodeWords[dspBusAddress >> 2] != 0) hw.arm7.InvalidateCacheRange((uint)dspBusAddress, 2);
                    WaveRam[dspBusAddress] = (byte)dspBusWord;
                    WaveRam[dspBusAddress + 1] = (byte)(dspBusWord >> 8);
                }
                dspReadPending = (flags & StepRead) != 0;
                dspWritePending = (flags & StepWrite) != 0;
                if ((flags & (StepRead | StepWrite)) != 0)
                {
                    int address = s.Address;
                    // The twelve-bit ADRS displacement is signed in word units.
                    if ((flags & StepAddAddress) != 0) address += (dspAddress & 0x7FF) - (dspAddress & 0x800);
                    if ((flags & StepNextAddress) != 0) address++;
                    address &= 65535;
                    if ((flags & StepTable) == 0) address = (address + counter) & ringMask;
                    dspBusAddress = ((address << 1) + ringBase) & 0x1FFFFE;
                    dspReadLinear = (flags & StepLinear) != 0;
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
                // An ADREG load takes effect after this step's memory access.
                if ((flags & StepLoadAddress) != 0)
                    dspAddress = (shift == 3 ? shifted >> 12 : input >> 16) & 0xFFF;
            }
            dspAccumulator = accumulator;
            dspFraction = fraction;
            dspY = latchY;
            dspInputLatch = input;
            dspMemory = memory;
            dspCounter = (counter - 1) & ringMask;
        }
    }
}
