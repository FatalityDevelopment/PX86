using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Dmac_IOP
    {


        private const uint SaveSpan1Start = 0x080u, SaveSpan1End = 0x100u; // exclusive
        private const uint SaveSpan2Start = 0x500u, SaveSpan2End = 0x584u; // exclusive
        private const int SavedRequestSize = 40;

        private static void WriteUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        private static uint ReadUInt32(byte[] data, ref int offset)
        {
            uint value = (uint)(data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24));
            offset += 4;
            return value;
        }

        private static void WriteInt32(byte[] data, ref int offset, int value)
        {
            WriteUInt32(data, ref offset, unchecked((uint)value));
        }

        private static int ReadInt32(byte[] data, ref int offset)
        {
            return unchecked((int)ReadUInt32(data, ref offset));
        }

        private static void WriteUInt64(byte[] data, ref int offset, ulong value)
        {
            WriteUInt32(data, ref offset, (uint)value);
            WriteUInt32(data, ref offset, (uint)(value >> 32));
        }

        private static ulong ReadUInt64(byte[] data, ref int offset)
        {
            ulong lo = ReadUInt32(data, ref offset);
            ulong hi = ReadUInt32(data, ref offset);
            return lo | (hi << 32);
        }

        private static void WriteRequest(byte[] data, ref int offset, DmaRequest request)
        {
            WriteUInt64(data, ref offset, request.Sequence);
            WriteInt32(data, ref offset, request.Channel);
            WriteUInt32(data, ref offset, request.Madr);
            WriteUInt32(data, ref offset, request.Bcr);
            WriteUInt32(data, ref offset, request.Chcr);
            WriteUInt32(data, ref offset, request.Tadr);
            data[offset++] = (byte)(request.Started ? 1 : 0);
            data[offset++] = (byte)(request.ForceCompleteOnly ? 1 : 0);
            data[offset++] = (byte)(request.CompletionScheduled ? 1 : 0);
            data[offset++] = (byte)(request.DeviceArmed ? 1 : 0);
            WriteUInt64(data, ref offset, request.RemainingBytes);
        }

        private DmaRequest ReadRequest(byte[] data, ref int offset)
        {
            DmaRequest request = RentRequest();
            request.Sequence = ReadUInt64(data, ref offset);
            request.Channel = ReadInt32(data, ref offset);
            request.Madr = ReadUInt32(data, ref offset);
            request.Bcr = ReadUInt32(data, ref offset);
            request.Chcr = ReadUInt32(data, ref offset);
            request.Tadr = ReadUInt32(data, ref offset);
            request.Started = data[offset++] != 0;
            request.ForceCompleteOnly = data[offset++] != 0;
            request.CompletionScheduled = data[offset++] != 0;
            request.DeviceArmed = data[offset++] != 0;
            request.RemainingBytes = ReadUInt64(data, ref offset);
            return request;
        }

        private void ClearRequestsForStateLoad()
        {
            for (int channel = 0; channel < 13; channel++)
            {
                if (activeRequests[channel] != null)
                {
                    ReturnRequest(activeRequests[channel]);
                    activeRequests[channel] = null;
                }

                while (pending[channel].Count != 0)
                    ReturnRequest(pending[channel].Dequeue());
            }
        }

        public byte[] DumpState()
        {
            int span1Words = (int)((SaveSpan1End - SaveSpan1Start) >> 2);
            int span1StartWord = (int)(SaveSpan1Start >> 2);
            int span2Words = (int)((SaveSpan2End - SaveSpan2Start) >> 2);
            int span2StartWord = (int)(SaveSpan2Start >> 2);

            int size =
                (span1Words * 4)
                + (span2Words * 4)
                + 29
                + (13 * 8)
                + 13
                + (13 * 4)
                + 13
                + (13 * 4)
                + 13;

            for (int channel = 0; channel < 13; channel++)
            {
                size += 1;
                if (activeRequests[channel] != null)
                    size += SavedRequestSize;

                size += 4 + (pending[channel].Count * SavedRequestSize);
            }

            byte[] data = new byte[size];
            int offset = 0;

            for (int i = 0; i < span1Words; i++)
                WriteUInt32(data, ref offset, RAM.IOP_HW_REGS[span1StartWord + i]);

            for (int i = 0; i < span2Words; i++)
                WriteUInt32(data, ref offset, RAM.IOP_HW_REGS[span2StartWord + i]);

            WriteUInt32(data, ref offset, dmacEnable);
            WriteUInt32(data, ref offset, dmacInten);
            data[offset++] = (byte)(cdvdDmaActive ? 1 : 0);
            WriteUInt32(data, ref offset, cdvdDmaMadr);
            WriteUInt32(data, ref offset, activePumpMask);
            WriteUInt32(data, ref offset, pendingStartMask);
            WriteUInt64(data, ref offset, nextSequence);

            for (int i = 0; i < 13; i++)
                WriteUInt64(data, ref offset, dmaByteCredit[i]);

            for (int i = 0; i < 13; i++)
                data[offset++] = (byte)(completeInstant[i] ? 1 : 0);

            for (int i = 0; i < 13; i++)
                WriteInt32(data, ref offset, completeDelay[i]);

            for (int i = 0; i < 13; i++)
                data[offset++] = (byte)(dmaActive[i] ? 1 : 0);

            for (int i = 0; i < 13; i++)
                WriteUInt32(data, ref offset, dmaGeneration[i]);

            for (int i = 0; i < 13; i++)
                data[offset++] = (byte)(atomicResumeScheduled[i] ? 1 : 0);

            for (int channel = 0; channel < 13; channel++)
            {
                DmaRequest active = activeRequests[channel];
                data[offset++] = (byte)(active != null ? 1 : 0);
                if (active != null)
                    WriteRequest(data, ref offset, active);

                WriteInt32(data, ref offset, pending[channel].Count);
                foreach (DmaRequest request in pending[channel])
                    WriteRequest(data, ref offset, request);
            }

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int span1Words = (int)((SaveSpan1End - SaveSpan1Start) >> 2);
            int span1StartWord = (int)(SaveSpan1Start >> 2);
            int span2Words = (int)((SaveSpan2End - SaveSpan2Start) >> 2);
            int span2StartWord = (int)(SaveSpan2Start >> 2);
            int offset = 0;

            ClearRequestsForStateLoad();

            for (int i = 0; i < span1Words; i++)
                RAM.IOP_HW_REGS[span1StartWord + i] = ReadUInt32(stateData, ref offset);

            for (int i = 0; i < span2Words; i++)
                RAM.IOP_HW_REGS[span2StartWord + i] = ReadUInt32(stateData, ref offset);

            dmacEnable = ReadUInt32(stateData, ref offset);
            dmacInten = ReadUInt32(stateData, ref offset);
            cdvdDmaActive = stateData[offset++] != 0;
            cdvdDmaMadr = ReadUInt32(stateData, ref offset);
            activePumpMask = ReadUInt32(stateData, ref offset);
            pendingStartMask = ReadUInt32(stateData, ref offset);
            nextSequence = ReadUInt64(stateData, ref offset);

            for (int i = 0; i < 13; i++)
                dmaByteCredit[i] = ReadUInt64(stateData, ref offset);

            for (int i = 0; i < 13; i++)
                completeInstant[i] = stateData[offset++] != 0;

            for (int i = 0; i < 13; i++)
                completeDelay[i] = ReadInt32(stateData, ref offset);

            for (int i = 0; i < 13; i++)
                dmaActive[i] = stateData[offset++] != 0;

            for (int i = 0; i < 13; i++)
                dmaGeneration[i] = ReadUInt32(stateData, ref offset);

            for (int i = 0; i < 13; i++)
                atomicResumeScheduled[i] = stateData[offset++] != 0;

            for (int channel = 0; channel < 13; channel++)
            {
                if (stateData[offset++] != 0)
                    activeRequests[channel] = ReadRequest(stateData, ref offset);

                int pendingCount = ReadInt32(stateData, ref offset);
                for (int i = 0; i < pendingCount; i++)
                    pending[channel].Enqueue(ReadRequest(stateData, ref offset));
            }

            // The scheduler restores the original callback and deadline after all devices.
        }
    }
}
