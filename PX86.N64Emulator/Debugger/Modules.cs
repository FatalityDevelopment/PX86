using PX86.Grpc;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.Debugger;

// The one module the cartridge itself declares: the boot segment, the first megabyte after the
// ROM's header and loader, which the loader (IPL3) puts at the header's entry address. What a game
// loads after that is in formats of its own.
public sealed unsafe partial class Grpc
{
    private const uint BootOffset = 0x1000, BootBytes = 0x100000;
    private ConsoleModule[] bootModule = [];
    private uint bootAddress, bootLength;

    public override bool SupportsModules => true;

    public override IReadOnlyList<ConsoleModule> Modules()
    {
        if (Debugger.cpu?.bus is not { } bus || bus.cartridge.ROMSize <= BootOffset) return [];
        uint* rom = (uint*)bus.ROMPtr;
        uint length = Math.Min(BootBytes, (uint)bus.cartridge.ROMSize - BootOffset);
        // The loaders of the 6103 and 6106 chips take their own offset from the entry address: the
        // place is the one that holds the segment's start, and none does until it is loaded.
        foreach (uint less in (ReadOnlySpan<uint>)[0, 0x100000, 0x200000])
        {
            uint address = rom[2] - less, offset = address & 0x1FFFFFFF;
            if (address >> 30 != 2 || (address & 3) != 0 || offset > RAM.InstalledRDRAMSize - length ||
                !new ReadOnlySpan<uint>(RAM.RDRAMPtr + offset, 16).SequenceEqual(new ReadOnlySpan<uint>(rom + BootOffset / 4, 16))) continue;
            if (bootModule.Length == 0 || bootAddress != address || bootLength != length)
            {
                (bootAddress, bootLength) = (address, length);
                bootModule = [new($"boot@{address:x8}", "boot", 0, [new("text", 2, offset, length)], Source: $"rom:{BootOffset:x}")];
            }
            return bootModule;
        }
        return [];
    }
}
