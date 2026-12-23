using System;
using System.IO;
using System.Runtime.InteropServices;
using PX86;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {
        public static void DumpMemory(string path)
        {
            File.WriteAllBytes(path + ".bin", RAM.Bytes(RAM.EE, RAM.SIZE_EE));
            File.WriteAllText(path + "_EE_Registers.txt", instance.regDump());
            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"EE Memory Dumped: {path}.bin");
        }

        public bool ExecPS2(ELF elf)
        {
            if (elf == null)
                return false;

            uint* ram = RAM.EE;
            uint argvPtr = elf.ArgvAddress;
            uint strPtr = elf.ArgStringAddress;
            string arg0 = elf.LoadedFromCdvd ? elf.PathName : elf.FileName;
            if (string.IsNullOrEmpty(arg0))
                arg0 = elf.PathName;

            if ((ulong)strPtr + (ulong)arg0.Length + 1 > RAM.SIZE_EE ||
                (ulong)argvPtr + 8 > RAM.SIZE_EE || (argvPtr & 3) != 0)
                return false;

            // Load PT_LOAD segments into EE RAM without resetting the running BIOS.
            if (!elf.Load(RAM.EE))
                return false;

            // The ELF may replace pages which were already compiled by the EE JIT.
            foreach (ELF.LoadSegment segment in elf.Segments)
            {
                if (segment.MemorySize == 0)
                    continue;

                int first = (int)(segment.PhysicalAddress >> 2);
                int last = (int)(((ulong)segment.PhysicalAddress + segment.MemorySize - 1) >> 2);
                InvalidateCacheRange(first, last, RAM.EE);
            }

            // Write arg0 string directly into EE RAM backing uint[].
            for (uint i = 0; i < arg0.Length; i++)
            {
                uint addr = strPtr + i;
                uint idx = addr >> 2;
                int shift = (int)((addr & 3u) * 8u);
                uint mask = 0xFFu << shift;
                ram[idx] = (ram[idx] & ~mask) | ((uint)(byte)arg0[(int)i] << shift);
            }

            // Null terminator.
            {
                uint addr = strPtr + (uint)arg0.Length;
                uint idx = addr >> 2;
                int shift = (int)((addr & 3u) * 8u);
                ram[idx] &= ~(0xFFu << shift);
            }

            // argv[0] = strPtr, argv[1] = NULL. Direct aligned EE RAM writes.
            ram[(argvPtr + 0u) >> 2] = strPtr;
            ram[(argvPtr + 4u) >> 2] = 0u;

            // Stage the real ExecPS2 syscall ABI.
            // ExecPS2(void *entry, void *gp, int argc, char **argv)
            GPr[3].u64_1 = 0x07u;              // v1 = ExecPS2 syscall number
            GPr[4].u64_1 = elf.EntryPoint;     // a0 = entry
            GPr[5].u64_1 = elf.GP;             // a1 = gp from .reginfo ri_gp_value
            GPr[6].u64_1 = 1u;                 // a2 = argc
            GPr[7].u64_1 = argvPtr;            // a3 = argv

            // Do NOT jump to the ELF entry here.
            // Raise the EE syscall exception exactly as if the EE executed a syscall instruction.
            // ExcCode 8 = Syscall. Cause.ExcCode bits are [6:2].
            CPr[13] = (CPr[13] & ~0x7Cu) | (8u << 2);

            // EPC is the current EE PC at the point where we inject the syscall.
            CPr[14] = (uint)Position;

            // Set Status.EXL so the BIOS/kernel handler sees exception level active.
            CPr[12] |= 0x2u;

            // Send execution to the normal EE general exception vector.
            Position = unchecked((int)0x80000180u);
            runState->isBranching = 0;
            runState->PollingMode = false;
            return true;
        }

        public bool LoadExecPS2(string path)
        {
            if (string.IsNullOrEmpty(path))
                return false;

            uint* ram = RAM.EE;

            uint argvPtr = 0x01FFFF00u;
            uint pathPtr = 0x01FFFE00u;
            if ((ulong)pathPtr + (ulong)path.Length + 1 > RAM.SIZE_EE ||
                (ulong)argvPtr + 8 > RAM.SIZE_EE)
                return false;

            for (uint i = 0; i < path.Length; i++)
            {
                uint addr = pathPtr + i;
                uint idx = addr >> 2;
                int shift = (int)((addr & 3u) * 8u);
                uint mask = 0xFFu << shift;
                ram[idx] = (ram[idx] & ~mask) | ((uint)(byte)path[(int)i] << shift);
            }

            {
                uint addr = pathPtr + (uint)path.Length;
                uint idx = addr >> 2;
                int shift = (int)((addr & 3u) * 8u);
                ram[idx] &= ~(0xFFu << shift);
            }

            ram[(argvPtr + 0u) >> 2] = pathPtr;
            ram[(argvPtr + 4u) >> 2] = 0u;

            GPr[3].u64_1 = 0x06u;       // v1 = LoadExecPS2 syscall
            GPr[4].u64_1 = pathPtr;     // a0 = filename
            GPr[5].u64_1 = 1u;          // a1 = argc
            GPr[6].u64_1 = argvPtr;     // a2 = argv

            CPr[13] = (CPr[13] & ~0x7Cu) | (8u << 2);
            CPr[14] = (uint)Position;
            CPr[12] |= 0x2u;
            Position = unchecked((int)0x80000180u);
            runState->isBranching = 0;
            runState->PollingMode = false;
            return true;
        }

        public void StartManualSyscall(uint syscallNumber)
        {
            GPr[3].u64_1 = syscallNumber;
            CPr[13] = (CPr[13] & ~0x7Cu) | (8u << 2);
            CPr[14] = (uint)Position;
            CPr[12] |= 0x2u;
            Position = unchecked((int)0x80000180u);
            runState->isBranching = 0;
            runState->PollingMode = false;
        }

        // The ee_execution setting: compiled code, else the interpreter.
        internal bool Recompile = true;

        // Both run to a return address nothing can execute, on the executor the setting selects:
        // EXC_AddressError_LoadFetch means the call returned, any other result is a failure of its own.
        public int ExecFunction(long cycleLimit, uint funcAddr)
        {
            int rt = 0;

            SaveRegisters();
            StoredPosition0 = (uint)Position;
            Position = (int)funcAddr;


            GPr[(int)GprRegs.ra].u32_1 = 0xEEEEEEEE;
            while (rt >= 0) rt = Recompile ? RunX86Chain(cycleLimit) : (int)RunX(cycleLimit);
            StoredPosition1 = Position;
            if (Position != -1) StoredRegDump = regDump();

            // The timers and the VUs were brought up to COUNT: it stays where it is.
            uint count = CPr[9];
            Position = (int)StoredPosition0;
            RestoreRegisters();
            CPr[9] = count;

            return rt;
        }

        public int ExecSyscall(long cycleLimit, uint syscallNum)
        {
            int rt = 0;

            SaveRegisters();
            StoredPosition0 = (uint)Position;

            StartManualSyscall(syscallNum);
            CPr[14] = 0xEEEEEEEE;
            while (rt >= 0) rt = Recompile ? RunX86Chain(cycleLimit) : (int)RunX(cycleLimit);
            StoredPosition1 = Position;
            if (Position != -1) StoredRegDump = regDump();

            // The timers and the VUs were brought up to COUNT: it stays where it is.
            uint count = CPr[9];
            Position = (int)StoredPosition0;
            RestoreRegisters();
            CPr[9] = count;

            return rt;
        }
    }
}
