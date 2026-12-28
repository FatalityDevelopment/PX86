namespace PX86.Grpc;

// Console operations use guest addresses, native byte order and register widths.
// Transport, protobuf messages and gRPC status codes stay in the host.
public record Register(string Id, int Bits, int Index, int Bank = 0, string Group = "gpr",
    bool Writable = true, string? Alias = null);

public record Processor(string Id, string Name, string Isa, int Bits, Register[] Registers,
    int DebugIndex = 0, bool BigEndian = false, int InstructionBytes = 0);

// Bus: the CPU's own address space: its addresses are the CPU's own, and Origin is added only to
// tell Read and Write whose bus it is (a second CPU's). Otherwise a physical memory
// (RAM, a cartridge ROM) by its own offsets; a CPU executing from it can break on them.
public record MemorySpace(string Id, int Cpu, ulong Size, bool Writable, uint Origin = 0, bool Bus = true);

// What a CPU sees at an address of its own: one of the memories (Space, an index into Spaces) from its start.
public record MemoryPart(string Id, string Name, ulong Start, ulong Length, int Space, string View = "");

// Values 0 to 255: an axis rests at 128 (down and right are positive), a trigger and a button at 0.
// Pressure: a button that reports how hard it is pressed.
public record Control(string Id, bool Axis = false, bool Trigger = false, bool Pressure = false);

public abstract partial class GrpcAdapter
{
    public abstract string SystemId { get; }
    public abstract string Name { get; }
    public abstract Processor[] Processors { get; }
    public virtual MemorySpace[] Spaces => [];
    // The memories on a CPU's own bus.
    public virtual MemoryPart[] Parts(int processor) => [];
    public virtual bool Running => false;
    public virtual string Title => "";
    public virtual string Serial => "";
    public virtual string GamePath => "";
    public virtual bool SupportsStep => false;
    public virtual bool SupportsGameplayControls => false;
    public virtual bool InstallsBreakpoints => false;
    public virtual bool CanBreak(int processor) => InstallsBreakpoints;
    public virtual int BreakpointCpu => -1;
    public virtual bool SupportsDiscInfo => false;
    public virtual string StatePath(int slot) => "";
    public virtual bool Step(int processor) => false;
    public virtual string Isa(int processor) => Processors[processor].Isa;

    // Breakpoint records by processor, keyed (ulong)space << 32 | address: space 0 is the CPU's
    // address (translated through its mapping when set), space n is the physical offset in
    // Spaces[n - 1] (whatever maps it). The breakpoint caches hold physical addresses either way.
    public abstract object BreakpointLock { get; }
    public abstract Dictionary<ulong, (byte Type, byte Flags)>[] Breakpoints { get; }
    public abstract bool SetBreakpoint(int processor, ulong key);
    public abstract bool RemoveBreakpoint(int processor, ulong key);
    public abstract bool ClearBreakpoints(int processor);
    // The physical key (space n, offset) of a CPU address as it is mapped now; 0 when not.
    public virtual ulong PhysicalKey(int processor, uint address) => 0;
    // Whether a CPU can break on offsets of a physical space (Spaces[space]): by default its
    // own; a memory several CPUs run from says so here.
    public virtual bool ExecutesFrom(int processor, int space) => Spaces[space].Cpu == processor;

    // Memory watches (read, write or both; system-wide: any access to the bytes, whoever makes
    // it). An address in Spaces[space]; the id is the protocol's. Hit: the watch the console is
    // stopped on, while it is (the access by the watch's own space, its width and direction).
    public virtual bool SupportsWatches => false;
    // Whether accesses to a space can be watched.
    public virtual bool CanWatch(int space) => true;
    public virtual bool SetWatch(ulong id, int space, ulong address, ulong length, bool read, bool write) => false;
    public virtual bool RemoveWatch(ulong id) => false;
    public virtual (ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write)[] Watches() => [];
    public virtual bool WatchHit(out ulong id, out ulong address, out int length, out bool write, out int cpu)
    {
        id = address = 0; length = 0; write = false; cpu = -1;
        return false;
    }

