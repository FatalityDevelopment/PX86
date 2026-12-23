using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.Grpc;
using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.Debugger;

// The software the console runs: the card's programs and overlays while they are in memory, and
// the threads of the operating system library the programs carry (each CPU runs its own).
public sealed unsafe partial class Grpc
{
    // Code the card holds: where it goes, and the bytes that stay as they are while it is there
    // (from FixedAt on), which is how it is found in memory.
    private sealed record CardProgram(int Cpu, string Id, string Name, uint Address, uint FixedAt, ReadOnlyMemory<byte> Fixed,
        (string Name, uint Offset, uint Length)[] Parts);

    // Of the ROM in the card slot, made when first asked for.
    private CardProgram[] programs = [];
    private int programsOf = -1;

    private CardProgram[] Programs()
    {
        var card = backend.hw.cartridge;
        if (programsOf == card.Loads) return programs;
        List<CardProgram> found = [];
        int loads = card.Loads;
        ReadOnlyMemory<byte> rom = card.ROM.AsMemory(0, card.ROMSize);
        if (rom.Length >= 0x200)
            for (int cpu = 0; cpu < 2; cpu++)
            {
                FindBinary(rom, cpu, found);
                FindOverlays(rom, cpu, found);
            }
        programs = found.ToArray();
        programsOf = loads;
        return programs;
    }

    private static uint Word(ReadOnlySpan<byte> data, long at) =>
        at >= 0 && at + 4 <= data.Length ? MemoryMarshal.Read<uint>(data[(int)at..]) : 0;

    private static ReadOnlyMemory<byte> Part(ReadOnlyMemory<byte> data, uint at, uint length) =>
        (ulong)at + length <= (ulong)data.Length ? data.Slice((int)at, (int)length) : default;

    // A CPU's main program (card header: offset, entry, address, size from 20h, 30h), and what its
    // start-up code moves out of it into faster memory (autoload segments).
    private static void FindBinary(ReadOnlyMemory<byte> rom, int cpu, List<CardProgram> found)
    {
        const uint sample = 128;
        string name = cpu == 0 ? "arm9" : "arm7";
        var header = rom.Span;
        int at = 0x20 + cpu * 16;
        uint source = Word(header, at), entry = Word(header, at + 4) & ~3u, address = Word(header, at + 8), size = Word(header, at + 12);
        ReadOnlyMemory<byte> image = Part(rom, source, size);
        if (size < sample || size > RAM.SIZE_MAIN_RAM || image.IsEmpty) return;

        // The start-up code names a table: the segments' list and its end, their bytes, the start
        // and end of the cleared memory, the end of a packed program or 0. Taken only where every
        // address lies in the program and the segments fill the space up to the list exactly.
        uint text = size;
        (uint Start, uint End) clear = default;
        List<(uint Address, uint Length, uint Clear, uint From)> segments = [];
        for (uint i = 0; i < 0x1000 && i + 4 <= size; i += 4)
        {
            uint table = Word(image.Span, i) - address;
            if ((table & 3) != 0 || table > size - 28) continue;
            uint list = Word(image.Span, table) - address, end = Word(image.Span, table + 4) - address, from = Word(image.Span, table + 8) - address;
            uint packed = Word(image.Span, table + 20) - address;
            if (from > list || list >= end || (end - list) % 12 != 0 || end - list > 32 * 12 || end > RAM.SIZE_MAIN_RAM) continue;
            ReadOnlyMemory<byte> whole = image;
            if (Word(image.Span, table + 20) != 0 && packed <= size)
            {
                if (Unpack(image.Span[..(int)packed]) is not { } unpacked) continue;
                whole = unpacked;
            }
            if (end > whole.Length) continue;
            uint next = from;
            segments.Clear();
            for (uint record = list; record < end; record += 12)
            {
                uint length = Word(whole.Span, record + 4);
                if (length > list - next) { next = uint.MaxValue; break; }
                segments.Add((Word(whole.Span, record), length, Word(whole.Span, record + 8), next));
                next += length;
            }
            if (next != list) { segments.Clear(); continue; }
            image = whole;
            text = from;
            clear = (Word(whole.Span, table + 12), Word(whole.Span, table + 16));
            break;
        }

        // The first 2 KiB of the ARM9's are encrypted on the card.
        uint check = Math.Max(entry - address < text ? entry - address : 0, source < 0x4800 && cpu == 0 ? 0x4800 - Math.Min(source, 0x4800) : 0);
        if (check + 4 <= text)
        {
            List<(string, uint, uint)> parts = [("text", 0, text)];
            if (clear.End > clear.Start && clear.Start >= address) parts.Add(("bss", clear.Start - address, clear.End - clear.Start));
            found.Add(new(cpu, name, name, address, check, image.Slice((int)check, (int)Math.Min(sample, text - check)), parts.ToArray()));
        }
        for (int i = 0; i < segments.Count; i++)
        {
            var (to, length, cleared, from) = segments[i];
            if (length == 0) continue;
            List<(string, uint, uint)> parts = [("text", 0, length)];
            if (cleared != 0) parts.Add(("bss", length, cleared));
            found.Add(new(cpu, $"{name}-autoload{i}", $"{name} autoload {i}", to, 0, image.Slice((int)from, (int)Math.Min(sample, length)), parts.ToArray()));
        }
    }

