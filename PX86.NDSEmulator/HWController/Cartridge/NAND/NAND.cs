using System.IO;
using System.Security.Cryptography;

namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class Cartridge
    {
        // NTR NAND chip geometry. Header fields are expressed in 128 KiB units.
        // The original Japanese UXB cartridge has zero in those fields; the
        // cartridge family identifies its documented 8 MiB hardware capacity.
        private uint IdentifyNAND()
        {
            if (ROMSize < 0x200 || ROM[0x12] != 0 || ROM[0x14] != 10 || ROM[0x0C] != (byte)'U') return 0;
            uint start = (uint)(ROM[0x96] | (ROM[0x97] << 8)) << 17;
            uint end = (uint)(ROM[0x94] | (ROM[0x95] << 8)) << 17;
            if ((start == NANDEnd - 0x800000 || start == NANDEnd - 0x1000000) && end <= start && end != 0) return start;
            if (ROM[0x0D] == (byte)'X' && ROM[0x0E] == (byte)'B') return NANDEnd - 0x800000;
            if (ROM[0x0D] == (byte)'O' && ROM[0x0E] == (byte)'R') return NANDEnd - 0x1000000;
            return 0;
        }

        private int LoadNANDBackup(string path)
        {
            uint start = nandBase;
            // Do not overwrite an incorrectly configured SPI save from an older build.
            int result = backup.LoadNAND(path, (int)(NANDEnd - start));
            if (result < 0) return result;
            // The ID data is stored in the last NAND page as well as returned by
            // command 94. Preserve imported ID data; initialize a stable virtual
            // serial only when the existing region is completely blank.
            Span<byte> serial = backup.Data.Slice(backup.Data.Length - 0x800, 16);
            bool blank = true;
            for (int i = 0; i < serial.Length; i++) if (serial[i] != 0xFF) { blank = false; break; }
            if (blank)
            {
                int idOffset = (int)NANDEnd - 0x800;
                if (ROMSize >= idOffset + 16 && ROM[idOffset] == 0xEC)
                    backup.ProgramNAND(backup.Data.Length - 0x800, ROM.AsSpan(idOffset, 16));
                else
                {
                    Span<byte> digest = stackalloc byte[32];
                    SHA256.HashData(ROM.AsSpan(0, 0x200), digest);
                    digest[0] = 0xEC;
                    digest[1] = 0;
                    backup.ProgramNAND(backup.Data.Length - 0x800, digest[..16]);
                }
            }
            return 0;
        }

        private void ResetNAND()
        {
            nandBase = IdentifyNAND();
            nandWindow = nandWriteAddress = 0;
            nandWriteLength = nandBusyCycles = 0;
            nandWriteEnabled = nandLocked = false;
            Array.Clear(nandWriteBuffer);
        }

        // Returns 1 for ordinary ROM commands, 0 for a NAND-handled command,
        // and -2 for genuinely unsupported transactions. Never bypass SPI/ROM
        // command decoding, encryption, transfer lengths, or bus completion.
        private int BeginNAND(ReadOnlySpan<byte> cmd, uint length, bool write)
        {
            uint target = ((uint)cmd[1] << 24) | ((uint)cmd[2] << 16) | ((uint)cmd[3] << 8) | cmd[4];
            if (write != (operation == 0x81)) return -2;
            switch (operation)
            {
                case 0x94:
                    if (length != 0x200 || nandWindow != 0) return -2;
                    address = 0; return 0;
                case 0xB2:
                    if (length != 0 || nandWindow != 0) return -2;
                    target &= ~(NANDWindowSize - 1);
                    if (target < nandBase) { nandLocked = true; return 0; }
                    nandWindow = target;
                    return 0;
                case 0xB3:
                    if (length != 4 || nandWindow != 0) return -2;
                    address = 0; return 0;
                case 0xBB:
                    if (length != 0x200 || nandWindow != 0) return -2;
                    address = 0; return 0;
                case 0x81:
                    if (length != 0x200 || nandWindow == 0) return -2;
                    if (nandBusyCycles == 0 && nandWriteEnabled && nandWriteLength < 0x800 &&
                        target >= nandWindow && target - nandWindow <= NANDWindowSize - 0x800 &&
                        target >= nandBase && target <= NANDEnd - 0x800 && (target & 0x7FF) == 0)
                    {
                        if (nandWriteLength == 0) nandWriteAddress = target;
                        else if (nandWriteAddress != target) nandWriteAddress = 0;
                    }
                    else nandWriteAddress = 0;
                    return 0;
                case 0x82:
                    if (length != 0 || nandWindow == 0) return -2;
                    if (nandBusyCycles == 0 && nandWriteEnabled && nandWriteAddress != 0 && nandWriteLength == 0x800)
                    {
                        // The last 128 KiB contains cartridge identity data and
                        // is read-only on the documented NTR NAND hardware.
                        if (nandWriteAddress <= NANDEnd - NANDWindowSize - 0x800 &&
                            (ulong)(nandWriteAddress - nandBase) + 0x800 <= (ulong)backup.Data.Length)
                            backup.ProgramNAND((int)(nandWriteAddress - nandBase), nandWriteBuffer);
                        nandBusyCycles = 33514; // nominal 1 ms program busy interval
                        nandWriteEnabled = false;
                        nandWriteAddress = 0;
                        nandWriteLength = 0;
                    }
                    return 0;
                case 0x84:
                    if (length != 0 || nandWindow == 0) return -2;
                    nandWriteAddress = 0; nandWriteLength = 0; return 0;
                case 0x85:
                    if (length != 0 || nandWindow == 0) return -2;
                    if (nandBusyCycles == 0) nandWriteEnabled = true;
                    return 0;
                case 0x87:
                    if (length != 0 || nandWindow == 0) return -2;
                    nandWriteEnabled = false; return 0;
                case 0x8B:
                    if (length != 0) return -2;
                    nandWindow = 0; nandWriteEnabled = false;
                    nandWriteAddress = 0; nandWriteLength = 0; return 0;
                case 0x0B:
                    if (length != 0x200) return -2;
                    address = 0; return 0;
                case >= 0x58 and <= 0x5F:
                    if (length != 0) return -2;
                    operation = 0x9F; return 0;
                case >= 0x60 and <= 0x68:
                    if (length != 0x800) return -2;
                    address = 0; return 0;
                case 0xB0:
                    if (length != 4) return -2;
                    address = 0; return 0;
                case 0xB5:
                    if (length != 0) return -2;
                    return 0;
                case 0xB7:
                    if (length != 0x200) return -2;
                    if (nandWindow != 0 || target >= nandBase)
                    {
                        address = target;
                        return 0;
                    }
                    return 1;
                case 0xB8:
                    if (length != 4) return -2;
                    return 1;
                case 0xD6:
                    if (length != 4) return -2;
                    address = 0; return 0;
                default: return -2;
            }
        }

        private bool ReadNAND(out uint value)
        {
            value = uint.MaxValue;
            switch (operation)
            {
                case 0x94:
                    // Samsung NAND ID + cartridge-local identification bytes.
                    if (address == 0) value = 0x9500F1EC;
                    else if (address == 4) value = 0x40;
                    else if (address >= 0x18 && address < 0x28 && backup.Data.Length >= 0x800)
                    {
                        fixed (byte* p = backup.Data) value = *(uint*)(p + backup.Data.Length - 0x800 + address - 0x18);
                    }
                    else value = 0;
                    address += 4;
                    return true;
                case 0x0B:
                    if (address + 4 <= 0x200) { fixed (byte* p = ROM) value = *(uint*)(p + address); }
                    address += 4; return true;
                case 0xB3: case >= 0x60 and <= 0x68: value = 0; return true;
                case 0xBB:
                    value = address == 0 ? 0x20090417u : address == 4 ? 4u : 0u;
                    address += 4; return true;
                case 0xB0: value = 0x01010101; return true;
                case 0xD6:
                    value = (uint)((nandBusyCycles == 0 ? 0x20 : 0) | (nandWriteEnabled ? 0x10 : 0)) * 0x01010101u;
                    return true;
                case 0xB7:
                    if (nandWindow == 0 && address < nandBase) return false;
                    if (nandWindow != 0 && address >= nandWindow && address - nandWindow < NANDWindowSize && address >= nandBase && address < NANDEnd)
                    {
                        uint offset = address - nandBase;
                        if (offset < (uint)backup.Data.Length)
                        {
                            fixed (byte* p = backup.Data)
                            {
                                if ((offset & 3) == 0) value = *(uint*)(p + offset);
                                else
                                {
                                    uint high = offset & ~0xFFFu;
                                    uint low = offset & 0xFFFu;
                                    value = (uint)(p[high | low] | (p[high | ((low + 1) & 0xFFF)] << 8) |
                                        (p[high | ((low + 2) & 0xFFF)] << 16) | (p[high | ((low + 3) & 0xFFF)] << 24));
                                }
                            }
                        }
                    }
                    address = readBase | ((address + 4) & 0xFFF);
                    return true;
                default: return false;
            }
        }

    }
}
