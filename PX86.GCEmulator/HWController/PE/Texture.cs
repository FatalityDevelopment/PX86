using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class PE
    {
        public static int TransferTexture(uint value, bool palette)
        {
            uint lines = palette ? (value >> 10) & 0x7FF : value & 0x7FFF;
            // A zero-line preload is GX_TexModeSync. It performs no memory read.
            if (lines == 0) return 0;

            uint source = RAM.GX_BP_REGS[palette ? 0x64 : 0x60] << 5;
            if (palette) source &= 0x01FFFFFF;
            uint even = palette ? (value & 0x3FF) << 9 : RAM.GX_BP_REGS[0x61] << 5;
            uint odd = RAM.GX_BP_REGS[0x62] << 5;
            bool split = !palette && ((value >> 15) & 3) == 3;
            uint bytes = lines * 32;
            if ((ulong)source + (split ? bytes * 2u : bytes) > RAM.SIZE_MAIN_RAM ||
                (ulong)even + bytes > RAM.SIZE_GX_TMEM || (split && (ulong)odd + bytes > RAM.SIZE_GX_TMEM))
            {
                LastError = "GX texture transfer exceeds its main-memory or TMEM backing.";
                return Gekko.Gekko.HardwareUnavailable;
            }
            RAM.ResolveGpuWrites(source, split ? bytes * 2u : bytes);
            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(source, split ? bytes * 2u : bytes, false);

            if (!split)
            {
                new ReadOnlySpan<uint>(RAM.MAIN_RAM + (int)(source >> 2), (int)(bytes >> 2)).CopyTo(new Span<uint>(RAM.GX_TMEM + (int)(even >> 2), (int)(bytes >> 2)));
                TextureSourceRevision++;
                return 0;
            }

            // RGBA8 main-memory tiles contain one AR line followed by one GB
            // line. Each destination advances by one TMEM line per tile.
            for (uint line = 0; line < lines; line++)
            {
                new ReadOnlySpan<uint>(RAM.MAIN_RAM + (int)(source >> 2), 8).CopyTo(new Span<uint>(RAM.GX_TMEM + (int)(even >> 2), 8));
                new ReadOnlySpan<uint>(RAM.MAIN_RAM + (int)((source + 32) >> 2), 8).CopyTo(new Span<uint>(RAM.GX_TMEM + (int)(odd >> 2), 8));
                source += 64;
                even += 32;
                odd += 32;
            }
            TextureSourceRevision++;
            return 0;
        }
    }
}
