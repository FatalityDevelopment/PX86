using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController
{
    internal partial class Sio2
    {
        private const int StateRegisterWordCount = ((int)ISTAT >> 2) + 1;

        internal void FlushDirectoryWritesForStateLoad()
        {
            foreach (var card in memoryCards) card.FlushDirectoryChanges();
        }

        private static void StateWriteInt32(byte[] data, ref int offset, int value) =>
            StateWriteUInt32(data, ref offset, unchecked((uint)value));

        private static int StateReadInt32(byte[] data, ref int offset) =>
            unchecked((int)StateReadUInt32(data, ref offset));

        private static void StateWriteUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        private static uint StateReadUInt32(byte[] data, ref int offset)
        {
            uint value = (uint)(data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24));
            offset += 4;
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
            byte[] fifoInData = fifoIn.ToArray();
            byte[] fifoOutData = fifoOut.DumpState();
            byte[] commandScratchData = commandScratch.ToArray();

            byte[][] controllerData = new byte[8][];
            for (int p = 0; p < 2; p++)
                for (int s = 0; s < 4; s++)
                    controllerData[(p * 4) + s] = controllers[p, s].DumpState();

            byte[] multitapData = multitap.DumpState();

            byte[][] memoryCardData = new byte[8][];
            for (int p = 0; p < 2; p++)
                for (int s = 0; s < 4; s++)
                    memoryCardData[(p * 4) + s] = memoryCards[p, s].DumpState();

            int total =
                4 + fifoInData.Length
                + 4 + fifoOutData.Length
                + 4 + dma11InputScratch.Length
                + 4 + commandScratchData.Length
                + 80 + 8 * 9
                + 4 + multitapData.Length
                + (StateRegisterWordCount * 4);

            for (int i = 0; i < 8; i++)
                total += 4 + controllerData[i].Length;
            for (int i = 0; i < 8; i++)
                total += 4 + memoryCardData[i].Length;

            byte[] data = new byte[total];
            int offset = 0;

            StateWriteBlob(data, ref offset, fifoInData);
            StateWriteBlob(data, ref offset, fifoOutData);
            StateWriteBlob(data, ref offset, dma11InputScratch);
            StateWriteBlob(data, ref offset, commandScratchData);

            StateWriteInt32(data, ref offset, queuePosition);
            data[offset++] = (byte)(queueRead ? 1 : 0);
            data[offset++] = (byte)(queueComplete ? 1 : 0);
            StateWriteInt32(data, ref offset, commandLength);
            StateWriteInt32(data, ref offset, dmaBlockSize);
            StateWriteInt32(data, ref offset, port);

            data[offset++] = (byte)(dma12Pending ? 1 : 0);
            StateWriteUInt32(data, ref offset, dma12Madr);
            StateWriteUInt32(data, ref offset, dma12Bcr);
            StateWriteUInt32(data, ref offset, dma12Chcr);
            StateWriteInt32(data, ref offset, dma12CompletionDelay);

            data[offset++] = (byte)(dma11Streaming ? 1 : 0);
            StateWriteUInt32(data, ref offset, dma11StreamingBlockBytes);

            for (int i = 0; i < 4; i++)
                StateWriteUInt32(data, ref offset, portCtrl0[i]);
            for (int i = 0; i < 4; i++)
                StateWriteUInt32(data, ref offset, portCtrl1[i]);

            StateWriteUInt32(data, ref offset, dataIn);
            StateWriteUInt32(data, ref offset, dataOut);

            for (int i = 0; i < 8; i++)
                StateWriteBlob(data, ref offset, controllerData[i]);

            StateWriteBlob(data, ref offset, multitapData);

            for (int i = 0; i < 8; i++)
                StateWriteBlob(data, ref offset, memoryCardData[i]);

            // SIO2 owns the complete 0x00..0x80 register window.  Save the backing
            // directly; it is not part of the IOP core's architectural state.
            for (int i = 0; i < StateRegisterWordCount; i++)
                StateWriteUInt32(data, ref offset, Reg((uint)(i << 2)));

            for (int i = 0; i < 8; i++)
            {
                StateWriteUInt32(data, ref offset, (uint)memoryCardLastWriteTick[i]);
                StateWriteUInt32(data, ref offset, (uint)(memoryCardLastWriteTick[i] >> 32));
                data[offset++] = (byte)(memoryCardFlushScheduled[i] ? 1 : 0);
            }

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            byte[] fifoInData = StateReadBlob(stateData, ref offset);
            fifoIn.Clear();
            for (int i = 0; i < fifoInData.Length; i++)
                fifoIn.Enqueue(fifoInData[i]);

            fifoOut.LoadState(StateReadBlob(stateData, ref offset));

            dma11InputScratch = StateReadBlob(stateData, ref offset);

            byte[] commandScratchData = StateReadBlob(stateData, ref offset);
            commandScratch.Clear();
            for (int i = 0; i < commandScratchData.Length; i++)
                commandScratch.Enqueue(commandScratchData[i]);

            queuePosition = StateReadInt32(stateData, ref offset);
            queueRead = stateData[offset++] != 0;
            queueComplete = stateData[offset++] != 0;
            commandLength = StateReadInt32(stateData, ref offset);
            dmaBlockSize = StateReadInt32(stateData, ref offset);
            port = StateReadInt32(stateData, ref offset);

            dma12Pending = stateData[offset++] != 0;
            dma12Madr = StateReadUInt32(stateData, ref offset);
            dma12Bcr = StateReadUInt32(stateData, ref offset);
            dma12Chcr = StateReadUInt32(stateData, ref offset);
            dma12CompletionDelay = StateReadInt32(stateData, ref offset);

            dma11Streaming = stateData[offset++] != 0;
            dma11StreamingBlockBytes = StateReadUInt32(stateData, ref offset);

            for (int i = 0; i < 4; i++)
                portCtrl0[i] = StateReadUInt32(stateData, ref offset);
            for (int i = 0; i < 4; i++)
                portCtrl1[i] = StateReadUInt32(stateData, ref offset);

            dataIn = StateReadUInt32(stateData, ref offset);
            dataOut = StateReadUInt32(stateData, ref offset);

            for (int p = 0; p < 2; p++)
                for (int s = 0; s < 4; s++)
                    controllers[p, s].LoadState(StateReadBlob(stateData, ref offset));

            multitap.LoadState(StateReadBlob(stateData, ref offset));

            for (int p = 0; p < 2; p++)
                for (int s = 0; s < 4; s++)
                    memoryCards[p, s].LoadState(StateReadBlob(stateData, ref offset));

            // Restore this module's register backing directly.  Do not route through
            // WriteRegister32/SetCtrl/WriteIstat: those paths intentionally trigger
            // SIO2/INTC behavior and a state load must not execute another module.
            for (int i = 0; i < StateRegisterWordCount; i++)
                Reg((uint)(i << 2)) = StateReadUInt32(stateData, ref offset);            for (int i = 0; i < 8; i++)
            {
                ulong lo = StateReadUInt32(stateData, ref offset);
                memoryCardLastWriteTick[i] = lo | ((ulong)StateReadUInt32(stateData, ref offset) << 32);
                memoryCardFlushScheduled[i] = stateData[offset++] != 0;
            }
        }
    }
}
