using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class SCUDSP
    {
        private const uint EX = 1u << 16, E = 1u << 18, V = 1u << 19;
        private const uint C = 1u << 20, Z = 1u << 21, S = 1u << 22, T0 = 1u << 23;
        private readonly SCU scu;
        private readonly uint* program;
        private readonly uint* data;
        private readonly byte[] CT = new byte[4];
        private readonly Entry[] ICache = new Entry[256];
        private readonly XCacheEntry[] XCache = new XCacheEntry[256];
        private byte PC, TOP, hostAddress;
        private ushort LOP;
        private uint flags, RA0, WA0;
        private int RX, RY, phase;
        private long A, P, ALU, MUL;
        private int branch = -1, repeat = -1;
        private bool paused, step;
        private uint dmaAddress, dmaCount, dmaStep;
        private int dmaBank, dmaProgramIndex;
        private bool dmaWrite, dmaHold, dmaProgramLead;
        public string Error { get; private set; } = string.Empty;

        public SCUDSP(SCU scu)
        {
            this.scu = scu;
            program = (uint*)RAM.SCU_DSP_PROGRAM_RAM;
            data = (uint*)RAM.SCU_DSP_DATA_RAM;
        }

        public void Reset()
        {
            new Span<byte>(RAM.SCU_DSP_PROGRAM_RAM, RAM.SIZE_SCU_DSP_PROGRAM_RAM).Clear();
            new Span<byte>(RAM.SCU_DSP_DATA_RAM, RAM.SIZE_SCU_DSP_DATA_RAM).Clear();
            Array.Clear(CT);
            Array.Clear(ICache);
            Array.Clear(XCache);
            PC = TOP = hostAddress = 0;
            LOP = 0;
            flags = RA0 = WA0 = 0;
            RX = RY = phase = 0;
            A = P = ALU = MUL = 0;
            branch = repeat = -1;
            paused = step = false;
            dmaAddress = dmaCount = dmaStep = 0;
            dmaBank = dmaProgramIndex = 0;
            dmaWrite = dmaHold = dmaProgramLead = false;
            Error = string.Empty;
        }

        public int Read(uint offset, out uint value)
        {
            value = 0;
            switch (offset)
            {
                case 0x80:
                    value = flags | PC;
                    flags &= ~(E | V);
                    return 0;
                case 0x8C:
                    if ((flags & EX) != 0) return -2;
                    value = data[hostAddress];
                    hostAddress = unchecked((byte)(hostAddress + 1));
                    return 0;
                default:
                    return -2;
            }
        }

        public int Write(uint offset, uint value)
        {
            switch (offset)
            {
                case 0x80:
                    bool wasRunning = (flags & EX) != 0;
                    if (!wasRunning && (value & 0x8000) != 0)
                    {
                        PC = (byte)value;
                        branch = repeat = -1;
                    }
                    if (wasRunning && (value & (1u << 25)) != 0) paused = true;
                    if ((value & (1u << 26)) != 0) paused = false;
                    flags = (flags & ~EX) | (value & EX);
                    if ((flags & EX) == 0) paused = false;
                    step = !wasRunning && (flags & EX) == 0 && (value & (1u << 17)) != 0;
                    return 0;
                case 0x84:
                    if ((flags & EX) != 0) return -2;
                    program[PC] = value;
                    XCache[PC].Exec = null;
                    PC++;
                    return 0;
                case 0x88:
                    if ((flags & EX) != 0) return -2;
                    hostAddress = (byte)value;
                    return 0;
                case 0x8C:
                    if ((flags & EX) != 0) return -2;
                    data[hostAddress] = value;
                    hostAddress = unchecked((byte)(hostAddress + 1));
                    return 0;
                default:
                    return -2;
            }
        }

        public int Advance(int cycles, TLB tlb)
        {
            if ((flags & (EX | T0)) == 0 && !step) return 0;
            int clocks = phase + cycles;
            phase = clocks & 1;
            clocks >>= 1;
            while (clocks-- > 0)
            {
                bool lead = dmaProgramLead;
                dmaProgramLead = false;
                if (dmaCount != 0 && !lead)
                {
                    bool programTransfer = dmaBank == 4;
                    int result = AdvanceDMA(tlb);
                    if (result < 0) return result;
                    if (programTransfer) continue;
                }
                if (paused || ((flags & EX) == 0 && !step))
                {
                    if (dmaCount == 0) break;
                    continue;
                }
                byte index = PC;
                if (XCache[index].Exec == null) Decode(index);
                ref Entry entry = ref ICache[index];
                // A bank involved in D0 DMA cannot simultaneously serve the execution buses.
                if (dmaCount != 0 && ((!lead && dmaBank == 4) || (entry.Banks & (1 << dmaBank)) != 0 || entry.Kind == 3)) continue;
                int target = branch;
                branch = -1;
                PC++;
                int resultCode = XCache[index].Exec(this, ref entry);
                if (resultCode < 0)
                {
                    PC = index;
                    Error = $"SCU DSP PC={index:X2} OPCODE={entry.Raw:X8} returned {resultCode}.";
                    return resultCode;
                }
                MUL = ((long)RX * RY << 16) >> 16;
                if (target >= 0) PC = (byte)target;
                if (repeat == index)
                {
                    if (LOP != 0)
                    {
                        LOP--;
                        PC = index;
                    }
                    else repeat = -1;
                }
                step = false;
            }
            return 0;
        }
    }
}
