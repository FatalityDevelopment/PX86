using PX86.XBOXEmulator.CPU;
using System.Runtime.InteropServices;
using Processor = PX86.XBOXEmulator.CPU.CPU;

namespace PX86.XBOXEmulator.Memory
{
    public sealed unsafe class TLB : IDisposable
    {
        private readonly Processor cpu;
        internal readonly RAM ram = new();
        // The 4 KiB translation table lives in the CPU state allocation, so
        // emitted code reaches every entry at a fixed offset from R12.
        private uint* tlb;
        private Processor.RuntimeState* runState;

        internal TLB(Processor cpu) => this.cpu = cpu;

        internal void Init(Processor.RuntimeState* state)
        {
            runState = state;
            tlb = (uint*)((byte*)state + Processor.TLBOffset);
            state->MainRAM = ram.MainAddress;
            state->FlashBacking = (nint)(UnifiedMemory.Base + MemoryLayout.FLASH);
            state->TLB = (nint)tlb;
        }

        internal void Reset()
        {
            ram.MainRAM.Clear();
            InvalidateTranslations();
        }

        internal void InvalidateTranslations()
        {
            NativeMemory.Clear(tlb, (nuint)(4 << 20));
            NativeMemory.Clear((byte*)runState + Processor.TLBChunksOffset, 128);
            JITx86_x86ia32.FastClearAll();
            JITx86_x86ia32.InvalidateTranslationBlocks();
        }

        internal void InvalidatePage(uint linear)
        {
            uint page = linear >> 12, first = page & ~1023u;
            // Large translations occupy independent cached 4 KiB slots here.
            // INVLPG must invalidate every cached portion of a 4 MiB page.
            bool large = false;
            for (uint i = first; i < first + 1024; i++)
            {
                if ((tlb[i] & 9u) != 9u) continue;
                tlb[i] = 0; large = true;
            }
            tlb[page] = 0;
            JITx86_x86ia32.FastClearPages(large ? first : page, large ? 1024u : 1u);
            JITx86_x86ia32.InvalidateTranslationBlocks(large ? first : page, large ? 1024u : 1u);
        }

        public void Dispose()
        {
            tlb = null;
            runState = null;
        }

