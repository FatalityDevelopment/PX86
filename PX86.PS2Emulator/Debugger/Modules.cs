using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using PX86.Grpc;
using PX86.PS2Emulator.HWController;

namespace PX86.PS2Emulator.Debugger;

// The software the console runs: the game's main executable, the modules loadcore keeps in the
// IOP, and the functions they name.
public sealed unsafe partial class Grpc
{
    private record struct IopModule(string Name, uint Version, uint Text, uint TextSize, uint DataSize, uint BssSize);
    private record struct IopLibrary(string Name, uint Version, uint Exports);

    // Printable text of at most 'length' bytes in IOP RAM; "" where there is none.
    private static string IopText(uint address, int length)
    {
        StringBuilder text = new();
        address &= 0x1FFFFFFF;
        if (address == 0) return "";
        for (int i = 0; i < length && address + (uint)i < Memory.RAM.SIZE_IOP; i++)
        {
            byte c = ((byte*)Memory.RAM.IOP)[address + (uint)i];
            if (c == 0) break;
            if (c is < 0x20 or > 0x7E) return "";
            text.Append((char)c);
        }
        return text.ToString();
    }

    // loadcore's data: the word at 0x3F0 points to its boot modes, which are part of it. Its first
    // word heads the list of libraries, the fifth that of modules.
    private static uint LoadCore()
    {
        uint modes = IopWord(0x3F0);
        if (!InIop(modes) || modes < 0x800) return 0;
        for (uint back = 0; back <= 0x50; back += 4)
            if (IopWord(modes - back) == 0x49497350 && IopWord(modes - back + 4) == 0x64616F6C) return modes - back + 0x18; // "PsIIload"
        return modes - 0x20;
    }

    private static List<IopModule> IopModules()
    {
        List<IopModule> modules = [];
        uint core = LoadCore();
        if (core == 0) return modules;
        uint at = IopWord(core + 0x10);
        for (int i = 0; i < 256 && InIop(at); i++, at = IopWord(at))
        {
            uint text = IopWord(at + 0x18), textSize = IopWord(at + 0x1C), data = IopWord(at + 0x20), bss = IopWord(at + 0x24);
            // Not a module: the list is not up yet, or is being changed.
            if (!InIop(text) || textSize == 0 || (ulong)text + textSize + data + bss > Memory.RAM.SIZE_IOP) break;
            string name = IopText(IopWord(at + 4), 64);
            modules.Add(new(name.Length != 0 ? name : $"module_{text:x}", IopWord(at + 8) & 0xFFFF, text, textSize, data, bss));
        }
        return modules;
    }

    // Each library: next, its users, version and flags, name[8], then its functions up to a 0.
    private static List<IopLibrary> IopLibraries()
    {
        List<IopLibrary> libraries = [];
        uint core = LoadCore();
        if (core == 0) return libraries;
        uint at = IopWord(core);
        for (int i = 0; i < 256 && InIop(at); i++, at = IopWord(at))
        {
            string name = IopText(at + 12, 8);
            if (name.Length == 0) break;
            libraries.Add(new(name, IopWord(at + 8) & 0xFFFF, at + 20));
        }
        return libraries;
    }

    // The main executable of the disc in the drive (or the ELF file booted), read when first asked for.
    private (string Medium, string Name, byte[] File)? mainExecutable;

    private (string Name, byte[] File) MainExecutable()
    {
        string medium = GamePath + "|" + (Cdvd.instance?.Drive ?? "");
        if (mainExecutable is { } known && known.Medium == medium) return (known.Name, known.File);
        string name = "";
        byte[] file = [];
        try
        {
            if (Path.GetExtension(GamePath).Equals(".elf", StringComparison.OrdinalIgnoreCase))
                (name, file) = (Path.GetFileName(GamePath), File.ReadAllBytes(GamePath));
            else
                OnEmulationThread(() =>
                {
                    if (Cdvd.instance.TryGetDiscBootPath(out string path) && Cdvd.instance.TryReadIsoFile(path, out byte[] read) && read != null)
                        (name, file) = (ELF.GetPs2FileName(path), read);
                });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return ("", []); // asked for again
        }
        mainExecutable = (medium, name, file);
        return (name, file);
    }

