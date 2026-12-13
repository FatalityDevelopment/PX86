using PX86.XBOXEmulator.Memory;
using ICacheEntry = PX86.x86ia32.ICacheEntry;

namespace PX86.XBOXEmulator.CPU
{
    public sealed unsafe partial class CPU
    {
        public nint[] ICache => runState->ICache == runState->ROMCache ? XBOX_ROM_Cache : XBOX_RAM_Cache;
        public nint[] XBOX_RAM_Cache = null!;
        public nint[] XBOX_ROM_Cache = null!;
        internal ICacheEntry** ramInstructionPointer, romInstructionPointer;

        internal void InitICache()
        {
            XBOX_RAM_Cache = GC.AllocateArray<nint>(RAM.SIZE_RAM, pinned: true);
            XBOX_ROM_Cache = GC.AllocateArray<nint>(RAM.FLASH_SIZE, pinned: true);
            fixed (nint* ram = XBOX_RAM_Cache, rom = XBOX_ROM_Cache)
            {
                ramInstructionPointer = (ICacheEntry**)ram;
                romInstructionPointer = (ICacheEntry**)rom;
            }
            runState->RAMCache = (nint)ramInstructionPointer;
            runState->ROMCache = (nint)romInstructionPointer;
            runState->ICache = runState->ROMCache;
        }

        internal void DisposeICache()
        {
            XBOX_RAM_Cache = XBOX_ROM_Cache = null!;
            ramInstructionPointer = romInstructionPointer = null;
        }
    }
}
