using System.Buffers.Binary;
using System.Text;
using PX86.Grpc;
using PX86.XBOXEmulator.HWController;
using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.Debugger;

// The software the console runs, read in place from guest memory, running or paused: the kernel
// image and the title (modules), the kernel's threads and its exports. Every pointer is followed
// only while what it leads to checks out, and every walk is bounded.
internal sealed unsafe class Kernel(Program backend)
{
    private const uint RetailBase = 0x80010000, SystemSpace = 0x80000000, XbeBase = 0x00010000;
    private const uint MZ = 0x5A4D, PE = 0x00004550, XBEH = 0x48454258;
    // PE section characteristics.
    private const uint Discardable = 0x02000000, Writable = 0x80000000;

    // KPCR: its own address, the thread on the CPU, the idle thread.
    private const uint PcrSelf = 0x1C, PcrCurrentThread = 0x28, PcrIdleThread = 0x30;
    // KPROCESS: the list of its threads.
    private const uint ProcessThreads = 0x08, ProcessSize = 0x1C;
    // KTHREAD, and the ETHREAD after it.
    private const uint ThreadStackBase = 0x1C, ThreadStackLimit = 0x20, ThreadKernelStack = 0x24, ThreadState = 0x2C,
        ThreadPriority = 0x32, ThreadProcess = 0x44, ThreadWaitReason = 0x57, ThreadWaitBlocks = 0x58, ThreadSuspendCount = 0x75,
        ThreadListEntry = 0x104, ThreadStart = 0x130;
    // The dispatcher header of a thread: type 6, its size in dwords.
    private const uint ThreadHeader = 0x00440006, ThreadHeaderMask = 0x00FF00FF;
    private const int MaxThreads = 256, MaxStack = 1 << 24;

    private bool Read(uint address, Span<byte> data)
    {
        var cpu = backend.cpu;
        while (!data.IsEmpty)
        {
            int run = Math.Min(data.Length, 4096 - (int)(address & 4095));
            if (cpu.memory.DebugPhysical(address, out uint physical) < 0) return false;
            if (physical >= 0xF0000000 && physical < 0xF8000000 || physical < RAM.RAM_APERTURE) physical &= RAM.RAM_MASK;
            if (physical > RAM.SIZE_RAM - (uint)run) return false;
            cpu.memory.ram.MainRAM.Slice((int)physical, run).CopyTo(data);
            data = data[run..];
            address += (uint)run;
        }
        return true;
    }
    private bool Read(uint address, out uint value)
    {
        Span<byte> data = stackalloc byte[4];
        bool read = Read(address, data);
        value = read ? U32(data) : 0;
        return read;
    }
    private static uint U32(ReadOnlySpan<byte> data, uint at = 0) => BinaryPrimitives.ReadUInt32LittleEndian(data[(int)at..]);
    private static uint U16(ReadOnlySpan<byte> data, uint at) => BinaryPrimitives.ReadUInt16LittleEndian(data[(int)at..]);
    private string Text(uint address, int most)
    {
        Span<byte> data = stackalloc byte[1];
        StringBuilder text = new();
        while (text.Length < most && Read(address + (uint)text.Length, data) && data[0] is >= 0x20 and < 0x7F) text.Append((char)data[0]);
        return text.ToString();
    }

    private bool Up => backend.initialized && backend.cpu.runState != null && backend.cpu.Paging;

    //------------------------------------------------------------------------------- Images

    private readonly record struct Section(string Name, uint Address, uint Size, uint Flags);
    private readonly record struct Image(uint Base, uint Size, uint Stamp, uint Exports, Section[] Sections);

    // The kernel image: where every retail kernel is linked.
    private bool FindKernel(out Image image)
    {
        image = default;
        if (!Up) return false;
        byte[] header = new byte[0x1000];
        if (!Read(RetailBase, header) || U16(header, 0) != MZ) return false;
        uint pe = U32(header, 0x3C);
        if (pe > 0x800 || U32(header, pe) != PE) return false;
        uint count = U16(header, pe + 6), optional = pe + 24, table = optional + U16(header, pe + 20), size = U32(header, optional + 56);
        if (U32(header, optional + 28) != RetailBase || size > 0x400000 || count > 32 || table + count * 40 > header.Length) return false;
        var sections = new Section[count];
        for (uint i = 0; i < count; i++)
        {
            uint at = table + i * 40, start = U32(header, at + 12), length = U32(header, at + 8);
            if (start >= size || length > size - start) return false;
            sections[i] = new(Encoding.ASCII.GetString(header, (int)at, 8).TrimEnd('\0'), RetailBase + start, length, U32(header, at + 36));
        }
        image = new(RetailBase, size, U32(header, pe + 8), RetailBase + U32(header, optional + 96), sections);
        return true;
    }