    private static uint Word(ReadOnlySpan<byte> file, ulong at) =>
        at + 4 <= (ulong)file.Length ? BinaryPrimitives.ReadUInt32LittleEndian(file[(int)at..]) : 0;
    private static uint Half(ReadOnlySpan<byte> file, ulong at) =>
        at + 2 <= (ulong)file.Length ? BinaryPrimitives.ReadUInt16LittleEndian(file[(int)at..]) : 0u;
    private static string FileText(ReadOnlySpan<byte> file, ulong at)
    {
        if (at >= (ulong)file.Length) return "";
        ReadOnlySpan<byte> rest = file[(int)at..];
        int end = rest.IndexOf((byte)0);
        return end is > 0 and < 1024 ? Encoding.UTF8.GetString(rest[..end]) : "";
    }

    // Whether EE RAM holds the executable: the code at its entry point is there.
    private static bool InMemory(ReadOnlySpan<byte> file)
    {
        if (Word(file, 0) != 0x464C457F || Half(file, 0x12) != 8) return false;
        uint entry = Word(file, 0x18), size = Half(file, 0x2A), count = Half(file, 0x2C);
        for (uint i = 0; i < count; i++)
        {
            ulong at = (ulong)Word(file, 0x1C) + i * size;
            uint offset = Word(file, at + 4), address = Word(file, at + 8), length = Word(file, at + 16);
            if (Word(file, at) != 1 || entry < address || entry - address >= length) continue;
            uint from = entry & 0x1FFFFFFF;
            int bytes = (int)Math.Min(64, length - (entry - address));
            ulong source = (ulong)offset + (entry - address);
            return (ulong)from + (uint)bytes <= Memory.RAM.SIZE_EE && source + (uint)bytes <= (ulong)file.Length &&
                file.Slice((int)source, bytes).SequenceEqual(new ReadOnlySpan<byte>((byte*)Memory.RAM.EE + from, bytes));
        }
        return false;
    }

    // Section headers: name, type, flags, address, offset, size, link, info, alignment, entry size.
    private static (ulong Table, uint Size, uint Count, ulong Names) SectionHeaders(ReadOnlySpan<byte> file)
    {
        uint table = Word(file, 0x20), size = Half(file, 0x2E), count = Half(file, 0x30);
        if (table == 0 || size < 40 || (ulong)table + size * count > (ulong)file.Length) return default;
        return (table, size, count, Word(file, table + (ulong)Half(file, 0x32) * size + 16));
    }

    private static ConsoleModuleSection[] ElfSections(ReadOnlySpan<byte> file)
    {
        List<ConsoleModuleSection> sections = [];
        var (table, size, count, names) = SectionHeaders(file);
        for (uint i = 0; i < count; i++)
        {
            ulong at = table + i * size;
            uint length = Word(file, at + 20);
            if ((Word(file, at + 8) & 2) == 0 || length == 0) continue; // not in memory
            string name = FileText(file, names + Word(file, at)).TrimStart('.');
            sections.Add(new(name.Length != 0 ? name : $"section{i}", 0, Word(file, at + 12), length));
        }
        if (sections.Exists(s => s.Name == "text")) return sections.ToArray();
        // Stripped: what it loads, code first.
        sections.Clear();
        uint entry = Word(file, 0x18), each = Half(file, 0x2A), segments = Half(file, 0x2C);
        for (uint i = 0; i < segments; i++)
        {
            ulong at = (ulong)Word(file, 0x1C) + i * each;
            uint address = Word(file, at + 8), length = Word(file, at + 16), memory = Word(file, at + 20);
            if (Word(file, at) != 1 || memory == 0 || length > memory) continue;
            if (length != 0) sections.Add(new(entry - address < length ? "text" : "data", 0, address, length));
            // Overlays share one address: named once.
            ConsoleModuleSection bss = new("bss", 0, (ulong)address + length, memory - length);
            if (memory > length && !sections.Contains(bss)) sections.Add(bss);
        }
        return sections.ToArray();
    }

