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
        public byte Read8(uint offset)
        {
            offset &= 0xFF;
            byte value;

            switch (offset)
            {
                case NCOMMAND:
                    value = CDVD_REGS8[NCOMMAND];
                    if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                    return value;

                case SCOMMAND:
                    value = CDVD_REGS8[SCOMMAND];
                    if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                    return value;

                case READY:
                    value = ApplyReadyDeviceBits(CDVD_REGS8[READY]);
                    if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                    return value;

                case ERROR:
                    value = CDVD_REGS8[ERROR];
                    CDVD_REGS8[ERROR] = 0x00;
                    if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                    return value;

                case NDATAOUT:
                    value = ToBcd((int)((readActive ? readLsn : pendingLsn) / (60u * 75u)));
                    if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                    return value;

                case 0x0D:
                    value = ToBcd((int)((((readActive ? readLsn : pendingLsn) / 75u) % 60u) + 2u));
                    if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                    return value;

                case 0x0E:
                    value = ToBcd((int)((readActive ? readLsn : pendingLsn) % 75u));
                    if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                    return value;

                case DISC_TYPE:
                    value = ReadDiscTypeRegister();
                    if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                    return value;

                case 0x13: // SPEED
                    if (!driveOpen || CDVD_REGS8[STATUS] == CDVD_STATUS_STOP || CDVD_REGS8[STATUS] == CDVD_STATUS_TRAY_OPEN)
                        value = 0x00;
                    else
                        value = discType == CDVD_DISC_PS2_DVD ? (byte)0x12 : (byte)0x04;
                    if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                    return value;

                case 0x15: 
                    value = 0x00;
                    if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                    return value;

                case SDATAOUT:
                    value = sResult.Count != 0 ? sResult.Dequeue() : CDVD_REGS8[SDATAOUT];
                    CDVD_REGS8[SDATAOUT] = sResult.Count != 0 ? sResult.Peek() : (byte)0x00;
                    CDVD_REGS8[SREADY] = sResult.Count == 0 ? SREADY_READY : SREADY_BUSY;
                    if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                    return value;

                case 0x39:
                    value = keyXor;
                    if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                    return value;

                case 0x3A:
                    value = decSet;
                    if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                    return value;

                default:
                    if (IsKeyRegister(offset, out int keyIndex))
                    {
                        value = key[keyIndex];
                        if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                        return value;
                    }

                    value = CDVD_REGS8[offset];
                    if (value == 0x00 && !IsKnownReadableRegister(offset))
                        value = 0xFF;
                    if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 0, value); // DIAG
                    return value;
            }
        }

        private bool IsKnownReadableRegister(uint offset)
        {
            switch (offset & 0xFFu)
            {
                case NCOMMAND:
                case READY:
                case ERROR:
                case BREAK:
                case INTR_STAT:
                case STATUS:
                case STATUS_STICKY:
                case NDATAOUT:
                case 0x0D:
                case 0x0E:
                case DISC_TYPE:
                case 0x13:
                case 0x15:
                case SCOMMAND:
                case SREADY:
                case SDATAOUT:
                case 0x39:
                case 0x3A:
                    return true;
                default:
                    return IsKeyRegister(offset, out _);
            }
        }

        public ushort Read16(uint offset)
        {
            byte lo = Read8(offset);
            byte hi = Read8(offset + 1);
            ushort value = (ushort)(lo | (hi << 8));
            if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 1, value); // DIAG
            return value;
        }

        public uint Read32(uint offset)
        {
            byte b0 = Read8(offset);
            byte b1 = Read8(offset + 1);
            byte b2 = Read8(offset + 2);
            byte b3 = Read8(offset + 3);
            uint value = (uint)(b0 | (b1 << 8) | (b2 << 16) | (b3 << 24));
            if (Diagnostics.DumpCdvdReads) Diagnostics.CdvdRead(this, offset, 2, value); // DIAG
            return value;
        }

        public void Write8(uint offset, byte value)
        {
            offset &= 0xFF;
            if (Diagnostics.DumpCdvdWrites) Diagnostics.CdvdWrite(this, offset, 0, value); // DIAG
            switch (offset)
            {
                case NDATAIN:
                    if (nParam.Count >= 16)
                        nParam.Clear();
                    nParam.Add(value);
                    return;

                case SDATAIN:
                    // 0x17 is write-only SDATAIN, but read from 0x17 is SREADY.
                    // Keep S-command parameters separate from the readable ready bit.
                    if (sParam.Count >= 16)
                        sParam.Clear();
                    sParam.Enqueue(value);
                    return;

                case HOWTO:
                    howTo = value;
                    return;

                case NCOMMAND:
                    TryStartNCommand(value);
                    return;

                case SCOMMAND:
                    StartSCommand(value);
                    return;

                case 0x39:
                    keyXor = value;
                    CDVD_REGS8[offset] = value;
                    return;

                case 0x3A:
                    decSet = value;
                    CDVD_REGS8[offset] = value;
                    return;

                case INTR_STAT:
                    CDVD_REGS8[INTR_STAT] &= unchecked((byte)~value);
                    return;

                case BREAK:
                    {
                        bool busy = readActive || pendingRead || readCommandWaitingForDma3 ||
                                    activeNCommand != 0 || nDelay > 0 ||
                                    (CDVD_REGS8[READY] & 0x80) != 0;
                        if (!busy || abortPending)
                            return;

                        activeNCommand = 0;
                        nDelay = 0;
                        pendingRead = false;
                        readCommandWaitingForDma3 = false;
                        readCommandWaitingCommand = 0;
                        nParam.Clear();
                        nResult.Clear();
                        CancelActiveRead();
                        CDVD_REGS8[NDATAOUT] = 0x00;

                        abortPending = true;
                        hw.ScheduleEvent(Dmac_IOP.CDVD_ABORT_COMPLETION_DELAY_TICKS, abortCompleteEventCallback, ++abortGeneration);
                        return;
                    }

                case STATUS:
                case STATUS_STICKY:
                case DISC_TYPE:
                    // Device-owned registers.
                    return;

                default:
                    if (IsKeyRegister(offset, out int keyIndex))
                    {
                        key[keyIndex] = value;
                        CDVD_REGS8[offset] = value;
                        return;
                    }

                    CDVD_REGS8[offset] = value;
                    return;
            }
        }

        public void Write16(uint offset, ushort value)
        {
            if (Diagnostics.DumpCdvdWrites) Diagnostics.CdvdWrite(this, offset, 1, value); // DIAG
            Write8(offset, (byte)(value & 0xFF));
            Write8(offset + 1, (byte)(value >> 8));
        }

        public void Write32(uint offset, uint value)
        {
            if (Diagnostics.DumpCdvdWrites) Diagnostics.CdvdWrite(this, offset, 2, value); // DIAG
            Write8(offset, (byte)(value & 0xFF));
            Write8(offset + 1, (byte)((value >> 8) & 0xFF));
            Write8(offset + 2, (byte)((value >> 16) & 0xFF));
            Write8(offset + 3, (byte)(value >> 24));
        }

    }
}