        // One physical bus. Native code uses exactly these RAM/ROM backings.
        public int Read(uint address, int width, out uint value)
        {
            value = 0;
            byte* backing;
            uint offset, limit;
            switch (address >> 24)
            {
                case 0: case 1: case 2: case 3: case 4: case 5: case 6: case 7:
                case 0xF0: case 0xF1: case 0xF2: case 0xF3: case 0xF4: case 0xF5: case 0xF6: case 0xF7:
                    backing = (byte*)runState->MainRAM; offset = address & RAM.RAM_MASK; limit = RAM.SIZE_RAM; break;
                case 0xFF when ram.ROMReady:
                    backing = (byte*)runState->FlashBacking; offset = address & 0xFFFFFF; limit = RAM.FLASH_SIZE; break;
                default: return HWController.HWController.HW_Read(HWController.HWController.instance, address, width, out value);
            }
            switch (width)
            {
                case 8: value = backing[offset]; return 0;
                case 16 when offset <= limit - 2: value = *(ushort*)(backing + offset); return 0;
                case 32 when offset <= limit - 4: value = *(uint*)(backing + offset); return 0;
                case 16 or 32 when limit == RAM.SIZE_RAM &&
                    (address <= RAM.RAM_APERTURE - (uint)(width / 8) ||
                    address >= 0xF0000000 && address <= 0xF8000000u - (uint)(width / 8)):
                    for (int i = 0; i < width / 8; i++) value |= (uint)backing[(offset + (uint)i) & RAM.RAM_MASK] << (i * 8);
                    return 0;
                default: return Processor.HardwareUnavailable;
            }
        }
        public int Write(uint address, int width, uint value)
        {
            switch (address >> 24)
            {
                case 0: case 1: case 2: case 3: case 4: case 5: case 6: case 7:
                case 0xF0: case 0xF1: case 0xF2: case 0xF3: case 0xF4: case 0xF5: case 0xF6: case 0xF7:
                    uint physical = address;
                    address &= RAM.RAM_MASK;
                    byte* backing = (byte*)runState->MainRAM + address;
                    switch (width)
                    {
                        case 8: *backing = (byte)value; break;
                        case 16 when address <= RAM.SIZE_RAM - 2: *(ushort*)backing = (ushort)value; break;
                        case 32 when address <= RAM.SIZE_RAM - 4: *(uint*)backing = value; break;
                        case 16 or 32 when physical <= RAM.RAM_APERTURE - (uint)(width / 8) ||
                            physical >= 0xF0000000 && physical <= 0xF8000000u - (uint)(width / 8):
                            byte* ramBase = (byte*)runState->MainRAM;
                            int bytes = width / 8, first = RAM.SIZE_RAM - (int)address;
                            for (int i = 0; i < bytes; i++) ramBase[(address + (uint)i) & RAM.RAM_MASK] = (byte)(value >> (i * 8));
                            JITx86_x86ia32.InvalidateRange(address, first);
                            JITx86_x86ia32.InvalidateRange(0, bytes - first);
                            return 0;
                        default: return Processor.HardwareUnavailable;
                    }
                    JITx86_x86ia32.InvalidateRange(address, width / 8);
                    return 0;
                case 0xFF: return Processor.HardwareUnavailable;
                default: return HWController.HWController.HW_Write(HWController.HWController.instance, address, width, value);
            }
        }
        internal int Fetch(uint linear, byte* buffer, uint* physicalBytes, bool resolve)
        {
            runState->PageFaultCode = -1;
            if (unchecked(linear - cpu.CSBase) > cpu.CSLimit) return 0;
            uint available = (uint)Math.Min(15UL, (ulong)cpu.CSLimit - unchecked(linear - cpu.CSBase) + 1);
            available = (uint)Math.Min(available, 0x100000000UL - linear);
            int copied = 0;
            while (copied < available)
            {
                uint address = linear + (uint)copied;
                uint physical = address;
                if (resolve)
                {
                    if (TranslateLinear(address, false, out physical) < 0)
                        break;
                }
                else if (cpu.Paging)
                {
                    uint translation = tlb[address >> 12];
                    if ((translation & 1) == 0)
                        break;
                    physical = (translation & 0xFFFFF000) | (address & 0xFFF);
                }
                uint count = Math.Min(available - (uint)copied, 4096 - (address & 0xFFF));
                byte* backing;
                uint physicalBase;
                switch (physical >> 24)
                {
                    case 0: case 1: case 2: case 3: case 4: case 5: case 6: case 7:
                    case 0xF0: case 0xF1: case 0xF2: case 0xF3: case 0xF4: case 0xF5: case 0xF6: case 0xF7:
                        physical &= RAM.RAM_MASK; backing = (byte*)runState->MainRAM; physicalBase = 0; break;
                    case 0xFF when cpu.FirmwareMode && ram.ROMReady:
                        physical &= 0xFFFFFF; backing = (byte*)runState->FlashBacking; physicalBase = RAM.FLASH_BASE; break;
                    default: return copied;
                }
                for (int i = 0; i < count; i++)
                {
                    buffer[copied + i] = backing[physical + i];
                    physicalBytes[copied + i] = physicalBase + physical + (uint)i;
                }
                copied += (int)count;
            }
            return copied;
        }
        // Called by the block compiler only, after Fetch established the mapping.
        internal uint PhysicalCodeAddress(uint linear)
        {
            uint physical = cpu.Paging ? (tlb[linear >> 12] & 0xFFFFF000) | (linear & 0xFFF) : linear;
            return physical switch
            {
                < RAM.RAM_APERTURE or >= 0xF0000000 and < 0xF8000000 => physical & RAM.RAM_MASK,
                _ => physical
            };
        }
        public int Load(uint address, ReadOnlySpan<byte> data)
        {
            if ((ulong)address + (uint)data.Length > RAM.SIZE_RAM) return Processor.HardwareUnavailable;
            fixed (byte* source = data)
                return Load(address, source, data.Length);
        }

        // Device DMA into RAM (IDE, APU, USB). A pending GPU result or a line an
        // unpublished GPU batch still reads completes first, as for a CPU store:
        // the deferred GPU must not see data written after its guest-time point.
        internal static Func<uint, int, int>? DeviceWrite;
        internal int Load(uint address, byte* source, int length)
        {
            if (length < 0 || (ulong)address + (uint)length > RAM.SIZE_RAM) return Processor.HardwareUnavailable;
            if (length == 0) return 0;
            if (DeviceWrite != null && DeviceWrite(address, length) < 0) return Processor.HardwareUnavailable;
            fixed (byte* destination = ram.MainRAM)
                if (length <= 256) Buffer.MemoryCopy(source, destination + address, length, length);
                else NativeDMA.Copy(source, destination + address, (nuint)length);
            if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess(address, length, true);
            JITx86_x86ia32.InvalidateRange(address, length);
            return 0;
        }