    public override bool SupportsModules => true;
    public override IReadOnlyList<ConsoleModule> Modules()
    {
        List<ConsoleModule> modules = [];
        if (!Loaded) return modules;
        var (name, file) = MainExecutable();
        if (InMemory(file)) modules.Add(new($"ee:{name}", name, 0, ElfSections(file), Source: GamePath));
        foreach (IopModule module in IopModules())
        {
            List<ConsoleModuleSection> sections = [new("text", 2, module.Text, module.TextSize)];
            if (module.DataSize != 0) sections.Add(new("data", 2, module.Text + module.TextSize, module.DataSize));
            if (module.BssSize != 0) sections.Add(new("bss", 2, module.Text + module.TextSize + module.DataSize, module.BssSize));
            modules.Add(new($"iop:{module.Name}@0x{module.Text:x}", module.Name, 1, sections.ToArray(),
                $"{module.Version >> 8:x}.{module.Version & 0xFF:x2}"));
        }
        return modules;
    }

    // The functions of the IOP's own libraries, by number from 4 on ("-": no name for it), as
    // ModuleJumps.cs names those it handles. The first
    // four of every library are its module's: start, and three more it may leave out.
    private static readonly Dictionary<string, string[]> LibraryFunctions = new()
    {
        ["stdio"] = "printf".Split(' '),
        ["sysmem"] = "- - - - - - - - - - Kprintf - Kprintf".Split(' '),
        ["loadcore"] = "- - RegisterLibrary ReleaseLibrary - - - - QueryBootMode - - - RegisterModule ReleaseModule".Split(' '),
        ["modload"] = "- - - LoadStartModule StartModuleBuffer - LoadModuleBuffer - - - - IsIllegalBootDevice".Split(' '),
        ["sifcmd"] = "- - - - - - - - - - - - - - - - - - RpcLoop".Split(' '),
        ["ioman"] = ("open close read write lseek ioctl remove mkdir rmdir dopen dclose dread getstat chstat format - AddDrv DelDrv " +
            "GetDevType StdioInit - rename chdir sync mount unmount lseek64 devctl symlink readlink ioctl2").Split(' '),
        ["iomanx"] = ("open close read write lseek ioctl remove mkdir rmdir dopen dclose dread getstat chstat format - AddDrv DelDrv " +
            "GetDevType StdioInit - rename chdir sync mount unmount lseek64 devctl symlink readlink ioctl2").Split(' '),
        ["thbase"] = ("CreateThread DeleteThread StartThread StartThreadArgs ExitThread ExitDeleteThread TerminateThread iTerminateThread " +
            "DisableDispatchThread EnableDispatchThread ChangeThreadPriority iChangeThreadPriority RotateThreadReadyQueue " +
            "iRotateThreadReadyQueue ReleaseWaitThread iReleaseWaitThread GetThreadId CheckThreadStack ReferThreadStatus " +
            "iReferThreadStatus SleepThread WakeupThread iWakeupThread CancelWakeupThread iCancelWakeupThread SuspendThread " +
            "iSuspendThread ResumeThread iResumeThread DelayThread GetSystemTime SetAlarm iSetAlarm CancelAlarm iCancelAlarm " +
            "USec2SysClock SysClock2USec").Split(' '),
        ["thsemap"] = "CreateSema DeleteSema SignalSema iSignalSema WaitSema PollSema - ReferSemaStatus iReferSemaStatus".Split(' '),
        ["thevent"] = ("CreateEventFlag DeleteEventFlag SetEventFlag iSetEventFlag ClearEventFlag iClearEventFlag WaitEventFlag " +
            "PollEventFlag - ReferEventFlagStatus iReferEventFlagStatus").Split(' ')
    };

