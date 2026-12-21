using PX86.SEGADreamcastEmulator.HWController;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.PVR
{
    // PowerVR2 (CLX2) core: registers, texture memory, SPG raster timing and the
    // tile accelerator input. VRAM is stored in its 64-bit (interleaved) layout;
    // the 32-bit path is translated.
    public sealed unsafe partial class PVR
    {
        private const int RegisterBase = RAM.SIZE_PVR_VRAM;
        // Texture memory followed by the whole register file (palette and fog tables included).
        public const int GPUBytes = RegisterBase + 0x2000;
        private const uint VramMask = RAM.SIZE_PVR_VRAM - 1;

        private readonly HWController.HWController hw;
        private readonly uint[] registers = new uint[0x2000 / 4];
        private readonly VideoChanges changes = new();
        public DreamcastVulkan? Renderer;
        public ulong Frames { get; private set; }
        // Displayed frames that changed: a new scanout address, or a render into the shown buffer.
        public ulong Flips { get; private set; }
        private uint shownAddress = uint.MaxValue, renderedAddress = uint.MaxValue;
        public string Error = string.Empty;

        // SPG state.
        private int line;
        private int scanField;
        private ulong lineStart;
        private ulong nextLineAt
        {
            get => hw.events.DueAt(HardwareEvent.PvrLine);
            set => hw.events.Schedule(HardwareEvent.PvrLine, value);
        }
        private ulong linePhase;
        // SH4 clock at which the ISP/TSP finishes the current render (MaxValue: idle).
        private ulong renderDue
        {
            get => hw.events.DueAt(HardwareEvent.PvrRenderEnd);
            set => hw.events.Schedule(HardwareEvent.PvrRenderEnd, value);
        }

        public PVR(HWController.HWController hw)
        {
            this.hw = hw;
            ta = contexts[0];
            hw.events.Register(HardwareEvent.PvrRenderEnd, RenderEnd);
            hw.events.Register(HardwareEvent.PvrLine, AdvanceLine);
        }

        public void Reset()
        {
            RAM.Bytes(RAM.PVR_VRAM).Clear();
            Array.Clear(registers);
            Frames = 0;
            Error = string.Empty;
            registers[0x000 >> 2] = 0x17FD11DBu;
            registers[0x004 >> 2] = 0x00000011u;
            registers[0x0F4 >> 2] = 0x00000400u;   // SCALER_CTL: no vertical scaling
            registers[0x11C >> 2] = 0x000000FFu;   // PT_ALPHA_REF: only opaque texels pass; many programs never set it
            // SPG timing before the boot ROM programs it: NTSC 858x525 lines.
            registers[0x0D0 >> 2] = 0x00000150u;
            registers[0x0D8 >> 2] = 0x020C0359u;
            registers[0x0CC >> 2] = 0x00150104u;
            registers[0x0DC >> 2] = 0x00150104u;
            registers[0x0D4 >> 2] = 0x007E0345u;
            registers[0x0E0 >> 2] = 0x07D6C63Fu;
            registers[0x0C8 >> 2] = 0x03450000u;
            line = 0;
            scanField = 0;
            linePhase = 0;
            lineStart = hw.sh4.runState->Cycle;
            renderDue = ulong.MaxValue;
            ResetTA();
            changes.MarkAll();
            // First line: lines are a whole number of pixel clocks; carry the SH4-clock remainder.
            ulong pixelClock = (registers[0x044 >> 2] & 0x00800000u) != 0 ? 27_000_000UL : 13_500_000UL;
            ulong numerator = ((registers[0x0D8 >> 2] & 0x3FF) + 1) * 200_000_000UL;
            linePhase = numerator % pixelClock;
            nextLineAt = lineStart + numerator / pixelClock;
        }

        //================================================================ SPG
        // ((registers[0x0D0 >> 2] & 0x10u) != 0) scan counts each field separately: an odd line total splits
        // into a long (first) and a short field, e.g. 313 + 312 for 625 lines.

        // SH4 clocks from one vertical blank to the next, as the SPG is programmed.
        internal ulong FieldClocks
        {
            get
            {
                ulong pixelClock = (registers[0x044 >> 2] & 0x00800000u) != 0 ? 27_000_000UL : 13_500_000UL;
                ulong dots = ((registers[0x0D8 >> 2] & 0x3FFu) + 1UL) * (((registers[0x0D8 >> 2] >> 16) & 0x3FFu) + 1UL);
                return dots * 200_000_000UL / pixelClock / ((registers[0x0D0 >> 2] & 0x10u) != 0 ? 2UL : 1UL);
            }
        }

        private void RenderEnd(ulong due)
        {
            hw.holly.istnrm |= 1u << Holly.IRQ_RENDER_TSP | 1u << Holly.IRQ_RENDER_ISP | 1u << Holly.IRQ_RENDER_VIDEO;
            hw.holly.UpdateIRL();
        }

        // A raster line begins: V/H-blank interrupts, and the next line.
        private void AdvanceLine(ulong due)
        {
            lineStart = due;
            line++;
            if (line >= (((registers[0x0D0 >> 2] & 0x10u) != 0) ? (scanField == 0 ? (int)(((registers[0x0D8 >> 2] >> 16) & 0x3FF) + 2) / 2 : (int)(((registers[0x0D8 >> 2] >> 16) & 0x3FF) + 1) / 2) : (int)((registers[0x0D8 >> 2] >> 16) & 0x3FF) + 1))
            {
                line = 0;
                scanField = ((registers[0x0D0 >> 2] & 0x10u) != 0) ? scanField ^ 1 : 0;
            }
            uint vint = registers[0x0CC >> 2];
            if (line == (int)(vint & 0x3FF))
            {
                hw.holly.istnrm |= 1u << Holly.IRQ_VBLANK_IN;
                hw.holly.UpdateIRL();
                PresentFrame();
                hw.maple.VBlank();
            }
            if (line == (int)((vint >> 16) & 0x3FF))
            {
                hw.holly.istnrm |= 1u << Holly.IRQ_VBLANK_OUT;
                hw.holly.UpdateIRL();
            }
            uint hint = registers[0x0C8 >> 2];
            int compare = (int)(hint & 0x3FF);
            bool hblank = ((hint >> 12) & 3) switch
            {
                0 => line == compare,
                1 => compare != 0 && line % compare == 0,
                2 => true,
                _ => false
            };
            if (hblank)
            {
                hw.holly.istnrm |= 1u << Holly.IRQ_HBLANK;
                hw.holly.UpdateIRL();
            }
            // Next line: a whole number of pixel clocks; carry the SH4-clock remainder.
            ulong pixelClock = (registers[0x044 >> 2] & 0x00800000u) != 0 ? 27_000_000UL : 13_500_000UL;
            ulong numerator = ((registers[0x0D8 >> 2] & 0x3FF) + 1) * 200_000_000UL + linePhase;
            linePhase = numerator % pixelClock;
            nextLineAt = lineStart + numerator / pixelClock;
        }

        private uint ReadSPGStatus()
        {
            uint vblank = registers[0x0DC >> 2];
            int vbStart = (int)(vblank & 0x3FF), vbEnd = (int)((vblank >> 16) & 0x3FF);
            bool blank = vbStart <= vbEnd ? line >= vbStart && line < vbEnd : line >= vbStart || line < vbEnd;
            uint width = registers[0x0E0 >> 2];
            int vsWidth = (int)((width >> 8) & 0xF);
            ulong hsWidth = (width & 0x7F) + 1;
            ulong pixel = (hw.sh4.runState->Cycle - lineStart) * ((registers[0x044 >> 2] & 0x00800000u) != 0 ? 27_000_000UL : 13_500_000UL) / 200_000_000UL;
            uint status = (uint)line & 0x3FFu;
            if (scanField != 0) status |= 1u << 10;
            if (blank) status |= 1u << 11;
            if (pixel < hsWidth) status |= 1u << 12;
            if (line < vsWidth) status |= 1u << 13;
            return status;
        }

        private void PresentFrame()
        {
            uint ctrl = registers[0x044 >> 2];
            uint size = registers[0x05C >> 2];
            int bytesPerPixel = ((ctrl >> 2) & 3) switch { 2 => 3, 3 => 4, _ => 2 };
            int width = ((int)(size & 0x3FF) + 1) * 4 / bytesPerPixel;
            int height = (int)((size >> 10) & 0x3FF) + 1;
            if (((registers[0x0D0 >> 2] & 0x10u) != 0)) height *= 2;
            else if ((ctrl & 2u) != 0) height *= 2; // line double
            if ((registers[0x0E8 >> 2] & 0x100u) != 0) width *= 2; // pixel double
            if ((ctrl & 1u) == 0 || width > 720 || height > 576)
            {
                width = 640;
                height = 480;
            }
            VideoBatch? shown = Renderer?.Acquire();
            if (shown != null)
            {
                fixed (uint* r = registers)
                    shown.ChangedBlocks = changes.Take(shown.ChangeHeaders, shown.ChangeData, Vram, r);
                shown.Kind = VideoBatch.KindFrame;
                shown.Width = width;
                shown.Height = height;
                shown.ReadAddress = registers[0x050 >> 2];
                // Second field of an interlaced picture.
                shown.ReadAddress2 = (registers[0x0D0 >> 2] & 0x10u) != 0 ? registers[0x054 >> 2] : registers[0x050 >> 2];
                Renderer!.Queue(shown);
            }
            uint read = registers[0x050 >> 2] & 0x7FFFFCu;
            uint read2 = (registers[0x0D0 >> 2] & 0x10u) != 0 ? registers[0x054 >> 2] & 0x7FFFFCu : read;
            if (read != shownAddress || renderedAddress == read || renderedAddress == read2) Flips++;
            shownAddress = read;
            renderedAddress = uint.MaxValue;
            Frames++;
        }

        //================================================================ VRAM
        // 32-bit path address -> 64-bit storage offset.
        public int ReadVRAM(uint physical, int bits, out uint value)
        {
            uint offset = ((physical & 0x01000000u) != 0 ? ((((physical & VramMask) >> 20) & 4u) | (((physical & VramMask) & 0x3FFFFCu) << 1) | ((physical & VramMask) & 3u)) : physical & VramMask);
            value = bits switch { 8 => Vram[offset], 16 => *(ushort*)(Vram + offset), _ => *(uint*)(Vram + offset) };
            return 0;
        }

        public int WriteVRAM(uint physical, int bits, uint value)
        {
            uint offset = ((physical & 0x01000000u) != 0 ? ((((physical & VramMask) >> 20) & 4u) | (((physical & VramMask) & 0x3FFFFCu) << 1) | ((physical & VramMask) & 3u)) : physical & VramMask);
            switch (bits)
            {
                case 8: Vram[offset] = (byte)value; break;
                case 16: *(ushort*)(Vram + offset) = (ushort)value; break;
                default: *(uint*)(Vram + offset) = value; break;
            }
            changes.Mark((int)(offset >> 2));
            return 0;
        }

        internal void WriteVRAMBlock(uint physical, uint* data, uint bytes)
        {
            if ((physical & 0x01000000u) != 0)
            {
                for (uint n = 0; n < bytes; n += 4) WriteVRAM(physical + n, 32, data[n >> 2]);
                return;
            }
            uint offset = physical & VramMask;
            while (bytes != 0)
            {
                uint run = Math.Min(bytes, RAM.SIZE_PVR_VRAM - offset);
                Buffer.MemoryCopy(data, Vram + offset, run, run);
                changes.MarkRange((int)offset, (int)run);
                data += run >> 2;
                bytes -= run;
                offset = 0;
            }
        }

        //================================================================ Registers 0x005F8000
        public int Read(uint physical, int bits, out uint value)
        {
            if (bits != 32)
            {
                // Narrow reads return the addressed part of the 32-bit register.
                int r = Read(physical & ~3u, 32, out uint word);
                value = (word >> (int)((physical & 3u) * 8)) & (bits == 16 ? 0xFFFFu : 0xFFu);
                return r;
            }
            value = 0;
            uint offset = physical - 0x005F8000u;
            if (offset >= 0x2000) return hw.Fail($"PVR read {physical:X8} ({bits}-bit) is not a PVR register.");
            if (offset >= 0x1000) { value = registers[offset >> 2]; return 0; }   // palette RAM
            if (offset >= 0x200 && offset < 0x400) { value = registers[offset >> 2]; return 0; } // fog table
            if (offset >= 0x600 && offset < 0x700) { value = registers[offset >> 2]; return 0; } // TA_OL_POINTERS
            switch (offset)
            {
                case 0x10C: value = ReadSPGStatus(); return 0;
                case 0x014: return 0;   // STARTRENDER is write-only
                case 0x000: case 0x004: case 0x008: case 0x018: case 0x020: case 0x02C: case 0x030:
                case 0x040: case 0x044: case 0x048: case 0x04C: case 0x050: case 0x054: case 0x05C:
                case 0x060: case 0x064: case 0x068: case 0x06C: case 0x074: case 0x078: case 0x07C:
                case 0x080: case 0x084: case 0x088: case 0x08C: case 0x098: case 0x0A0: case 0x0A4:
                case 0x0A8: case 0x0B0: case 0x0B4: case 0x0B8: case 0x0BC: case 0x0C0: case 0x0C4:
                case 0x0C8: case 0x0CC: case 0x0D0: case 0x0D4: case 0x0D8: case 0x0DC: case 0x0E0:
                case 0x0E4: case 0x0E8: case 0x0EC: case 0x0F0: case 0x0F4: case 0x108: case 0x110:
                case 0x114: case 0x118: case 0x11C: case 0x124: case 0x128: case 0x12C: case 0x130:
                case 0x134: case 0x138: case 0x13C: case 0x140: case 0x144: case 0x148: case 0x14C:
                case 0x150: case 0x160: case 0x164:
                    value = registers[offset >> 2];
                    return 0;
            }
            // Offsets between the registers decode nothing: they read 0 and writes are lost.
            return 0;
        }

        public int Write(uint physical, int bits, uint value)
        {
            uint offset = physical - 0x005F8000u;
            if (offset >= 0x2000) return hw.Fail($"PVR write {physical:X8} ({bits}-bit) is not a PVR register.");
            if (bits != 32)
            {
                // Narrow writes merge into the 32-bit register.
                uint shift = (physical & 3u) * 8, lanes = (bits == 16 ? 0xFFFFu : 0xFFu) << (int)shift;
                int current = Read(physical & ~3u, 32, out uint word);
                if (current < 0) return current;
                return Write(physical & ~3u, 32, (word & ~lanes) | ((value << (int)shift) & lanes));
            }
            if (offset >= 0x1000 || (offset >= 0x200 && offset < 0x400))
            {
                // The GPU never writes registers: the same value again changes nothing there.
                if (registers[offset >> 2] == value) return 0;
                registers[offset >> 2] = value;
                changes.Mark((RegisterBase + (int)offset) >> 2);
                return 0;
            }
            uint before = registers[offset >> 2];
            switch (offset)
            {
                case 0x000: case 0x004: case 0x10C: case 0x114: case 0x134: case 0x138: case 0x150:
                case 0x0C4:
                    return 0; // read-only
                case 0x008:
                    // SOFTRESET bits: 0 TA, 1 ISP/TSP, 2 SDRAM I/F. The TA restarts its list state.
                    registers[offset >> 2] = value & 7u;
                    if ((value & 1u) != 0) ResetTAState();
                    return 0;
                case 0x014:
                    return StartRender();
                case 0x144:
                    if ((value & 0x80000000u) != 0) ListInit();
                    return 0;
                case 0x160:
                    if ((value & 0x80000000u) != 0) ResetTAState();
                    return 0;
                case 0x018: case 0x020: case 0x02C: case 0x030:
                case 0x048: case 0x04C: case 0x060: case 0x064: case 0x068: case 0x06C: case 0x074:
                case 0x078: case 0x07C: case 0x080: case 0x084: case 0x088: case 0x08C: case 0x098:
                case 0x0A0: case 0x0A4: case 0x0A8: case 0x0B0: case 0x0B4: case 0x0B8: case 0x0BC:
                case 0x0C0: case 0x0C8: case 0x0CC: case 0x0D4: case 0x0DC: case 0x0E0:
                case 0x0E4: case 0x0EC: case 0x0F0: case 0x0F4: case 0x108: case 0x110: case 0x118:
                case 0x11C: case 0x124: case 0x128: case 0x12C: case 0x130: case 0x13C: case 0x140:
                case 0x14C: case 0x164:
                    registers[offset >> 2] = value;
                    break;
                case 0x148:
                    registers[offset >> 2] = value;
                    YuvRestart();
                    break;
                case 0x040: case 0x044: case 0x050: case 0x054: case 0x05C: case 0x0E8:
                    registers[offset >> 2] = value;
                    break;
                case 0x0D0:
                    registers[offset >> 2] = value;
                    break;
                case 0x0D8:
                    registers[offset >> 2] = value;
                    break;
                default:
                    // TA_OL_POINTERS (0x600-0x6FF) are the TA's own output; writes are dropped.
                    if (offset >= 0x600 && offset < 0x700) return 0;
                    return 0;
            }
            if (value != before) changes.Mark((RegisterBase + (int)offset) >> 2);
            return 0;
        }
    }
}
