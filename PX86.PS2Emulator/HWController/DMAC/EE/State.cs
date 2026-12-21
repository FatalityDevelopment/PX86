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

        // A legacy save's request, into its channel's block.
        private static DmaRequest ReadLegacyRequest(byte[] data, ref int offset)
        {
            ulong sequence = ReadUInt64(data, ref offset);
            int channel = ReadInt32(data, ref offset);
            DmaRequest request = TakeBlock(channel);
            request.Sequence = sequence;
            request.Channel = channel;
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
                activeRequests[channel] = default;
            S->ActiveMask = 0;
            S->PendingMask = 0;
            for (int channel = 0; channel < 10; channel++)
                Native->PendingCount[channel] = 0;
        }

        // The state: the registers, the enable latches, DmacState as it stands, the MFIFO
        // drain channel, D_ENABLE and STADR. Tagged, so a save from before the blittable
        // layout still loads (LoadLegacyState).
        private const ulong StateTag = 0x4C434D4431424D44ul;   // "DMB1DMCL"

        public byte[] DumpState()
        {
            int spanWords = (int)((SaveSpanEnd - SaveSpanStart) >> 2);
            int startWord = (int)(SaveSpanStart >> 2);
            int size = 8 + spanWords * 4 + EnableRegOffsets.Length * 4 + sizeof(DmacState) + 4 + 4 + 4;
            byte[] data = new byte[size];
            int offset = 0;
            WriteUInt64(data, ref offset, StateTag);
            for (int i = 0; i < spanWords; i++)
                WriteUInt32(data, ref offset, RAM.HW_REGS[startWord + i]);
            for (int i = 0; i < EnableRegOffsets.Length; i++)
                WriteUInt32(data, ref offset, RAM.HW_REGS[EnableRegOffsets[i] >> 2]);
            new ReadOnlySpan<byte>(S, sizeof(DmacState)).CopyTo(data.AsSpan(offset));
            offset += sizeof(DmacState);
            WriteInt32(data, ref offset, mfifoDrainChannel);
            WriteUInt32(data, ref offset, enable);
            WriteUInt32(data, ref offset, RAM.HW_REGS[0xE060 >> 2]);
            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;
            if (stateData.Length < 8 || ReadUInt64(stateData, ref offset) != StateTag)
            {
                LoadLegacyState(stateData);
                return;
            }
            int spanWords = (int)((SaveSpanEnd - SaveSpanStart) >> 2);
            int startWord = (int)(SaveSpanStart >> 2);
            ClearRequestsForStateLoad();
            for (int i = 0; i < spanWords; i++)
                RAM.HW_REGS[startWord + i] = ReadUInt32(stateData, ref offset);
            for (int i = 0; i < EnableRegOffsets.Length; i++)
                RAM.HW_REGS[EnableRegOffsets[i] >> 2] = ReadUInt32(stateData, ref offset);
            stateData.AsSpan(offset, sizeof(DmacState)).CopyTo(new Span<byte>(S, sizeof(DmacState)));
            offset += sizeof(DmacState);
            mfifoDrainChannel = ReadInt32(stateData, ref offset);
            enable = ReadUInt32(stateData, ref offset);
            RAM.HW_REGS[0xE060 >> 2] = ReadUInt32(stateData, ref offset);
            // The derived views: the emitted walk's active pointers and pending counts.
            uint active = S->ActiveMask, pendingMask = S->PendingMask;
            for (int channel = 0; channel < 10; channel++)
            {
                Native->Active[channel] = (active & (1u << channel)) != 0 ? (ulong)Block(channel) : 0;
                Native->PendingCount[channel] = (int)((pendingMask >> channel) & 1u);
                Block(channel)->HandlerExecuting = 0;
            }
            S->IpuPumpActive = 0;
            S->IpuPumpWant3 = 0;
            S->IpuPumpWant4 = 0;
        }

        // A save from before the blittable layout.
        private void LoadLegacyState(byte[] stateData)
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
                    activeRequests[channel] = ReadLegacyRequest(stateData, ref offset);

                int pendingCount = ReadInt32(stateData, ref offset);
                for (int i = 0; i < pendingCount; i++)
                    pending[channel].Enqueue(ReadLegacyRequest(stateData, ref offset));
            }

            // Older snapshots did not contain these fields; never inherit the live machine's values.
            RAM.HW_REGS[0xE060 >> 2] = stateData.Length - offset >= 5 ? ReadUInt32(stateData, ref offset) : 0;
            gifDrainWait = offset < stateData.Length && stateData[offset++] != 0;

            // The scheduler restores the original callbacks and deadlines after all devices.
        }
    }
}