    private bool Export(in Image image, uint ordinal, out uint address)
    {
        address = 0;
        if (!Read(image.Exports + 16, out uint first) || !Read(image.Exports + 20, out uint count) || !Read(image.Exports + 28, out uint table) ||
            ordinal - first >= count || !Read(image.Base + table + (ordinal - first) * 4, out uint offset) || offset == 0 || offset >= image.Size) return false;
        address = image.Base + offset;
        return true;
    }

    // Its code section is "text", as the protocol calls the one that holds a module's code.
    private static string SectionName(string name) => name == ".text" ? "text" : name;

    internal IReadOnlyList<ConsoleModule> Modules()
    {
        List<ConsoleModule> modules = new();
        if (!FindKernel(out Image kernel)) return modules;
        ConsoleModule? title = Title(kernel);
        string version = "";
        Span<byte> number = stackalloc byte[8];
        if (Export(kernel, 324, out uint at) && Read(at, number)) // XboxKrnlVersion
            version = $"{U16(number, 0)}.{U16(number, 2)}.{U16(number, 4)}.{U16(number, 6)}";
        // Its INIT section is given back once a title runs.
        modules.Add(new($"xboxkrnl-{kernel.Stamp:x8}", "xboxkrnl.exe", 0,
            kernel.Sections.Where(s => title == null || (s.Flags & Discardable) == 0)
                .Select(s => new ConsoleModuleSection(SectionName(s.Name), 0, s.Address, s.Size)).ToArray(), version, "flash"));
        if (title != null) modules.Add(title);
        return modules;
    }

    // The running XBE: its certificate's title, and the sections the kernel has loaded.
    private ConsoleModule? Title(in Image kernel)
    {
        Span<byte> header = stackalloc byte[0x178];
        if (!Read(XbeBase, header) || U32(header) != XBEH || U32(header, 0x104) != XbeBase) return null;
        uint headers = U32(header, 0x108), size = U32(header, 0x10C), certificate = U32(header, 0x118), count = U32(header, 0x11C), table = U32(header, 0x120);
        bool Inside(uint address, uint length) => address >= XbeBase && length <= headers && address - XbeBase <= headers - length;
        if (headers > size || size > RAM.SIZE_RAM * 2u || count is 0 or > 256 || !Inside(certificate, 0xB0) || !Inside(table, count * 0x38)) return null;
        Span<byte> about = stackalloc byte[0xB0];
        byte[] list = new byte[count * 0x38];
        if (!Read(certificate, about) || !Read(table, list)) return null;

        List<ConsoleModuleSection> sections = new();
        for (uint i = 0; i < count; i++)
        {
            var section = list.AsSpan((int)i * 0x38, 0x38);
            uint start = U32(section, 4), length = U32(section, 8), name = U32(section, 0x14);
            if (U32(section, 0x18) == 0 || start < XbeBase || start - XbeBase > size || length > size - (start - XbeBase)) continue; // reference count
            sections.Add(new(Inside(name, 1) ? SectionName(Text(name, 32)) : "", 0, start, length));
        }
        // XeImageFileName: a counted string.
        string file = "";
        Span<byte> counted = stackalloc byte[8];
        if (Export(kernel, 326, out uint at) && Read(at, counted)) file = Text(U32(counted, 4), Math.Min((int)U16(counted, 0), 260));
        string title = Encoding.Unicode.GetString(about.Slice(0x0C, 80));
        int end = title.IndexOf('\0');
        if (end >= 0) title = title[..end];
        if (string.IsNullOrWhiteSpace(title)) title = file[(file.LastIndexOf('\\') + 1)..];
        return new($"xbe-{U32(about, 8):x8}-{U32(header, 0x114):x8}", title, 0, sections.ToArray(), U32(about, 0xAC).ToString(), file);
    }

    private uint symbolsOf;
    private ConsoleSymbol[] symbols = [];
    internal IReadOnlyList<ConsoleSymbol> Symbols()
    {
        if (!FindKernel(out Image kernel)) return [];
        if (symbolsOf == kernel.Stamp && symbols.Length != 0) return symbols;
        List<ConsoleSymbol> found = new();
        for (uint ordinal = 1; ordinal < KernelExports.Names.Length; ordinal++)
        {
            string name = KernelExports.Names[ordinal];
            if (name == "-" || !Export(kernel, ordinal, out uint address)) continue;
            found.Add(new(name.TrimStart('!'), 0, address, 0, name[0] == '!' ? ConsoleSymbolKind.Data : ConsoleSymbolKind.Function, "xboxkrnl.exe"));
        }
        symbols = found.ToArray();
        symbolsOf = kernel.Stamp;
        return symbols;
    }

