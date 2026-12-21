using PX86.XBOXEmulator.CPU;
namespace PX86.XBOXEmulator.Memory
{
    public sealed unsafe partial class RAM
    {
        public const int SIZE_RAM = 0x04000000;
        public const uint RAM_APERTURE = 0x08000000;
        public const uint RAM_MASK = SIZE_RAM - 1;
        public const uint FLASH_BASE = 0xFF000000;
        public const int FLASH_SIZE = 0x01000000;
        private nint backing;
        private byte[]? headlessBacking;
        internal nint MainAddress => backing;
        internal bool HasVulkanMapping => backing != 0 && headlessBacking == null;
        internal Span<byte> MainRAM => new((void*)backing, SIZE_RAM);
        internal int BindMapping(nint address)
        {
            if (address == 0 || (address & 15) != 0 || backing != 0) return -2;
            backing = address;
            return 0;
        }
        internal void UnbindMapping() => backing = 0;
        // Only the standalone hardware harness allocates ordinary RAM.
        internal void InitHeadless()
        {
            UnifiedMemory.Require(MemoryLayout.TOTAL);
            UnifiedMemory.Allocate();
            UnifiedMemory.Clear(MemoryLayout.TOTAL);
            headlessBacking = GC.AllocateArray<byte>(SIZE_RAM, pinned: true);
            fixed (byte* address = headlessBacking) backing = (nint)address;
        }
        // One contiguous read-only physical window, mirrored flash plus the
        // MCPX overlay. The guest never receives a host address.
        internal static Span<byte> Flash => new(UnifiedMemory.Base + MemoryLayout.FLASH, FLASH_SIZE);
        private byte[] bios = [], mcpx = [];
        // Completion is published on the console thread, after the device has
        // finished writing UMA. Invalidate exactly those instruction byte ranges
        // here, rather than polling a queue on every native CPU slice.
        internal void NotifyDMAWrite(uint address, int length)
        {
            JITx86_x86ia32.InvalidateRange(address, length);
        }
        public bool ROMReady { get; private set; }
        internal int LoadROM(byte[] flash, byte[] boot)
        {
            if (flash.Length is not (0x40000 or 0x80000 or 0x100000) || boot.Length != 512) return -2;
            RestoreLogicalDVD();
            IdentifyLogicalDVDFirmware(flash);
            bios = (byte[])flash.Clone(); mcpx = (byte[])boot.Clone();
            for (int i = 0; i < FLASH_SIZE; i += bios.Length) bios.CopyTo(Flash[i..]);
            mcpx.CopyTo(Flash[^512..]);
            ROMReady = true;
            return 0;
        }
        internal void RestoreOverlay() { if (ROMReady) mcpx.CopyTo(Flash[^512..]); }
        internal void HideOverlay() { if (ROMReady) bios.AsSpan(bios.Length - 512).CopyTo(Flash[^512..]); }
    }
}
