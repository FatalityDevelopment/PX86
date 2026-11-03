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
        private bool TryStartNCommand(byte command)
        {

            if (command > 0x00 && IsDiscUnavailableForNCommand(out byte discError))
            {
                RejectNCommand(discError);
                return false;
            }

            if ((uint)command >= NCommandParamLength.Length)
            {
                RejectNCommand(0x10);
                return false;
            }

            byte expected = NCommandParamLength[command];
            if (expected != 255 && nParam.Count != expected)
            {
                RejectNCommand(0x22);
                return false;
            }

            StartNCommand(command);
            return true;
        }

        private bool IsDiscUnavailableForNCommand(out byte error)
        {
            if (discType == CDVD_DISC_NO_DISC)
            {
                error = 0x12;
                return true;
            }

            if ((CDVD_REGS8[STATUS] & CDVD_STATUS_TRAY_OPEN) != 0)
            {
                error = 0x11;
                return true;
            }

            error = 0x00;
            return false;
        }

        private void RejectNCommand(byte error)
        {
            CDVD_REGS8[ERROR] = error;
            SetReady((byte)(CDVD_REGS8[READY] | READY_FLAG_ERROR));
            nParam.Clear();
            RaiseInterrupt(INTR_COMPLETE);
        }

        private void StartNCommand(byte command)
        {
            CancelAbortEvent();
            activeNCommand = command;
            CDVD_REGS8[NCOMMAND] = command;
            SetReady(READY_BUSY);
            CDVD_REGS8[ERROR] = 0x00;
            nResult.Clear();
            nDelay = 0;

            switch (command)
            {
                case 0x03: // stop
                    SetReady(READY_BUSY);
                    SetStatus(CDVD_STATUS_SPIN);
                    break;

                case 0x05: // seek
                    SetStatus(CDVD_STATUS_SEEK);
                    break;

                case 0x06: // read_cd
                case 0x07: // read_cdda
                case 0x08: // read_dvd
                case 0x0E: // read_xcdda
                    SetStatus(CDVD_STATUS_READ);
                    break;
            }
            CompleteNCommand();
        }

        private void StartSCommand(byte command)
        {
            activeSCommand = command;
            sDelay = 0;
            CDVD_REGS8[SCOMMAND] = command;
            CDVD_REGS8[ERROR] = 0x00;
            CDVD_REGS8[SDATAOUT] = 0x00;
            sResult.Clear();
            BuildSCommandResult(command);
            CDVD_REGS8[SDATAOUT] = sResult.Count != 0 ? sResult.Peek() : (byte)0x00;
            CDVD_REGS8[SREADY] = sResult.Count == 0 ? SREADY_READY : SREADY_BUSY;

            sParam.Clear();
        }

        private void CompleteNCommand()
        {
            byte command = activeNCommand;
            activeNCommand = 0;
            CDVD_REGS8[ERROR] = 0x00;
            bool deferCompletionUntilDma3 = false;

            switch (command)
            {
                case 0x03: // stop
                    StopSpindle();
                    SetReady(READY_READY);
                    break;

                case 0x00: // nop
                case 0x04: // pause
                    SetReady(READY_READY);
                    break;

                case 0x01: // reset / CdSync
                    SetReady(READY_READY);
                    sParam.Clear();
                    sResult.Clear();
                    activeSCommand = 0;
                    sDelay = 0;
                    CDVD_REGS8[SDATAOUT] = 0x00;
                    CDVD_REGS8[SREADY] = SREADY_READY;
                    CancelActiveRead();
                    readCommandWaitingForDma3 = false;
                    readCommandWaitingCommand = 0;
                    pendingRead = false;
                    SetStatus(CDVD_STATUS_STOP);
                    break;

                case 0x02: // standby: seek to sector 0, spinning
                    SetHeadAfterSeek(0u);
                    SetReady(READY_READY);
                    break;

                case 0x05: // seek
                    SetHeadAfterSeek(nParam.Count >= 4 ? ReadNParamU32LE(0) : 0u);
                    SetReady(READY_READY);
                    break;

                case 0x06: // read_cd
                case 0x07: // read_cdda
                case 0x08: // read_dvd
                case 0x0E: // read_xcdda
                    CompleteReadCommand(command);
                    if (readCommandParamError)
                    {
                        readCommandParamError = false;
                        readCommandWaitingForDma3 = false;
                        readCommandWaitingCommand = 0;
                        SetReady((byte)(READY_READY | READY_FLAG_ERROR));
                        SetStatus(driveOpen ? CDVD_STATUS_PAUSE : CDVD_STATUS_TRAY_OPEN);
                    }
                    else
                    {
                        readCommandWaitingForDma3 = readActive && readRemaining != 0;
                        readCommandWaitingCommand = readCommandWaitingForDma3 ? command : (byte)0;
                        SetReady(readCommandWaitingForDma3 ? READY_BUSY : READY_READY);
                        SetStatus(driveOpen
                            ? (readCommandWaitingForDma3 ? CDVD_STATUS_READ : CDVD_STATUS_PAUSE)
                            : CDVD_STATUS_TRAY_OPEN);
                        if (readCommandWaitingForDma3)
                            deferCompletionUntilDma3 = true;
                    }
                    break;

                case 0x09: // get_toc
                    SetReady(READY_READY);
                    BuildTocResult();
                    break;

                case 0x0A: 
                case 0x0B:
                case 0x0D:
                    SetReady(READY_READY);
                    break;

                case 0x0C: // read_key
                    SetReady(READY_READY);
                    BuildReadKeyFromNParams();
                    break;

                case 0x0F: // chg_spdl_ctrl
                    SetReady(READY_READY);
                    break;

                default:
                    SetReady(READY_READY);
                    CDVD_REGS8[ERROR] = 0x80;
                    break;
            }

            if (!deferCompletionUntilDma3)
            {
                switch (command)
                {
                    case 0x03: // stop
                        SetStatus(CDVD_STATUS_STOP);
                        break;

                    case 0x01: // reset
                        SetStatus(CDVD_STATUS_STOP);
                        break;

                    case 0x02: // standby
                    case 0x04: // pause
                    case 0x05: // seek
                        SetStatus(CDVD_STATUS_PAUSE);
                        break;

                    case 0x06: // read_cd
                    case 0x07: // read_cdda
                    case 0x08: // read_dvd
                    case 0x0E: // read_xcdda
                        SetStatus(HasNDataOut() ? CDVD_STATUS_READ : CDVD_STATUS_PAUSE);
                        break;

                    default:
                        SetStatus(driveOpen ? CDVD_STATUS_SPIN : CDVD_STATUS_TRAY_OPEN);
                        break;
                }

            }

            nParam.Clear();

            if (deferCompletionUntilDma3)
                return;
            RaiseInterrupt(INTR_COMPLETE);
        }

        private void BuildReadKeyFromNParams()
        {
            byte[] p = nParam.ToArray();
            byte arg0 = p.Length >= 1 ? p[0] : (byte)0x00;
            ushort arg1 = p.Length >= 3 ? (ushort)(p[1] | (p[2] << 8)) : (ushort)0;
            uint arg2 = p.Length >= 7
                ? (uint)(p[3] | (p[4] << 8) | (p[5] << 16) | (p[6] << 24))
                : 0u;

            Array.Clear(key, 0, key.Length);

            string serial = GetDiscSerialForKey();
            int numbers = 0;
            int letters = 0;

            if (!string.IsNullOrEmpty(serial) && serial.Length >= 10)
            {
                int parsed;
                if (int.TryParse(serial.Substring(5, 5), out parsed))
                    numbers = parsed;

                letters = ((serial[3] & 0x7F) << 0) |
                          ((serial[2] & 0x7F) << 7) |
                          ((serial[1] & 0x7F) << 14) |
                          ((serial[0] & 0x7F) << 21);
            }

            uint key03 = (uint)(((numbers & 0x1FC00) >> 10) | ((0x01FFFFFF & letters) << 7));
            byte key4 = (byte)(((numbers & 0x0001F) << 3) | ((0x0E000000 & letters) >> 25));
            key[0] = (byte)((key03 >> 0) & 0xFF);
            key[1] = (byte)((key03 >> 8) & 0xFF);
            key[2] = (byte)((key03 >> 16) & 0xFF);
            key[3] = (byte)((key03 >> 24) & 0xFF);
            key[4] = key4;

            switch (arg2)
            {
                case 75: // 0x4B: DNAS sceCdReadDiskID / unique-disc-key request
                {
                    // The Disc ID belongs to the mounted media and was finalized once
                    // at mount time. ReadKey must only expose that stable device state;
                    // it must never touch the JSON database or regenerate bytes here.
                    if (mountedDnasIdValid)
                    {
                        key[10] = mountedDnasId[0];
                        key[11] = mountedDnasId[1];
                        key[12] = mountedDnasId[2];
                        key[13] = mountedDnasId[3];
                        key[14] = mountedDnasId[4];
                        key[15] = 0x05;
                    }
                    else
                    {
                        // Disc-present paths initialize this state during SetDisc().
                        // Keep the normal key group only if no mounted-media identity
                        // exists, which can only occur without initialized media.
                        key[15] = 0x01;
                    }

                    Console.WriteLine($"[CDVD N] read_key cmd=0x0000004B serial={serial} DNAS_ID={(mountedDnasIdValid ? "CACHED" : "UNINITIALIZED")}->{key[10]:X2}-{key[11]:X2}-{key[12]:X2}-{key[13]:X2}-{key[14]:X2} valid=0x{key[15]:X2}");
                    break;
                }

                case 4246:
                    key[0] = 0x07;
                    key[1] = 0xF7;
                    key[2] = 0xF2;
                    key[3] = 0x01;
                    key[4] = 0x00;
                    key[15] = 0x01;
                    break;

                default:
                    key[15] = 0x01;
                    break;
            }

            keyXor = 0x00;
            CDVD_REGS8[0x39] = keyXor;
        }

        internal string GetDiscSerialForKey()
        {
            string bootPath;
            if (!TryGetDiscBootPath(out bootPath) || string.IsNullOrEmpty(bootPath))
                return string.Empty;

            string name = bootPath;
            int slash = Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/'));
            if (slash >= 0 && slash + 1 < name.Length)
                name = name.Substring(slash + 1);
            else
            {
                int colon = name.LastIndexOf(':');
                if (colon >= 0 && colon + 1 < name.Length)
                    name = name.Substring(colon + 1);
            }

            int semi = name.IndexOf(';');
            if (semi >= 0)
                name = name.Substring(0, semi);

            name = name.Trim().ToUpperInvariant().Replace('_', '-').Replace(".", string.Empty);
            return name;
        }

    }
}
