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
        private byte GetReadParamByte(int index, byte fallback = 0)
        {
            return nParam.Count > index ? nParam[index] : fallback;
        }

        private bool IsReadRangeValid(uint lsn, uint sectors)
        {
            if (sectors == 0)
                return false;

            uint last = GetLastDiscSector();
            if (last == 0)
                return true;

            ulong end = (ulong)lsn + (ulong)sectors - 1ul;
            return end <= last;
        }

        private void SetReadCommandError(byte error)
        {
            CDVD_REGS8[ERROR] = error;
            readCommandParamError = true;
            CancelActiveRead();
            SetStatus(CDVD_STATUS_SEEK);
        }

        private bool ValidateReadSpeed(bool dvdTransfer)
        {
            byte spindle = GetReadParamByte(9);
            int speed = (spindle & 0x3F) != 0 ? (spindle & 0x3F) : (dvdTransfer ? 3 : 5);

            if (speed < 1)
                return false;

            if (dvdTransfer)
                return speed <= 3;

            return speed <= 5;
        }

        private void CompleteReadCommand(byte command)
        {
            if (!driveOpen || (!mountedDriveMode && driveStream == null) || (mountedDriveMode && !virtualIsoReady))
            {
                CDVD_REGS8[ERROR] = 0x80;
                SetStatus(0x01);
                CDVD_REGS8[DISC_TYPE] = CDVD_DISC_NO_DISC;
                return;
            }

            if ((command == 0x07 || command == 0x0E) && discType == CDVD_DISC_PS2_DVD)
            {
                SetReadCommandError(0x14);
                return;
            }

            DecodeReadParams(command, out uint lsn, out uint sectors);

            if (sectors == 0)
            {
                SetReadCommandError(0x21);
                return;
            }

            if (!IsReadRangeValid(lsn, sectors))
            {
                ConsoleOutput.PrintLine(ConsoleColor.Magenta,
                    $"[CDVD-RANGE] REJECT lsn={lsn} sectors={sectors} end={(ulong)lsn + sectors - 1} last={GetLastDiscSector()} driveLength={driveLength} rawSectorSize={rawSectorSize} mountedDriveMode={mountedDriveMode}");
                SetReadCommandError(0x30);
                return;
            }

            pendingLsn = lsn;
            pendingSectors = sectors;
            pendingDest = 0;
            pendingRead = true;

            // CDVD does not copy sector data to an address contained in the N-command
            // parameter stream.  The command prepares CDVD read state; IOP DMA3 is
            // the data path.  Treating the third parameter as a destination corrupts
            // low IOP RAM when the command format is lsn/sectors/mode/retry/etc.
            QueueSectorData(lsn, sectors, command == 0x08);
            pendingRead = false;
        }

        private void DecodeReadParams(byte command, out uint lsn, out uint sectors)
        {
            lsn = nParam.Count >= 4 ? ReadNParamU32LE(0) : 0u;
            sectors = nParam.Count >= 8 ? ReadNParamU32LE(4) : 1u;
        }

        private byte GetReadDataPattern()
        {
            return nParam.Count >= 11 ? nParam[10] : (byte)0x00;
        }

        private uint ReadNParamU32LE(int index)
        {
            return (uint)(nParam[index] | (nParam[index + 1] << 8) | (nParam[index + 2] << 16) | (nParam[index + 3] << 24));
        }

        private void QueueSectorData(uint lsn, uint sectors, bool dvdRead)
        {
            byte dataPattern = GetReadDataPattern();
            int blockSize;
            bool discIsDvd = discType == CDVD_DISC_PS2_DVD;
            bool dvdSpeedDomain = dvdRead || discIsDvd;

            if (!ValidateReadSpeed(dvdSpeedDomain))
            {
                CDVD_REGS8[ERROR] = 0x22;
                readCommandParamError = true;
                CancelActiveRead();
                return;
            }

            if (dvdRead)
            {
                if (dataPattern != 0x00)
                {
                    CDVD_REGS8[ERROR] = 0x22;
                    readCommandParamError = true;
                    CancelActiveRead();
                    return;
                }

                blockSize = 2064;
            }
            else
            {
                if (discIsDvd && dataPattern != 0x00)
                {
                    CDVD_REGS8[ERROR] = 0x22;
                    readCommandParamError = true;
                    CancelActiveRead();
                    return;
                }

                switch (dataPattern)
                {
                    case 0x00:
                        blockSize = SECTOR_SIZE;
                        break;
                    case 0x01:
                        blockSize = 2328;
                        break;
                    case 0x02:
                        blockSize = 2340;
                        break;
                    default:
                        CDVD_REGS8[ERROR] = 0x22;
                        readCommandParamError = true;
                        CancelActiveRead();
                        return;
                }
            }

            readActive = sectors != 0;
            readDvd = dvdRead;
            readLsn = lsn;
            readRemaining = sectors;
            readBlockSize = blockSize;
            // The first sector reaches DMA3 only after the drive gets there:
            // spin-up or seek, rotation, the sector read, then its DMA.
            StartReadTiming(lsn, dvdSpeedDomain, blockSize);
            dmaSectorPos = 0;
            dmaSectorSize = 0;
        }

        private void CancelActiveRead()
        {
            readActive = false;
            readDvd = false;
            readLsn = 0;
            readRemaining = 0;
            readBlockSize = 0;
            CancelReadDataReadyEvent();
            dmaSectorPos = 0;
            dmaSectorSize = 0;
        }

        private static string HexBytes(IReadOnlyList<byte> bytes, int count)
        {
            if (bytes == null || count <= 0)
                return string.Empty;

            int max = Math.Min(count, bytes.Count);
            StringBuilder sb = new StringBuilder(max * 3);
            for (int i = 0; i < max; i++)
            {
                if (i != 0)
                    sb.Append(' ');
                sb.Append(bytes[i].ToString("X2"));
            }

            return sb.ToString();
        }


    }
}
