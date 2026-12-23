using PX86.Grpc;
using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.Debugger;

// Traces, the software the console runs, and its storage (GrpcAdapter.Analysis).
public sealed unsafe partial class Grpc
{
    private readonly Kernel kernel = new(backend);
    private readonly Storage storage = new(backend);

    // IA-32 addresses through the TLB and page tables as they stand (no fill, no fault): RAM, the
    // flash, and the NV2A's instance memory. A DSP's own program memory.
    public override bool Translate(int processor, uint address, bool write, out int space, out ulong offset)
    {
        if (processor != 0) return base.Translate(processor, address, write, out space, out offset);
        space = 0;
        offset = 0;
        if (!backend.initialized || backend.cpu.memory.DebugPhysical(address, out uint physical) < 0) return false;
        if (physical < RAM.RAM_APERTURE || physical >= 0xF0000000 && physical < 0xF8000000) (space, offset) = (2, physical & RAM.RAM_MASK);
        else if (physical >= RAM.FLASH_BASE) (space, offset) = (3, physical - RAM.FLASH_BASE);
        else if (physical - 0xFD700000u < 0x100000) (space, offset) = (1, physical - 0xFD700000u);
        else return false;
        return true;
    }

    public override bool SupportsTrace(int processor) => (uint)processor < 3;
    public override void TraceExecution(int processor, bool on)
    {
        if (!backend.initialized) return;
        if (processor == 0) backend.cpu.TraceExecution(on);
        else (processor == 1 ? backend.hw.apu.gp : backend.hw.apu.ep).TraceExecution(on);
    }

    // A device's write is recorded once it is in memory; the CPU's before its instruction runs.
    public override bool WatchValue(int space, ulong address, bool write, Span<byte> value) =>
        write && MemoryWatches.HitByCpu ? StoredValue.Read(backend.cpu, MemoryWatches.HitPhysical, value) : base.WatchValue(space, address, false, value);

    public override bool SupportsModules => true;
    public override IReadOnlyList<ConsoleModule> Modules() => kernel.Modules();
    public override bool SupportsSymbols => true;
    public override IReadOnlyList<ConsoleSymbol> Symbols() => kernel.Symbols();
    public override bool SupportsThreads(int processor) => processor == 0;
    public override IReadOnlyList<ConsoleThread> Threads(int processor) => processor == 0 ? kernel.Threads() : [];
    public override bool ThreadStack(int processor, string thread, List<(uint Entry, uint PC, uint SP, uint Size)> frames) =>
        processor == 0 && kernel.Stack(thread, frames);

    public override StorageSlotInfo[] StorageSlots() => storage.Slots();
    public override void CreateStorage(string slot, string format, ulong size, string path) => storage.Create(format, path);
    public override void InsertStorage(string slot, string path, string format, bool readOnly) => storage.Insert(path, format, readOnly);
    // The console does not start without its hard disk: another one can only take its place.
    public override void EjectStorage(string slot) => throw new NotSupportedException();
    public override void FlushStorage(string slot) => storage.Flush();
}