    // The EE's system calls by number, as SyscallTable.cs names them.
    private static readonly Dictionary<int, string> SyscallNames = ReadSyscallNames();
    private static Dictionary<int, string> ReadSyscallNames()
    {
        Dictionary<int, string> names = [];
        foreach (FieldInfo field in typeof(EE.EE).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            if (field.IsLiteral && field.GetRawConstantValue() is int number and >= 0 && field.Name.StartsWith("SYSCALL_"))
                names.TryAdd(number, field.Name["SYSCALL_".Length..]);
        return names;
    }

    public override bool SupportsSymbols => true;
    public override IReadOnlyList<ConsoleSymbol> Symbols()
    {
        List<ConsoleSymbol> symbols = [];
        if (!Loaded) return symbols;
        var (name, file) = MainExecutable();
        if (InMemory(file)) ElfSymbols(file, name, symbols);
        KernelSymbols(symbols);
        foreach (IopLibrary library in IopLibraries())
        {
            LibraryFunctions.TryGetValue(library.Name, out string[]? names);
            // Numbers a library does not use share one empty function: the first names it.
            HashSet<uint> seen = [];
            for (uint i = 0; i < 512; i++)
            {
                uint function = IopWord(library.Exports + i * 4);
                if (!InIop(function)) break;
                if (!seen.Add(function)) continue;
                string own = names != null && i >= 4 && i - 4 < names.Length && names[i - 4] != "-" ? "." + names[i - 4] : $"#{i}";
                symbols.Add(new(library.Name + own, 2, function, Source: "iop-exports"));
            }
        }
        return symbols;
    }

    private static void ElfSymbols(ReadOnlySpan<byte> file, string name, List<ConsoleSymbol> symbols)
    {
        var (table, size, count, _) = SectionHeaders(file);
        for (uint i = 0; i < count; i++)
        {
            ulong at = table + i * size;
            uint link = Word(file, at + 24);
            if (Word(file, at + 4) != 2 || link >= count) continue; // SHT_SYMTAB
            ulong names = Word(file, table + link * size + 16), first = Word(file, at + 16), end = first + Word(file, at + 20);
            if (end > (ulong)file.Length) continue;
            for (ulong symbol = first; symbol + 16 <= end; symbol += 16)
            {
                uint type = (uint)file[(int)symbol + 12] & 15, section = Half(file, symbol + 14);
                // Defined in a section: functions, objects and the assembler's labels.
                if (type > 2 || section == 0 || section >= 0xFF00) continue;
                string text = FileText(file, names + Word(file, symbol));
                if (text.Length == 0) continue;
                symbols.Add(new(text, 0, Word(file, symbol + 4), Word(file, symbol + 8),
                    type switch { 2 => ConsoleSymbolKind.Function, 1 => ConsoleSymbolKind.Data, _ => ConsoleSymbolKind.Label }, name));
            }
        }
    }

    // The kernel's handler of each system call, from the table its dispatcher reads:
    // sll v1, v1, 2; lui k0, hi; addu k0, k0, v1; lw k0, lo(k0).
    private static void KernelSymbols(List<ConsoleSymbol> symbols)
    {
        for (uint at = 0; at < 0x80000; at += 4)
        {
            uint high = EeWord(at + 4), low = EeWord(at + 12);
            if (EeWord(at) != 0x00031880 || high >> 16 != 0x3C1A || EeWord(at + 8) != 0x0343D021 || low >> 16 != 0x8F5A) continue;
            uint table = (high << 16) + (uint)(short)low;
            HashSet<uint> seen = [];
            for (int number = 0; number < 128; number++)
            {
                uint handler = EeWord(table + (uint)number * 4);
                if ((handler & 3) == 0 && handler >= 0x80000000 && handler < 0x80000000u + Memory.RAM.SIZE_EE && seen.Add(handler) &&
                    SyscallNames.TryGetValue(number, out string? name))
                    symbols.Add(new(name, 0, handler, Source: "ee-kernel"));
            }
            return;
        }
    }
}
