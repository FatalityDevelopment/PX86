using PX86;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.VU.VU1
{
    public unsafe partial class VU1
    {
        public void Reset()
        {
            // VU1 may own a live native worker. Quiesce it before touching any
            // register or micro memory shared with the JIT/GIF.
            StopVuThread();
            StopCount = 0;
            StopCountValid = false;

            ulong stagingBase = runState->XgkickStagingBase;
            ulong gifAdmission = runState->GifCanAcceptPath1;
            ulong smartV2Table = runState->SmartV2Table;

            Array.Clear(RAM.CPU_REGISTERS_VU1);
            Array.Clear(RAM.VU1_CODE);
            Array.Clear(RAM.VU1_DATA);
            Array.Clear(xgkickStaging);
            System.Runtime.InteropServices.NativeMemory.Clear(runState, (nuint)sizeof(RuntimeState));

            // These are process-lifetime native entry/data addresses, not guest state.
            runState->XgkickStagingBase = stagingBase;
            runState->GifCanAcceptPath1 = gifAdmission;
            runState->SmartV2Table = smartV2Table;
            FlushRegisters();
            CurrentInstructionPosition = 0;
            FConvert = default;
            PX86.PS2Emulator.EE.EE ee = Cpu;
            runState->Count = ee != null ? ee.CPr[9] : 0u;
            vuThreadCount = 0;
            vuThreadGifBlocked = false;
            vuThreadStopPending = false;
            for (int i = 0; i < VU_ICache.Length; i++)
                VU_ICache[i].Valid = false;

            for (int i = 0; i < VU_CD_ICache.Length; i++)
            {
                VU_CD_ICache[i].Valid = false;
                VU1_JITx86.InvalidatePair(i);
            }
        }

        // 166 + StopCount (4) + StopCountValid (1).
        private const int ExecutionStateSize = 171;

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

        private static void WriteInt64(byte[] data, ref int offset, long value)
        {
            ulong raw = unchecked((ulong)value);
            WriteUInt32(data, ref offset, (uint)raw);
            WriteUInt32(data, ref offset, (uint)(raw >> 32));
        }

        private static long ReadInt64(byte[] data, ref int offset)
        {
            ulong lo = ReadUInt32(data, ref offset);
            ulong hi = ReadUInt32(data, ref offset);
            return unchecked((long)(lo | (hi << 32)));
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
            int registerBytes = RAM.CPU_REGISTERS_VU1.Length * sizeof(uint);
            int codeBytes = RAM.VU1_CODE.Length * sizeof(uint);
            int dataBytes = RAM.VU1_DATA.Length * sizeof(uint);
            int stagingBytes = xgkickStagingQwords * 16;
            int cacheBytes = (VU_ICache.Length + 7) / 8;

            byte[] data = new byte[
                registerBytes
                + codeBytes
                + dataBytes
                + ExecutionStateSize
                + stagingBytes
                + cacheBytes];

            int offset = 0;

            Buffer.BlockCopy(RAM.CPU_REGISTERS_VU1, 0, data, offset, registerBytes);
            offset += registerBytes;

            Buffer.BlockCopy(RAM.VU1_CODE, 0, data, offset, codeBytes);
            offset += codeBytes;

            Buffer.BlockCopy(RAM.VU1_DATA, 0, data, offset, dataBytes);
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
            WriteInt32(data, ref offset, runState->SmartRequestedStallLeft);

            WriteUInt32(data, ref offset, BranchTarget);
            WriteUInt32(data, ref offset, DelayBranchTarget);
            WriteUInt32(data, ref offset, BranchDelaySlotTarget);
            WriteUInt32(data, ref offset, PendingQStatus);

            WriteSingle(data, ref offset, PreviousQ);
            WriteSingle(data, ref offset, PendingQ);
            WriteSingle(data, ref offset, PreviousP);
            WriteInt16(data, ref offset, VIOldValue);

            WriteUInt32(data, ref offset, CommittedMac);
            WriteUInt32(data, ref offset, CommittedStatus);
            WriteUInt32(data, ref offset, CommittedClip);
            WriteInt64(data, ref offset, CommittedFlagReady);
            WriteInt64(data, ref offset, CommittedClipReady);

            WriteBool(data, ref offset, xgkickEnabled);
            WriteBool(data, ref offset, xgkickEndPacket);
            WriteBool(data, ref offset, xgkickCountPending);
            WriteUInt32(data, ref offset, xgkickQwordAddress);
            WriteInt32(data, ref offset, xgkickQwordsRemaining);
            WriteInt32(data, ref offset, xgkickCycleCredit);
            WriteUInt32(data, ref offset, runState->XgkickRequestAddress);
            WriteInt32(data, ref offset, runState->XgkickRequestPending);
            WriteInt32(data, ref offset, runState->XgkickDrainDue);
            WriteInt32(data, ref offset, xgkickStagingQwords);
            WriteUInt32(data, ref offset, runState->Count);
            for (int i = 0; i < 8; i++)
                WriteUInt32(data, ref offset, (&runState->FlagLatch)[i]);
            WriteUInt32(data, ref offset, vuThreadCount);
            WriteBool(data, ref offset, vuThreadStopPending);
            // The cycle the last program stopped at, for VIF to launch the next from.
            WriteUInt32(data, ref offset, StopCount);
            WriteBool(data, ref offset, StopCountValid);

            if (stagingBytes != 0)
                Buffer.BlockCopy(xgkickStaging, 0, data, offset, stagingBytes);
            offset += stagingBytes;

            // Preserve decoded interpreter cache coverage, not host function
            // pointer addresses. Load regenerates the entries from microcode.
            for (int i = 0; i < VU_ICache.Length; i++)
            {
                if (VU_ICache[i].Valid &&
                    VU_ICache[i].u64 == ((ulong)RAM.VU1_CODE[i * 2 + 1] << 32 | RAM.VU1_CODE[i * 2]))
                    data[offset + (i >> 3)] |= (byte)(1 << (i & 7));
            }

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            // The full-machine state coordinator parks an existing worker first.

            int registerBytes = RAM.CPU_REGISTERS_VU1.Length * sizeof(uint);
            int codeBytes = RAM.VU1_CODE.Length * sizeof(uint);
            int dataBytes = RAM.VU1_DATA.Length * sizeof(uint);
            int offset = 0;

            Buffer.BlockCopy(stateData, offset, RAM.CPU_REGISTERS_VU1, 0, registerBytes);
            offset += registerBytes;

            Buffer.BlockCopy(stateData, offset, RAM.VU1_CODE, 0, codeBytes);
            offset += codeBytes;

            Buffer.BlockCopy(stateData, offset, RAM.VU1_DATA, 0, dataBytes);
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
            runState->SmartRequestedStallLeft = ReadInt32(stateData, ref offset);

            BranchTarget = ReadUInt32(stateData, ref offset);
            DelayBranchTarget = ReadUInt32(stateData, ref offset);
            BranchDelaySlotTarget = ReadUInt32(stateData, ref offset);
            PendingQStatus = ReadUInt32(stateData, ref offset);

            PreviousQ = ReadSingle(stateData, ref offset);
            PendingQ = ReadSingle(stateData, ref offset);
            PreviousP = ReadSingle(stateData, ref offset);
            VIOldValue = ReadInt16(stateData, ref offset);

            CommittedMac = ReadUInt32(stateData, ref offset);
            CommittedStatus = ReadUInt32(stateData, ref offset);
            CommittedClip = ReadUInt32(stateData, ref offset);
            CommittedFlagReady = ReadInt64(stateData, ref offset);
            CommittedClipReady = ReadInt64(stateData, ref offset);

            xgkickEnabled = ReadBool(stateData, ref offset);
            xgkickEndPacket = ReadBool(stateData, ref offset);
            xgkickCountPending = ReadBool(stateData, ref offset);
            xgkickQwordAddress = ReadUInt32(stateData, ref offset);
            xgkickQwordsRemaining = ReadInt32(stateData, ref offset);
            xgkickCycleCredit = ReadInt32(stateData, ref offset);
            runState->XgkickRequestAddress = ReadUInt32(stateData, ref offset);
            runState->XgkickRequestPending = ReadInt32(stateData, ref offset);
            runState->XgkickDrainDue = ReadInt32(stateData, ref offset);
            xgkickStagingQwords = ReadInt32(stateData, ref offset);
            runState->Count = ReadUInt32(stateData, ref offset);
            for (int i = 0; i < 8; i++)
                (&runState->FlagLatch)[i] = ReadUInt32(stateData, ref offset);
            vuThreadCount = ReadUInt32(stateData, ref offset);
            vuThreadStopPending = ReadBool(stateData, ref offset);
            StopCount = ReadUInt32(stateData, ref offset);
            StopCountValid = ReadBool(stateData, ref offset);

            int stagingBytes = xgkickStagingQwords * 16;
            if (stagingBytes != 0)
                Buffer.BlockCopy(stateData, offset, xgkickStaging, 0, stagingBytes);
            offset += stagingBytes;

            int cacheBytes = (VU_ICache.Length + 7) / 8;
            bool hasCache = stateData.Length - offset == cacheBytes;

            // A save/load boundary is outside an active native invocation.
            runState->InRun = 0;
            runState->CyclesRan = 0;
            runState->CycleLimit = 0;
            runState->ExitReason = 0;
            runState->SmartResume = 0;
            runState->SmartCarryOn = 0;
            runState->SmartCacheMap = 0;

            // Restore interpreter cache with current process function pointers.
            // Older states omit the bitmap and decode on demand.
            for (int i = 0; i < VU_ICache.Length; i++)
            {
                if (hasCache && (stateData[offset + (i >> 3)] & (1 << (i & 7))) != 0)
                    VU_ICache[i] = DecodeCyclePair(i);
                else
                    VU_ICache[i].Valid = false;
            }

            // Native JIT addresses cannot be persisted across emulator sessions.
            for (int i = 0; i < VU_CD_ICache.Length; i++)
            {
                VU_CD_ICache[i].Valid = false;
                VU1_JITx86.InvalidatePair(i);
            }
        }
    }
}
