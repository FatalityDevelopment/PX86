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
        private void CompleteSCommand()
        {
            byte command = activeSCommand;
            activeSCommand = 0;
            CDVD_REGS8[ERROR] = 0x00;

            BuildSCommandResult(command);
            CDVD_REGS8[SDATAOUT] = sResult.Count != 0 ? sResult.Peek() : (byte)0x00;
            CDVD_REGS8[SREADY] = sResult.Count == 0 ? SREADY_READY : SREADY_BUSY;

            // Same latch rule for S commands: parameters belong to exactly one command.
            sParam.Clear();

            // SCOMMAND result availability is reported through SREADY/SDATAOUT.
            // Do not raise the N-command CDVD interrupt here.
        }

        private void BuildSCommandResult(byte command)
        {
            switch (command)
            {
                case 0x02: // CdReadSubQ (0:11)
                    BuildReadSubQResult();
                    break;

                case 0x03: // subcommand prefix.  First parameter selects the mechacon subcommand.
                    BuildS03Subcommand();
                    break;

                case 0x05: // UpdateStickyFlags / tray state update.
                    CDVD_REGS8[STATUS_STICKY] = (byte)(CDVD_REGS8[STATUS] & CDVD_STATUS_TRAY_OPEN);
                    sResult.Enqueue(0x00);
                    break;

                case 0x06: // TrayCtrl.
                    sResult.Enqueue(ControlTrayFromParams());
                    break;

                case 0x08: // sceCdReadClock / ReadRTC.
                    BuildReadClockResult();
                    break;

                case 0x09: // sceCdWriteClock / WriteRTC.
                    StoreClockFromParams();
                    sResult.Enqueue(0x00);
                    break;

                case 0x0A: // sceCdReadNVM.
                    BuildReadNvmResult();
                    break;

                case 0x0B: // sceCdWriteNVM.
                    sResult.Enqueue(StoreWriteNvmParams());
                    break;

                case 0x0E: // disc type/status-ish path commonly used by OSDSYS
                    sResult.Enqueue(discType);
                    break;

                case 0x0F: // sceCdPowerOff
                    ConsoleOutput.PrintLine(ConsoleColor.Red, $"PowerOFF");
                    break;

                case 0x12: // sceCdRI / sceCdReadILinkId (0:9)
                    BuildReadIdResult();
                    break;

                case 0x13: // sceCdWriteILinkID (8:1)
                    StoreNvramBytes(nvmLayout.IlinkIdOffset, sParam.ToArray(), 0, 8);
                    sResult.Enqueue(0x00);
                    break;

                case 0x14: // CdCtrlAudioDigitalOut (1:1)
                    sResult.Enqueue(0x00);
                    break;

                case 0x15: // sceCdForbidDVDP (0:1)
                    sResult.Enqueue(0x05);
                    break;

                case 0x16: // AutoAdjustCtrl (1:1)
                    sResult.Enqueue(0x00);
                    break;

                case 0x17: // CdReadModelNumber (1:9)
                    BuildReadModelNumberResult();
                    break;

                case 0x18: // CdWriteModelNumber (9:1)
                    StoreWriteModelNumberParams();
                    sResult.Enqueue(0x00);
                    break;

                case 0x1A: // sceCdBootCertify (4:1)
                    sResult.Enqueue(0x01);
                    break;

                case 0x1B: // sceCdCancelPOffRdy (0:1)
                    sResult.Enqueue(0x00);
                    break;

                case 0x1C: // sceCdBlueLEDCtl (1:1)
                    sResult.Enqueue(0x00);
                    break;

                case 0x1E: // sceRemote2Read (0:5)
                    EnqueueBytes(new byte[] { 0x00, 0x14, 0x00, 0x00, 0x00 });
                    break;

                case 0x1F: // sceRemote2_7 (2:1)
                    StoreRemote2_7State();
                    sResult.Enqueue(0x00);
                    break;

                case 0x20: // sceRemote2_6 (0:3)
                    EnqueueBytes(new byte[] { 0x00, 0x01, 0x00 });
                    break;

                case 0x22: // sceCdReadWakeUpTime (0:10)
                    EnqueueBytes(new byte[10]);
                    break;

                case 0x24: // sceCdRCBypassCtrl (1:1)
                    sResult.Enqueue(0x00);
                    break;

                case 0x26: // sceRemote2_7Get (0:3)
                    BuildRemote2_7GetResult();
                    break;

                case 0x27: // GetPS1BootParam (0:13)
                    BuildDiscSerialResult();
                    break;

                case 0x29: // sceCdNoticeGameStart (1:1)
                    sResult.Enqueue(0x00);
                    break;

                case 0x31: // sceCdSetMediumRemoval (1:1)
                    sResult.Enqueue(0x00);
                    break;

                case 0x32: // sceCdGetMediumRemoval (0:2)
                    EnqueueBytes(new byte[] { 0x00, 0x00 });
                    break;

                case 0x36: // __sceCdReadRegionParams (0:15)
                    BuildRegionParamsResult();
                    break;

                case 0x37: // sceCdReadMAC (0:9)
                    EnqueueStatusPlusNvram(nvmLayout.MacOffset, 8);
                    break;

                case 0x38: // sceCdWriteMAC (8:1)
                    StoreNvramBytes(nvmLayout.MacOffset, sParam.ToArray(), 0, 8);
                    sResult.Enqueue(0x00);
                    break;

                case 0x3E: // __sceCdWriteRegionParams (15:1)
                    StoreRegionParamsFromSParams();
                    sResult.Enqueue(0x00);
                    break;

                case 0x40: // CdOpenConfig (3:1)
                    OpenConfigFromParams();
                    sResult.Enqueue(0x00);
                    break;

                case 0x41: // CdReadConfig (0:16)
                    BuildReadConfigResult();
                    break;

                case 0x42: // CdWriteConfig (16:1)
                    StoreWriteConfigParams();
                    sResult.Enqueue(0x00);
                    break;

                case 0x43: // CdCloseConfig (0:1)
                    CloseConfig();
                    sResult.Enqueue(0x00);
                    break;

                case 0x80:
                case 0x81:
                    mgDataType = 0;
                    sResult.Enqueue(0x00);
                    break;

                case 0x82:
                case 0x83:
                case 0x86:
                case 0x87:
                    sResult.Enqueue(0x00);
                    break;

                case 0x88:
                case 0x8F:
                    MagicGateFinalizeAuth();
                    break;

                case 0x84:
                    EnqueueBytes(new byte[] { 0x00, 0x21, 0xDC, 0x31, 0x96, 0xCE, 0x72, 0xE0, 0xC8, 0x69, 0xDA, 0x34, 0x9B });
                    break;

                case 0x85:
                    EnqueueBytes(new byte[] { 0x00, 0xEB, 0x01, 0xC7, 0xA9, 0x3F, 0x9C, 0x5B, 0x19, 0x31, 0xA0, 0xB3, 0xA3 });
                    break;

                case 0x8D: // sceMgWriteData
                    MagicGateWriteData();
                    break;

                case 0x8E: // sceMgReadData
                    MagicGateReadData();
                    break;

                case 0x90: // sceMgWriteHeaderStart
                    MagicGateWriteHeaderStart();
                    break;

                case 0x91: // sceMgReadBITLength
                    MagicGateReadBitLength();
                    break;

                case 0x92: // sceMgWriteDatainLength
                    MagicGateWriteDataInLength();
                    break;

                case 0x93: // sceMgWriteDataoutLength
                    MagicGateWriteDataOutLength();
                    break;

                case 0x94: // sceMgReadKbit first half
                    sResult.Enqueue(0x00);
                    for (int i = 0; i < 8; i++)
                        sResult.Enqueue(mgKbit[i]);
                    break;

                case 0x95: // sceMgReadKbit second half
                    sResult.Enqueue(0x00);
                    for (int i = 8; i < 16; i++)
                        sResult.Enqueue(mgKbit[i]);
                    break;

                case 0x96: // sceMgReadKcon first half
                    sResult.Enqueue(0x00);
                    for (int i = 0; i < 8; i++)
                        sResult.Enqueue(mgKcon[i]);
                    break;

                case 0x97: // sceMgReadKcon second half
                    sResult.Enqueue(0x00);
                    for (int i = 8; i < 16; i++)
                        sResult.Enqueue(mgKcon[i]);
                    break;

                default:
                    sResult.Enqueue(0x80);
                    break;
            }
        }

        private byte ReadDiscTypeRegister()
        {
            byte status = CDVD_REGS8[STATUS];
            if ((status & CDVD_STATUS_TRAY_OPEN) != 0)
                return CDVD_DISC_NO_DISC;

            if (discType == CDVD_DISC_NO_DISC)
                return CDVD_DISC_NO_DISC;

            if (status == CDVD_STATUS_SEEK)
                return discType == CDVD_DISC_PS2_DVD ? CDVD_DISC_DETECT_DVD_SINGLE : CDVD_DISC_DETECT_CD;

            return discType;
        }

        private void BuildReadSubQResult()
        {
            byte[] result = new byte[11];
            if (discType == CDVD_DISC_NO_DISC || (CDVD_REGS8[STATUS] & CDVD_STATUS_TRAY_OPEN) != 0)
            {
                result[0] = 0x80;
                EnqueueBytes(result);
                return;
            }

            uint lsn = readActive ? readLsn : pendingLsn;
            result[0] = 0x00;
            result[1] = 0x14; 
            result[2] = ToBcd(1);
            result[3] = ToBcd(1);
            WriteMsf(result, 4, lsn);
            result[7] = 0x00;
            WriteMsf(result, 8, lsn + 150u);
            EnqueueBytes(result);
        }

        private byte ControlTrayFromParams()
        {
            byte[] p = sParam.ToArray();
            bool open = p.Length == 0 || p[0] == 0;
            bool trayOpen = (CDVD_REGS8[STATUS] & CDVD_STATUS_TRAY_OPEN) != 0;

            if (open)
            {
                if (trayOpen)
                    return 0x80;

                CancelActiveRead();
                readCommandWaitingForDma3 = false;
                readCommandWaitingCommand = 0;
                pendingRead = false;
                SetReady((byte)(READY_READY & unchecked((byte)~READY_FLAG_READY)));
                SetStatus(CDVD_STATUS_TRAY_OPEN);
                RaiseInterrupt(0x08);
                return 0x00;
            }

            if (!trayOpen)
                return 0x80;

            trayCloseCycles = 0;
            spinning = driveOpen;
            SetReady(driveOpen ? READY_READY : (byte)(READY_READY & unchecked((byte)~READY_FLAG_READY)));
            SetStatus(driveOpen ? CDVD_STATUS_PAUSE : CDVD_STATUS_STOP);
            CDVD_REGS8[DISC_TYPE] = discType;
            return 0x00;
        }

        private void StoreRegionParamsFromSParams()
        {
            StoreNvramBytes(nvmLayout.RegParamsOffset, sParam.ToArray(), 2, 8);
        }

        private void StoreWriteModelNameParams()
        {
            if (sParam.Count == 0)
                return;

            byte[] p = sParam.ToArray();
            int count = p.Length;
            if (count > 16)
                count = 16;

            StoreNvramBytes(nvmLayout.ModelNumOffset, p, 0, count);
        }

        private void BuildS03Subcommand()
        {
            byte selector = sParam.Count != 0 ? sParam.Dequeue() : (byte)0x00;

            switch (selector)
            {
                case 0x00: // Four MEC bytes, with no additional status byte.
                    sResult.Enqueue((byte)mechaconVersion);
                    sResult.Enqueue((byte)(mechaconVersion >> 8));
                    sResult.Enqueue((byte)(mechaconVersion >> 16));
                    sResult.Enqueue((byte)(mechaconVersion >> 24));
                    break;

                case 0x30: // Tray check (1:2)
                    sResult.Enqueue(CDVD_REGS8[STATUS]);
                    sResult.Enqueue((byte)((CDVD_REGS8[STATUS] & CDVD_STATUS_TRAY_OPEN) != 0 ? 0x08 : 0x00));
                    break;

                case 0x44: // write console ID (9:1)
                    StoreNvramBytes(nvmLayout.ConsoleIdOffset, sParam.ToArray(), 0, 8);
                    sResult.Enqueue(0x00);
                    break;

                case 0x45: // read console ID (1:9)
                    EnqueueStatusPlusNvram(nvmLayout.ConsoleIdOffset, 8);
                    break;

                case 0x40: // OpenConfig via 03:40 on some CDVDMANs.
                    OpenConfigFromParams();
                    sResult.Enqueue(0x00);
                    break;

                case 0x41: // ReadConfig via 03:41.
                    BuildReadConfigResult();
                    break;

                case 0x42: // WriteConfig via 03:42.
                    StoreWriteConfigParams();
                    sResult.Enqueue(0x00);
                    break;

                case 0x43: // CloseConfig via 03:43.
                    CloseConfig();
                    sResult.Enqueue(0x00);
                    break;

                case 0x46: // DNAS/newer mechacon unlock sequence part 1.
                case 0x47: // DNAS/newer mechacon unlock sequence part 2.
                    sResult.Enqueue(0x00);
                    break;

                case 0xEF: // read console temperature (1:3)
                    EnqueueBytes(new byte[] { 0x00, 0x0F, 0x05 });
                    break;

                case 0xFD: // _sceCdReadRenewalDate (1:6), BCD
                    EnqueueBytes(new byte[] { 0x00, 0x04, 0x12, 0x10, 0x01, 0x30 });
                    break;

                default:
                    sResult.Enqueue(0x81);
                    break;
            }
        }

        private void BuildReadModelNumberResult()
        {
            byte[] p = sParam.ToArray();
            int offset = p.Length != 0 ? p[0] : 0;
            int modelOffset = nvmLayout.ModelNumOffset + offset;

            sResult.Enqueue(0x00);
            for (int i = 0; i < 8; i++)
                sResult.Enqueue(modelOffset + i >= 0 && modelOffset + i < NvmBytes.Length ? NvmBytes[modelOffset + i] : (byte)0x00);
        }

        private void StoreWriteModelNumberParams()
        {
            byte[] p = sParam.ToArray();
            if (p.Length == 0)
                return;

            int offset = p[0];
            StoreNvramBytes(nvmLayout.ModelNumOffset + offset, p, 1, 8);
        }

        private void BuildReadClockResult()
        {
            DateTime now = GetRtcTime();
            sResult.Enqueue(0x00);
            sResult.Enqueue(ToBcd(now.Second));
            sResult.Enqueue(ToBcd(now.Minute));
            sResult.Enqueue(ToBcd(now.Hour));
            sResult.Enqueue(0x00);
            sResult.Enqueue(ToBcd(now.Day));
            sResult.Enqueue(ToBcd(now.Month));
            sResult.Enqueue(ToBcd(now.Year % 100));
        }

        private void StoreClockFromParams()
        {
            byte[] p = sParam.ToArray();
            DateTime fallback = GetRtcTime();

            int second = p.Length >= 1 ? FromBcd(p[0]) : fallback.Second;
            int minute = p.Length >= 2 ? FromBcd(p[1]) % 60 : fallback.Minute;
            int hour = p.Length >= 3 ? FromBcd(p[2]) % 24 : fallback.Hour;
            int day = p.Length >= 5 ? FromBcd(p[4]) : fallback.Day;
            int month = p.Length >= 6 ? FromBcd((byte)(p[5] & 0x7F)) : fallback.Month;
            int year = p.Length >= 7 ? 2000 + FromBcd(p[6]) : fallback.Year;

            month = Math.Clamp(month, 1, 12);
            day = Math.Clamp(day, 1, DateTime.DaysInMonth(year, month));
            DateTime newTime = new DateTime(year, month, day, hour, minute, Math.Clamp(second, 0, 59), DateTimeKind.Local);
            bool sameSecondResync = newTime == new DateTime(
                fallback.Year,
                fallback.Month,
                fallback.Day,
                fallback.Hour,
                fallback.Minute,
                fallback.Second,
                DateTimeKind.Local);

            rtcBaseTime = newTime;
            if (!sameSecondResync)
            {
                rtcCrystalNumeratorRemainder = 0;
                rtcCrystalTickRemainder = 0;
            }
            rtcClockValid = true;

        }

        private void BuildReadNvmResult()
        {
            byte[] p = sParam.ToArray();
            int address = p.Length >= 2 ? ((p[0] << 8) | p[1]) : 0;
            int byteOffset = address << 1;

            if (byteOffset < 0 || byteOffset + 1 >= NvmBytes.Length)
            {
                sResult.Enqueue(0xFF);
                return;
            }

            sResult.Enqueue(0x00);
            sResult.Enqueue(NvmBytes[byteOffset + 1]);
            sResult.Enqueue(NvmBytes[byteOffset]);
        }

        private byte StoreWriteNvmParams()
        {
            byte[] p = sParam.ToArray();
            if (p.Length < 4)
                return 0xFF;

            int address = (p[0] << 8) | p[1];
            int byteOffset = address << 1;
            if (byteOffset < 0 || byteOffset + 1 >= NvmBytes.Length)
                return 0xFF;

            Span<byte> word = stackalloc byte[2] { p[3], p[2] };
            StoreNvramBytes(byteOffset, word, 0, 2);
            return 0x00;
        }

        private void BuildReadConfigResult()
        {
            byte[] result = new byte[16];

            if (configReadWrite != 0)
            {
                result[0] = 0x80;
                EnqueueBytes(result);
                return;
            }

            if (configBlockIndex >= configNumBlocks)
            {
                EnqueueBytes(result);
                return;
            }

            int sourceOffset;
            switch (configOffset)
            {
                case 0:
                    if (configBlockIndex >= 4)
                    {
                        EnqueueBytes(result);
                        return;
                    }
                    sourceOffset = nvmLayout.Config0Offset + (configBlockIndex++ * 16);
                    break;

                case 2:
                    if (configBlockIndex >= 7)
                    {
                        EnqueueBytes(result);
                        return;
                    }
                    sourceOffset = nvmLayout.Config2Offset + (configBlockIndex++ * 16);
                    break;

                default:
                    if (configBlockIndex >= 2)
                    {
                        EnqueueBytes(result);
                        return;
                    }
                    sourceOffset = nvmLayout.Config1Offset + (configBlockIndex++ * 16);
                    break;
            }

            NvmBytes.Slice(sourceOffset, result.Length).CopyTo(result);

            EnqueueBytes(result);
        }

        private void StoreWriteConfigParams()
        {
            if (configReadWrite != 1 || configBlockIndex >= configNumBlocks)
                return;

            byte[] p = sParam.ToArray();
            int copy = Math.Min(16, p.Length);

            int destOffset;
            switch (configOffset)
            {
                case 0:
                    if (configBlockIndex >= 4)
                        return;
                    destOffset = nvmLayout.Config0Offset + (configBlockIndex++ * 16);
                    break;

                case 2:
                    if (configBlockIndex >= 7)
                        return;
                    destOffset = nvmLayout.Config2Offset + (configBlockIndex++ * 16);
                    break;

                default:
                    if (configBlockIndex >= 2)
                        return;
                    destOffset = nvmLayout.Config1Offset + (configBlockIndex++ * 16);
                    break;
            }

            StoreNvramBytes(destOffset, p, 0, copy);
        }

        private void OpenConfigFromParams()
        {
            byte[] p = sParam.ToArray();
            configOpen = true;
            configReadWrite = p.Length > 0 ? p[0] : 0;
            configOffset = p.Length > 1 ? p[1] : 0;
            configNumBlocks = p.Length > 2 ? p[2] : 0;
            configBlockIndex = 0;
            configReadOffset = configOffset switch
            {
                0 => nvmLayout.Config0Offset,
                2 => nvmLayout.Config2Offset,
                _ => nvmLayout.Config1Offset
            };
        }

        private void CloseConfig()
        {
            configOpen = false;
            configReadOffset = nvmLayout.Config0Offset;
            configReadWrite = 0;
            configOffset = 0;
            configNumBlocks = 0;
            configBlockIndex = 0;
        }

        private void EnqueueStatusPlusNvram(int offset, int count)
        {
            sResult.Enqueue(0x00);
            EnqueueNvram(offset, count);
        }

        private void StoreNvramBytes(int offset, ReadOnlySpan<byte> data, int dataOffset, int count)
        {
            Span<byte> destination = NvmBytes;
            for (int i = 0; i < count; i++)
            {
                int src = dataOffset + i;
                int dst = offset + i;
                if (src < 0 || src >= data.Length || dst < 0 || dst >= destination.Length)
                    continue;

                if (destination[dst] != data[src])
                {
                    destination[dst] = data[src];
                    nvmDirty = true;
                }
            }
            SaveNvramOverride();
        }

        private void BuildRegionParamsResult()
        {
            byte[] result = new byte[15];

            result[0] = 0x00;
            int zone = (byte)mechaconVersion;
            result[1] = zone < 8 ? (byte)(1 << zone) : (byte)0;
            result[2] = 0x00;

            NvmBytes.Slice(nvmLayout.RegParamsOffset, 8).CopyTo(result.AsSpan(3));

            EnqueueBytes(result);
        }

        private void BuildReadIdResult()
        {
            byte[] result = new byte[9];
            result[0] = 0x00;
            NvmBytes.Slice(nvmLayout.IlinkIdOffset, 8).CopyTo(result.AsSpan(1));

            EnqueueBytes(result);
        }

        private void StoreRemote2_7State()
        {
            byte[] p = sParam.ToArray();
            remote2ActionMask = (ushort)((p.Length > 0 ? p[0] : 0) |
                                         ((p.Length > 1 ? p[1] : 0) << 8));
        }

        private void BuildRemote2_7GetResult()
        {
            sResult.Enqueue(0x00);
            sResult.Enqueue((byte)remote2ActionMask);
            sResult.Enqueue((byte)(remote2ActionMask >> 8));
        }

        private void BuildDiscSerialResult()
        {
            byte[] result = new byte[13];
            result[0] = 0x00;

            string serial = FormatDiscSerialForBootParam(GetDiscSerialForKey());

            for (int i = 0; i < 8; i++)
                result[i + 1] = i < serial.Length ? (byte)serial[i] : (byte)0x00;

            for (int i = 9; i <= 12; i++)
                result[i] = i < serial.Length ? (byte)serial[i] : (byte)0x00;

            EnqueueBytes(result);
        }

        private static string FormatDiscSerialForBootParam(string serial)
        {
            serial = (serial ?? string.Empty).Trim().ToUpperInvariant().Replace('_', '-');
            int semi = serial.IndexOf(';');
            if (semi >= 0)
                serial = serial.Substring(0, semi);

            string compact = serial.Replace("-", string.Empty).Replace(".", string.Empty);
            if (compact.Length >= 9)
                return compact.Substring(0, 4) + "-" + compact.Substring(4, 3) + "." + compact.Substring(7);

            return serial;
        }

        private void EnqueueBytes(byte[] data)
        {
            if (data == null)
                return;

            for (int i = 0; i < data.Length; i++)
                sResult.Enqueue(data[i]);
        }

        private void BuildConfigResponse()
        {
            // Consume optional selector byte if the BIOS wrote one.
            byte selector = sParam.Count != 0 ? sParam.Dequeue() : (byte)0x00;

            switch (selector)
            {
                case 0x00:
                    EnqueueNvram(nvmLayout.Config0Offset, 16);
                    break;
                case 0x01:
                    EnqueueNvram(nvmLayout.Config1Offset, 16);
                    break;
                case 0x02:
                    EnqueueNvram(nvmLayout.Config2Offset, 16);
                    break;
                default:
                    for (int i = 0; i < 4; i++)
                        sResult.Enqueue(0x00);
                    break;
            }
        }

    }
}