    //------------------------------------------------------------------------------- Threads

    private bool Thread(uint address, Span<byte> thread) =>
        address >= SystemSpace && (address & 3) == 0 && Read(address, thread) && (U32(thread) & ThreadHeaderMask) == ThreadHeader;

    // The process holding `address`'s threads: each names it, and links back to it.
    private void ProcessList(uint process, HashSet<uint> threads)
    {
        Span<byte> thread = stackalloc byte[0x140];
        uint head = process + ProcessThreads, previous = head;
        if (!Read(head, out uint link)) return;
        while (link != head && threads.Count < MaxThreads)
        {
            if (!Thread(link - ThreadListEntry, thread) || U32(thread, ThreadProcess) != process ||
                U32(thread, ThreadListEntry + 4) != previous || !threads.Add(link - ThreadListEntry)) return;
            previous = link;
            link = U32(thread, ThreadListEntry);
        }
    }

    // FS holds the processor control region, whichever thread runs.
    private bool Region(out uint current, out uint idle)
    {
        current = idle = 0;
        if (!Up) return false;
        uint region = backend.cpu.runState->Segment[4 * 4 + 1];
        return region >= SystemSpace && Read(region + PcrSelf, out uint self) && self == region &&
            Read(region + PcrCurrentThread, out current) && Read(region + PcrIdleThread, out idle);
    }

    internal IReadOnlyList<ConsoleThread> Threads()
    {
        List<ConsoleThread> list = new();
        if (!Region(out uint current, out uint idle) || !FindKernel(out Image kernel)) return list;
        // The kernel's processes (system, title, idle) are variables of its own: a list head there
        // whose first thread names the process it would belong to.
        HashSet<uint> found = new();
        foreach (Section section in kernel.Sections)
        {
            if ((section.Flags & Writable) == 0 || (section.Flags & Discardable) != 0) continue;
            byte[] data = new byte[section.Size];
            if (!Read(section.Address, data)) continue;
            for (uint at = 0; at + ProcessSize <= data.Length; at += 4)
            {
                uint process = section.Address + at, first = U32(data, at + ProcessThreads), last = U32(data, at + ProcessThreads + 4);
                if (first < SystemSpace || last < SystemSpace || first == process + ProcessThreads ||
                    !Read(first - ThreadListEntry + ThreadProcess, out uint owner) || owner != process) continue;
                ProcessList(process, found);
            }
        }
        Span<byte> thread = stackalloc byte[0x140];
        foreach (uint address in found)
        {
            if (!Thread(address, thread)) continue;
            uint high = U32(thread, ThreadStackBase), low = U32(thread, ThreadStackLimit);
            (int, ulong, ulong)? stack = low < high && high - low <= MaxStack ? (0, low, high - low) : null;
            uint pc = backend.cpu.PC, sp = backend.cpu.GPr[4];
            if (address != current) (pc, sp) = Saved(thread);
            byte state = thread[(int)ThreadState];
            bool suspended = (sbyte)thread[(int)ThreadSuspendCount] > 0;
            byte reason = thread[(int)ThreadWaitReason];
            list.Add(new(address.ToString("x8"), address == idle ? "Idle" : "",
                address == current ? ConsoleThreadState.Running : state switch
                {
                    0 or 4 => ConsoleThreadState.Dormant, // initialized, terminated
                    5 => !suspended ? ConsoleThreadState.Waiting : reason == 5 ? ConsoleThreadState.Suspended : ConsoleThreadState.WaitingSuspended,
                    _ => ConsoleThreadState.Ready // ready, standby, in transition; the idle thread while it is not on the CPU
                }, pc, sp, U32(thread, ThreadStart), (uint)Math.Max((sbyte)0, (sbyte)thread[(int)ThreadPriority]),
                state == 5 && address != current ? Wait(address, thread, reason) : "", stack));
        }
        return list;
    }

