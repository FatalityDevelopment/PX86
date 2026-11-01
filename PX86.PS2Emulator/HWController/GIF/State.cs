using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Threading;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Gif
    {
        private static void StateWriteUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        private static uint StateReadUInt32(byte[] data, ref int offset)
        {
            uint value =
                (uint)data[offset] |
                ((uint)data[offset + 1] << 8) |
                ((uint)data[offset + 2] << 16) |
                ((uint)data[offset + 3] << 24);

            offset += 4;
            return value;
        }

        private static void StateWriteInt32(byte[] data, ref int offset, int value)
        {
            StateWriteUInt32(data, ref offset, unchecked((uint)value));
        }

        private static int StateReadInt32(byte[] data, ref int offset)
        {
            return unchecked((int)StateReadUInt32(data, ref offset));
        }

        private static void StateWriteUInt64(byte[] data, ref int offset, ulong value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
            data[offset++] = (byte)(value >> 32);
            data[offset++] = (byte)(value >> 40);
            data[offset++] = (byte)(value >> 48);
            data[offset++] = (byte)(value >> 56);
        }

        private static ulong StateReadUInt64(byte[] data, ref int offset)
        {
            ulong value =
                data[offset] |
                ((ulong)data[offset + 1] << 8) |
                ((ulong)data[offset + 2] << 16) |
                ((ulong)data[offset + 3] << 24) |
                ((ulong)data[offset + 4] << 32) |
                ((ulong)data[offset + 5] << 40) |
                ((ulong)data[offset + 6] << 48) |
                ((ulong)data[offset + 7] << 56);

            offset += 8;
            return value;
        }

        private static void StateWriteBlob(byte[] data, ref int offset, byte[] blob)
        {
            StateWriteInt32(data, ref offset, blob.Length);
            Buffer.BlockCopy(blob, 0, data, offset, blob.Length);
            offset += blob.Length;
        }

        private static byte[] StateReadBlob(byte[] data, ref int offset)
        {
            int length = StateReadInt32(data, ref offset);
            byte[] blob = new byte[length];
            Buffer.BlockCopy(data, offset, blob, 0, length);
            offset += length;
            return blob;
        }

        public byte[] DumpState()
        {
            byte[] p1 = path1Queue.DumpState();
            byte[] p2 = path2Queue.DumpState();
            byte[] p3 = path3Queue.DumpState();

            byte[][] pathData = new byte[paths.Length][];

            int size = 125;
            size += 4 + p1.Length;
            size += 4 + p2.Length;
            size += 4 + p3.Length;

            for (int i = 0; i < paths.Length; i++)
            {
                pathData[i] = paths[i].DumpState();
                size += 4 + pathData[i].Length;
            }

            byte[] data = new byte[size];
            int offset = 0;

            StateWriteUInt32(data, ref offset, ctrl);
            StateWriteUInt32(data, ref offset, mode);

            for (int i = 0; i < 4; i++)
                StateWriteUInt32(data, ref offset, tag[i]);

            StateWriteUInt32(data, ref offset, cnt);
            StateWriteUInt32(data, ref offset, p3cnt);
            StateWriteUInt32(data, ref offset, p3tag);

            StateWriteInt32(data, ref offset, fifoQwc);
            StateWriteInt32(data, ref offset, pendingFifoQwc);

            data[offset++] = (byte)(stopped ? 1 : 0);
            data[offset++] = (byte)(path3MaskedByVif ? 1 : 0);
            data[offset++] = (byte)(path1Queued ? 1 : 0);
            data[offset++] = (byte)(path2Queued ? 1 : 0);
            data[offset++] = (byte)(path3Queued ? 1 : 0);
            data[offset++] = (byte)(signalStalled ? 1 : 0);
            data[offset++] = (byte)(path3FinishAfterDrain ? 1 : 0);
            data[offset++] = (byte)(vif1ResumePending ? 1 : 0);

            StateWriteInt32(data, ref offset, activePath);
            StateWriteUInt64(data, ref offset, gifEnqueueSeq);

            for (int i = 0; i < fifoWords.Length; i++)
                StateWriteUInt32(data, ref offset, fifoWords[i]);

            for (int i = 0; i < fifoByteMask.Length; i++)
                StateWriteUInt32(data, ref offset, fifoByteMask[i]);

            StateWriteBlob(data, ref offset, p1);
            StateWriteBlob(data, ref offset, p2);
            StateWriteBlob(data, ref offset, p3);

            for (int i = 0; i < pathData.Length; i++)
                StateWriteBlob(data, ref offset, pathData[i]);

            data[offset++] = (byte)(path3DrainWake ? 1 : 0);
            data[offset++] = (byte)(path2TransferEndPending ? 1 : 0);
            data[offset++] = (byte)(presentDmaResumeScheduled ? 1 : 0);
            data[offset++] = (byte)(signalSchedulerYieldPending ? 1 : 0);
            StateWriteUInt64(data, ref offset, unchecked((ulong)retiredTotal));
            StateWriteUInt64(data, ref offset, unchecked((ulong)presentMark));
            data[offset++] = (byte)(path3StatusPending ? 1 : 0);
            StateWriteUInt64(data, ref offset, path3StatusGeneration);
            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            ctrl = StateReadUInt32(stateData, ref offset);
            mode = StateReadUInt32(stateData, ref offset);

            for (int i = 0; i < 4; i++)
                tag[i] = StateReadUInt32(stateData, ref offset);

            cnt = StateReadUInt32(stateData, ref offset);
            p3cnt = StateReadUInt32(stateData, ref offset);
            p3tag = StateReadUInt32(stateData, ref offset);

            fifoQwc = StateReadInt32(stateData, ref offset);
            pendingFifoQwc = StateReadInt32(stateData, ref offset);

            stopped = stateData[offset++] != 0;
            path3MaskedByVif = stateData[offset++] != 0;
            path1Queued = stateData[offset++] != 0;
            path2Queued = stateData[offset++] != 0;
            path3Queued = stateData[offset++] != 0;
            signalStalled = stateData[offset++] != 0;
            path3FinishAfterDrain = stateData[offset++] != 0;
            vif1ResumePending = stateData[offset++] != 0;

            activePath = StateReadInt32(stateData, ref offset);
            gifEnqueueSeq = StateReadUInt64(stateData, ref offset);

            for (int i = 0; i < fifoWords.Length; i++)
                fifoWords[i] = StateReadUInt32(stateData, ref offset);

            for (int i = 0; i < fifoByteMask.Length; i++)
                fifoByteMask[i] = StateReadUInt32(stateData, ref offset);

            path1Queue.LoadState(StateReadBlob(stateData, ref offset));
            path2Queue.LoadState(StateReadBlob(stateData, ref offset));
            path3Queue.LoadState(StateReadBlob(stateData, ref offset));

            for (int i = 0; i < paths.Length; i++)
                paths[i].LoadState(StateReadBlob(stateData, ref offset));

            path3DrainWake = offset < stateData.Length && stateData[offset++] != 0;
            path2TransferEndPending = offset < stateData.Length && stateData[offset++] != 0;
            presentDmaResumeScheduled = stateData[offset++] != 0;
            signalSchedulerYieldPending = stateData[offset++] != 0;
            retiredTotal = unchecked((long)StateReadUInt64(stateData, ref offset));
            presentMark = unchecked((long)StateReadUInt64(stateData, ref offset));
            path3StatusPending = offset < stateData.Length && stateData[offset++] != 0;
            path3StatusGeneration = offset + 8 <= stateData.Length
                ? StateReadUInt64(stateData, ref offset) : path3StatusGeneration + 1;

            // Host-transient execution guards/batching state must not survive a snapshot.
            inlineDrainInProgress = false;
            statCommitBatchDepth = 0;
            statCommitPending = false;
            Interlocked.Exchange(ref runState->PendingPath1Publications, 0);
            Interlocked.Exchange(ref pendingPresentCommand, 0);

            // Rebuild the derived register publication/cache state from the restored
            // authoritative GIF state instead of serializing host-side mirrors.
            uint rebuiltStat = BuildStat();
            committedStat = ~rebuiltStat;
            committedCtrl = ~ctrl;
            committedMode = ~mode;
            for (int i = 0; i < 4; i++)
                committedTag[i] = ~tag[i];
            committedCnt = ~cnt;
            committedP3cnt = ~p3cnt;
            committedP3tag = ~p3tag;

            CommitStat();
        }
    }
}