    // The card's overlay tables (header 50h, 58h: number, address, size, cleared size, start and
    // end of the start-up functions' list, file, packed size and flags). Code and constants come
    // before that list and never change; the data after it does.
    private static void FindOverlays(ReadOnlyMemory<byte> rom, int cpu, List<CardProgram> found)
    {
        var header = rom.Span;
        uint table = Word(header, 0x50 + cpu * 8), size = Word(header, 0x54 + cpu * 8), files = Word(header, 0x48);
        if (table == 0 || (ulong)table + size > (ulong)rom.Length || size > 32 * 8192) return;
        for (uint at = table; at + 32 <= table + size; at += 32)
        {
            uint number = Word(header, at), address = Word(header, at + 4), length = Word(header, at + 8), clear = Word(header, at + 12);
            uint list = Word(header, at + 16) - address, listEnd = Word(header, at + 20) - address, file = Word(header, at + 24), flags = Word(header, at + 28);
            uint start = Word(header, files + file * 8L), end = Word(header, files + file * 8L + 4);
            if (length == 0 || length > RAM.SIZE_MAIN_RAM || clear > RAM.SIZE_MAIN_RAM || end <= start) continue;
            ReadOnlyMemory<byte> data = Part(rom, start, end - start);
            if ((flags & 1 << 24) != 0)
            {
                uint packed = flags & 0xFFFFFF;
                data = packed != 0 && packed <= data.Length && Unpack(data.Span[..(int)packed]) is { } unpacked ? unpacked : default;
            }
            uint fixedLength = list <= length && listEnd >= list && listEnd <= length ? list : length;
            if (data.Length < length || fixedLength == 0) continue;
            List<(string, uint, uint)> parts = [("text", 0, fixedLength)];
            if (fixedLength < length) parts.Add(("data", fixedLength, length - fixedLength));
            if (clear != 0) parts.Add(("bss", length, clear));
            string id = $"overlay{(cpu == 0 ? 9 : 7)}_{number}";
            found.Add(new(cpu, id, id, address, 0, data[..(int)fixedLength], parts.ToArray()));
        }
    }

    // A program packed from its end backwards: 8 bytes at the end hold the packed length with the
    // length of this trailer, and what it grows by; flag bytes, then a byte as it is or a copy of
    // 3-18 bytes from 3-4098 further on. Null: not one.
    private static byte[]? Unpack(ReadOnlySpan<byte> data)
    {
        uint lengths = Word(data, data.Length - 8), grows = Word(data, data.Length - 4);
        int trailer = (int)(lengths >> 24), packed = (int)(lengths & 0xFFFFFF);
        if (data.Length < 8 || grows > RAM.SIZE_MAIN_RAM || grows != 0 && (trailer < 8 || packed > data.Length || trailer > packed)) return null;
        byte[] memory = new byte[data.Length + (int)grows];
        data.CopyTo(memory);
        if (grows == 0) return memory;
        int from = data.Length - trailer, stop = data.Length - packed, to = memory.Length;
        while (from > stop)
        {
            int flags = memory[--from];
            for (int bit = 0; bit < 8 && from > stop; bit++, flags <<= 1)
            {
                if ((flags & 0x80) == 0)
                {
                    if (to <= 0) return null;
                    memory[--to] = memory[--from];
                    continue;
                }
                if (from - stop < 2) return null;
                from -= 2;
                int copy = memory[from] | memory[from + 1] << 8, length = (copy >> 12) + 3, distance = (copy & 0xFFF) + 3;
                if (to < length || to - 1 + distance >= memory.Length) return null;
                while (length-- > 0) { to--; memory[to] = memory[to + distance]; }
            }
        }
        return memory;
    }