    // Where a thread off the CPU goes on: the kernel stack it left holds the exception list, the
    // flags and the return address of the context switch.
    private (uint PC, uint SP) Saved(ReadOnlySpan<byte> thread)
    {
        uint stack = U32(thread, ThreadKernelStack), high = U32(thread, ThreadStackBase);
        if (stack < U32(thread, ThreadStackLimit) || high < 12 || stack > high - 12 || !Read(stack + 8, out uint pc)) return (0, 0);
        return (pc, stack + 12);
    }

    private static readonly string[] reasons =
    [
        "Executive", "FreePage", "PageIn", "PoolAllocation", "DelayExecution", "Suspended", "UserRequest", "WrExecutive", "WrFreePage", "WrPageIn",
        "WrPoolAllocation", "WrDelayExecution", "WrSuspended", "WrUserRequest", "WrEventPair", "WrQueue", "WrLpcReceive", "WrLpcReply",
        "WrVirtualMemory", "WrPageOut", "WrRendezvous", "WrFsCacheIn", "WrFsCacheOut"
    ];
    private static string ObjectName(byte type) => type switch
    {
        0 or 1 => "event", 2 => "mutant", 4 => "queue", 5 => "semaphore", 6 => "thread", 8 or 9 => "timer", _ => "object"
    };

    // The reason, and the objects of its wait blocks (a ring).
    private string Wait(uint address, ReadOnlySpan<byte> thread, byte reason)
    {
        StringBuilder text = new(reason < reasons.Length ? reasons[reason] : $"reason {reason}");
        Span<byte> block = stackalloc byte[0x18], type = stackalloc byte[1];
        uint first = U32(thread, ThreadWaitBlocks), at = first;
        for (int i = 0; i < 8 && at >= SystemSpace && Read(at, block) && U32(block, 8) == address; i++)
        {
            uint waited = U32(block, 12);
            if (waited < SystemSpace || !Read(waited, type)) break;
            text.Append(i == 0 ? ": " : ", ").Append(ObjectName(type[0])).Append(' ').Append(waited.ToString("x8"));
            at = U32(block, 16);
            if (at == first) break;
        }
        return text.ToString();
    }

    // PX86's own BIOS says in its image header where a thread that left the CPU goes on, and where its EBP
    // and its caller's address are from its ESP on: a mark, the offset in the image, two halfwords.
    private bool OwnSwitch(out uint back, out uint frame, out uint caller)
    {
        Span<byte> mark = stackalloc byte[12];
        back = frame = caller = 0;
        if (!Read(RetailBase + EEPROM.OwnMarkAt, mark) || U32(mark) != EEPROM.OwnMark) return false;
        (back, frame, caller) = (RetailBase + U32(mark, 4), U16(mark, 8), U16(mark, 10));
        return true;
    }

    // An original kernel has no such mark. KiSwapThread's way out: EBP, EDI, ESI and EBX back from the stack, ADD ESP,10h, RET.
    private static ReadOnlySpan<byte> SwapExit => [0x8B, 0x2C, 0x24, 0x8B, 0x7C, 0x24, 0x04, 0x8B, 0x74, 0x24, 0x08, 0x8B, 0x5C, 0x24, 0x0C, 0x83, 0xC4, 0x10, 0xC3];

    internal bool Stack(string id, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        Span<byte> thread = stackalloc byte[0x140];
        if (!Up || !uint.TryParse(id, System.Globalization.NumberStyles.HexNumber, null, out uint address) || !Thread(address, thread)) return false;
        var (pc, sp) = Saved(thread);
        if (pc == 0) return false;
        frames.Add((0, pc, sp, 0));
        // A kernel (or a thread not yet started) that leaves the switch another way: this frame only.
        if (OwnSwitch(out uint back, out uint frameAt, out uint callerAt))
        {
            if (pc != back) return true;
        }
        else
        {
            Span<byte> code = stackalloc byte[64];
            if (!Read(pc, code) || code.IndexOf(SwapExit) < 0) return true;
            (frameAt, callerAt) = (0, 16);
        }
        if (!Read(sp + frameAt, out uint ebp) || !Read(sp + callerAt, out uint caller)) return true;
        frames.Add((0, caller, sp + callerAt + 4, 0));
        uint low = sp, high = U32(thread, ThreadStackBase);
        for (int depth = 0; depth < 32 && ebp > low && ebp <= high - 8 && (ebp & 3) == 0; depth++)
        {
            if (!Read(ebp, out uint next) || !Read(ebp + 4, out caller) || !Read(caller, out _)) break;
            frames.Add((0, caller, ebp + 8, next > ebp && next <= high ? next - ebp : 0));
            low = ebp;
            ebp = next;
        }
        return true;
    }
}
