using System.IO;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.DSP
{
    public unsafe partial class DSP
    {
        public const int StackDepthOffset = (32 + 32) * 2;
        public const int RuntimeStateOffset = StackDepthOffset + 4 + (int)RAM.SIZE_DSP_IRAM + (int)RAM.SIZE_DSP_DRAM;
        public static readonly int SavedStateSize = RuntimeStateOffset + sizeof(RuntimeState);

        public byte[] DumpState()
        {
            if (runState == null)
                throw new InvalidOperationException("DSP is not initialized.");
            byte[] data = new byte[SavedStateSize];
            MemoryMarshal.AsBytes(RAM.CPU_REGISTERS_DSP.AsSpan()).CopyTo(data);
            MemoryMarshal.AsBytes(RAM.DSP_STACKS.AsSpan()).CopyTo(data.AsSpan(64));
            RAM.DSP_STACK_DEPTH.CopyTo(data, StackDepthOffset);
            int offset = StackDepthOffset + 4;
            MemoryMarshal.AsBytes(RAM.DSP_IRAM.AsSpan()).CopyTo(data.AsSpan(offset));
            offset += (int)RAM.SIZE_DSP_IRAM;
            MemoryMarshal.AsBytes(RAM.DSP_DRAM.AsSpan()).CopyTo(data.AsSpan(offset));
            offset += (int)RAM.SIZE_DSP_DRAM;
            MemoryMarshal.AsBytes(state.AsSpan()).CopyTo(data.AsSpan(offset));
            return data;
        }

        public void LoadState(byte[] data)
        {
            if (runState == null)
                throw new InvalidOperationException("DSP is not initialized.");
            if (data.Length != SavedStateSize)
                throw new InvalidDataException("Invalid DSP state size.");
            for (int stack = 0; stack < 4; stack++)
                if (data[StackDepthOffset + stack] > (stack == 0 ? 8 : 4))
                    throw new InvalidDataException("Invalid DSP stack depth.");
            RuntimeState restored = MemoryMarshal.Read<RuntimeState>(data.AsSpan(RuntimeStateOffset));
            if ((restored.PendingExceptions & ~0x38u) != 0 ||
                (restored.BackingIndex != 0 && restored.BackingIndex != 1 && restored.BackingIndex != -1) ||
                (restored.BackingIndex == 0 && (restored.BaseAddress != 0 || restored.GlobalIndex > RAM.DSP_IRAM.Length)) ||
                (restored.BackingIndex == 1 && (restored.BaseAddress != 0x8000 || restored.GlobalIndex > RAM.DSP_IROM.Length)) ||
                (restored.BackingIndex == -1 && restored.BaseAddress != 0))
                throw new InvalidDataException("Invalid DSP execution state.");

            data.AsSpan(0, 64).CopyTo(MemoryMarshal.AsBytes(RAM.CPU_REGISTERS_DSP.AsSpan()));
            data.AsSpan(64, 64).CopyTo(MemoryMarshal.AsBytes(RAM.DSP_STACKS.AsSpan()));
            data.AsSpan(StackDepthOffset, 4).CopyTo(RAM.DSP_STACK_DEPTH);
            int offset = StackDepthOffset + 4;
            data.AsSpan(offset, (int)RAM.SIZE_DSP_IRAM).CopyTo(MemoryMarshal.AsBytes(RAM.DSP_IRAM.AsSpan()));
            offset += (int)RAM.SIZE_DSP_IRAM;
            data.AsSpan(offset, (int)RAM.SIZE_DSP_DRAM).CopyTo(MemoryMarshal.AsBytes(RAM.DSP_DRAM.AsSpan()));
            offset += (int)RAM.SIZE_DSP_DRAM;
            *runState = MemoryMarshal.Read<RuntimeState>(data.AsSpan(offset));
            ResetNativeCache();
            BranchTaken = false;
            LastError = string.Empty;
        }
    }
}