    // The memories a CPU's address range lies in now, in order; empty where part of it is in none.
    private List<(int Space, ulong Offset, uint Length)> Pieces(int cpu, uint address, uint length)
    {
        List<(int Space, ulong Offset, uint Length)> pieces = [];
        for (uint done = 0; done < length;)
        {
            uint at = address + done, part = Math.Min(length - done, 0x800 - (at & 0x7FF));
            if (!Translate(cpu, at, false, out int space, out ulong offset)) return [];
            if (pieces.Count != 0 && pieces[^1] is var last && last.Space == space && last.Offset + last.Length == offset)
                pieces[^1] = last with { Length = last.Length + part };
            else pieces.Add((space, offset, part));
            done += part;
        }
        return pieces;
    }

    private bool InMemory(CardProgram program)
    {
        ReadOnlySpan<byte> code = program.Fixed.Span;
        uint address = program.Address + program.FixedAt;
        for (int done = 0; done < code.Length;)
        {
            uint at = address + (uint)done;
            int part = Math.Min(code.Length - done, 0x800 - (int)(at & 0x7FF));
            if (!Translate(program.Cpu, at, false, out int space, out ulong offset)) return false;
            var (memory, size) = Physical(space);
            if (memory == IntPtr.Zero || offset + (ulong)part > (ulong)size ||
                !new ReadOnlySpan<byte>((byte*)memory + offset, part).SequenceEqual(code.Slice(done, part))) return false;
            done += part;
        }
        return true;
    }

    public override bool SupportsModules => true;
    public override IReadOnlyList<ConsoleModule> Modules()
    {
        List<ConsoleModule> modules = [];
        if (backend.arm9 == null) return modules;
        foreach (var program in Programs())
        {
            if (!InMemory(program)) continue;
            List<ConsoleModuleSection> sections = [];
            foreach (var (name, offset, length) in program.Parts)
                foreach (var (space, at, bytes) in Pieces(program.Cpu, program.Address + offset, length))
                    sections.Add(new(name, space, at, bytes));
            // One that lies across two memories is a module in each.
            int[] spaces = sections.Where(s => s.Name == "text").Select(s => s.Space).Distinct().ToArray();
            foreach (int space in spaces)
            {
                string suffix = spaces.Length > 1 ? Spaces[space].Id : "";
                modules.Add(new(suffix.Length == 0 ? program.Id : $"{program.Id}-{suffix}", suffix.Length == 0 ? program.Name : $"{program.Name} ({suffix})", program.Cpu,
                    sections.Where(s => s.Space == space || space == spaces[^1] && !spaces.Contains(s.Space)).ToArray()));
            }
        }
        return modules;
    }

    // The threads. The library leaves the address of each CPU's thread information at 27FFFA0h
    // and 27FFFA4h of the shared main RAM: the running thread and the list of all by priority, a
    // word later in the older libraries, whose thread records are shorter too. A record: the saved
    // CPSR, r0-r12, sp, lr, pc + 4, the supervisor's sp, on the ARM9 the divider and square root
    // unit; then state, next, number, priority. All of it must hold together, or none is shown.
    private const uint ThreadInfo = 0x3FFFA0;
    private sealed record OsThread(uint Address, uint State, uint Id, uint Priority, uint Pc, uint Sp, uint Lr, uint StackLow, uint StackHigh, uint Queue, bool Running);

