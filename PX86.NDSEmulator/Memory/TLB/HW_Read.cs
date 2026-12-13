using PX86.NDSEmulator.HWController;

namespace PX86.NDSEmulator.Memory
{
    public unsafe partial class TLB
    {
        public int HW_Read_ARM9(uint pAddr, byte* mem8, int bits, out uint value)
        {
            value = 0;
            if (bits != 8 && bits != 16 && bits != 32) return -2;
            int shift = (int)(pAddr & 3) * 8;
            uint mask = uint.MaxValue >> (32 - bits);
            switch (pAddr & ~3u)
            {
                // Unpopulated word slots in the original NDS ARM9 I/O map.
                // Keep defined device registers in their own cases below.
                case 0x058: case 0x05C:
                case >= 0x070 and <= 0x0AC:
                case >= 0x0F0 and <= 0x0FC:
                case >= 0x110 and <= 0x12C:
                case >= 0x134 and <= 0x17C:
                case >= 0x18C and <= 0x19C:
                case >= 0x1BC and <= 0x200:
                case 0x20C:
                case >= 0x218 and <= 0x23C:
                case >= 0x24C and <= 0x27C:
                case 0x284: case 0x288: case 0x28C:
                case >= 0x2C0 and <= 0x2FC:
                case >= 0x308 and <= 0x31C:
                case >= 0x6A4 and <= 0xFFC:
                case >= 0x1070 and <= 0x1FFC:
                case 0x324: case 0x328: case 0x32C:
                case 0x344: case 0x348: case 0x34C:
                case >= 0x3C0 and <= 0x5FC:
                case 0x608: case 0x60C:
                case 0x614: case 0x618: case 0x61C: case 0x638: case 0x63C:
                case 0x1004: case >= 0x1058 and <= 0x1068:
                    value = 0; break;
                case 0x000: case >= 0x008 and <= 0x054: case 0x060: case 0x064: case 0x068: case 0x06C:
                case >= 0x330 and <= 0x340: case >= 0x350 and <= 0x3BC: case 0x610:
                case 0x1000: case >= 0x1008 and <= 0x1054: case 0x106C:
                    int displayResult = PPU.ReadRegister(pAddr & ~3u, mem8, out value);
                    if (displayResult < 0) return displayResult;
                    break;
                case 0x320: return -2; // RDLINES_COUNT requires the 3D rasterizer.
                case 0x604: value = ppu.geometry.RAMCount; break;
                case 0x600: value = ppu.geometry.Status; break;
                case >= 0x620 and <= 0x634: case >= 0x640 and <= 0x6A0:
                    value = ppu.geometry.ReadResult(pAddr & ~3u); break;
                case >= 0x0B0 and <= 0x0DC:
                    value = arm9.dmac.Read(pAddr & ~3u); break;
                case 0x280: value = arm9.division.Control; break;
                case 0x290: value = (uint)arm9.division.Numerator; break;
                case 0x294: value = (uint)(arm9.division.Numerator >> 32); break;
                case 0x298: value = (uint)arm9.division.Denominator; break;
                case 0x29C: value = (uint)(arm9.division.Denominator >> 32); break;
                case 0x2A0: value = (uint)arm9.division.Quotient; break;
                case 0x2A4: value = (uint)(arm9.division.Quotient >> 32); break;
                case 0x2A8: value = (uint)arm9.division.Remainder; break;
                case 0x2AC: value = (uint)(arm9.division.Remainder >> 32); break;
                case 0x2B0: value = arm9.squareRoot.Control; break;
                case 0x2B4: value = arm9.squareRoot.Result; break;
                case 0x2B8: value = (uint)arm9.squareRoot.Parameter; break;
                case 0x2BC: value = (uint)(arm9.squareRoot.Parameter >> 32); break;
                case >= 0x0E0 and <= 0x0EC: value = *(uint*)(mem8 + (pAddr & ~3u)); break;
                case 0x004: // DISPSTAT / VCOUNT
                    value = *(uint*)(mem8 + 0x004);
                    break;
                case 0x100: case 0x104: case 0x108: case 0x10C:
                    int channel = (int)((pAddr - 0x100) >> 2);
                    value = arm9.timers.Counter[channel] | ((uint)arm9.timers.Control[channel] << 16);
                    break;
                case 0x130: // KEYINPUT / KEYCNT
                    value = *(uint*)(mem8 + 0x130);
                    break;
                case 0x180: value = ipc.ReadSync(0); break;
                case 0x184: value = ipc.ReadControl(0); break;
                case 0x188: // Write-only IPC send port.
                case 0x1A8: case 0x1AC: // Write-only cartridge command.
                case 0x1B0: case 0x1B4: case 0x1B8: // Write-only encryption seeds.
                    value = 0; break;
                case 0x1A0: if ((mem8[0x205] & 8) != 0) break; value = cartridge.AuxControl | ((uint)cartridge.AuxData << 16); break;
                case 0x1A4: if ((mem8[0x205] & 8) != 0) break; value = cartridge.ROMControl; break;
                case 0x204: value = *(uint*)(mem8 + 0x204); break;
                case 0x208: value = arm9.cpuio.IME ? 1u : 0u; break;
                case 0x210: value = arm9.cpuio.IE; break;
                case 0x214: value = arm9.cpuio.IF; break;
                case 0x300: value = mem8[0x300]; break;
                case 0x304: value = *(ushort*)(mem8 + 0x304); break;
                case 0x100000:
                    if (bits != 32) return -2;
                    value = ipc.Receive(0);
                    return 0;
                case 0x100010:
                    if ((mem8[0x205] & 8) != 0) return 0;
                    if (bits != 32) return -2;
                    value = cartridge.ReadData();
                    return 0;
                case 0x240: case 0x244: case 0x248:
                    value = *(uint*)(mem8 + (pAddr & ~3u));
                    break;
                default: return -2;
            }
            value = (value >> shift) & mask;
            return 0;
        }

