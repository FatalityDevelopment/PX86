namespace PX86.PS1Emulator.HWController
{
    public sealed partial class MDEC
    {
        private readonly byte[] quant = new byte[128];
        private readonly short[] scale = new short[64];
        private readonly int[,] blocks = new int[6, 64];
        private readonly int[] coefficients = new int[64];
        private readonly int[] intermediate = new int[64];
        private readonly Queue<uint> output = new();
        private readonly Queue<uint> input = new(32);
        private int decodeTicks;
        private bool halfPending;
        private ushort pendingHalf;
        private uint command, control, last;
        private int remaining, parameter, block, coefficient = -1, qScale;
        private int outputWord;
        private bool busy;

        public bool DMAWriteReady => (control & 0x40000000) != 0 && input.Count < 32;
        public bool DMAReadReady => (control & 0x20000000) != 0 && decodeTicks == 0 && output.Count > 0;
        public int Depth => (int)((command >> 27) & 3);

        public void Reset()
        {
            Array.Clear(quant);
            Array.Clear(scale);
            Array.Clear(intermediate);
            qScale = 0;
            WriteControl(0x80000000);
        }

        public void WriteControl(uint value)
        {
            if ((value & 0x80000000) != 0)
            {
                command = last = 0;
                remaining = 1;
                parameter = block = outputWord = 0;
                coefficient = -1;
                busy = false;
                output.Clear();
                input.Clear();
                decodeTicks = 0;
                halfPending = false;
                pendingHalf = 0;
                Array.Clear(coefficients);
                Array.Clear(blocks);
            }

            control = value & 0x60000000;
        }

        public uint Status
        {
            get
            {
                uint currentBlock = Depth < 2 ? 4u : (uint)((block + 4) % 6);
                if (Depth >= 2 && decodeTicks == 0 && output.Count != 0)
                    currentBlock = (uint)(outputWord / (Depth == 2 ? 48 : 32));
                uint value = ((command >> 2) & 0x07800000) | (currentBlock << 16) | ((uint)(remaining - 1) & 0xFFFF);
                if (output.Count == 0 || decodeTicks != 0)
                    value |= 0x80000000;
                if (input.Count >= 32 || (busy && remaining == 0))
                    value |= 0x40000000;
                if (busy || decodeTicks != 0 || halfPending)
                    value |= 0x20000000;
                if (DMAWriteReady)
                    value |= 0x10000000;
                if (DMAReadReady)
                    value |= 0x08000000;


                return value;
            }
        }

        public int DMAOffset
        {
            get
            {
                int width = Depth == 2 ? 6 : 4;
                if (Depth < 2)
                    return 0;
                int subblock = outputWord / (width * 8);
                int line = outputWord % (width * 8) / width;
                int x = outputWord % width;
                return ((subblock >> 1) * 8 + line) * width * 2 + (subblock & 1) * width + x - outputWord;
            }
        }

        public uint Read()
        {
            if (decodeTicks == 0 && output.Count != 0)
            {
                last = output.Dequeue();
                int words = Depth switch { 0 => 8, 1 => 16, 2 => 192, _ => 128 };
                outputWord = (outputWord + 1) % words;
            }
            return last;
        }

        public void Advance(long cycles)
        {
            if (decodeTicks > 0)
                decodeTicks = (int)Math.Max(0L, decodeTicks - cycles);
            Pump();
        }

        public void Write(uint value)
        {
            input.Enqueue(value);
            Pump();
        }

        private void Pump()
        {
            // A completed macroblock owns the output FIFO until it has drained.
            // Do not overwrite it with a subsequent command or macroblock.
            while (decodeTicks == 0 && output.Count == 0)
            {
                if (halfPending)
                {
                    halfPending = false;
                    Decode(pendingHalf);
                    continue;
                }
                if (input.Count == 0) return;
                Process(input.Dequeue());
            }
        }

        private void Process(uint value)
        {
            if (!busy)
            {
                command = value;
                outputWord = 0;
                output.Clear();
                parameter = block = 0;
                coefficient = -1;
                switch (command >> 29)
                {
                    case 1:
                        remaining = (int)(command & 0xFFFF);
                        break;

                    case 2:
                        remaining = (command & 1) == 0 ? 16 : 32;
                        break;

                    case 3:
                        remaining = 32;
                        break;

                    default:
                        remaining = (int)(command & 0xFFFF) + 1;
                        return;
                }
                busy = remaining != 0;
                return;
            }

            switch (command >> 29)
            {
                case 1:
                    Decode((ushort)value);
                    if (decodeTicks != 0)
                    {
                        halfPending = true;
                        pendingHalf = (ushort)(value >> 16);
                    }
                    else
                        Decode((ushort)(value >> 16));
                    break;
                case 2:
                    for (int i = 0; i < 4; i++)
                        quant[parameter++] = (byte)(value >> (i * 8));
                    break;
                case 3:
                    scale[parameter++] = (short)value;
                    scale[parameter++] = (short)(value >> 16);
                    break;
            }

            if (--remaining == 0)
                busy = false;
        }
    }
}
