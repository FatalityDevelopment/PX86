using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.N64Emulator.HWController;

namespace PX86.N64Emulator.Memory
{
    public sealed unsafe partial class Bus : IDisposable
    {
        public readonly Cartridge cartridge = new();
        public readonly MI mi = new();
        public readonly VI vi;
        public readonly PI pi;
        public readonly SP sp;
        public readonly DPC dpc;
        public readonly SI si;
        public readonly AI ai;
        public readonly RI ri;
        public readonly RDRAM rdram;
        public readonly PIF pif;
        private readonly GCHandle romPin;
        private readonly GCHandle savePin;
        public readonly byte* ROMPtr;
        private readonly byte* save;
        public byte* SavePtr => save;

        public Bus()
        {
            romPin = GCHandle.Alloc(cartridge.ROM, GCHandleType.Pinned);
            savePin = GCHandle.Alloc(cartridge.Save, GCHandleType.Pinned);
            ROMPtr = (byte*)romPin.AddrOfPinnedObject();
            save = (byte*)savePin.AddrOfPinnedObject();
            pif = new PIF(cartridge);
            pi = new PI(this);
            dpc = new DPC();
            sp = new SP(mi, dpc);
            si = new SI(mi, pif);
            vi = new VI(mi);
            ai = new AI(mi, vi);
            ri = new RI();
            rdram = new RDRAM();
        }

        public void Dispose()
        {
            if (romPin.IsAllocated) romPin.Free();
            if (savePin.IsAllocated) savePin.Free();
            pif.Dispose();
        }

