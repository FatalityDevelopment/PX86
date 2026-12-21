namespace PX86.Grpc;

// Console operations use guest addresses, native byte order and register widths.
// Transport, protobuf messages and gRPC status codes stay in the host.
public record Register(string Id, int Bits, int Index, int Bank = 0, string Group = "gpr",
    bool Writable = true, string? Alias = null);

public record Processor(string Id, string Name, string Isa, int Bits, Register[] Registers,
    int DebugIndex = 0, bool BigEndian = false, int InstructionBytes = 0);

public record MemorySpace(string Id, int Cpu, ulong Size, bool Writable, uint Origin = 0, bool Bus = true);

public record Control(string Id, bool Axis = false);

public abstract class GrpcAdapter
{
    public abstract string SystemId { get; }
    public abstract string Name { get; }
    public abstract Processor[] Processors { get; }
    public virtual MemorySpace[] Spaces => [];
    public virtual bool Running => false;
    public virtual string Title => "";
    public virtual string Serial => "";
    public virtual string GamePath => "";
    public virtual bool SupportsStep => false;
    public virtual bool SupportsStepOver => false;
    public virtual bool SupportsGameplayControls => false;
    public virtual bool InstallsBreakpoints => false;
    public virtual bool CanBreak(int processor) => InstallsBreakpoints;
    public virtual int BreakpointCpu => -1;
    public virtual bool SupportsDiscInfo => false;
    public virtual string StatePath(int slot) => "";
    public virtual bool Step(int processor, bool over) => false;
    public virtual string Isa(int processor) => Processors[processor].Isa;

    public abstract object BreakpointLock { get; }
    public abstract Dictionary<uint, (byte Type, byte Flags)>[] Breakpoints { get; }
    public abstract bool SetBreakpoint(int processor, uint address);
    public abstract bool RemoveBreakpoint(int processor, uint address);
    public abstract bool ClearBreakpoints(int processor);

    // A backend can copy a contiguous range directly. Other addresses use bus reads.
    public virtual bool TryReadBlock(uint address, Span<byte> destination) => false;
    public virtual byte[] Read(uint address, byte length) => [];
    public virtual bool Write(uint address, byte[] data) => false;
    public virtual bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing) => false;
    // Studio sends complete port snapshots. Remember which controls were
    // injected so a subsequent snapshot can release just those controls.
    internal readonly Dictionary<int, uint> Injected = new();
    public virtual int Ports => 0;
    public virtual Control[] Controls => [];
    public virtual string Device => "pad";
    public virtual bool Connected(int port) => port >= 0 && port < Ports;
    public virtual bool ReadInput(int port, Span<byte> values) => false;
    public virtual bool SetInput(int port, ReadOnlySpan<byte> values, uint mask, bool release) => false;
    public virtual bool SupportsStack => false;
    public virtual bool Stack(int processor, List<(uint Entry, uint PC, uint SP, uint Size)> frames) => false;
    public virtual float? Fps => null;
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