    private bool GuestWord(int cpu, uint address, out uint value)
    {
        value = 0;
        if ((address & 3) != 0 || !Translate(cpu, address, false, out int space, out ulong offset)) return false;
        var (memory, size) = Physical(space);
        if (memory == IntPtr.Zero || offset + 4 > (ulong)size) return false;
        value = *(uint*)((byte*)memory + offset);
        return true;
    }

    private List<OsThread> OsThreads(int cpu)
    {
        uint info = *(uint*)(RAM.MainRAM + ThreadInfo + cpu * 4);
        // A running console may switch threads as they are read: then once more.
        for (int attempt = 0; attempt < 3; attempt++)
            foreach (bool older in (ReadOnlySpan<bool>)[false, true])
            {
                uint at = info + (older ? 8u : 4u);
                if (!GuestWord(cpu, at, out uint running) || !GuestWord(cpu, at + 4, out uint first) || running == 0 || first == 0) continue;
                if (ReadThreads(cpu, older, running, first) is { } threads) return threads;
            }
        return [];
    }

    private List<OsThread>? ReadThreads(int cpu, bool older, uint running, uint first)
    {
        List<OsThread> threads = [];
        HashSet<uint> numbers = [];
        uint priority = 0;
        bool found = false;
        for (uint thread = first; thread != 0;)
        {
            uint rest = thread + (cpu == 0 ? 0x64u : 0x48u), queue = 0;
            if (threads.Count == 128 || !GuestWord(cpu, thread + 0x38, out uint sp) || !GuestWord(cpu, thread + 0x3C, out uint lr) || !GuestWord(cpu, thread + 0x40, out uint pc) ||
                !GuestWord(cpu, rest, out uint state) || !GuestWord(cpu, rest + 4, out uint next) || !GuestWord(cpu, rest + 8, out uint number) || !GuestWord(cpu, rest + 12, out uint level) ||
                !GuestWord(cpu, rest + (older ? 0x20u : 0x2Cu), out uint low) || !GuestWord(cpu, rest + (older ? 0x24u : 0x30u), out uint high) ||
                !older && !GuestWord(cpu, rest + 0x14, out queue)) return null;
            if (state > 2 || level > 32 || level < priority || low >= high || !numbers.Add(number)) return null;
            found |= thread == running;
            priority = level;
            threads.Add(new(thread, state, number, level, pc - 4, sp, lr, low, high, queue, thread == running));
            thread = next;
        }
        return found ? threads : null;
    }

    public override bool SupportsThreads(int processor) => (uint)processor < 2;
    public override IReadOnlyList<ConsoleThread> Threads(int processor)
    {
        List<ConsoleThread> threads = [];
        if (backend.arm9 == null || (uint)processor > 1) return threads;
        uint pc = processor == 0 ? backend.arm9.Position : backend.arm7.Position;
        uint sp = processor == 0 ? backend.arm9.GPr[13].u32 : backend.arm7.GPr[13].u32;
        foreach (var thread in OsThreads(processor))
        {
            var stack = Pieces(processor, thread.StackLow, thread.StackHigh - thread.StackLow);
            threads.Add(new(thread.Id.ToString(), "", thread.Running ? ConsoleThreadState.Running : thread.State switch
                {
                    0 => ConsoleThreadState.Waiting, 1 => ConsoleThreadState.Ready, _ => ConsoleThreadState.Dormant
                },
                thread.Running ? pc : thread.Pc, thread.Running ? sp : thread.Sp, Priority: thread.Priority,
                Wait: thread.State == 0 && thread.Queue != 0 ? $"queue {thread.Queue:X8}" : "",
                Stack: stack.Count == 1 ? (stack[0].Space, stack[0].Offset, stack[0].Length) : null));
        }
        return threads;
    }

    public override bool ThreadStack(int processor, string thread, List<(uint Entry, uint PC, uint SP, uint Size)> frames)
    {
        if (backend.arm9 == null || OsThreads(processor).Find(t => t.Id.ToString() == thread) is not { } found) return false;
        if (processor == 0) backend.arm9.StackTrace(found.Pc, found.Sp, found.Lr, frames);
        else backend.arm7.StackTrace(found.Pc, found.Sp, found.Lr, frames);
        return true;
    }
}
