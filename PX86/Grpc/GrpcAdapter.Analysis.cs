namespace PX86.Grpc;

// What a console reports about the software it runs, and its save media and added hardware.
// Space is an index into the adapter's Spaces, everywhere.
public enum ConsoleSymbolKind { None, Function, Data, Label }
public record ConsoleSymbol(string Name, int Space, ulong Address, ulong Size = 0,
    ConsoleSymbolKind Kind = ConsoleSymbolKind.Function, string Source = "");

// Code loaded now. The section named "text" holds its code. Id: stable while it stays loaded.
public record ConsoleModuleSection(string Name, int Space, ulong Address, ulong Length);
public record ConsoleModule(string Id, string Name, int Cpu, ConsoleModuleSection[] Sections,
    string Version = "", string Source = "");

public enum ConsoleThreadState { None, Running, Ready, Waiting, Suspended, WaitingSuspended, Dormant }
public record ConsoleThread(string Id, string Name, ConsoleThreadState State, ulong Pc, ulong Sp, ulong Entry = 0,
    uint Priority = 0, string Wait = "", (int Space, ulong Address, ulong Length)? Stack = null);

public enum StorageMediumKind { None, MemoryCard, HardDisk, CartridgeSave, ControllerPak, SdCard, DiskDrive, Other }
public record StorageFormatInfo(string Id, string Name, ulong[] Sizes, string[] Extensions);
public record StorageMediumInfo(string Path, string Format, ulong Size, bool ReadOnly = false);
// HotSwap: a medium can be changed while the game runs. ProvidedBy: the expansion option that adds the slot.
public record StorageSlotInfo(string Id, string Name, StorageMediumKind Kind, StorageFormatInfo[] Formats,
    bool HotSwap, StorageMediumInfo? Current, string ProvidedBy = "");

public record ExpansionOptionInfo(string Id, string Name, string Description, bool RequiresReset, string[]? AddsStorage = null);
// Location: "console", or the input port it hangs off ("port-1").
public record ExpansionSlotInfo(string Id, string Name, string Location, ExpansionOptionInfo[] Options, string Current);

public abstract partial class GrpcAdapter
{
    // Every member here is called on a gRPC thread under the page lock, with the console running
    // or paused, unless it says otherwise. One that refuses throws: ArgumentException for a bad
    // request, InvalidOperationException when it cannot be done now, NotSupportedException.

    // Where a CPU address is mapped, without side effects (no TLB fill, no fault): the physical
    // space and the offset in it. False when it is not mapped, or not to one of Spaces.
    public virtual bool Translate(int processor, uint address, bool write, out int space, out ulong offset)
    {
        ulong key = PhysicalKey(processor, address);
        space = (int)(key >> 32) - 1;
        offset = (uint)key;
        return key != 0;
    }

    public virtual bool SupportsSymbols => false;
    public virtual IReadOnlyList<ConsoleSymbol> Symbols() => [];

    // The code formats its cheat engine runs, its usual one first (Handlers/Cheats.cs).
    public virtual string[] CheatFormats => ["raw"];

    public virtual bool SupportsModules => false;
    public virtual IReadOnlyList<ConsoleModule> Modules() => [];

    // The threads of the operating system a CPU runs, read in place; empty while it is not up.
    public virtual bool SupportsThreads(int processor) => false;
    public virtual IReadOnlyList<ConsoleThread> Threads(int processor) => [];
    // The calls a thread that is not running is in, innermost first (Stack does the CPU's own).
    public virtual bool ThreadStack(int processor, string thread, List<(uint Entry, uint PC, uint SP, uint Size)> frames) => false;

    // Execution traces. While on, the emulation thread calls Executed for every instruction the
    // CPU runs, before it runs. Off costs the CPU nothing: no test in its hot path. May be called
    // from any thread, Executed's own included; the console applies it when it next can.
    public virtual bool SupportsTrace(int processor) => false;
    public virtual void TraceExecution(int processor, bool on) { }

    // The bytes the last memory watch hit (WatchHit) read or wrote, guest order. Emulation thread.
    // False when they are not known; without one of its own, a read's are what the memory holds.
    public virtual bool WatchValue(int space, ulong address, bool write, Span<byte> value) =>
        !write && ReadSpace(space, address, value);

    // Save media. Everything a caller changes is for this session: the user's settings stay as they
    // are. Taking a medium out writes it to its own file first. Create makes the file (the host has
    // checked that none is there).
    public virtual StorageSlotInfo[] StorageSlots() => [];
    public virtual void CreateStorage(string slot, string format, ulong size, string path) => throw new NotSupportedException();
    public virtual void InsertStorage(string slot, string path, string format, bool readOnly) => throw new NotSupportedException();
    public virtual void EjectStorage(string slot) => throw new NotSupportedException();
    public virtual void FlushStorage(string slot) => throw new NotSupportedException();

    // Added hardware the console emulates. Set: true when it takes effect at the next reset.
    public virtual ExpansionSlotInfo[] ExpansionSlots() => [];
    public virtual bool SetExpansion(string slot, string option) => throw new NotSupportedException();
}
