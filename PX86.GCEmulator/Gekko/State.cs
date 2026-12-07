using System.IO;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.Gekko
{
    public unsafe partial class Gekko
    {
        private static unsafe int GetArchitecturalStateSize()
        {
            RuntimeState state = default;
            return (int)((byte*)&state.PC - (byte*)&state);
        }
        private static readonly int ArchitecturalStateSize = GetArchitecturalStateSize();
        public static readonly int SavedStateSize = RAM.CPU_REGISTERS_GEKKO.Length * 4 +
            RAM.MAIN_RAM.Length * 4 + RAM.LOCKED_CACHE.Length * 4 + ArchitecturalStateSize + 1;

        // Gekko owns its register backing, execution state, and main RAM, as EE
        // does in PS2. ROM is immutable media; decoded instructions and translated
        // mappings are host state and are rebuilt after loading a snapshot.
        public byte[] DumpState()
        {
            if (runState == null)
                throw new InvalidOperationException("Gekko is not initialized.");

            RAM.ResolveAllGpuWrites();
            byte[] data = new byte[SavedStateSize];
            int offset = 0;
            MemoryMarshal.AsBytes(RAM.CPU_REGISTERS_GEKKO.AsSpan()).CopyTo(data.AsSpan(offset));
            offset += RAM.CPU_REGISTERS_GEKKO.Length * 4;
            MemoryMarshal.AsBytes(RAM.MAIN_RAM.AsSpan()).CopyTo(data.AsSpan(offset));
            offset += RAM.MAIN_RAM.Length * 4;
            MemoryMarshal.AsBytes(RAM.LOCKED_CACHE.AsSpan()).CopyTo(data.AsSpan(offset));
            offset += RAM.LOCKED_CACHE.Length * 4;
            MemoryMarshal.AsBytes(state.AsSpan()).Slice(0, ArchitecturalStateSize).CopyTo(data.AsSpan(offset));
            offset += ArchitecturalStateSize;
            data[offset] = InterruptPending ? (byte)1 : (byte)0;
            return data;
        }

        public void LoadState(byte[] data)
        {
            if (runState == null)
                throw new InvalidOperationException("Gekko is not initialized.");
            if (data.Length != SavedStateSize || data[^1] > 1)
                throw new InvalidDataException("Invalid Gekko state size or interrupt flag.");

            // A deferred EFB copy must not later overwrite the restored RAM.
            RAM.ResolveAllGpuWrites();
            JITx86_Gekko.Invalidate(this);
            RuntimeState restored = default;
            data.AsSpan(SavedStateSize - ArchitecturalStateSize - 1, ArchitecturalStateSize).CopyTo(
                MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref restored, 1)));
            if (restored.TimeBasePhase >= 12)
                throw new InvalidDataException("Invalid Gekko time-base phase.");

            int offset = 0;
            data.AsSpan(offset, RAM.CPU_REGISTERS_GEKKO.Length * 4).CopyTo(
                MemoryMarshal.AsBytes(RAM.CPU_REGISTERS_GEKKO.AsSpan()));
            offset += RAM.CPU_REGISTERS_GEKKO.Length * 4;
            data.AsSpan(offset, RAM.MAIN_RAM.Length * 4).CopyTo(
                MemoryMarshal.AsBytes(RAM.MAIN_RAM.AsSpan()));
            RAM.MarkGXMainRamWrite(0, RAM.SIZE_MAIN_RAM);
            offset += RAM.MAIN_RAM.Length * 4;
            data.AsSpan(offset, RAM.LOCKED_CACHE.Length * 4).CopyTo(
                MemoryMarshal.AsBytes(RAM.LOCKED_CACHE.AsSpan()));
            *runState = restored;
            InterruptPending = data[^1] != 0;

            runState->MappingValid = false;
            execRAM = RAM.IPL;
            ICache = GEKKO_ROM_Cache;
            XCache = GEKKO_ROM_XCache;
            tlb.InvalidateDataTranslations();
            tlb.InvalidateInstructionTranslations();
            tlb.SelectDataMap();
            JITx86_Gekko.PrepareRuntimeState(this);
            LastError = string.Empty;
        }
    }
}
