using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class PPU
    {
        public const int ScreenWidth = 256, ScreenHeight = 192;
        public const int MappingOffset = 0xA4000;
        public const int ScanlineOffset = 0xA6400;
        public const int ScanlineStride = 0x1200;
        // Unused space in row zero’s register snapshot holds the mapping key.
        public const int FrameMappingKeyOffset = ScanlineOffset + 0x1F0;
        public const int DisplayFIFOOffset = ScanlineOffset + ScreenHeight * ScanlineStride;
        public const int GeometryOffset = DisplayFIFOOffset + ScreenWidth * ScreenHeight * 2;
        public const int SpriteMaskOffset = GeometryOffset + Geometry.RenderWords * 4;
        public const int SpriteMaskStride = 32;
        public const int FrameBytes = SpriteMaskOffset + ScreenHeight * SpriteMaskStride;
        public byte[] FrameState = new byte[FrameBytes];
        public ulong Frames;
        private readonly int[] affineReference = new int[8];
        private readonly int[] affineMosaicReference = new int[8];

        private static int Sign28(int value) => (value << 4) >> 4;

        private void ReloadAffineReferences(byte* registers)
        {
            for (int engine = 0; engine < 2; engine++)
                for (int component = 0; component < 4; component++)
                {
                    int register = engine * 0x1000 + 0x28 + (component >> 1) * 16 + (component & 1) * 4;
                    int index = engine * 4 + component;
                    affineMosaicReference[index] = affineReference[index] = Sign28(*(int*)(registers + register));
                }
        }

        private void AdvanceAffineReferences(byte* registers)
        {
            for (int engine = 0; engine < 2; engine++)
                for (int layer = 0; layer < 2; layer++)
                {
                    int matrix = engine * 0x1000 + 0x20 + layer * 16;
                    int index = engine * 4 + layer * 2;
                    affineReference[index] = Sign28(affineReference[index] + *(short*)(registers + matrix + 2));
                    affineReference[index + 1] = Sign28(affineReference[index + 1] + *(short*)(registers + matrix + 6));
                }
        }

        private void SnapshotAffineReferences(byte* scanline, int line)
        {
            for (int engine = 0; engine < 2; engine++)
                for (int layer = 0; layer < 2; layer++)
                {
                    byte* regs = scanline + engine * 0x80;
                    int index = engine * 4 + layer * 2;
                    int matrix = 0x20 + layer * 16;
                    int mosaic = (*(ushort*)(regs + 0x4C) >> 4 & 15) + 1;
                    bool enabled = (*(ushort*)(regs + 0x0C + layer * 2) & 0x40) != 0;
                    if (!enabled || line % mosaic == 0)
                    {
                        affineMosaicReference[index] = affineReference[index];
                        affineMosaicReference[index + 1] = affineReference[index + 1];
                    }
                    *(int*)(regs + matrix + 8) = affineMosaicReference[index];
                    *(int*)(regs + matrix + 12) = affineMosaicReference[index + 1];
                }
        }

        // Old states recorded programmed origins rather than internal origins.
        // Reconstruct the previous approximation for existing rows on import.
        private void RestoreLegacyAffineReferences()
        {
            byte* registers = RAM.ARM9_HW_REGS;
            fixed (byte* frame = FrameState)
            {
                ReloadAffineReferences(registers);
                int completed = Math.Min(ScreenHeight, line + (dotCycles >= 1606 ? 1 : 0));
                for (int y = 0; y < completed; y++)
                    for (int engine = 0; engine < 2; engine++)
                        for (int layer = 0; layer < 2; layer++)
                        {
                            byte* regs = frame + ScanlineOffset + y * ScanlineStride + engine * 0x80;
                            int matrix = 0x20 + layer * 16;
                            int sampleY = y;
                            if ((*(ushort*)(regs + 0x0C + layer * 2) & 0x40) != 0)
                                sampleY -= sampleY % ((*(ushort*)(regs + 0x4C) >> 4 & 15) + 1);
                            *(int*)(regs + matrix + 8) = Sign28(*(int*)(regs + matrix + 8) + *(short*)(regs + matrix + 2) * sampleY);
                            *(int*)(regs + matrix + 12) = Sign28(*(int*)(regs + matrix + 12) + *(short*)(regs + matrix + 6) * sampleY);
                        }
                for (int y = 0; y < completed; y++) AdvanceAffineReferences(registers);
                Array.Copy(affineReference, affineMosaicReference, affineReference.Length);
            }
        }

        private void CaptureScanline(int line)
        {
            int offset = ScanlineOffset + line * ScanlineStride;
            byte* registers = RAM.ARM9_HW_REGS, palette = RAM.Palette, oam = RAM.OAM;
            fixed (byte* destination = FrameState)
            {
                byte* scanline = destination + offset;
                Buffer.MemoryCopy(registers, scanline, 0x80, 0x80);
                Buffer.MemoryCopy(registers + 0x1000, scanline + 0x80, 0x80, 0x80);
                SnapshotAffineReferences(scanline, line);
                *(uint*)(scanline + 0x110) = *(uint*)(registers + 0x350);
                *(uint*)(scanline + 0x114) = *(uint*)(registers + 0x354);
                scanline[0x118] = registers[0x340];
                Buffer.MemoryCopy(registers + 0x358, scanline + 0x120, 0x28, 0x28);
                Buffer.MemoryCopy(registers + 0x380, scanline + 0x180, 0x40, 0x40);
                *(ushort*)(scanline + 0x100) = *(ushort*)(registers + 0x304);
                Buffer.MemoryCopy(registers + 0x240, scanline + 0x104, 12, 12);
                Buffer.MemoryCopy(palette, scanline + 0x200, 0x800, 0x800);
                Buffer.MemoryCopy(oam, scanline + 0xA00, 0x800, 0x800);
                uint* masks = (uint*)(destination + SpriteMaskOffset + line * SpriteMaskStride);
                for (int n = 0; n < 8; n++) masks[n] = 0;
                for (int engine = 0; engine < 2; engine++)
                {
                    ushort* attributes = (ushort*)(oam + engine * 0x400);
                    for (int i = 0; i < 128; i++)
                    {
                        int at0 = attributes[i * 4], at1 = attributes[i * 4 + 1];
                        bool affine = (at0 & 256) != 0;
                        if ((!affine && (at0 & 512) != 0) || (at0 >> 14) == 3) continue;
                        int size = at1 >> 14;
                        int height = (at0 >> 14) switch
                        {
                            0 => 8 << size,
                            1 => size < 2 ? 8 : 16 << (size - 2),
                            _ => size == 0 ? 16 : size == 1 ? 32 : size == 2 ? 32 : 64
                        };
                        if (affine && (at0 & 512) != 0) height *= 2;
                        if (((line - (at0 & 255)) & 255) < height)
                            masks[engine * 4 + (i >> 5)] |= 1u << (i & 31);
                    }
                }
            }
        }

        // In LCDC display mode the video engine reads the selected bank during
        // this line, not at VBlank. Preserve those raw RGB555 words before
        // display capture can overwrite that same bank. FIFO display and LCDC
        // display are mutually exclusive; the capture source FIFO is consumed
        // before reusing the row's existing display-data storage.
        private int CompleteDisplayLine(byte* registers, int scanline, TLB? tlb)
        {
            uint display = *(uint*)registers;
            if (((display >> 16) & 3) != 2)
                return CaptureVRAMLine(registers, scanline, tlb);

            int bank = (int)((display >> 18) & 3);
            ushort* pixels = stackalloc ushort[ScreenWidth];
            if ((registers[0x240 + bank] & 0x87) == 0x80)
            {
                Buffer.MemoryCopy(RAM.VRAM + bank * 0x20000 + scanline * ScreenWidth * 2,
                        pixels, ScreenWidth * 2, ScreenWidth * 2);
            }
            else new Span<ushort>(pixels, ScreenWidth).Clear();
            int result = CaptureVRAMLine(registers, scanline, tlb);
            if (result < 0) return result;
            fixed (byte* frame = FrameState)
                Buffer.MemoryCopy(pixels, frame + DisplayFIFOOffset + scanline * ScreenWidth * 2,
                    ScreenWidth * 2, ScreenWidth * 2);
            return 0;
        }

        // The 3D engine starts rendering the swapped polygon list 48 lines
        // before line 0 and reads texture and texture-palette VRAM from then
        // on. Software may upload the next list's textures afterwards, so the
        // banks mapped for 3D (A-G) and their assignment are latched here and
        // kept by the VBlank snapshot. Geometry header words 2-3 hold the
        // assignment; banks are copied once per frame either here or at VBlank.
        public const int TextureLatchLine = Scanlines - 48;
        public const int TextureBanksOffset = GeometryOffset + 8;
        private static readonly int[] TextureBankOffset = [0, 0x20000, 0x40000, 0x60000, 0x80000, 0x90000, 0x94000];
        private static readonly int[] TextureBankSize = [0x20000, 0x20000, 0x20000, 0x20000, 0x10000, 0x4000, 0x4000];

        private void LatchTextureMemory()
        {
            byte* vram = RAM.VRAM, registers = RAM.ARM9_HW_REGS;
            fixed (byte* frame = FrameState)
            {
                byte* banks = frame + TextureBanksOffset;
                for (int bank = 0; bank < 7; bank++)
                {
                    byte control = registers[0x240 + bank];
                    banks[bank] = control;
                    if ((control & 0x87) == 0x83)
                        Buffer.MemoryCopy(vram + TextureBankOffset[bank], frame + TextureBankOffset[bank], TextureBankSize[bank], TextureBankSize[bank]);
                }
                banks[7] = 0;
            }
        }

        public void CaptureVRAM(TLB tlb)
        {
            byte* vram = RAM.VRAM, registers = RAM.ARM9_HW_REGS;
            fixed (byte* destination = FrameState)
            {
                // A bank still mapped for 3D keeps its render-start contents.
                // Banks remapped since then are copied live for the 2D engine.
                byte* latched = destination + TextureBanksOffset;
                int start = 0;
                for (int bank = 0; bank < 7; bank++)
                {
                    if ((latched[bank] & 0x87) != 0x83 || (registers[0x240 + bank] & 0x87) != 0x83) continue;
                    Buffer.MemoryCopy(vram + start, destination + start, TextureBankOffset[bank] - start, TextureBankOffset[bank] - start);
                    start = TextureBankOffset[bank] + TextureBankSize[bank];
                }
                Buffer.MemoryCopy(vram + start, destination + start, RAM.SIZE_VRAM - start, RAM.SIZE_VRAM - start);
                tlb.CopyDisplayMappings((int*)(destination + MappingOffset));
                Buffer.MemoryCopy(registers + 0x240, destination + FrameMappingKeyOffset, 12, 12);
                geometry.CopyRenderList((uint*)(destination + GeometryOffset));
            }
        }
    }
}
