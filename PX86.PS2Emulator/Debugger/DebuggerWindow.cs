using System.Collections.Concurrent;
using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator
{
    public sealed unsafe partial class Program
    {
        public IConsoleDebugger DebuggerWindow => this;
        bool IConsoleDebugger.Paused => paused;

        string[] IConsoleDebugger.Processors() => ["EE", "VU0", "VU1", "IOP"];

        (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() =>
        [
            ("HLE RAM", 0x05390000u, RAM.HLE_RAM.Length * 4, 0),
            ("Expansion RAM", 0x05400000u, (int)RAM.SIZE_EE_EXPANSION_RAM, 0),
            ("EE RAM", 0x00000000u, (int)RAM.SIZE_EE, 0),
            ("EE Scratchpad", 0x70000000u, (int)RAM.SIZE_EE_SCRATCHPAD, 0),
            ("HW Registers", 0x10000000u, RAM.HW_REGS.Length * 4, 0),
            ("GS Registers", 0x12000000u, RAM.GS_REGS.Length * 4, 0),
            ("ROM0", 0x1FC00000u, (int)RAM.SIZE_ROM0, 0),
            ("ROM1", 0x1E000000u, RAM.ROM1.Length * 4, 0),
            ("ROM2", 0x1E400000u, RAM.ROM2.Length * 4, 0),
            ("EROM", 0x1A000000u, RAM.EROM.Length * 4, 0),
            ("NVM", 0x00000000u, RAM.NVM.Length * 4, 0),
            ("IOP RAM", 0x1C000000u, (int)RAM.SIZE_IOP, 3),
            ("PS1 Expansion", 0x1F000000u, (int)RAM.SIZE_PS1_EXPANSION, 3),
            ("IOP HW Registers", 0x1F800000u, RAM.IOP_HW_REGS.Length * 4, 3),
            ("CDVD Registers", 0x1F402000u, RAM.CDVD_REGS.Length * 4, 3),
            ("VU0 Code", 0x11000000u, RAM.VU0_CODE.Length * 4, 1),
            ("VU0 Data", 0x11004000u, RAM.VU0_DATA.Length * 4, 1),
            ("VU1 Code", 0x11008000u, RAM.VU1_CODE.Length * 4, 2),
            ("VU1 Data", 0x1100C000u, RAM.VU1_DATA.Length * 4, 2),
            ("KSEG3", 0xC0000000u, (int)RAM.SIZE_KSEG3, 0),
            ("0BC1", 0x0BC10000u, (int)RAM.SIZE_0BC1, 0),
            ("EE Registers", 0x00000000u, RAM.CPU_REGISTERS_EE.Length * 4, 0),
            ("IOP Registers", 0x00000000u, RAM.CPU_REGISTERS_IOP.Length * 4, 3),
            ("VU0 Registers", 0x00000000u, RAM.SIZE_CPU_REGISTERS_VU0, 1),
            ("VU1 Registers", 0x00000000u, RAM.CPU_REGISTERS_VU1.Length * 4, 2),
            ("IOP Scratchpad", 0x1F800000u, (int)RAM.SIZE_IOP_SCRATCHPAD, 3),
            ("SPU2 Registers", 0x1F900000u, RAM.SPU2_REGS.Length * 4, 3),
            ("SPU2 RAM", 0x00000000u, (int)RAM.SIZE_SPU2_RAM, 3),
            ("Config Registers", 0x1F801000u, RAM.CONFIG_REGS.Length * 4, 3),
            ("GS Local", 0x00000000u, (int)RAM.SIZE_GS_LOCAL, 0),
            ("IOP SIF", 0x1D000000u, RAM.IOP_SIF.Length * 4, 3),
            ("IOP KSEG3", 0xFFFE0000u, (int)RAM.SIZE_IOP_KSEG3, 3),
            ("IOP ISC", 0x00000000u, (int)RAM.SIZE_IOP_ISC, 3),
            ("DEV9", 0x1E000000u, (int)RAM.SIZE_DEV9, 3),
        ];

        ulong IConsoleDebugger.ExecutionPC(int processor) => processor switch
        {
            0 when ee != null && ee.runState != null => (uint)ee.Position,
            1 when vu0 != null => 0x11000000u + (uint)vu0.Position,
            2 when vu1 != null => 0x11008000u + (uint)vu1.Position,
            3 when iop != null && iop.runState != null => (uint)iop.Position,
            _ => ulong.MaxValue
        };

        byte[] IConsoleDebugger.ReadExecution(int processor, ulong address, int length)
        {
            if (address > uint.MaxValue || length < 4 || length > 4096 || (address & 3) != 0) return [];
            byte[] bytes = new byte[length & ~3];
            int done = 0;
            for (; done + 4 <= bytes.Length; done += 4)
            {
                uint addr = (uint)address + (uint)done;
                uint value;
                if (processor == 1 || processor == 2)
                {
                    uint origin = processor == 1 ? 0x11000000u : 0x11008000u;
                    uint[] code = processor == 1 ? RAM.VU0_CODE : RAM.VU1_CODE;
                    uint offset = addr - origin;
                    if (addr < origin || (offset >> 2) >= code.Length) break;
                    value = code[offset >> 2];
                }
                else if (processor == 0 && ee != null && ee.runState != null)
                {
                    uint current = (uint)ee.Position;
                    if (ee.execRAM != null && (addr >> 12) == (current >> 12) && addr >= ee.runState->BaseAddress &&
                        (addr - ee.runState->BaseAddress) / 4 < (uint)RAM.Words(ee.execRAM) &&
                        (addr & 0xF0000000u) == (current & 0xF0000000u))
                        value = ee.execRAM[(addr - ee.runState->BaseAddress) >> 2];
                    else
                    {
                        uint mappedBase = 0, offset = 0;
                        uint* backing = null;
                        if (ee.tlb.TranslateAddress(addr, ref mappedBase, ref offset, ref backing) != 0 ||
                            backing == null || (offset >> 2) >= RAM.Words(backing)) break;
                        value = backing[offset >> 2];
                    }
                }
                else if (processor == 3 && iop != null && iop.runState != null)
                {
                    uint current = (uint)iop.Position;
                    if (iop.execRAM != null && (addr >> 12) == (current >> 12) && addr >= iop.runState->BaseAddress &&
                        (addr - iop.runState->BaseAddress) / 4 < (uint)RAM.Words(iop.execRAM) &&
                        (addr & 0xF0000000u) == (current & 0xF0000000u))
                        value = iop.execRAM[(addr - iop.runState->BaseAddress) >> 2];
                    else
                    {
                        uint mappedBase = 0, offset = 0;
                        uint* backing = null;
                        if (iop.tlb.TranslateAddress(addr, ref mappedBase, ref offset, ref backing) != 0 ||
                            backing == null || (offset >> 2) >= RAM.Words(backing)) break;
                        value = backing[offset >> 2];
                    }
                }
                else break;
                bytes[done] = (byte)value;
                bytes[done + 1] = (byte)(value >> 8);
                bytes[done + 2] = (byte)(value >> 16);
                bytes[done + 3] = (byte)(value >> 24);
            }
            if (done != bytes.Length) Array.Resize(ref bytes, done);
            return bytes;
        }

        byte[] IConsoleDebugger.ReadMemory(int region, uint offset, int length)
        {
            if (length < 1 || length > 4096) return [];
            byte[] data = new byte[length];
            switch (region)
            {
                case 0:
                    if ((ulong)offset + (uint)length > (ulong)RAM.HLE_RAM.Length * 4) return [];
                    Buffer.BlockCopy(RAM.HLE_RAM, (int)offset, data, 0, length);
                    return data;
                case 1:
                    if ((ulong)offset + (uint)length > RAM.SIZE_EE_EXPANSION_RAM) return [];
                    RAM.Bytes(RAM.EE_EXPANSION_RAM, RAM.SIZE_EE_EXPANSION_RAM).Slice((int)offset, length).CopyTo(data);
                    return data;
                case 2:
                    if ((ulong)offset + (uint)length > RAM.SIZE_EE) return [];
                    RAM.Bytes(RAM.EE, RAM.SIZE_EE).Slice((int)offset, length).CopyTo(data);
                    return data;
                case 3:
                    if ((ulong)offset + (uint)length > RAM.SIZE_EE_SCRATCHPAD) return [];
                    RAM.Bytes(RAM.EE_SCRATCHPAD, RAM.SIZE_EE_SCRATCHPAD).Slice((int)offset, length).CopyTo(data);
                    return data;
                case 4:
                    if ((ulong)offset + (uint)length > (ulong)RAM.HW_REGS.Length * 4) return [];
                    Buffer.BlockCopy(RAM.HW_REGS, (int)offset, data, 0, length);
                    return data;
                case 5:
                    if ((ulong)offset + (uint)length > (ulong)RAM.GS_REGS.Length * 4) return [];
                    Buffer.BlockCopy(RAM.GS_REGS, (int)offset, data, 0, length);
                    return data;
                case 6:
                    if ((ulong)offset + (uint)length > RAM.SIZE_ROM0) return [];
                    RAM.Bytes(RAM.ROM0, RAM.SIZE_ROM0).Slice((int)offset, length).CopyTo(data);
                    return data;
                case 7:
                    if ((ulong)offset + (uint)length > (ulong)RAM.ROM1.Length * 4) return [];
                    Buffer.BlockCopy(RAM.ROM1, (int)offset, data, 0, length);
                    return data;
                case 8:
                    if ((ulong)offset + (uint)length > (ulong)RAM.ROM2.Length * 4) return [];
                    Buffer.BlockCopy(RAM.ROM2, (int)offset, data, 0, length);
                    return data;
                case 9:
                    if ((ulong)offset + (uint)length > (ulong)RAM.EROM.Length * 4) return [];
                    Buffer.BlockCopy(RAM.EROM, (int)offset, data, 0, length);
                    return data;
                case 10:
                    if ((ulong)offset + (uint)length > (ulong)RAM.NVM.Length * 4) return [];
                    Buffer.BlockCopy(RAM.NVM, (int)offset, data, 0, length);
                    return data;
                case 11:
                    if ((ulong)offset + (uint)length > RAM.SIZE_IOP) return [];
                    RAM.Bytes(RAM.IOP, RAM.SIZE_IOP).Slice((int)offset, length).CopyTo(data);
                    return data;
                case 12:
                    if ((ulong)offset + (uint)length > RAM.SIZE_PS1_EXPANSION) return [];
                    RAM.Bytes(RAM.PS1_EXPANSION, RAM.SIZE_PS1_EXPANSION).Slice((int)offset, length).CopyTo(data);
                    return data;
                case 13:
                    if ((ulong)offset + (uint)length > (ulong)RAM.IOP_HW_REGS.Length * 4) return [];
                    Buffer.BlockCopy(RAM.IOP_HW_REGS, (int)offset, data, 0, length);
                    return data;
                case 14:
                    if ((ulong)offset + (uint)length > (ulong)RAM.CDVD_REGS.Length * 4) return [];
                    Buffer.BlockCopy(RAM.CDVD_REGS, (int)offset, data, 0, length);
                    return data;
                case 15:
                    if ((ulong)offset + (uint)length > (ulong)RAM.VU0_CODE.Length * 4) return [];
                    Buffer.BlockCopy(RAM.VU0_CODE, (int)offset, data, 0, length);
                    return data;
                case 16:
                    if ((ulong)offset + (uint)length > (ulong)RAM.VU0_DATA.Length * 4) return [];
                    Buffer.BlockCopy(RAM.VU0_DATA, (int)offset, data, 0, length);
                    return data;
                case 17:
                    if ((ulong)offset + (uint)length > (ulong)RAM.VU1_CODE.Length * 4) return [];
                    Buffer.BlockCopy(RAM.VU1_CODE, (int)offset, data, 0, length);
                    return data;
                case 18:
                    if ((ulong)offset + (uint)length > (ulong)RAM.VU1_DATA.Length * 4) return [];
                    Buffer.BlockCopy(RAM.VU1_DATA, (int)offset, data, 0, length);
                    return data;
                case 19:
                    if ((ulong)offset + (uint)length > RAM.SIZE_KSEG3) return [];
                    RAM.Bytes(RAM.KSEG3, RAM.SIZE_KSEG3).Slice((int)offset, length).CopyTo(data);
                    return data;
                case 20:
                    if ((ulong)offset + (uint)length > RAM.SIZE_0BC1) return [];
                    RAM.Bytes(RAM._0BC1, RAM.SIZE_0BC1).Slice((int)offset, length).CopyTo(data);
                    return data;
                case 21:
                    if ((ulong)offset + (uint)length > (ulong)RAM.CPU_REGISTERS_EE.Length * 4) return [];
                    Buffer.BlockCopy(RAM.CPU_REGISTERS_EE, (int)offset, data, 0, length);
                    return data;
                case 22:
                    if ((ulong)offset + (uint)length > (ulong)RAM.CPU_REGISTERS_IOP.Length * 4) return [];
                    Buffer.BlockCopy(RAM.CPU_REGISTERS_IOP, (int)offset, data, 0, length);
                    return data;
                case 23:
                    if ((ulong)offset + (uint)length > (ulong)RAM.SIZE_CPU_REGISTERS_VU0) return [];
                    new Span<byte>((byte*)RAM.CPU_REGISTERS_VU0 + (int)offset, length).CopyTo(data);
                    return data;
                case 24:
                    if ((ulong)offset + (uint)length > (ulong)RAM.CPU_REGISTERS_VU1.Length * 4) return [];
                    Buffer.BlockCopy(RAM.CPU_REGISTERS_VU1, (int)offset, data, 0, length);
                    return data;
                case 25:
                    if ((ulong)offset + (uint)length > RAM.SIZE_IOP_SCRATCHPAD) return [];
                    RAM.Bytes(RAM.IOP_SCRATCHPAD, RAM.SIZE_IOP_SCRATCHPAD).Slice((int)offset, length).CopyTo(data);
                    return data;
                case 26:
                    if ((ulong)offset + (uint)length > (ulong)RAM.SPU2_REGS.Length * 4) return [];
                    Buffer.BlockCopy(RAM.SPU2_REGS, (int)offset, data, 0, length);
                    return data;
                case 27:
                    if ((ulong)offset + (uint)length > RAM.SIZE_SPU2_RAM) return [];
                    RAM.Bytes(RAM.SPU2_RAM, RAM.SIZE_SPU2_RAM).Slice((int)offset, length).CopyTo(data);
                    return data;
                case 28:
                    if ((ulong)offset + (uint)length > (ulong)RAM.CONFIG_REGS.Length * 4) return [];
                    Buffer.BlockCopy(RAM.CONFIG_REGS, (int)offset, data, 0, length);
                    return data;
                case 29:
                    if ((ulong)offset + (uint)length > RAM.SIZE_GS_LOCAL) return [];
                    RAM.Bytes(RAM.GS_LOCAL, RAM.SIZE_GS_LOCAL).Slice((int)offset, length).CopyTo(data);
                    return data;
                case 30:
                    if ((ulong)offset + (uint)length > (ulong)RAM.IOP_SIF.Length * 4) return [];
                    Buffer.BlockCopy(RAM.IOP_SIF, (int)offset, data, 0, length);
                    return data;
                case 31:
                    if ((ulong)offset + (uint)length > RAM.SIZE_IOP_KSEG3) return [];
                    RAM.Bytes(RAM.IOP_KSEG3, RAM.SIZE_IOP_KSEG3).Slice((int)offset, length).CopyTo(data);
                    return data;
                case 32:
                    if ((ulong)offset + (uint)length > RAM.SIZE_IOP_ISC) return [];
                    RAM.Bytes(RAM.IOP_ISC, RAM.SIZE_IOP_ISC).Slice((int)offset, length).CopyTo(data);
                    return data;
                case 33:
                    if ((ulong)offset + (uint)length > RAM.SIZE_DEV9) return [];
                    RAM.Bytes(RAM.DEV9, RAM.SIZE_DEV9).Slice((int)offset, length).CopyTo(data);
                    return data;
                default: return [];
            }
        }

        private readonly ConcurrentQueue<(int Region, uint Offset, byte[] Data)> pendingDebuggerWrites = new();

        // UI writes are applied on the emulation thread between execution quanta.
        // This keeps live RAM editing safe for recompiler code-cache invalidation.
        private void ApplyDebuggerMemoryWrites()
        {
            while (pendingDebuggerWrites.TryDequeue(out var write))
                WriteDebuggerMemory(write.Region, write.Offset, write.Data);
        }

        bool IConsoleDebugger.WriteMemory(int region, uint offset, byte[] data)
        {
            if (data == null || data.Length == 0 || data.Length > 4096) return false;
            if (running && !paused)
            {
                var regions = ((IConsoleDebugger)this).MemoryRegions();
                if ((uint)region >= (uint)regions.Length ||
                    (ulong)offset + (uint)data.Length > (uint)regions[region].Length) return false;
                pendingDebuggerWrites.Enqueue((region, offset, (byte[])data.Clone()));
                return true;
            }
            return WriteDebuggerMemory(region, offset, data);
        }

        private static bool WriteDebuggerMainRam(uint address, byte[] data)
        {
            // The PS2 debugger's original Write supports at most 16 bytes per call.
            // Split an arbitrary in-bounds memory edit into its supported widths.
            int index = 0;
            while (index < data.Length)
            {
                int remaining = data.Length - index;
                int length = remaining >= 16 ? 16 : remaining >= 8 ? 8 : remaining >= 4 ? 4 : remaining >= 2 ? 2 : 1;
                byte[] piece = new byte[length];
                Buffer.BlockCopy(data, index, piece, 0, length);
                if (!Debugger.Debugger.Write(address + (uint)index, piece, (byte)length)) return false;
                index += length;
            }
            return true;
        }

        private bool WriteDebuggerMemory(int region, uint offset, byte[] data)
        {
            switch (region)
            {
                case 0:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.HLE_RAM.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.HLE_RAM, (int)offset, data.Length);
                    return true;
                case 1:
                    if ((ulong)offset + (uint)data.Length > RAM.SIZE_EE_EXPANSION_RAM) return false;
                    data.CopyTo(RAM.Bytes(RAM.EE_EXPANSION_RAM, RAM.SIZE_EE_EXPANSION_RAM)[(int)offset..]);
                    return true;
                case 2:
                    if ((ulong)offset + (uint)data.Length > RAM.SIZE_EE) return false;
                    return WriteDebuggerMainRam(0u + offset, data);
                case 3:
                    if ((ulong)offset + (uint)data.Length > RAM.SIZE_EE_SCRATCHPAD) return false;
                    data.CopyTo(RAM.Bytes(RAM.EE_SCRATCHPAD, RAM.SIZE_EE_SCRATCHPAD)[(int)offset..]);
                    return true;
                case 4:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.HW_REGS.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.HW_REGS, (int)offset, data.Length);
                    return true;
                case 5:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.GS_REGS.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.GS_REGS, (int)offset, data.Length);
                    return true;
                case 6:
                    if ((ulong)offset + (uint)data.Length > RAM.SIZE_ROM0) return false;
                    data.CopyTo(RAM.Bytes(RAM.ROM0, RAM.SIZE_ROM0)[(int)offset..]);
                    return true;
                case 7:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.ROM1.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.ROM1, (int)offset, data.Length);
                    return true;
                case 8:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.ROM2.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.ROM2, (int)offset, data.Length);
                    return true;
                case 9:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.EROM.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.EROM, (int)offset, data.Length);
                    return true;
                case 10:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.NVM.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.NVM, (int)offset, data.Length);
                    return true;
                case 11:
                    if ((ulong)offset + (uint)data.Length > RAM.SIZE_IOP) return false;
                    return WriteDebuggerMainRam(0x1C000000u + offset, data);
                case 12:
                    if ((ulong)offset + (uint)data.Length > RAM.SIZE_PS1_EXPANSION) return false;
                    data.CopyTo(RAM.Bytes(RAM.PS1_EXPANSION, RAM.SIZE_PS1_EXPANSION)[(int)offset..]);
                    return true;
                case 13:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.IOP_HW_REGS.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.IOP_HW_REGS, (int)offset, data.Length);
                    return true;
                case 14:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.CDVD_REGS.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.CDVD_REGS, (int)offset, data.Length);
                    return true;
                case 15:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.VU0_CODE.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.VU0_CODE, (int)offset, data.Length);
                    return true;
                case 16:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.VU0_DATA.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.VU0_DATA, (int)offset, data.Length);
                    return true;
                case 17:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.VU1_CODE.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.VU1_CODE, (int)offset, data.Length);
                    return true;
                case 18:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.VU1_DATA.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.VU1_DATA, (int)offset, data.Length);
                    return true;
                case 19:
                    if ((ulong)offset + (uint)data.Length > RAM.SIZE_KSEG3) return false;
                    data.CopyTo(RAM.Bytes(RAM.KSEG3, RAM.SIZE_KSEG3)[(int)offset..]);
                    return true;
                case 20:
                    if ((ulong)offset + (uint)data.Length > RAM.SIZE_0BC1) return false;
                    data.CopyTo(RAM.Bytes(RAM._0BC1, RAM.SIZE_0BC1)[(int)offset..]);
                    return true;
                case 21:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.CPU_REGISTERS_EE.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.CPU_REGISTERS_EE, (int)offset, data.Length);
                    return true;
                case 22:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.CPU_REGISTERS_IOP.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.CPU_REGISTERS_IOP, (int)offset, data.Length);
                    return true;
                case 23:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.SIZE_CPU_REGISTERS_VU0) return false;
                    data.CopyTo(new Span<byte>((byte*)RAM.CPU_REGISTERS_VU0 + (int)offset, data.Length));
                    return true;
                case 24:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.CPU_REGISTERS_VU1.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.CPU_REGISTERS_VU1, (int)offset, data.Length);
                    return true;
                case 25:
                    if ((ulong)offset + (uint)data.Length > RAM.SIZE_IOP_SCRATCHPAD) return false;
                    data.CopyTo(RAM.Bytes(RAM.IOP_SCRATCHPAD, RAM.SIZE_IOP_SCRATCHPAD)[(int)offset..]);
                    return true;
                case 26:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.SPU2_REGS.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.SPU2_REGS, (int)offset, data.Length);
                    return true;
                case 27:
                    if ((ulong)offset + (uint)data.Length > RAM.SIZE_SPU2_RAM) return false;
                    data.CopyTo(RAM.Bytes(RAM.SPU2_RAM, RAM.SIZE_SPU2_RAM)[(int)offset..]);
                    return true;
                case 28:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.CONFIG_REGS.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.CONFIG_REGS, (int)offset, data.Length);
                    return true;
                case 29:
                    if ((ulong)offset + (uint)data.Length > RAM.SIZE_GS_LOCAL) return false;
                    data.CopyTo(RAM.Bytes(RAM.GS_LOCAL, RAM.SIZE_GS_LOCAL)[(int)offset..]);
                    return true;
                case 30:
                    if ((ulong)offset + (uint)data.Length > (ulong)RAM.IOP_SIF.Length * 4) return false;
                    Buffer.BlockCopy(data, 0, RAM.IOP_SIF, (int)offset, data.Length);
                    return true;
                case 31:
                    if ((ulong)offset + (uint)data.Length > RAM.SIZE_IOP_KSEG3) return false;
                    data.CopyTo(RAM.Bytes(RAM.IOP_KSEG3, RAM.SIZE_IOP_KSEG3)[(int)offset..]);
                    return true;
                case 32:
                    if ((ulong)offset + (uint)data.Length > RAM.SIZE_IOP_ISC) return false;
                    data.CopyTo(RAM.Bytes(RAM.IOP_ISC, RAM.SIZE_IOP_ISC)[(int)offset..]);
                    return true;
                case 33:
                    if ((ulong)offset + (uint)data.Length > RAM.SIZE_DEV9) return false;
                    data.CopyTo(RAM.Bytes(RAM.DEV9, RAM.SIZE_DEV9)[(int)offset..]);
                    return true;
                default: return false;
            }
        }

        string IConsoleDebugger.ReadRegisters(int processor)
        {
            if (ee == null || iop == null || vu0 == null || vu1 == null) return string.Empty;
            if (processor == 0) return ee.regDump();
            switch (processor)
            {
                case 1:
                {
                    SessionFrame frame = new SessionFrame(vu0);
                    frame.CaptureFrame();
                    return frame.ToString().Replace(';', '\n');
                }
                case 2:
                {
                    SessionFrame frame = new SessionFrame(vu1);
                    frame.CaptureFrame();
                    return frame.ToString().Replace(';', '\n');
                }
                case 3:
                {
                    SessionFrame frame = new SessionFrame(iop);
                    frame.CaptureFrame();
                    return frame.ToString().Replace(';', '\n');
                }
                default: return string.Empty;
            }
        }

        bool IConsoleDebugger.WriteRegister(int processor, string name, string value)
        {
            if (!paused) return false;
            name = name.ToLowerInvariant();
            if (processor == 0 && ee != null && ee.runState != null)
            {
                if (name == "pc" && uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out uint pc))
                {
                    if ((pc & 3) != 0) return false;
                    uint baseAddress = 0, offset = 0;
                    uint* backing = null;
                    uint* memory = null;
                    if (ee.tlb.TranslateAddress(pc, ref baseAddress, ref offset, ref backing, ref memory) != 0 || backing == null || offset / 4 >= RAM.Words(backing)) return false;
                    ee.Position = (int)pc;
                    ee.runState->isBranching = 0;
                    return true;
                }
                for (int i = 0; i < 32; i++)
                {
                    if (name == PX86.R5900.GetEERegStr(i).ToLowerInvariant() && i != 0 && value.Length == 32 &&
                        ulong.TryParse(value.AsSpan(0, 16), System.Globalization.NumberStyles.HexNumber, null, out ulong hi) &&
                        ulong.TryParse(value.AsSpan(16, 16), System.Globalization.NumberStyles.HexNumber, null, out ulong lo))
                    { ee.GPr[i].u64_3 = hi; ee.GPr[i].u64_1 = lo; return true; }
                    if (name == PX86.R5900.GetCOP0RegStr(i).ToLowerInvariant() && uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out uint cop))
                    { ee.CPr[i] = cop; return true; }
                    if (name == PX86.R5900.GetCOP1RegStr(i).ToLowerInvariant() && uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out uint fpu))
                    { ee.FPr[i].u32 = fpu; return true; }
                }
                if (value.Length == 32 &&
                    ulong.TryParse(value.AsSpan(0, 16), System.Globalization.NumberStyles.HexNumber, null, out ulong high) &&
                    ulong.TryParse(value.AsSpan(16, 16), System.Globalization.NumberStyles.HexNumber, null, out ulong low))
                {
                    int index = name switch { "hi" or "hi1" => 0, "lo" or "lo1" => 1, "sa" or "sa1" => 2, _ => -1 };
                    if (index >= 0)
                    {
                        if (name.EndsWith('1')) { ee.HIloSA1[index].u64_3 = high; ee.HIloSA1[index].u64_1 = low; }
                        else { ee.HIloSA[index].u64_3 = high; ee.HIloSA[index].u64_1 = low; }
                        return true;
                    }
                }
                return false;
            }
            if (processor == 3 && iop != null && iop.runState != null &&
                uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out uint number))
            {
                if (name == "pc")
                {
                    if ((number & 3) != 0) return false;
                    uint baseAddress = 0, offset = 0;
                    uint* backing = null;
                    uint* memory = null;
                    if (iop.tlb.TranslateAddress(number, ref baseAddress, ref offset, ref backing, ref memory) != 0 || backing == null || offset / 4 >= RAM.Words(backing)) return false;
                    iop.Position = (int)number;
                    iop.runState->isBranching = 0;
                    return true;
                }
                for (int i = 0; i < 32; i++)
                {
                    if (name == PX86.R3000A.GetIOPRegStr(i).ToLowerInvariant() && i != 0)
                    { iop.GPr[i].u32 = number; return true; }
                    if (name == PX86.R3000A.GetCOP0RegStr(i).ToLowerInvariant())
                    { iop.CPr[i] = number; return true; }
                    if (i < 3 && name == (i == 0 ? "hi" : i == 1 ? "lo" : "sa"))
                    { iop.HIloSA[i].u32 = number; return true; }
                }
                return false;
            }
            if (processor == 1 || processor == 2)
            {
                if (processor == 1 && vu0.v0registers == null) return false;
                if (processor == 2 && vu1.v1registers == null) return false;
                if (name.StartsWith("vf") && int.TryParse(name.AsSpan(2), out int vf) && vf > 0 && vf < 32 && value.Length == 32 &&
                    uint.TryParse(value.AsSpan(0, 8), System.Globalization.NumberStyles.HexNumber, null, out uint w) &&
                    uint.TryParse(value.AsSpan(8, 8), System.Globalization.NumberStyles.HexNumber, null, out uint z) &&
                    uint.TryParse(value.AsSpan(16, 8), System.Globalization.NumberStyles.HexNumber, null, out uint y) &&
                    uint.TryParse(value.AsSpan(24, 8), System.Globalization.NumberStyles.HexNumber, null, out uint x))
                {
                    if (processor == 1)
                    {
                        var regs = vu0.v0registers;
                        regs->VF[vf].uiX = x; regs->VF[vf].uiY = y; regs->VF[vf].uiZ = z; regs->VF[vf].uiW = w;
                    }
                    else
                    {
                        var regs = vu1.v1registers;
                        regs->VF[vf].uiX = x; regs->VF[vf].uiY = y; regs->VF[vf].uiZ = z; regs->VF[vf].uiW = w;
                    }
                    return true;
                }
                if (!uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out uint num)) return false;
                if (name.StartsWith("vi") && int.TryParse(name.AsSpan(2), out int vi) && vi > 0 && vi < 16 && num <= ushort.MaxValue)
                {
                    if (processor == 1) vu0.v0registers->VI[vi] = unchecked((short)num);
                    else vu1.v1registers->VI[vi] = unchecked((short)num);
                    return true;
                }
                switch (name)
                {
                    case "accx":
                        if (processor == 1) vu0.v0registers->ACC.uiX = num; else vu1.v1registers->ACC.uiX = num;
                        return true;
                    case "accy":
                        if (processor == 1) vu0.v0registers->ACC.uiY = num; else vu1.v1registers->ACC.uiY = num;
                        return true;
                    case "accz":
                        if (processor == 1) vu0.v0registers->ACC.uiZ = num; else vu1.v1registers->ACC.uiZ = num;
                        return true;
                    case "accw":
                        if (processor == 1) vu0.v0registers->ACC.uiW = num; else vu1.v1registers->ACC.uiW = num;
                        return true;
                    case "i":
                        if (processor == 1) { vu0.v0registers->IRaw = num; vu0.v0registers->I = BitConverter.UInt32BitsToSingle(num); }
                        else { vu1.v1registers->IRaw = num; vu1.v1registers->I = BitConverter.UInt32BitsToSingle(num); }
                        return true;
                    case "q":
                        if (processor == 1) vu0.v0registers->Q = BitConverter.UInt32BitsToSingle(num);
                        else vu1.v1registers->Q = BitConverter.UInt32BitsToSingle(num);
                        return true;
                    case "p":
                        if (processor == 1) vu0.v0registers->P = BitConverter.UInt32BitsToSingle(num);
                        else vu1.v1registers->P = BitConverter.UInt32BitsToSingle(num);
                        return true;
                    case "r":
                        if (processor == 1) vu0.v0registers->R = num; else vu1.v1registers->R = num;
                        return true;
                    case "status":
                        if (processor == 1) { vu0.v0registers->STATUS = num; vu0.StatusFlag = num; }
                        else vu1.v1registers->STATUS = num;
                        return true;
                    case "mac":
                        if (processor == 1) { vu0.v0registers->MAC = num; vu0.MACFlag = num; }
                        else vu1.v1registers->MAC = num;
                        return true;
                    case "clip":
                        if (processor == 1) vu0.v0registers->CLIP = num; else vu1.v1registers->CLIP = num;
                        return true;
                    default: return false;
                }
            }
            return false;
        }

        (int Processor, int Space, uint Address, byte Type, byte Flags)[] IConsoleDebugger.Breakpoints()
        {
            List<(int Processor, int Space, uint Address, byte Type, byte Flags)> entries = new();
            lock (Debugger.Debugger.BreakPointLock)
            {
                for (int i = 0; i < Debugger.Debugger.BreakPoints.Length; i++)
                    foreach (var point in Debugger.Debugger.BreakPoints[i])
                        entries.Add((i, (int)(point.Key >> 32), (uint)point.Key, point.Value.Type, point.Value.Flags));
            }
            entries.Sort((a, b) => a.Processor != b.Processor ? a.Processor.CompareTo(b.Processor) : a.Address.CompareTo(b.Address));
            return entries.ToArray();
        }

        string IConsoleDebugger.Disassemble(int processor, byte[] data, int offset, out int width)
        {
            width = 1;
            if ((uint)offset >= (uint)data.Length) return string.Empty;
            uint word = 0;
            if (offset + 4 > data.Length) return "truncated";
            word = (uint)(data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16 | data[offset + 3] << 24);
            if (processor == 1 || processor == 2)
            {
                // Each VU lower/upper word is its own 32-bit instruction and row.
                width = 4;
                return (offset & 4) == 0 ? MicroLowerAsm.Disassemble(word) : MicroUpperAsm.Disassemble(word);
            }
            width = 4;
            if (word == 0) return "nop";
            return processor == 3 ? R3000A.Disassemble(word) : R5900.Disassemble(word);
        }
    }
}
