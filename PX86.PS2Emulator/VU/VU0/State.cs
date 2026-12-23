using PX86;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.VU.VU0
{
    public unsafe partial class VU0
    {
        public void Reset()
        {
            // These buffers are pinned and referenced directly by emitted code.
            // Clear their contents, never replace the arrays or native state pointer.
            new Span<byte>(RAM.CPU_REGISTERS_VU0, RAM.SIZE_CPU_REGISTERS_VU0).Clear();
            Array.Clear(RAM.VU0_CODE);
            Array.Clear(RAM.VU0_DATA);
            System.Runtime.InteropServices.NativeMemory.Clear(runState, (nuint)sizeof(RuntimeState));

            FlushRegisters();
            CurrentInstructionPosition = 0;
            FConvert = default;
            macroStruct = default;
            lowerStruct = default;
            upperStruct = default;
            PX86.PS2Emulator.EE.EE ee = Cpu;
            runState->Count = ee != null ? ee.CPr[9] : 0u;
            SmartVU_Cache = null;

            for (int i = 0; i < VU_ICache.Length; i++)
                VU_ICache[i].Valid = false;

            for (int i = 0; i < VU_CD_ICache.Length; i++)
            {
                VU_CD_ICache[i].Valid = false;
                VU0_JITx86.InvalidatePair(i);
            }
        }

        private const int ExecutionStateSize = 90;

        private static void WriteUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        private static uint ReadUInt32(byte[] data, ref int offset)
        {
            uint value = (uint)(
                data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24));
            offset += 4;
            return value;
        }

        private static void WriteInt32(byte[] data, ref int offset, int value) =>
            WriteUInt32(data, ref offset, unchecked((uint)value));

        private static int ReadInt32(byte[] data, ref int offset) =>
            unchecked((int)ReadUInt32(data, ref offset));

        private static void WriteInt16(byte[] data, ref int offset, short value)
        {
            ushort raw = unchecked((ushort)value);
            data[offset++] = (byte)raw;
            data[offset++] = (byte)(raw >> 8);
        }

        private static short ReadInt16(byte[] data, ref int offset)
        {
            short value = unchecked((short)(data[offset] | (data[offset + 1] << 8)));
            offset += 2;
            return value;
        }

        private static void WriteSingle(byte[] data, ref int offset, float value) =>
            WriteUInt32(data, ref offset, BitConverter.SingleToUInt32Bits(value));

        private static float ReadSingle(byte[] data, ref int offset) =>
            BitConverter.UInt32BitsToSingle(ReadUInt32(data, ref offset));

        private static void WriteBool(byte[] data, ref int offset, bool value) =>
            data[offset++] = value ? (byte)1 : (byte)0;

        private static bool ReadBool(byte[] data, ref int offset) =>
            data[offset++] != 0;

        public byte[] DumpState()
        {
            int registerBytes = RAM.SIZE_CPU_REGISTERS_VU0;
            int codeBytes = RAM.VU0_CODE.Length * sizeof(uint);
            int dataBytes = RAM.VU0_DATA.Length * sizeof(uint);
            int cacheBytes = (VU_ICache.Length + 7) / 8;

            byte[] data = new byte[registerBytes + codeBytes + dataBytes + ExecutionStateSize + cacheBytes];
            int offset = 0;

            new Span<byte>(RAM.CPU_REGISTERS_VU0, registerBytes).CopyTo(data.AsSpan(offset));
            offset += registerBytes;

            Buffer.BlockCopy(RAM.VU0_CODE, 0, data, offset, codeBytes);
            offset += codeBytes;

            Buffer.BlockCopy(RAM.VU0_DATA, 0, data, offset, dataBytes);
            offset += dataBytes;

            WriteBool(data, ref offset, Running);
            WriteBool(data, ref offset, Stalled);
            WriteBool(data, ref offset, PendingQValid);
            WriteBool(data, ref offset, WaitForQ);
            WriteBool(data, ref offset, WaitForP);
            WriteBool(data, ref offset, BranchPending);
            WriteBool(data, ref offset, DelayBranchPending);
            WriteBool(data, ref offset, BranchDelaySlotActive);
            WriteBool(data, ref offset, EBitPending);
            WriteBool(data, ref offset, TBitPending);
            WriteBool(data, ref offset, DBitPending);
            WriteBool(data, ref offset, SuppressLowerVectorWrite);

            WriteInt32(data, ref offset, QBusyCycles);
            WriteInt32(data, ref offset, PBusyCycles);
            WriteInt32(data, ref offset, VIBackupCycles);
            WriteInt32(data, ref offset, VIRegNumber);
            WriteInt32(data, ref offset, CurrentInstructionPosition);

            WriteUInt32(data, ref offset, BranchTarget);
            WriteUInt32(data, ref offset, DelayBranchTarget);
            WriteUInt32(data, ref offset, BranchDelaySlotTarget);
            WriteUInt32(data, ref offset, PendingQStatus);

            WriteSingle(data, ref offset, PreviousQ);
            WriteSingle(data, ref offset, PendingQ);
            WriteSingle(data, ref offset, PreviousP);
            WriteInt16(data, ref offset, VIOldValue);

            WriteUInt32(data, ref offset, FmacPipeState.Stage0);
            WriteUInt32(data, ref offset, FmacPipeState.Stage1);
            WriteUInt32(data, ref offset, FmacPipeState.Stage2);
            WriteUInt32(data, ref offset, FmacPipeState.Stage3);
            WriteUInt32(data, ref offset, MacroPipeCount);
            WriteUInt32(data, ref offset, MacroPipeClockValid);
            WriteUInt32(data, ref offset, runState->Count);

            // Save which interpreted pairs were decoded. The decoded fields and
            // function pointers are recreated from the saved microcode on load.
            for (int i = 0; i < VU_ICache.Length; i++)
            {
                if (VU_ICache[i].Valid &&
                    VU_ICache[i].u64 == ((ulong)RAM.VU0_CODE[i * 2 + 1] << 32 | RAM.VU0_CODE[i * 2]))
                    data[offset + (i >> 3)] |= (byte)(1 << (i & 7));
            }

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int registerBytes = RAM.SIZE_CPU_REGISTERS_VU0;
            int codeBytes = RAM.VU0_CODE.Length * sizeof(uint);
            int dataBytes = RAM.VU0_DATA.Length * sizeof(uint);
            int offset = 0;

            stateData.AsSpan(offset, registerBytes).CopyTo(new Span<byte>(RAM.CPU_REGISTERS_VU0, registerBytes));
            offset += registerBytes;

            Buffer.BlockCopy(stateData, offset, RAM.VU0_CODE, 0, codeBytes);
            offset += codeBytes;

            Buffer.BlockCopy(stateData, offset, RAM.VU0_DATA, 0, dataBytes);
            offset += dataBytes;

            Running = ReadBool(stateData, ref offset);
            Stalled = ReadBool(stateData, ref offset);
            PendingQValid = ReadBool(stateData, ref offset);
            WaitForQ = ReadBool(stateData, ref offset);
            WaitForP = ReadBool(stateData, ref offset);
            BranchPending = ReadBool(stateData, ref offset);
            DelayBranchPending = ReadBool(stateData, ref offset);
            BranchDelaySlotActive = ReadBool(stateData, ref offset);
            EBitPending = ReadBool(stateData, ref offset);
            TBitPending = ReadBool(stateData, ref offset);
            DBitPending = ReadBool(stateData, ref offset);
            SuppressLowerVectorWrite = ReadBool(stateData, ref offset);

            QBusyCycles = ReadInt32(stateData, ref offset);
            PBusyCycles = ReadInt32(stateData, ref offset);
            VIBackupCycles = ReadInt32(stateData, ref offset);
            VIRegNumber = ReadInt32(stateData, ref offset);
            CurrentInstructionPosition = ReadInt32(stateData, ref offset);

            BranchTarget = ReadUInt32(stateData, ref offset);
            DelayBranchTarget = ReadUInt32(stateData, ref offset);
            BranchDelaySlotTarget = ReadUInt32(stateData, ref offset);
            PendingQStatus = ReadUInt32(stateData, ref offset);

            PreviousQ = ReadSingle(stateData, ref offset);
            PendingQ = ReadSingle(stateData, ref offset);
            PreviousP = ReadSingle(stateData, ref offset);
            VIOldValue = ReadInt16(stateData, ref offset);

            FmacPipeState.Stage0 = ReadUInt32(stateData, ref offset);
            FmacPipeState.Stage1 = ReadUInt32(stateData, ref offset);
            FmacPipeState.Stage2 = ReadUInt32(stateData, ref offset);
            FmacPipeState.Stage3 = ReadUInt32(stateData, ref offset);
            MacroPipeCount = ReadUInt32(stateData, ref offset);
            MacroPipeClockValid = ReadUInt32(stateData, ref offset);
            runState->Count = ReadUInt32(stateData, ref offset);

            int cacheBytes = (VU_ICache.Length + 7) / 8;
            bool hasCache = stateData.Length - offset == cacheBytes;

            // A save/load boundary is outside an active native invocation.
            runState->InRun = 0;
            runState->CyclesRan = 0;
            runState->CycleLimit = 0;
            runState->ExitReason = 0;
            // Nothing is known about the loaded registers: every fast entry verifies first.
            runState->SmartVfMaybeRaw = 0xFFFFFFFEu;
            runState->ParkRow = 0;
            runState->PendingWrites = 0;
            runState->PendingNext = 0;
            runState->PendingRelative = 0;

            // Restore interpreter cache contents with valid, current function
            // pointers. Older state files have no bitmap and decode on demand.
            for (int i = 0; i < VU_ICache.Length; i++)
            {
                if (hasCache && (stateData[offset + (i >> 3)] & (1 << (i & 7))) != 0)
                    VU_ICache[i] = DecodeCyclePair(i);
                else
                    VU_ICache[i].Valid = false;
            }

            // Native JIT entry addresses are process-local, never disk state.
            for (int i = 0; i < VU_CD_ICache.Length; i++)
            {
                VU_CD_ICache[i].Valid = false;
                VU0_JITx86.InvalidatePair(i);
            }
        }
    }
}