    // A backend can copy a contiguous range directly. Other addresses use bus reads.
    public virtual bool TryReadBlock(uint address, Span<byte> destination) => false;
    // Without one of its own: what the CPU would execute there, or the memory it executes from.
    public virtual byte[] Read(uint address, byte length)
    {
        int skip = (int)(address & 3); // whole words: a CPU of 32-bit instructions reads no less
        byte[] words = GameConsole.ActiveConsole?.DebuggerWindow?.ReadExecution(Processors[0].DebugIndex, address - (uint)skip, skip + length + 3 & ~3) ?? [];
        return words.Length < skip + length ? [] : words[skip..(skip + length)];
    }
    // A physical space read by its own offsets (Spaces[space]); false: read it through the bus.
    public virtual bool ReadPhysical(int space, ulong offset, Span<byte> destination) => false;
    // The firmware a load may bring for its game alone: the console's settings folder, and each
    // file's name with the setting that holds it (and one that turns it on).
    public virtual (string Console, (string Name, string Key, string? Enable)[] Files) Firmware => ("", []);

    // Without one of its own: the memory the CPU executes from there, by the debugger's edit.
    public virtual bool Write(uint address, byte[] data)
    {
        // By whole words: a CPU may translate no other address.
        uint end = address + (uint)data.Length - 1;
        ulong first = PhysicalKey(0, address & ~3u), last = PhysicalKey(0, end & ~3u);
        if (first == 0 || last >> 32 != first >> 32) return false;
        uint offset = (uint)first + (address & 3);
        if ((uint)last + (end & 3) != offset + (uint)data.Length - 1) return false;
        var (region, at) = WriteRegion((int)(first >> 32) - 1, offset);
        return region >= 0 && GameConsole.ActiveConsole?.DebuggerWindow?.WriteMemory(region, at, data) == true;
    }
    // The debugger memory region (IConsoleDebugger.MemoryRegions) and offset holding an offset of
    // a physical space, for writes; -1: write through the bus.
    public virtual (int Region, uint Offset) WriteRegion(int space, uint offset) => (-1, 0);
    public virtual bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing) => false;
    public virtual int Ports => 0;
    public virtual Control[] Controls => [];
    // A touch screen by its three controls: contact, then x and y in the screen's pixels.
    public virtual (string Id, string Screen, int Width, int Height, string Touch, string X, string Y)? Pointer => null;
    public virtual string Device => "pad";
    public virtual bool Connected(int port) => port >= 0 && port < Ports;
    public virtual bool ReadInput(int port, Span<byte> values) => false;
    // The debugger's whole state of a port: the controls it holds now (mask, by Controls index) and
    // their values; every other control is the host's own. release: it holds none.
    public virtual bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release) => false;
    public virtual bool SupportsStack => false;
    public virtual bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames) => false;
    public virtual float? Fps => null;
    // Guest vertical blanks per second, when the console measures them.
    public virtual float? Vbs => null;
    public virtual string? GameVersion() => null;
    public virtual string? ExecutableId() => null;
    public virtual string? DecodeFrame(byte[] frame) => null;

    protected static Register[] Bank(string prefix, int count, int bits, int bank = 0,
        string group = "gpr", int writableCount = int.MaxValue) =>
        Enumerable.Range(0, count).Select(i => new Register(prefix + i, bits, i, bank, group, i < writableCount)).ToArray();

    protected static Register[] Mips(int bits)
    {
        string[] names = ["zero", "at", "v0", "v1", "a0", "a1", "a2", "a3",
            "t0", "t1", "t2", "t3", "t4", "t5", "t6", "t7", "s0", "s1", "s2", "s3",
            "s4", "s5", "s6", "s7", "t8", "t9", "k0", "k1", "gp", "sp", "fp", "ra"];
        return names.Select((id, i) => new Register(id, bits, i, Writable: i != 0, Alias: $"r{i}")).ToArray();
    }
}
