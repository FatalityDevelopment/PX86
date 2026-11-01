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
        // The 8MB card image itself is NOT saved here -- directory mode is persisted
        // by the scheduled directory flush and image mode by the card protocol end, and
        // embedding a stale copy in a save-state risks clobbering out-of-band
        // edits to that file later. Only the transfer/protocol state machine
        // (which command byte we're mid-transaction on) is real save-state data.
        // Inserted/McDirPath/backingPath etc. are host-configuration set once at
        // startup (SetMCDir/SetMCImage), not saved either.
        public byte[] DumpState()
        {
            byte[] data = new byte[18 + ps1Buffer.Length];
            int offset = 0;

            data[offset++] = terminator;

            data[offset++] = (byte)currentSector;
            data[offset++] = (byte)(currentSector >> 8);
            data[offset++] = (byte)(currentSector >> 16);
            data[offset++] = (byte)(currentSector >> 24);

            data[offset++] = (byte)sectorOffset;
            data[offset++] = (byte)(sectorOffset >> 8);
            data[offset++] = (byte)(sectorOffset >> 16);
            data[offset++] = (byte)(sectorOffset >> 24);

            data[offset++] = (byte)(dirty ? 1 : 0);

            data[offset++] = (byte)ps1CurrentByte;
            data[offset++] = (byte)(ps1CurrentByte >> 8);
            data[offset++] = (byte)(ps1CurrentByte >> 16);
            data[offset++] = (byte)(ps1CurrentByte >> 24);

            data[offset++] = ps1SectorAddrMSB;
            data[offset++] = ps1SectorAddrLSB;
            data[offset++] = ps1Checksum;
            data[offset++] = ps1ExpectedChecksum;

            for (int i = 0; i < ps1Buffer.Length; i++)
                data[offset++] = ps1Buffer[i];

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            terminator = stateData[offset++];

            currentSector = (uint)(stateData[offset]
                | (stateData[offset + 1] << 8)
                | (stateData[offset + 2] << 16)
                | (stateData[offset + 3] << 24));
            offset += 4;

            sectorOffset = stateData[offset]
                | (stateData[offset + 1] << 8)
                | (stateData[offset + 2] << 16)
                | (stateData[offset + 3] << 24);
            offset += 4;

            // Backing contents are external in both modes. Keep their current dirty flag.
            offset++;

            ps1CurrentByte = stateData[offset]
                | (stateData[offset + 1] << 8)
                | (stateData[offset + 2] << 16)
                | (stateData[offset + 3] << 24);
            offset += 4;

            ps1SectorAddrMSB = stateData[offset++];
            ps1SectorAddrLSB = stateData[offset++];
            ps1Checksum = stateData[offset++];
            ps1ExpectedChecksum = stateData[offset++];

            for (int i = 0; i < ps1Buffer.Length; i++)
                ps1Buffer[i] = stateData[offset++];
        }
    }
}