        internal int ReadDMA(uint address, byte* destination, int length)
        {
            if (length < 0 || (ulong)address + (uint)length > RAM.SIZE_RAM) return Processor.HardwareUnavailable;
            if (length != 0)
            {
                if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess(address, length, false);
                fixed (byte* source = ram.MainRAM)
                    if (length <= 256) Buffer.MemoryCopy(source + address, destination, length, length);
                    else NativeDMA.Copy(source + address, destination, (nuint)length);
            }
            return 0;
        }

        // Paused debugger read. Inspect the active translation without changing
        // the TLB, page-table A/D bits, CR2, LastError, or any MMIO device state.
        internal int ReadDebug(uint linear, out byte value)
        {
            value = 0;
            if (DebugPhysical(linear, out uint physical) < 0) return -2;
            // A debugger must never acknowledge a guest interrupt by reading MMIO.
            if (physical >= RAM.RAM_APERTURE && physical is not (>= 0xF0000000 and < 0xF8000000) &&
                (physical < RAM.FLASH_BASE || !ram.ROMReady)) return -2;
            int result = Read(physical, 8, out uint data);
            value = (byte)data;
            return result;
        }

        // The active translation of a linear address, without changing the
        // TLB, page-table A/D bits, CR2 or LastError.
        internal int DebugPhysical(uint linear, out uint physical)
        {
            physical = linear;
            if (cpu.Paging)
            {
                uint cached = tlb[linear >> 12];
                if ((cached & 1) != 0)
                    physical = (cached & 0xFFFFF000) | (linear & 0xFFF);
                else
                {
                    uint pdeAddress = (runState->CR3 & 0xFFFFF000) + ((linear >> 22) << 2);
                    if (pdeAddress >= RAM.RAM_APERTURE || Read(pdeAddress, 32, out uint pde) < 0 || (pde & 1) == 0) return -2;
                    if ((pde & 0x80) != 0)
                    {
                        if ((runState->CR4 & 0x10) == 0 || (pde & 0x003FE000) != 0) return -2;
                        physical = (pde & 0xFFC00000) | (linear & 0x003FFFFF);
                    }
                    else
                    {
                        uint pteAddress = (pde & 0xFFFFF000) + (((linear >> 12) & 0x3FF) << 2);
                        if (pteAddress >= RAM.RAM_APERTURE || Read(pteAddress, 32, out uint pte) < 0 || (pte & 1) == 0) return -2;
                        physical = (pte & 0xFFFFF000) | (linear & 0xFFF);
                    }
                }
            }
            return 0;
        }

        // Non-mutating page-table inspection for exception diagnostics.
        internal void PageTableDebug(uint linear, out uint pde, out uint pte)
        {
            pde = pte = 0;
            if (!cpu.Paging) return;
            uint address = (runState->CR3 & 0xFFFFF000) + ((linear >> 22) << 2);
            if (address >= RAM.RAM_APERTURE || Read(address, 32, out pde) < 0 || (pde & 0x81) != 1) return;
            address = (pde & 0xFFFFF000) + (((linear >> 12) & 0x3FF) << 2);
            if (address < RAM.RAM_APERTURE) Read(address, 32, out pte);
        }

        internal string ReadDebugTranslation(uint linear)
        {
            if (!cpu.Paging) return $"linear={linear:X8} physical={linear:X8} (paging disabled)";
            PageTableDebug(linear, out uint pde, out uint pte);
            uint cached = tlb[linear >> 12];
            string mapped = (pde & 1) == 0 ? "unmapped" : (pde & 0x80) != 0
                ? ((pde & 0xFFC00000) | (linear & 0x003FFFFF)).ToString("X8")
                : (pte & 1) != 0 ? ((pte & 0xFFFFF000) | (linear & 0xFFF)).ToString("X8") : "unmapped";
            return $"linear={linear:X8} TLB={cached:X8} PDE={pde:X8} PTE={pte:X8} walked={mapped}";
        }

