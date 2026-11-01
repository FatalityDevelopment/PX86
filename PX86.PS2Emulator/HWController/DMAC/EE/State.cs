using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Dmac
    {
        private const uint SaveSpanStart = 0x8000u;
        private const uint SaveSpanEnd = 0xE060u; // exclusive; STADR is in the state extension below
        private static readonly uint[] EnableRegOffsets = { 0xF520u, 0xF590u };
        private const int SavedRequestSize = 52;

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
            WriteUInt32(data, ref offset, request.Qwc);
            WriteUInt32(data, ref offset, request.Chcr);
            WriteUInt32(data, ref offset, request.Tadr);
            WriteUInt32(data, ref offset, request.Sadr);
            data[offset++] = (byte)(request.Started ? 1 : 0);
            data[offset++] = (byte)(request.ForceCompleteOnly ? 1 : 0);
            data[offset++] = (byte)(request.CompletionScheduled ? 1 : 0);
            data[offset++] = (byte)(request.DeviceArmed ? 1 : 0);
            data[offset++] = (byte)(request.ChainTerminalAfterPayload ? 1 : 0);
            data[offset++] = (byte)(request.VifChainResume ? 1 : 0);
            data[offset++] = (byte)(request.VifChainMfifoResume ? 1 : 0);
            data[offset++] = (byte)(request.VifChainSkipTte ? 1 : 0);
            data[offset++] = (byte)(request.VifChainPlainPayloadResume ? 1 : 0);
            data[offset++] = (byte)(request.VifChainPayloadResume ? 1 : 0);
            data[offset++] = (byte)(request.VifChainDone ? 1 : 0);
            data[offset++] = (byte)(request.VifChainResumeScheduled ? 1 : 0);
            WriteUInt32(data, ref offset, request.VifChainChcr);
            WriteUInt32(data, ref offset, request.VifChainTagAddr);
        }

        private DmaRequest ReadRequest(byte[] data, ref int offset)
        {
            DmaRequest request = RentRequest();
            request.Sequence = ReadUInt64(data, ref offset);
            request.Channel = ReadInt32(data, ref offset);
            request.Madr = ReadUInt32(data, ref offset);
            request.Qwc = ReadUInt32(data, ref offset);
            request.Chcr = ReadUInt32(data, ref offset);
            request.Tadr = ReadUInt32(data, ref offset);
            request.Sadr = ReadUInt32(data, ref offset);
            request.Started = data[offset++] != 0;
            request.ForceCompleteOnly = data[offset++] != 0;
            request.CompletionScheduled = data[offset++] != 0;
            request.DeviceArmed = data[offset++] != 0;
            request.ChainTerminalAfterPayload = data[offset++] != 0;
            request.HandlerExecuting = false;
            request.VifChainResume = data[offset++] != 0;
            request.VifChainMfifoResume = data[offset++] != 0;
            request.VifChainSkipTte = data[offset++] != 0;
            request.VifChainPlainPayloadResume = data[offset++] != 0;
            request.VifChainPayloadResume = data[offset++] != 0;
            request.VifChainDone = data[offset++] != 0;
            request.VifChainResumeScheduled = data[offset++] != 0;
            request.VifChainChcr = ReadUInt32(data, ref offset);
            request.VifChainTagAddr = ReadUInt32(data, ref offset);
            return request;
        }

        private void ClearRequestsForStateLoad()
        {
            for (int channel = 0; channel < 10; channel++)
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
            int spanWords = (int)((SaveSpanEnd - SaveSpanStart) >> 2);
            int startWord = (int)(SaveSpanStart >> 2);

            int size =
                (spanWords * 4)
                + (EnableRegOffsets.Length * 4)
                + 32
                + (10 * 8)
                + 10
                + (10 * 4)
                + 10
                + (10 * 9)
                + 10
                + 2
                + 5;

            for (int channel = 0; channel < 10; channel++)
            {
                size += 1;
                if (activeRequests[channel] != null)
                    size += SavedRequestSize;

                size += 4 + (pending[channel].Count * SavedRequestSize);
            }

            byte[] data = new byte[size];
            int offset = 0;

            for (int i = 0; i < spanWords; i++)
                WriteUInt32(data, ref offset, RAM.HW_REGS[startWord + i]);

            for (int i = 0; i < EnableRegOffsets.Length; i++)
                WriteUInt32(data, ref offset, RAM.HW_REGS[EnableRegOffsets[i] >> 2]);

            WriteUInt32(data, ref offset, activePumpMask);
            WriteUInt32(data, ref offset, pendingStartMask);
            WriteInt32(data, ref offset, mfifoDrainChannel);
            WriteInt32(data, ref offset, stallControl);
            WriteInt32(data, ref offset, stallDrain);
            WriteUInt32(data, ref offset, enable);
            WriteUInt64(data, ref offset, nextSequence);

            for (int i = 0; i < 10; i++)
                WriteUInt64(data, ref offset, dmaByteCredit[i]);

            for (int i = 0; i < 10; i++)
                data[offset++] = (byte)(scheduledCompletion[i] ? 1 : 0);

            for (int i = 0; i < 10; i++)
                WriteInt32(data, ref offset, completionDelay[i]);

            for (int i = 0; i < 10; i++)
                data[offset++] = (byte)(dmaActive[i] ? 1 : 0);

            for (int i = 0; i < 10; i++)
            {
                data[offset++] = (byte)(terminalResumeRetired[i] ? 1 : 0);
                WriteUInt32(data, ref offset, terminalResumeChcr[i]);
                WriteUInt32(data, ref offset, terminalResumeTadr[i]);
            }

            for (int i = 0; i < 10; i++)
                data[offset++] = (byte)(atomicResumeScheduled[i] ? 1 : 0);

            data[offset++] = (byte)(ipu3ResumeScheduled ? 1 : 0);
            data[offset++] = (byte)(ipu4ResumeScheduled ? 1 : 0);

            for (int channel = 0; channel < 10; channel++)
            {
                DmaRequest active = activeRequests[channel];
                data[offset++] = (byte)(active != null ? 1 : 0);
                if (active != null)
                    WriteRequest(data, ref offset, active);

                WriteInt32(data, ref offset, pending[channel].Count);
                foreach (DmaRequest request in pending[channel])
                    WriteRequest(data, ref offset, request);
            }

            WriteUInt32(data, ref offset, RAM.HW_REGS[0xE060 >> 2]);
            data[offset++] = (byte)(gifDrainWait ? 1 : 0);
            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int spanWords = (int)((SaveSpanEnd - SaveSpanStart) >> 2);
            int startWord = (int)(SaveSpanStart >> 2);
            int offset = 0;

            ClearRequestsForStateLoad();

            for (int i = 0; i < spanWords; i++)
                RAM.HW_REGS[startWord + i] = ReadUInt32(stateData, ref offset);

            for (int i = 0; i < EnableRegOffsets.Length; i++)
                RAM.HW_REGS[EnableRegOffsets[i] >> 2] = ReadUInt32(stateData, ref offset);

            activePumpMask = ReadUInt32(stateData, ref offset);
            pendingStartMask = ReadUInt32(stateData, ref offset);
            mfifoDrainChannel = ReadInt32(stateData, ref offset);
            stallControl = ReadInt32(stateData, ref offset);
            stallDrain = ReadInt32(stateData, ref offset);
            enable = ReadUInt32(stateData, ref offset);
            nextSequence = ReadUInt64(stateData, ref offset);

            for (int i = 0; i < 10; i++)
                dmaByteCredit[i] = ReadUInt64(stateData, ref offset);

            for (int i = 0; i < 10; i++)
                scheduledCompletion[i] = stateData[offset++] != 0;

            for (int i = 0; i < 10; i++)
                completionDelay[i] = ReadInt32(stateData, ref offset);

            for (int i = 0; i < 10; i++)
                dmaActive[i] = stateData[offset++] != 0;

            for (int i = 0; i < 10; i++)
            {
                terminalResumeRetired[i] = stateData[offset++] != 0;
                terminalResumeChcr[i] = ReadUInt32(stateData, ref offset);
                terminalResumeTadr[i] = ReadUInt32(stateData, ref offset);
            }

            for (int i = 0; i < 10; i++)
                atomicResumeScheduled[i] = stateData[offset++] != 0;

            ipu3ResumeScheduled = stateData[offset++] != 0;
            ipu4ResumeScheduled = stateData[offset++] != 0;
            ipuPumpActive = false;
            ipuPumpWant3 = false;
            ipuPumpWant4 = false;

            for (int channel = 0; channel < 10; channel++)
            {
                if (stateData[offset++] != 0)
                    activeRequests[channel] = ReadRequest(stateData, ref offset);

                int pendingCount = ReadInt32(stateData, ref offset);
                for (int i = 0; i < pendingCount; i++)
                    pending[channel].Enqueue(ReadRequest(stateData, ref offset));
            }

            // Older snapshots did not contain these fields; never inherit the live machine's values.
            RAM.HW_REGS[0xE060 >> 2] = stateData.Length - offset >= 5 ? ReadUInt32(stateData, ref offset) : 0;
            gifDrainWait = offset < stateData.Length && stateData[offset++] != 0;

            // The scheduler restores the original callbacks and deadlines after all devices.
        }
    }
}