        public int HW_Read_ARM7(uint pAddr, byte* mem8, int bits, out uint value)
        {
            value = 0;
            if (bits != 8 && bits != 16 && bits != 32) return -2;
            int shift = (int)(pAddr & 3) * 8;
            uint mask = uint.MaxValue >> (32 - bits);
            switch (pAddr & ~3u)
            {
                // Original DS ARM7 has no 2D/3D engine, DMA fill registers or math unit.
                // Unpopulated word slots in the ordinary ARM7 I/O pages.
                case 0x000:
                case >= 0x008 and <= 0x0AC:
                case >= 0x0E0 and <= 0x0FC:
                case >= 0x110 and <= 0x11C:
                case 0x124: case 0x12C:
                case >= 0x13C and <= 0x17C:
                case >= 0x18C and <= 0x19C:
                case 0x1BC:
                case >= 0x1C4 and <= 0x200:
                case 0x20C:
                case >= 0x218 and <= 0x23C:
                case >= 0x244 and <= 0x2FC:
                case >= 0x30C and <= 0x3FC:
                case 0x50C:
                case >= 0x520 and <= 0x107C:
                case >= 0x1084 and <= 0x1FFC:
                    value = 0; break;
                case >= 0x800000 and < 0x810000:
                    return arm7.wifi.Read(pAddr - 0x800000, bits, out value);
                case >= 0x400 and <= 0x508:
                case 0x510: case 0x514: case 0x518: case 0x51C:
                    value = arm7.spu.Read(pAddr & ~3u); break;
                case 0x1080: value = 0; break;
                case 0x120: case 0x128: value = *(uint*)(mem8 + (pAddr & ~3u)); break;
                case >= 0x0B0 and <= 0x0DC:
                    value = arm7.dmac.Read(pAddr & ~3u); break;
                case 0x138: value = arm7.rtc.Read(); break;
                case 0x004: // DISPSTAT / VCOUNT
                    value = *(uint*)(mem8 + 0x004);
                    break;
                case 0x100: case 0x104: case 0x108: case 0x10C:
                    int channel = (int)((pAddr - 0x100) >> 2);
                    value = arm7.timers.Counter[channel] | ((uint)arm7.timers.Control[channel] << 16);
                    break;
                case 0x130: // KEYINPUT / KEYCNT
                    value = *(uint*)(mem8 + 0x130);
                    break;
                case 0x180: value = ipc.ReadSync(1); break;
                case 0x184: value = ipc.ReadControl(1); break;
                case 0x188: // Write-only IPC send port.
                case 0x1A8: case 0x1AC: // Write-only cartridge command.
                case 0x1B0: case 0x1B4: case 0x1B8: // Write-only encryption seeds.
                    value = 0; break;
                case 0x1A0: if ((mem8[0x205] & 8) == 0) break; value = cartridge.AuxControl | ((uint)cartridge.AuxData << 16); break;
                case 0x1A4: if ((mem8[0x205] & 8) == 0) break; value = cartridge.ROMControl; break;
                case 0x204:
                    value = *(uint*)(mem8 + 0x204);
                    if ((*(ushort*)(mem8 + 0x304) & 2) == 0) value &= 0xFFFF;
                    break;
                case 0x208: value = arm7.cpuio.IME ? 1u : 0u; break;
                case 0x210: value = arm7.cpuio.IE; break;
                case 0x214: value = arm7.cpuio.IF; break;
                case 0x300: value = *(ushort*)(mem8 + 0x300); break;
                case 0x304: value = *(ushort*)(mem8 + 0x304); break;
                case 0x100000:
                    if (bits != 32) return -2;
                    value = ipc.Receive(1);
                    return 0;
                case 0x100010:
                    if ((mem8[0x205] & 8) == 0) return 0;
                    if (bits != 32) return -2;
                    value = cartridge.ReadData();
                    return 0;
                case 0x134:
                    value = *(uint*)(mem8 + 0x134) & ~0x00400000u;
                    if (!spi.touchscreen.PenDown) value |= 0x00400000u;
                    break;
                case 0x1C0: value = spi.Control | ((uint)spi.Data << 16); break;
                case 0x240:
                    value = *(ushort*)(mem8 + 0x240);
                    break;
                case 0x308: value = *(ushort*)(mem8 + 0x308); break;
                default: return -2;
            }
            value = (value >> shift) & mask;
            return 0;
        }

    }
}
