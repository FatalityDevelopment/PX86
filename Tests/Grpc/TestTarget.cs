using PX86;
using PX86.Grpc;

// A paused backend with distinct bus and register byte orders. No ROM, BIOS,
// graphics device or host settings are needed to exercise the wire layout.
sealed class TestTarget : GrpcAdapter, IConsoleBackend, IConsoleDebugger
{
    private readonly byte[] memory = [1, 2, 3, 4, 5, 6, 7, 8];
    private readonly byte[] vector = new byte[16];
    public override string SystemId => "test";
    public override string Name => "Test";
    public override Processor[] Processors { get; } =
        [new("test", "Test", "test", 32, [new("v", 128, 0)], BigEndian: true)];
    public override MemorySpace[] Spaces { get; } = [new("test", 0, 16, true)];
    public override byte[] Read(uint address, byte length) =>
        address + length > memory.Length ? [] : memory.AsSpan((int)address, length).ToArray();
    public override bool Write(uint address, byte[] data)
    {
        if (address + data.Length > memory.Length) return false;
        data.CopyTo(memory, (int)address);
        return true;
    }
    public override bool AccessRegister(int processor, Register reg, Span<byte> bytes, bool writing)
    {
        if (writing) bytes.CopyTo(vector);
        else vector.CopyTo(bytes);
        return true;
    }

    public override object BreakpointLock => this;
    public override Dictionary<uint, (byte Type, byte Flags)>[] Breakpoints { get; } = [new()];
    public override bool SetBreakpoint(int cpu, uint address) => false;
    public override bool RemoveBreakpoint(int cpu, uint address) => false;
    public override bool ClearBreakpoints(int cpu) => false;

    public GrpcAdapter Grpc => this;
    public IConsoleDebugger DebuggerWindow => this;
    public override bool SupportsStep => true;
    public override bool SupportsGameplayControls => true;
    public uint Steps { get; private set; }
    public ulong ExecutionPC(int processor) => Steps;
    public override bool Step(int processor, bool over)
    {
        Steps++;
        return true;
    }

    public bool TransferState(string path, bool save)
    {
        if (save) File.WriteAllBytes(path, memory);
        else File.ReadAllBytes(path).CopyTo(memory, 0);
        return true;
    }

    public override bool Running => !Paused;
    public bool Paused => stopped;
    public volatile bool stopped;
    public SidePanel SidePanel => null!;
    public void Init() { }
    public bool LoadGame(string file) => false;
    public bool LoadFile(string file) => false;
    public (int Slot, string Name)[] GetSaveStateSlots(string file) => [];
    public int GetSelectedSaveStateSlot(string file) => 0;
    public bool SelectSaveStateSlot(string file, int slot) => false;
    public bool PrepareState(int slot) => false;
    public int Start() => 0;
    public int Restart() => 0;
    public string ReadError() => "";
    public void TearDown() { }
    (string Name, uint Start, int Length, int Processor)[] IConsoleDebugger.MemoryRegions() => [];
    string[] IConsoleDebugger.Processors() => [];
    byte[] IConsoleDebugger.ReadMemory(int i, uint offset, int length) => [];
    bool IConsoleDebugger.WriteMemory(int i, uint offset, byte[] data) => false;
    string IConsoleDebugger.ReadRegisters(int i) => "";
    bool IConsoleDebugger.WriteRegister(int i, string name, string value) => false;
    (int Processor, uint Address, byte Type, byte Flags)[] IConsoleDebugger.Breakpoints() => [];
    string IConsoleDebugger.Disassemble(int i, byte[] data, int offset, out int width) => throw new NotSupportedException();
}