        // Cold system-descriptor/TSS accesses. Resolve every byte before a
        // write, including operands spanning a guest translation boundary.
        internal int ReadSystem(uint linear, int width, out uint value)
        {
            value = 0;
            for (int i = 0; i < width / 8; i++)
            {
                if (TranslateLinear(unchecked(linear + (uint)i), false, out uint physical) < 0) return Processor.HardwareUnavailable;
                if (physical >= RAM.RAM_APERTURE && physical is not (>= 0xF0000000 and < 0xF8000000))
                    return cpu.SystemError($"non-RAM system read at {linear:X8}");
                if (Read(physical, 8, out uint data) < 0) return Processor.HardwareUnavailable;
                value |= data << (8 * i);
            }
            return 0;
        }
        internal int WriteSystem(uint linear, int width, uint value)
        {
            uint* addresses = stackalloc uint[4];
            for (int i = 0; i < width / 8; i++)
            {
                if (TranslateLinear(unchecked(linear + (uint)i), true, out addresses[i]) < 0) return Processor.HardwareUnavailable;
                if (addresses[i] >= RAM.RAM_APERTURE && addresses[i] is not (>= 0xF0000000 and < 0xF8000000))
                    return cpu.SystemError($"non-RAM system write at {linear:X8}");
            }
            for (int i = 0; i < width / 8; i++)
                if (Write(addresses[i], 8, (value >> (8 * i)) & 255) < 0) return Processor.HardwareUnavailable;
            return 0;
        }

        // 32-bit non-PAE paging, CPL0. The native recompiler uses this same
        // pinned 4 KiB translation table. Bit 0 = valid, bit 2 = dirty/write-ready.
        // Page-directory/table reads use the physical bus, never guest linear pointers.
        internal int TranslateLinear(uint linear, bool write, out uint physical)
        {
            runState->PageFaultCode = -1;
            physical = linear;
            if (!cpu.Paging) return 0;
            uint page = linear >> 12;
            uint entry = tlb[page];
            if ((entry & (write ? 4u : 1u)) != 0)
            {
                physical = (entry & 0xFFFFF000) | (linear & 0xFFF);
                return 0;
            }
            uint pdeAddress = (runState->CR3 & 0xFFFFF000) + ((linear >> 22) << 2);
            if (pdeAddress >= RAM.RAM_APERTURE || Read(pdeAddress, 32, out uint pde) < 0)
                return cpu.SystemError($"page-directory bus access at {pdeAddress:X8}");
            if ((pde & 1) == 0)
            { runState->PageFaultAddress = linear; runState->PageFaultCode = write ? 2 : 0; return cpu.SystemError($"page directory fault at {linear:X8}"); }
            bool large = (pde & 0x80) != 0;
            uint pteAddress = pdeAddress, pte = pde;
            if (large)
            {
                if ((runState->CR4 & 0x10) == 0 || (pde & 0x003FE000) != 0)
                { runState->PageFaultAddress = linear; runState->PageFaultCode = write ? 11 : 9; return cpu.SystemError($"reserved page-directory bits at {linear:X8}"); }
                physical = (pde & 0xFFC00000) | (linear & 0x003FFFFF);
            }
            else
            {
                pteAddress = (pde & 0xFFFFF000) + (((linear >> 12) & 0x3FF) << 2);
                if (pteAddress >= RAM.RAM_APERTURE || Read(pteAddress, 32, out pte) < 0)
                    return cpu.SystemError($"page-table bus access at {pteAddress:X8}");
                if ((pte & 1) == 0)
                { runState->PageFaultAddress = linear; runState->PageFaultCode = write ? 2 : 0; return cpu.SystemError($"page table fault at {linear:X8}"); }
                physical = (pte & 0xFFFFF000) | (linear & 0xFFF);
            }
            if (write && (runState->CR0 & 0x10000) != 0 && (pde & pte & 2) == 0)
            { runState->PageFaultAddress = linear; runState->PageFaultCode = 3; return cpu.SystemError($"page write-protection fault at {linear:X8}"); }
            uint updatedPde = pde | 0x20u | (large && write ? 0x40u : 0);
            if (updatedPde != pde && Write(pdeAddress, 32, updatedPde) < 0) return Processor.HardwareUnavailable;
            uint updatedPte = pte | 0x20u | (write ? 0x40u : 0);
            if (!large && updatedPte != pte && Write(pteAddress, 32, updatedPte) < 0) return Processor.HardwareUnavailable;
            if ((entry & 1u) != 0 && (entry & 0xFFFFF000) != (physical & 0xFFFFF000))
            {
                JITx86_x86ia32.FastClearPages(page, 1);
                JITx86_x86ia32.InvalidateTranslationBlocks(page, 1);
            }
            tlb[page] = (physical & 0xFFFFF000) | 1u | (write ? 4u : 0) | (large ? 8u : 0);
            ((uint*)((byte*)runState + Processor.TLBChunksOffset))[page >> 15] |= 1u << (int)((page >> 10) & 31);
            return 0;
        }
    }
}
