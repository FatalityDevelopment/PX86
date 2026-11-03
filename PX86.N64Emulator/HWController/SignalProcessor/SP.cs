using PX86.N64Emulator.Memory;
using PX86.N64Emulator;

namespace PX86.N64Emulator.HWController
{
    // Signal processor DMA and MMIO. RSP instruction execution is separate.
    public sealed unsafe partial class SP
    {
        private readonly MI mi;
        private readonly DPC dpc;
        public uint MemAddress;
        public uint DramAddress;
        public uint ReadLength;
        public uint WriteLength;
        // SP_STATUS and SP_PC live in the RSP's native state (its recompiler reads them).
        internal readonly RSP.RspState* State;
        public uint Semaphore;
        public readonly RSP Processor;
        public bool RDPSubmissionPending => dpc.SubmissionPending;

        public SP(MI interrupts, DPC commandProcessor)
        {
            mi = interrupts;
            dpc = commandProcessor;
            Processor = new RSP(this);
            State = Processor.State;
            Reset();
        }

        public void Reset()
        {
            MemAddress = DramAddress = ReadLength = WriteLength = Semaphore = State->PC = 0;
            State->Status = 1;
            Processor.Reset();
            mi.Pending &= ~MI.SP;
        }

        // The RSP COP0 register file exposes eight SP DMA/control registers and
        // eight RDP command registers. Decode the register index only once.
        public uint ReadCOP0(int index)
        {
            return index < 8 ? Read(0x04040000u + (uint)(index << 2)) : dpc.Read(0x04100000u + (uint)((index - 8) << 2));
        }

        public void WriteCOP0(int index, uint value)
        {
            if (index < 8)
                Write(0x04040000u + (uint)(index << 2), value);
            else
                dpc.Write(0x04100000u + (uint)((index - 8) << 2), value);
        }

        public uint Read(uint address)
        {
            if ((address & 0xffff0000) == 0x04080000)
                return State->PC;
            return (address & 0xffff) switch
            {
                0x00 => MemAddress,
                0x04 => DramAddress,
                0x08 => ReadLength,
                0x0c => WriteLength,
                0x10 => State->Status,
                0x14 => 0,
                0x18 => 0,
                0x1c => ReadSemaphore(),
                _ => 0
            };
        }

        private uint ReadSemaphore()
        {
            uint value = Semaphore;
            Semaphore = 1;
            return value;
        }

        public void Write(uint address, uint value)
        {
            if ((address & 0xffff0000) == 0x04080000)
            {
                State->PC = value & 0xffc;
                return;
            }
            switch (address & 0xffff)
            {
                case 0x00: MemAddress = value & 0x1ff8; break;
                case 0x04: DramAddress = value & 0x00fffff8; break;
                case 0x08:
                    ReadLength = value;
                    Transfer(false, value);
                    break;
                case 0x0c:
                    WriteLength = value;
                    Transfer(true, value);
                    break;
                case 0x10:
                    // A paired clear/set write leaves the flag unchanged.
                    if ((value & 3) == 1) State->Status &= ~1u;
                    else if ((value & 3) == 2) State->Status |= 1;
                    if ((value & 0x0004) != 0) State->Status &= ~2u;
                    if ((value & 0x0018) == 0x0008) mi.Pending &= ~MI.SP;
                    else if ((value & 0x0018) == 0x0010) mi.Pending |= MI.SP;
                    if ((value & 0x0060) == 0x0020) State->Status &= ~0x20u;
                    else if ((value & 0x0060) == 0x0040) State->Status |= 0x20;
                    if ((value & 0x0180) == 0x0080) State->Status &= ~0x40u;
                    else if ((value & 0x0180) == 0x0100) State->Status |= 0x40;
                    for (int i = 0; i < 8; i++)
                    {
                        uint pair = (value >> (9 + i * 2)) & 3;
                        uint flag = 0x80u << i;
                        if (pair == 1) State->Status &= ~flag;
                        else if (pair == 2) State->Status |= flag;
                    }
                    break;
                case 0x1c: Semaphore = 0; break;
            }
        }

        private void Transfer(bool toRdram, uint value)
        {
            uint length = ((value & 0xfff) | 7u) + 1;
            uint count = ((value >> 12) & 0xff) + 1;
            uint skip = (value >> 20) & 0xfff;
            for (uint block = 0; block < count; block++)
            {
                for (uint i = 0; i < length; i++)
                {
                    uint mem = (MemAddress + i) & 0xfff;
                    uint dram = (DramAddress + i) & 0x00ffffff;
                    // DMA wraps within the selected 4 KiB bank. It must never
                    // spill from DMEM into IMEM or from IMEM into DMEM.
                    byte* sp = (MemAddress & 0x1000) != 0 ? RAM.SPIMEMPtr : RAM.SPDMEMPtr;
                    uint offset = mem ^ 3;
                    if (dram >= RAM.InstalledRDRAMSize)
                    {
                        if (!toRdram)
                            sp[offset] = 0;
                        continue;
                    }
                    if (toRdram)
                        RAM.RDRAMPtr[dram ^ 3] = sp[offset];
                    else
                        sp[offset] = RAM.RDRAMPtr[dram ^ 3];
                }
                // Bytes DMA'd over decoded code stop it being valid.
                if (toRdram)
                    JITx86_VR4300.InvalidatePhysicalWrite(DramAddress & 0x00ffffff, length);
                else
                {
                    uint bank = CPU.SPPhysicalBase | (MemAddress & 0x1000);
                    uint start = MemAddress & 0xfff;
                    uint first = Math.Min(length, 0x1000 - start);
                    JITx86_VR4300.InvalidatePhysicalWrite(bank + start, first);
                    if (first < length)
                        JITx86_VR4300.InvalidatePhysicalWrite(bank, length - first);
                    // And the RSP's own code, for a transfer into IMEM.
                    if ((MemAddress & 0x1000) != 0)
                    {
                        JITx86_RSP.InvalidateImemWrite(start, first);
                        if (first < length)
                            JITx86_RSP.InvalidateImemWrite(0, length - first);
                    }
                }
                MemAddress = (MemAddress & 0x1000) | ((MemAddress + length) & 0xfff);
                DramAddress = (DramAddress + length + skip) & 0x00ffffff;
            }
        }
    }
}
