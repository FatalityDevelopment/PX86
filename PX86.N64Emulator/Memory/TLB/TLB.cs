using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace PX86.N64Emulator.Memory
{
    public sealed unsafe partial class TLB
    {
        public const byte User = 1;
        public const byte Supervisor = 2;
        public const byte Kernel = 4;
        private const byte Present = 1;
        private const byte Valid = 2;
        private const byte Dirty = 4;
        // Debugger memory watches cover bytes of the page (Debugger.MemoryWatches): the compiled
        // fast path's mode masks test these bits, so those accesses take the bus.
        internal const byte ReadWatched = 8;
        internal const byte WriteWatched = 16;
        private const byte WatchFlags = ReadWatched | WriteWatched;
        public const byte Hardware = 0;
        public const byte BackingRAM = 1;
        public const byte BackingROM = 2;
        public const byte BackingSRAM = 3;
        public const byte BackingPIF = 4;
        // The SP memories: RAM to the bus, but not RDRAM (the recompiler's inline path).
        public const byte BackingSP = 5;

        private readonly CPU cpu;
        private readonly Bus bus;
        // The host page map the recompiler's emitted loads, stores and fetches index.
        internal readonly MapEntry[] table = new MapEntry[1 << 20];
        private readonly MapEntry[] physicalTable = new MapEntry[1 << 17];
        private readonly Dictionary<ulong, MapEntry> extendedTable = new();
        private readonly HashSet<int> mappedPages = new();
        // Native, so the recompiler's emitted code reads and writes the same byte.
        internal readonly byte* Mode = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(1);
        public uint Generation = 1;

        public TLB(CPU processor)
        {
            cpu = processor;
            *Mode = Kernel;
            bus = processor.bus;
            InitializeTable();
        }

        // The physical address a 32-bit compatibility address fetches from now, for the debugger:
        // no fault, no register written. False where nothing is mapped (or, for a write, only for
        // reading).
        public bool Peek(ulong address, out uint physical, bool write = false)
        {
            uint low = (uint)address;
            physical = 0;
            if (address != unchecked((ulong)(long)(int)low) && !(address == low && low < 0x80000000))
                return false;
            MapEntry page = table[low >> 12];
            if ((page.Flags & Present) == 0 || (page.Flags & Valid) == 0 || write && (page.Flags & Dirty) == 0)
                return false;
            physical = page.Physical | (low & 0xfff);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Translate(ulong address, bool write, out uint physical)
        {
            return Translate(address, write, out physical, out _, out _);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Translate(ulong address, bool write, out uint physical, out byte* memory, out byte type)
        {
            uint low = (uint)address;
            MapEntry page;
            physical = 0;
            memory = null;
            type = Hardware;

            // 32-bit sign-extended addresses and low positive kuseg: one indexed load.
            if (address == unchecked((ulong)(long)(int)low) || address == low && low < 0x80000000)
            {
                if (low >= 0x80000000 &&
                    (low < 0xc0000000 ? *Mode != Kernel :
                     low < 0xe0000000 ? *Mode == User : *Mode != Kernel))
                {
                    cpu.CPr[CPU.BadVAddr] = address;
                    return write ? CPU.AddressStore : CPU.AddressLoad;
                }
                page = table[low >> 12];
            }
            else
            {
                // XKPHYS is architecturally direct-mapped (no guest TLB entry).
                if ((address >> 62) == 2)
                {
                    if (*Mode != Kernel || (cpu.CPr[CPU.Status] & 0x80) == 0 ||
                        (address & 0x07ffffff00000000UL) != 0)
                    {
                        cpu.CPr[CPU.BadVAddr] = address;
                        return write ? CPU.AddressStore : CPU.AddressLoad;
                    }
                    physical = low;
                    page = physical <= 0x1fffffff ? physicalTable[physical >> 12] : default;
                    memory = page.Memory == null ? null : page.Memory + (physical & 0xfff);
                    type = page.Type;
                    return 0;
                }

                // Extended mapped segments require enabled KX/SX/UX and valid range.
                ulong status = cpu.CPr[CPU.Status];
                ulong region = address >> 62;
                bool allowed = region switch
                {
                    0 => address <= 0x000000ffffffffffUL &&
                        (*Mode == Kernel ? (status & 0x80) != 0 :
                         *Mode == Supervisor ? (status & 0x40) != 0 : (status & 0x20) != 0),
                    1 => address <= 0x400000ffffffffffUL && *Mode != User &&
                        (status & (*Mode == Kernel ? 0x80UL : 0x40UL)) != 0,
                    3 => address <= 0xc00000ff7fffffffUL && *Mode == Kernel && (status & 0x80) != 0,
                    _ => false
                };
                if (!allowed)
                {
                    cpu.CPr[CPU.BadVAddr] = address;
                    return write ? CPU.AddressStore : CPU.AddressLoad;
                }
                if (!extendedTable.TryGetValue(address >> 12, out page))
                    return Fault(address, write, 0x100 | 0x200);
            }

            if ((page.Flags & Present) != 0 && (page.Access & *Mode) == 0)
            {
                cpu.CPr[CPU.BadVAddr] = address;
                return write ? CPU.AddressStore : CPU.AddressLoad;
            }
            if ((page.Flags & Present) == 0)
                return Fault(address, write, 0x100);
            if ((page.Flags & Valid) == 0)
                return Fault(address, write, 0);
            if (write && (page.Flags & Dirty) == 0)
                return Fault(address, true, CPU.TLBModification);

            physical = page.Physical | (low & 0xfff);
            memory = page.Memory == null ? null : page.Memory + (low & 0xfff);
            type = page.Type;
            return 0;
        }

        private int Fault(ulong address, bool write, int flags)
        {
            byte asid = (byte)cpu.CPr[CPU.EntryHi];
            cpu.CPr[CPU.BadVAddr] = address;
            cpu.CPr[CPU.EntryHi] = (address & 0xc00000ffffffe000UL) | asid;
            cpu.CPr[CPU.Context] = (cpu.CPr[CPU.Context] & ~0x7fffffUL) | ((address >> 9) & 0x7ffff0);
            cpu.CPr[CPU.XContext] = (cpu.CPr[CPU.XContext] & ~0x1ffffffffUL) |
                ((address >> 31) & 0x180000000UL) | ((address >> 9) & 0x7ffffff0);
            return (flags & 0xff) == CPU.TLBModification ? CPU.TLBModification :
                (write ? CPU.TLBStore : CPU.TLBLoad) | flags;
        }
    }
}
