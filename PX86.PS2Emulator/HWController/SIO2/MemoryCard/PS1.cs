using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal partial class MemoryCard
    {
        private void ResetPS1State()
        {
            ps1CurrentByte = 2;
            ps1SectorAddrMSB = 0;
            ps1SectorAddrLSB = 0;
            ps1Checksum = 0;
            ps1ExpectedChecksum = 0;
            Array.Clear(ps1Buffer, 0, ps1Buffer.Length);
        }

        private void RecalculatePS1Addr()
        {
            uint sector = (uint)((ps1SectorAddrMSB << 8) | ps1SectorAddrLSB);
            currentSector = sector % SectorCount;
            sectorOffset = 0;
        }

        private byte Ps1ReadByte(byte data)
        {
            if (!Inserted)
                return 0xFF;

            byte ret;

            switch (ps1CurrentByte)
            {
                case 2:
                    ret = 0x5A;
                    break;

                case 3:
                    ret = 0x5D;
                    break;

                case 4:
                    ps1SectorAddrMSB = data;
                    ret = 0x00;
                    break;

                case 5:
                    ps1SectorAddrLSB = data;
                    RecalculatePS1Addr();
                    ret = 0x00;
                    break;

                case 6:
                    ret = 0x5C;
                    break;

                case 7:
                    ret = 0x5D;
                    break;

                case 8:
                    ret = ps1SectorAddrMSB;
                    break;

                case 9:
                    ret = ps1SectorAddrLSB;
                    break;

                case 138:
                    ret = ps1Checksum;
                    break;

                case 139:
                    ret = 0x47;
                    break;

                case 10:
                    ps1Checksum = (byte)(ps1SectorAddrMSB ^ ps1SectorAddrLSB);
                    LoadPS1SectorBuffer();
                    ret = ps1Buffer[0];
                    ps1Checksum ^= ret;
                    break;

                default:
                    int index = ps1CurrentByte - 10;
                    ret = (uint)index < ps1Buffer.Length ? ps1Buffer[index] : (byte)0x00;
                    ps1Checksum ^= ret;
                    break;
            }

            ps1CurrentByte++;
            return ret;
        }

        private byte Ps1WriteByte(byte data)
        {
            byte ret;

            switch (ps1CurrentByte)
            {
                case 2:
                    ret = 0x5A;
                    break;

                case 3:
                    ret = 0x5D;
                    break;

                case 4:
                    ps1SectorAddrMSB = data;
                    ret = 0x00;
                    break;

                case 5:
                    ps1SectorAddrLSB = data;
                    RecalculatePS1Addr();
                    ret = 0x00;
                    break;

                case 134:
                    ps1ExpectedChecksum = data;
                    ret = 0x00;
                    break;

                case 135:
                    ret = 0x5C;
                    break;

                case 136:
                    ret = 0x5D;
                    break;

                case 137:
                    if (ps1ExpectedChecksum != ps1Checksum)
                    {
                        ret = 0x4E;
                    }
                    else
                    {
                        SavePS1SectorBuffer();
                        ret = 0x47;
                    }
                    break;

                case 6:
                    ps1Checksum = (byte)(ps1SectorAddrMSB ^ ps1SectorAddrLSB);
                    ps1Buffer[0] = data;
                    ps1Checksum ^= data;
                    ret = 0x00;
                    break;

                default:
                    int index = ps1CurrentByte - 6;
                    if ((uint)index < ps1Buffer.Length)
                        ps1Buffer[index] = data;
                    ps1Checksum ^= data;
                    ret = 0x00;
                    break;
            }

            ps1CurrentByte++;
            return ret;
        }

        private void LoadPS1SectorBuffer()
        {
            int cardOff = (int)((currentSector % SectorCount) * PageSizeWithEcc);

            int available = Math.Min(ps1Buffer.Length, Math.Max(0, card.Length - cardOff));
            if (available != 0)
                NativeHelpers.CopyUnmanaged(card, (uint)cardOff, ps1Buffer, 0u, (uint)available);
            if (available != ps1Buffer.Length)
                Array.Fill(ps1Buffer, (byte)0xFF, available, ps1Buffer.Length - available);
        }

        private void SavePS1SectorBuffer()
        {
            int cardOff = (int)((currentSector % SectorCount) * PageSizeWithEcc);

            int available = Math.Min(ps1Buffer.Length, Math.Max(0, card.Length - cardOff));
            if (available != 0)
                NativeHelpers.CopyUnmanaged(ps1Buffer, 0u, card, (uint)cardOff, (uint)available);

            MarkDirty();
        }

    }
}