        public void Reset()
        {
            dpc.Reset();
            RAM.RDRAM.Clear();
            new Span<byte>(RAM.SPDMEMPtr, (int)RAM.SPMemorySize).Clear();
            new Span<byte>(RAM.SPIMEMPtr, (int)RAM.SPMemorySize).Clear();
            mi.Reset();
            pi.Reset();
            sp.Reset();
            pif.Reset();
            si.Reset();
            vi.Reset();
            ai.Reset();
            ri.Reset();
            rdram.Reset();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Read_CPU(CPU cpu, ulong address, int register, int bits, bool linked = false, bool unaligned = false)
        {
            if (bits != 8 && bits != 16 && bits != 32 && bits != 64)
                return CPU.HardwareUnavailable;
            if (!unaligned && (address & (ulong)((bits >> 3) - 1)) != 0)
            {
                cpu.CPr[CPU.BadVAddr] = address;
                return CPU.AddressLoad;
            }
            int result = cpu.tlb.Translate(address, false, out uint physical, out byte* memory, out byte type);
            if (result != 0) return result;
            if (unaligned)
            {
                uint offset = physical & (uint)((bits >> 3) - 1);
                physical -= offset;
                if (memory != null) memory -= offset;
            }
            // A debugger memory watch on these RDRAM bytes stops the CPU before the access.
            if (Debugger.MemoryWatches.Active && physical < RAM.RDRAMSize &&
                (result = Debugger.MemoryWatches.CpuCheck(physical, bits >> 3, false, 0, 0)) != 0)
                return result;

            // Reads outside installed RDRAM return zero; the IPL3 probes for absent modules.
            if (type == TLB.Hardware && physical >= RAM.InstalledRDRAMSize && physical < 0x03F00000)
            {
                cpu.GPr[register].u64 = 0;
                return 0;
            }

            if (type == TLB.Hardware && physical < RAM.InstalledRDRAMSize)
            {
                cpu.GPr[register].u64 = rdram.ReadData(physical, bits);
                if (linked)
                {
                    cpu.CPr[CPU.LLAddr] = physical >> 4;
                    cpu.runState->Linked = 1;
                }
                return 0;
            }

            ulong value;
            switch (type)
            {
                case TLB.BackingRAM:
                case TLB.BackingSP:
                case TLB.BackingROM:
                case TLB.BackingSRAM:
                case TLB.BackingPIF:
                {
                    if (type == TLB.BackingPIF && (physical < 0x1fc00000 || physical >= 0x1fc00800))
                        return CPU.HardwareUnavailable;
                    if (type == TLB.BackingSRAM)
                    {
                        // A status read before any save access: FlashRAM.
                        if (cartridge.SaveType == Cartridge.SaveKind.None)
                            cartridge.DetectSave(physical == Cartridge.FlashStatusAddress
                                ? Cartridge.SaveKind.FlashRAM : Cartridge.SaveKind.SRAM);
                        if (cartridge.SaveType == Cartridge.SaveKind.FlashRAM)
                        {
                            uint status = cartridge.ReadFlashStatus();
                            value = bits switch
                            {
                                8 => status >> ((3 - (int)(physical & 3)) * 8) & 0xff,
                                16 => status >> ((2 - (int)(physical & 2)) * 8) & 0xffff,
                                64 => (ulong)status << 32 | status,
                                _ => status
                            };
                            break;
                        }
                        if (cartridge.SaveType != Cartridge.SaveKind.SRAM)
                            return CPU.HardwareUnavailable;
                    }

                    if (type == TLB.BackingROM &&
                        (ulong)(physical - 0x10000000) + (uint)(bits >> 3) > (ulong)cartridge.ROMSize)
                    {
                        uint open = (physical & 0xffff) * 0x10001;
                        value = bits switch
                        {
                            8 => open >> ((3 - (int)(physical & 3)) * 8) & 0xff,
                            16 => open >> ((2 - (int)(physical & 2)) * 8) & 0xffff,
                            32 => open,
                            _ => ((ulong)open << 32) | open
                        };
                        break;
                    }

                    uint lane = physical & 3;
                    value = bits switch
                    {
                        8 => *(memory + ((int)(lane ^ 3) - (int)lane)),
                        16 => *(ushort*)(memory + ((int)(lane ^ 2) - (int)lane)),
                        32 => *(uint*)memory,
                        _ => ((ulong)*(uint*)memory << 32) | *(uint*)(memory + 4)
                    };
                    break;
                }
                default:
                {
                    if (bits != 32)
                        return CPU.HardwareUnavailable;

                    int hardware = ReadHardware(physical, out uint word);
                    if (hardware < 0)
                    {
                        cpu.LastError = $"N64 hardware read unavailable at 0x{physical:X8}.";
                        return hardware;
                    }
                    if (hardware != 0)
                        return hardware;
                    value = word;
                    break;
                }
            }
            cpu.GPr[register].u64 = value;
            if (linked)
            {
                cpu.CPr[CPU.LLAddr] = physical >> 4;
                cpu.runState->Linked = 1;
            }
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Write_CPU(CPU cpu, ulong address, int register, int bits, bool conditional = false, ulong writeMask = 0)
        {
            if (bits != 8 && bits != 16 && bits != 32 && bits != 64)
                return CPU.HardwareUnavailable;
            if (writeMask == 0 && (address & (ulong)((bits >> 3) - 1)) != 0)
            {
                cpu.CPr[CPU.BadVAddr] = address;
                return CPU.AddressStore;
            }
            int result = cpu.tlb.Translate(address, true, out uint physical, out byte* memory, out byte type);
            if (result != 0) return result;
            // Partial stores carry a nonzero byte mask. Translate the original
            // address as a store before accessing or aligning the backing word.
            if (writeMask != 0)
            {
                uint offset = physical & (uint)((bits >> 3) - 1);
                physical -= offset;
                if (memory != null) memory -= offset;
            }
            if (conditional && (cpu.runState->Linked == 0 || cpu.CPr[CPU.LLAddr] != (physical >> 4)))
            {
                cpu.GPr[register].u64 = 0;
                return 0;
            }
            if (Debugger.MemoryWatches.Active && physical < RAM.RDRAMSize &&
                (result = Debugger.MemoryWatches.CpuCheck(physical, bits >> 3, true, cpu.GPr[register].u64, writeMask)) != 0)
                return result;

            // Writes outside installed RDRAM have no backing memory to modify.
            if (type == TLB.Hardware && physical >= RAM.InstalledRDRAMSize && physical < 0x03F00000)
            {
                if (conditional) cpu.GPr[register].u64 = 0;
                return 0;
            }

            ulong value = cpu.GPr[register].u64;
            if (type == TLB.Hardware && physical < RAM.InstalledRDRAMSize)
            {
                if (writeMask != 0)
                    value = (value & writeMask) | (rdram.ReadData(physical, bits) & ~writeMask);
                rdram.WriteData(physical, value, bits);
                JITx86_VR4300.InvalidatePhysicalWrite(physical, (uint)(bits >> 3));
                cpu.runState->Linked = 0;
                if (conditional) cpu.GPr[register].u64 = 1;
                return 0;
            }

            switch (type)
            {
                case TLB.BackingRAM:
                case TLB.BackingSP:
                case TLB.BackingSRAM:
                case TLB.BackingPIF:
                {
                    if (type == TLB.BackingPIF && (physical < 0x1fc007c0 || (ulong)physical + (uint)(bits >> 3) > 0x1fc00800))
                        return CPU.HardwareUnavailable;
                    if (type == TLB.BackingSRAM)
                    {
                        // A command write before any save access: FlashRAM.
                        if (cartridge.SaveType == Cartridge.SaveKind.None)
                            cartridge.DetectSave(physical == Cartridge.FlashCommandAddress
                                ? Cartridge.SaveKind.FlashRAM : Cartridge.SaveKind.SRAM);
                        if (cartridge.SaveType == Cartridge.SaveKind.FlashRAM)
                        {
                            // Only the command register takes writes.
                            if (physical == Cartridge.FlashCommandAddress && bits >= 32)
                                cartridge.FlashCommand(bits == 64 ? (uint)(value >> 32) : (uint)value);
                            break;
                        }
                        if (cartridge.SaveType != Cartridge.SaveKind.SRAM)
                            return CPU.HardwareUnavailable;
                    }

                    if (writeMask != 0)
                    {
                        ulong previous = bits == 32 ? *(uint*)memory :
                            ((ulong)*(uint*)memory << 32) | *(uint*)(memory + 4);
                        value = (value & writeMask) | (previous & ~writeMask);
                    }

                    uint lane = physical & 3;
                    switch (bits)
                    {
                        case 8:
                            *(memory + ((int)(lane ^ 3) - (int)lane)) = (byte)value;
                            break;
                        case 16:
                            *(ushort*)(memory + ((int)(lane ^ 2) - (int)lane)) = (ushort)value;
                            break;
                        case 32:
                            *(uint*)memory = (uint)value;
                            break;
                        case 64:
                            *(uint*)memory = (uint)(value >> 32);
                            *(uint*)(memory + 4) = (uint)value;
                            break;
                    }
                    if (type == TLB.BackingSRAM)
                        cartridge.Dirty = true;
                    // All CPU stores invalidate compiled code through this write path.
                    if (type == TLB.BackingRAM || type == TLB.BackingSP)
                        JITx86_VR4300.InvalidatePhysicalWrite(physical, (uint)(bits >> 3));
                    break;
                }
                // Cartridge ROM is read-only: the PI forwards the store to the
                // cartridge, which ignores it. Some games write here to probe an
                // IS-Viewer at 0x13FF0000; without one, its magic reads back as
                // ROM or open bus and the game skips its debug output.
                case TLB.BackingROM:
                    break;
                default:
                {
                    if (bits != 32)
                        return CPU.HardwareUnavailable;
                    if (writeMask != 0)
                    {
                        int read = ReadHardware(physical, out uint previous);
                        if (read != 0) return read;
                        value = (value & writeMask) | (previous & ~writeMask);
                    }
                    bool calibrationPending = rdram.CalibrationPending;
                    int hardware = WriteHardware(physical, (uint)value);
                    if (calibrationPending != rdram.CalibrationPending)
                        cpu.tlb.ConfigureRDRAM();
                    if (hardware < 0)
                    {
                        cpu.LastError = $"N64 hardware write unavailable at 0x{physical:X8}.";
                        return hardware;
                    }
                    if (hardware != 0)
                        return hardware;
                    break;
                }
            }
            cpu.runState->Linked = 0;
            if (conditional) cpu.GPr[register].u64 = 1;
            return 0;
        }

        // The RSP data bus addresses its 4 KiB DMEM independently of the CPU TLB.
        // The pinned backing uses word-swapped storage to match the rest of PX86.
        public static uint Read_RSP(uint address, int bits)
        {
            address &= 0xfff;
            switch (bits)
            {
                case 8:
                    return RAM.SPDMEMPtr[address ^ 3];
                case 16:
                    if ((address & 1) == 0)
                        return *(ushort*)(RAM.SPDMEMPtr + (address ^ 2));
                    return ((uint)RAM.SPDMEMPtr[address ^ 3] << 8) |
                        RAM.SPDMEMPtr[((address + 1) & 0xfff) ^ 3];
                case 32:
                    if ((address & 3) == 0)
                        return *(uint*)(RAM.SPDMEMPtr + address);
                    return ((uint)RAM.SPDMEMPtr[address ^ 3] << 24) |
                        ((uint)RAM.SPDMEMPtr[((address + 1) & 0xfff) ^ 3] << 16) |
                        ((uint)RAM.SPDMEMPtr[((address + 2) & 0xfff) ^ 3] << 8) |
                        RAM.SPDMEMPtr[((address + 3) & 0xfff) ^ 3];
                default:
                    return 0;
            }
        }

        public static void Write_RSP(uint address, uint value, int bits)
        {
            address &= 0xfff;
            // The VR4300 can run code from DMEM (the boot loader does).
            JITx86_VR4300.InvalidateDmemWrite(address, (uint)bits >> 3);
            switch (bits)
            {
                case 8:
                    RAM.SPDMEMPtr[address ^ 3] = (byte)value;
                    break;
                case 16:
                    if ((address & 1) == 0)
                    {
                        *(ushort*)(RAM.SPDMEMPtr + (address ^ 2)) = (ushort)value;
                        break;
                    }
                    RAM.SPDMEMPtr[address ^ 3] = (byte)(value >> 8);
                    RAM.SPDMEMPtr[((address + 1) & 0xfff) ^ 3] = (byte)value;
                    break;
                case 32:
                    if ((address & 3) == 0)
                    {
                        *(uint*)(RAM.SPDMEMPtr + address) = value;
                        break;
                    }
                    RAM.SPDMEMPtr[address ^ 3] = (byte)(value >> 24);
                    RAM.SPDMEMPtr[((address + 1) & 0xfff) ^ 3] = (byte)(value >> 16);
                    RAM.SPDMEMPtr[((address + 2) & 0xfff) ^ 3] = (byte)(value >> 8);
                    RAM.SPDMEMPtr[((address + 3) & 0xfff) ^ 3] = (byte)value;
                    break;
            }
        }
    }
}
