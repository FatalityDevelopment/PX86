using PX86;
using PX86.PS2Emulator.HWController.X86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Cdvd
    {
        private const int LegacyMagicGateBufferSize = 4096;
        private const uint SingleNvmStateHeader = 0x334D564E; // NVM3
        private const uint MagicGateStateExtension = 0x3242474D; // MGB2
        private const uint Remote2StateExtension = 0x32544D52;   // RMT2
        private const uint ReadTimingStateExtension = 0x32544452; // RDT2
        private const uint TrayStateExtension = 0x31595254; // TRY1
        private const int ReadTimingStateBytes = 4 + 4 + 1 + 1 + 4 + 4 + 4 + 4 + 1 + 8 + 1 + 4 + 1 + 8;
        // drive/mountedRoot/virtualSectorStreamPath/driveOpen/driveLength/
        // mountedDriveMode/virtualIsoReady/dvdLayer1Start are host-configuration (which disc
        // image file backs this drive), set once at startup -- not saved, same
        // as memory cards' backing-file fields. Derived ISO maps/streams are
        // rebuilt from that mounted media and are not serialized here.
        //
        // RAM.CDVD_REGS and RAM.NVM are CDVD-owned guest state and are saved.
        // Command parameter/result buffers and read callback generation are also
        // execution state and must round-trip exactly.

        private static void WriteUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        private static uint ReadUInt32(byte[] data, ref int offset)
        {
            uint value =
                (uint)data[offset] |
                ((uint)data[offset + 1] << 8) |
                ((uint)data[offset + 2] << 16) |
                ((uint)data[offset + 3] << 24);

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
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
            data[offset++] = (byte)(value >> 32);
            data[offset++] = (byte)(value >> 40);
            data[offset++] = (byte)(value >> 48);
            data[offset++] = (byte)(value >> 56);
        }

        private static ulong ReadUInt64(byte[] data, ref int offset)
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

        public byte[] DumpState()
        {
            int protocolBufferSize =
                16 +
                nParam.Count +
                sParam.Count +
                nResult.Count +
                sResult.Count;

            byte[] data = new byte[
                136 +
                dmaSector.Length +
                sectorBuffer.Length +
                key.Length +
                NvmBytes.Length +
                mgBuffer.Length +
                mgKbit.Length +
                mgKcon.Length +
                (RAM.CDVD_REGS.Length * 4) +
                protocolBufferSize +
                6 +
                ReadTimingStateBytes + 12];

            int offset = 0;

            WriteUInt32(data, ref offset, SingleNvmStateHeader);
            WriteInt32(data, ref offset, dmaSectorSize);
            WriteInt32(data, ref offset, dmaSectorPos);

            Buffer.BlockCopy(dmaSector, 0, data, offset, dmaSector.Length);
            offset += dmaSector.Length;

            data[offset++] = (byte)(readActive ? 1 : 0);
            data[offset++] = (byte)(readDvd ? 1 : 0);

            WriteUInt32(data, ref offset, readLsn);
            WriteUInt32(data, ref offset, readRemaining);
            WriteInt32(data, ref offset, readBlockSize);
            WriteInt32(data, ref offset, readDataDelay);

            data[offset++] = (byte)(readDataReady ? 1 : 0);
            data[offset++] = discType;

            data[offset++] = activeNCommand;
            data[offset++] = activeSCommand;

            WriteInt32(data, ref offset, nDelay);
            WriteInt32(data, ref offset, sDelay);

            WriteUInt32(data, ref offset, pendingLsn);
            WriteUInt32(data, ref offset, pendingSectors);
            WriteUInt32(data, ref offset, pendingDest);

            data[offset++] = (byte)(pendingRead ? 1 : 0);

            data[offset++] = howTo;
            data[offset++] = (byte)(readCommandWaitingForDma3 ? 1 : 0);
            data[offset++] = readCommandWaitingCommand;
            data[offset++] = (byte)(readCommandParamError ? 1 : 0);

            Buffer.BlockCopy(sectorBuffer, 0, data, offset, sectorBuffer.Length);
            offset += sectorBuffer.Length;

            Buffer.BlockCopy(key, 0, data, offset, key.Length);
            offset += key.Length;

            data[offset++] = keyXor;
            data[offset++] = decSet;

            NvmBytes.CopyTo(data.AsSpan(offset));
            offset += NvmBytes.Length;

            WriteUInt64(data, ref offset, unchecked((ulong)rtcBaseTime.ToBinary()));
            WriteUInt64(data, ref offset, rtcCrystalNumeratorRemainder);
            WriteUInt32(data, ref offset, rtcCrystalTickRemainder);

            data[offset++] = (byte)(rtcClockValid ? 1 : 0);
            data[offset++] = (byte)(configOpen ? 1 : 0);

            WriteInt32(data, ref offset, configReadOffset);
            WriteInt32(data, ref offset, configReadWrite);
            WriteInt32(data, ref offset, configOffset);
            WriteInt32(data, ref offset, configNumBlocks);
            WriteInt32(data, ref offset, configBlockIndex);

            WriteInt32(data, ref offset, mgSize);
            WriteInt32(data, ref offset, mgMaxSize);
            WriteInt32(data, ref offset, mgDataType);

            // Keep the legacy prefix layout; larger transfers live in the extension.
            Buffer.BlockCopy(mgBuffer, 0, data, offset, LegacyMagicGateBufferSize);
            offset += LegacyMagicGateBufferSize;

            Buffer.BlockCopy(mgKbit, 0, data, offset, mgKbit.Length);
            offset += mgKbit.Length;

            Buffer.BlockCopy(mgKcon, 0, data, offset, mgKcon.Length);
            offset += mgKcon.Length;

            for (int i = 0; i < RAM.CDVD_REGS.Length; i++)
                WriteUInt32(data, ref offset, RAM.CDVD_REGS[i]);

            // Scheduled read callbacks use this generation to reject stale events.
            WriteUInt64(data, ref offset, readDataReadyGeneration);

            // N-command input parameters.
            WriteInt32(data, ref offset, nParam.Count);
            for (int i = 0; i < nParam.Count; i++)
                data[offset++] = nParam[i];

            // S-command input parameters, preserving FIFO order.
            WriteInt32(data, ref offset, sParam.Count);
            foreach (byte value in sParam)
                data[offset++] = value;

            // N-command result FIFO.
            WriteInt32(data, ref offset, nResult.Count);
            foreach (byte value in nResult)
                data[offset++] = value;

            // S-command result FIFO.
            WriteInt32(data, ref offset, sResult.Count);
            foreach (byte value in sResult)
                data[offset++] = value;

            WriteUInt64(data, ref offset, abortGeneration);
            data[offset++] = (byte)(abortPending ? 1 : 0);
            WriteUInt32(data, ref offset, MagicGateStateExtension);
            int extraBytes = mgBuffer.Length - LegacyMagicGateBufferSize;
            Buffer.BlockCopy(mgBuffer, LegacyMagicGateBufferSize, data, offset, extraBytes);
            offset += extraBytes;

            WriteUInt32(data, ref offset, Remote2StateExtension);
            data[offset++] = (byte)remote2ActionMask;
            data[offset++] = (byte)(remote2ActionMask >> 8);

            // Drive read timing. Due times are saved relative to the IOP clock, clamped
            // at zero when already due.
            WriteUInt32(data, ref offset, ReadTimingStateExtension);
            WriteUInt32(data, ref offset, headSector);
            data[offset++] = (byte)(spinning ? 1 : 0);
            data[offset++] = spindleCtrl;
            WriteUInt32(data, ref offset, driveSpeed);
            WriteUInt32(data, ref offset, sectorReadTime);
            WriteUInt32(data, ref offset, rotationTime);
            WriteInt32(data, ref offset, readAheadSectors);
            data[offset++] = (byte)(readAheadPending ? 1 : 0);
            WriteUInt64(data, ref offset, readAheadDueCount);
            data[offset++] = (byte)(readSeekPending ? 1 : 0);
            WriteUInt32(data, ref offset, seekTargetSector);
            data[offset++] = (byte)(readEventPending ? 1 : 0);
            WriteUInt64(data, ref offset, readEventDueCount);
            WriteUInt32(data, ref offset, TrayStateExtension);
            WriteUInt64(data, ref offset, trayCloseCycles);
            return data;
        }

        public void LoadState(byte[] stateData)
        {
            trayCloseCycles = 0;
            int offset = 0;
            bool singleNvm = stateData.Length >= 4 &&
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(stateData) == SingleNvmStateHeader;
            if (singleNvm)
                offset += 4;

            dmaSectorSize = ReadInt32(stateData, ref offset);
            dmaSectorPos = ReadInt32(stateData, ref offset);

            Buffer.BlockCopy(stateData, offset, dmaSector, 0, dmaSector.Length);
            offset += dmaSector.Length;

            readActive = stateData[offset++] != 0;
            readDvd = stateData[offset++] != 0;

            readLsn = ReadUInt32(stateData, ref offset);
            readRemaining = ReadUInt32(stateData, ref offset);
            readBlockSize = ReadInt32(stateData, ref offset);
            readDataDelay = ReadInt32(stateData, ref offset);

            readDataReady = stateData[offset++] != 0;
            discType = stateData[offset++];

            activeNCommand = stateData[offset++];
            activeSCommand = stateData[offset++];

            nDelay = ReadInt32(stateData, ref offset);
            sDelay = ReadInt32(stateData, ref offset);

            pendingLsn = ReadUInt32(stateData, ref offset);
            pendingSectors = ReadUInt32(stateData, ref offset);
            pendingDest = ReadUInt32(stateData, ref offset);

            pendingRead = stateData[offset++] != 0;

            howTo = stateData[offset++];
            readCommandWaitingForDma3 = stateData[offset++] != 0;
            readCommandWaitingCommand = stateData[offset++];
            readCommandParamError = stateData[offset++] != 0;

            Buffer.BlockCopy(stateData, offset, sectorBuffer, 0, sectorBuffer.Length);
            offset += sectorBuffer.Length;

            Buffer.BlockCopy(stateData, offset, key, 0, key.Length);
            offset += key.Length;

            keyXor = stateData[offset++];
            decSet = stateData[offset++];

            ReadOnlySpan<byte> restoredNvm = stateData.AsSpan(offset, NvmBytes.Length);
            nvmDirty |= !restoredNvm.SequenceEqual(NvmBytes);
            restoredNvm.CopyTo(NvmBytes);
            offset += NvmBytes.Length;

            rtcBaseTime = DateTime.FromBinary(unchecked((long)ReadUInt64(stateData, ref offset)));
            rtcCrystalNumeratorRemainder = ReadUInt64(stateData, ref offset);
            rtcCrystalTickRemainder = ReadUInt32(stateData, ref offset);

            rtcClockValid = stateData[offset++] != 0;
            configOpen = stateData[offset++] != 0;

            configReadOffset = ReadInt32(stateData, ref offset);
            configReadWrite = ReadInt32(stateData, ref offset);
            configOffset = ReadInt32(stateData, ref offset);
            configNumBlocks = ReadInt32(stateData, ref offset);
            configBlockIndex = ReadInt32(stateData, ref offset);

            mgSize = ReadInt32(stateData, ref offset);
            mgMaxSize = ReadInt32(stateData, ref offset);
            mgDataType = ReadInt32(stateData, ref offset);

            Array.Clear(mgBuffer);
            Buffer.BlockCopy(stateData, offset, mgBuffer, 0, LegacyMagicGateBufferSize);
            offset += LegacyMagicGateBufferSize;

            Buffer.BlockCopy(stateData, offset, mgKbit, 0, mgKbit.Length);
            offset += mgKbit.Length;

            Buffer.BlockCopy(stateData, offset, mgKcon, 0, mgKcon.Length);
            offset += mgKcon.Length;

            for (int i = 0; i < RAM.CDVD_REGS.Length; i++)
                RAM.CDVD_REGS[i] = ReadUInt32(stateData, ref offset);

            // Older states held a stale RAM copy after the guest-visible NVM payload.
            if (!singleNvm)
                offset += NvmBytes.Length;

            readDataReadyGeneration = ReadUInt64(stateData, ref offset);

            nParam.Clear();
            int nParamCount = ReadInt32(stateData, ref offset);
            for (int i = 0; i < nParamCount; i++)
                nParam.Add(stateData[offset++]);

            sParam.Clear();
            int sParamCount = ReadInt32(stateData, ref offset);
            for (int i = 0; i < sParamCount; i++)
                sParam.Enqueue(stateData[offset++]);

            nResult.Clear();
            int nResultCount = ReadInt32(stateData, ref offset);
            for (int i = 0; i < nResultCount; i++)
                nResult.Enqueue(stateData[offset++]);

            sResult.Clear();
            int sResultCount = ReadInt32(stateData, ref offset);
            for (int i = 0; i < sResultCount; i++)
                sResult.Enqueue(stateData[offset++]);

            abortGeneration = stateData.Length - offset >= 9 ? ReadUInt64(stateData, ref offset) : 0;
            abortPending = offset < stateData.Length && stateData[offset++] != 0;
            remote2ActionMask = 0;
            int extraBytes = mgBuffer.Length - LegacyMagicGateBufferSize;
            if (stateData.Length - offset >= extraBytes + 4 && ReadUInt32(stateData, ref offset) == MagicGateStateExtension)
            {
                Buffer.BlockCopy(stateData, offset, mgBuffer, LegacyMagicGateBufferSize, extraBytes);
                offset += extraBytes;

                if (stateData.Length - offset >= 6 && ReadUInt32(stateData, ref offset) == Remote2StateExtension)
                {
                    remote2ActionMask = (ushort)(stateData[offset++] | (stateData[offset++] << 8));

                    if (stateData.Length - offset >= ReadTimingStateBytes && ReadUInt32(stateData, ref offset) == ReadTimingStateExtension)
                    {
                        // IOPTimers restores the same monotonic clock; do not advance it during load.
                        headSector = ReadUInt32(stateData, ref offset);
                        spinning = stateData[offset++] != 0;
                        spindleCtrl = stateData[offset++];
                        driveSpeed = ReadUInt32(stateData, ref offset);
                        sectorReadTime = ReadUInt32(stateData, ref offset);
                        rotationTime = ReadUInt32(stateData, ref offset);
                        readAheadSectors = ReadInt32(stateData, ref offset);
                        readAheadPending = stateData[offset++] != 0;
                        readAheadDueCount = ReadUInt64(stateData, ref offset);
                        readSeekPending = stateData[offset++] != 0;
                        seekTargetSector = ReadUInt32(stateData, ref offset);
                        readEventPending = stateData[offset++] != 0;
                        readEventDueCount = ReadUInt64(stateData, ref offset);
                        if (stateData.Length - offset >= 12 && ReadUInt32(stateData, ref offset) == TrayStateExtension)
                            trayCloseCycles = Math.Min(ReadUInt64(stateData, ref offset), EmulatedTiming.EeCyclesPerSecond / 2);
                        SaveNvramOverride();
                        return;
                    }
                }
            }

            // Older save without drive timing: the drive is spinning at the next
            // sector, and a read still waiting on a sector gets it at once.
            headSector = readLsn;
            spinning = true;
            readAheadSectors = 0;
            readAheadPending = false;
            readSeekPending = false;
            readEventPending = readActive && readRemaining != 0 && !readDataReady;
            readEventDueCount = IopNow;
            if (readEventPending)
                readAheadSectors = 1;
            SaveNvramOverride();
        }
    }
}
