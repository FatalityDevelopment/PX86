using System;
using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.HWController
{
    // SP DMA transfers complete at the MMIO length write. No host-side
    // queued copy can outlive the request or delay RSP access to the data.
    public sealed unsafe partial class SP
    {
        private readonly MI mi;
        private readonly DPC dpc;
        public uint MemAddress;
        public uint DramAddress;
        public uint ReadLength;
        public uint WriteLength;
        internal readonly RSP.RspState* State;
        public uint Semaphore;
        public readonly RSP Processor;
        public bool RDPSubmissionPending => dpc.SubmissionPending;
        // DPC_START..DPC_TMEM_BUSY (RSP COP0 8-15), pinned for compiled MFC0.
        internal uint[] DpcRegisters => dpc.Registers.u32;

        private struct DmaTransfer
        {
            public uint MemAddress;
            public uint DramAddress;
            public uint Length;
            public uint Count;
            public uint Skip;
            public bool ToRdram;
        }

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

        public uint ReadCOP0(int index)
        {
            return index < 8 ? Read(0x04040000u + (uint)(index << 2)) : dpc.Read(0x04100000u + (uint)((index - 8) << 2));
        }

        public void WriteCOP0(int index, uint value)
        {
            if (index < 8)
            {
                Write(0x04040000u + (uint)(index << 2), value);
            }
            else
            {
                dpc.Write(0x04100000u + (uint)((index - 8) << 2), value);
            }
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
                case 0x00:
                    MemAddress = value & 0x1ff8;
                    break;
                case 0x04:
                    DramAddress = value & 0x00fffff8;
                    break;
                case 0x08:
                    ReadLength = value;
                    Transfer(false, value);
                    break;
                case 0x0c:
                    WriteLength = value;
                    Transfer(true, value);
                    break;
                case 0x10:
                    // DMA_BUSY and DMA_FULL are read-only hardware status bits.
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
            DmaTransfer transfer = new()
            {
                MemAddress = MemAddress,
                DramAddress = DramAddress,
                Length = ((value & 0xfff) | 7u) + 1,
                Count = ((value >> 12) & 0xff) + 1,
                Skip = (value >> 20) & 0xfffu,
                ToRdram = toRdram
            };
            CompleteTransfer(ref transfer);
        }

        private void CompleteTransfer(ref DmaTransfer transfer)
        {
            for (uint i = 0; i < transfer.Count; i++)
            {
                TransferBlock(ref transfer);
                if (i + 1 < transfer.Count)
                    transfer.DramAddress = (transfer.DramAddress + transfer.Skip) & 0x00ffffff;
            }

            MemAddress = transfer.MemAddress;
            DramAddress = transfer.DramAddress;
            if (transfer.ToRdram) WriteLength = 0xff8;
            else ReadLength = 0xff8;
            State->Status &= ~12u;
        }

        private void TransferBlock(ref DmaTransfer transfer)
        {
            byte* sp = (transfer.MemAddress & 0x1000) != 0 ? RAM.SPIMEMPtr : RAM.SPDMEMPtr;
            uint mem = transfer.MemAddress & 0xfff;
            uint dram = transfer.DramAddress & 0x00ffffff;
            uint remaining = transfer.Length;
            while (remaining != 0)
            {
                uint bytes = Math.Min(remaining, Math.Min(0x1000u - mem, 0x01000000u - dram));
                if (dram < RAM.InstalledRDRAMSize)
                {
                    bytes = Math.Min(bytes, RAM.InstalledRDRAMSize - dram);
                    if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.DeviceAccess(dram, bytes, transfer.ToRdram);
                    if (((mem | dram | bytes) & 3) == 0)
                    {
                        if (transfer.ToRdram) NativeMemory.Copy(sp + mem, RAM.RDRAMPtr + dram, bytes);
                        else NativeMemory.Copy(RAM.RDRAMPtr + dram, sp + mem, bytes);
                    }
                    else
                    {
                        for (uint i = 0; i < bytes; i++)
                        {
                            if (transfer.ToRdram) RAM.RDRAMPtr[(dram + i) ^ 3] = sp[(mem + i) ^ 3];
                            else sp[(mem + i) ^ 3] = RAM.RDRAMPtr[(dram + i) ^ 3];
                        }
                    }
                    if (transfer.ToRdram)
                        JITx86_VR4300.InvalidatePhysicalWrite(dram, bytes);
                }
                else if (!transfer.ToRdram)
                {
                    if (((mem | bytes) & 3) == 0)
                        NativeMemory.Clear(sp + mem, bytes);
                    else
                        for (uint i = 0; i < bytes; i++) sp[(mem + i) ^ 3] = 0;
                }
                remaining -= bytes;
                mem = (mem + bytes) & 0xfff;
                dram = (dram + bytes) & 0x00ffffff;
            }

            if (!transfer.ToRdram)
            {
                uint bank = CPU.SPPhysicalBase | (transfer.MemAddress & 0x1000);
                uint start = transfer.MemAddress & 0xfff;
                uint first = Math.Min(transfer.Length, 0x1000 - start);
                JITx86_VR4300.InvalidatePhysicalWrite(bank + start, first);
                if (first < transfer.Length)
                    JITx86_VR4300.InvalidatePhysicalWrite(bank, transfer.Length - first);
            }

            transfer.MemAddress = (transfer.MemAddress & 0x1000) | ((transfer.MemAddress + transfer.Length) & 0xfff);
            transfer.DramAddress = (transfer.DramAddress + transfer.Length) & 0x00ffffff;
        }
    }
}
