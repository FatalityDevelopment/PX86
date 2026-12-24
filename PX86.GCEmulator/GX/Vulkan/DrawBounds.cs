using System;
using PX86.GCEmulator.HWController;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        // Pixel bounds of a draw, for the whole-EFB copy encode (DisplayCopy.cs):
        // while it is served, a draw whose pixels are bounded only excludes the
        // copies that sample them. The bound repeats the draw vertex shader's
        // position path (attribute decode, position matrix, projection, XF
        // viewport, raster origin) on the CPU, for triangle primitives whose
        // vertices are all in front of the eye; the GPU's rasterized pixels lie
        // within the vertices' projected hull. Anything else is unbounded and
        // ends the encode.
        private const int DrawBoundsVertexLimit = 64;
        // In pixels: far above the CPU/GPU float difference and the GPU's
        // subpixel snapping, far below the half pixel to the next center.
        private const double DrawBoundsSlack = 1.0 / 32;
        // Above native size a native copy reads the raster pixel at the EFB pixel's
        // center, whose own center is up to half an EFB pixel away from it.
        private double DrawBoundsReach => Enhanced ? DrawBoundsSlack + 0.5 : DrawBoundsSlack;

        // A draw changed the EFB.
        private void NoteEfbDraw(int formatSlot, uint vertexCount, int recordBytes, bool triangles)
        {
            copyResultValid = false;
            copyDrawsSinceTexture++;
            if (!copyGridValid) return;
            if (!triangles || vertexCount > DrawBoundsVertexLimit || copyGridDirty.Count == CopyGridDirtyLimit ||
                !DrawPixelBounds(formatSlot, vertexCount, recordBytes, out int left, out int top, out int right, out int bottom))
            {
                copyGridValid = false;
                return;
            }
            if (right > left && bottom > top) copyGridDirty.Add((left, top, right, bottom));
        }

        // [left, right) x [top, bottom) in EFB pixels holds every pixel the
        // draw's records can produce; false when no such bound is known.
        private bool DrawPixelBounds(int slot, uint vertexCount, int recordBytes,
            out int left, out int top, out int right, out int bottom)
        {
            left = top = right = bottom = 0;
            ref CP.VertexFormat layout = ref CP.vertexFormats[slot];
            uint[] xf = RAM.GX_XF_REGS;
            double p0 = Float(xf[0x1020]), p1 = Float(xf[0x1021]), p2 = Float(xf[0x1022]);
            double p3 = Float(xf[0x1023]), p4 = Float(xf[0x1024]), p5 = Float(xf[0x1025]);
            bool perspective = xf[0x1026] == 0;
            double scaleX = Float(xf[0x101a]), scaleY = Float(xf[0x101b]);
            // The draw shader's raster origin: XF viewport offset minus the BP
            // scissor offset ((offset + 342) / 2 per axis, doubled).
            uint scissorOffset = RAM.GX_BP_REGS[0x59];
            double originX = Float(xf[0x101d]) - 2.0 * (scissorOffset & 1023u);
            double originY = Float(xf[0x101e]) - 2.0 * ((scissorOffset >> 10) & 1023u);
            uint defaultMatrix = RAM.GX_CP_REGS[0x30] & 63;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            byte* records = RAM.GX_VERTEX_RECORDS;
            for (uint vertex = 0; vertex < vertexCount; vertex++)
            {
                byte* record = records + (nint)vertex * recordBytes;
                uint matrix = defaultMatrix;
                double x = 0, y = 0, z = 0;
                for (int i = 0; i < layout.Count; i++)
                {
                    ref CP.VertexAttribute op = ref CP.vertexAttributes[slot * 23 + i];
                    if (op.Format >= 8 || (op.Output != 0 && op.Output != 3)) continue;
                    uint address = (uint)op.Input;
                    bool indexed = op.Mode != 1;
                    if (indexed)
                    {
                        uint index = op.Mode == 2 ? record[op.Input] : (uint)(record[op.Input] << 8 | record[op.Input + 1]);
                        address = RAM.GX_CP_REGS[0xA0 + op.Array] + index * RAM.GX_CP_REGS[0xB0 + op.Array] + (uint)op.ArrayOffset;
                    }
                    if (op.Output == 3)
                    {
                        if (!AttributeByte(record, address, indexed, out uint value)) return false;
                        matrix = value & 63;
                        continue;
                    }
                    int width = op.Format <= 1 ? 1 : op.Format <= 3 ? 2 : 4;
                    for (int component = 0; component < op.Components && component < 3; component++)
                    {
                        if (!AttributeNumber(record, address + (uint)(component * width), op.Format, indexed, out double number))
                            return false;
                        number *= op.Scale;
                        if (component == 0) x = number;
                        else if (component == 1) y = number;
                        else z = number;
                    }
                }
                // Position matrices occupy XF words 0x000-0x0FF.
                uint row = matrix * 4;
                if (row + 12 > 0x100) return false;
                double worldX = x * Float(xf[row]) + y * Float(xf[row + 1]) + z * Float(xf[row + 2]) + Float(xf[row + 3]);
                double worldY = x * Float(xf[row + 4]) + y * Float(xf[row + 5]) + z * Float(xf[row + 6]) + Float(xf[row + 7]);
                double worldZ = x * Float(xf[row + 8]) + y * Float(xf[row + 9]) + z * Float(xf[row + 10]) + Float(xf[row + 11]);
                double clipX = worldX * p0 + p1 * (perspective ? worldZ : 1.0);
                double clipY = worldY * p2 + p3 * (perspective ? worldZ : 1.0);
                double clipW = perspective ? -worldZ : 1.0;
                // A vertex at or behind the eye plane: clipping makes the
                // vertex hull no bound.
                if (!(clipW > 1e-6)) return false;
                double screenX = clipX / clipW * scaleX + originX;
                double screenY = clipY / clipW * scaleY + originY;
                if (!double.IsFinite(screenX) || !double.IsFinite(screenY)) return false;
                if (screenX < minX) minX = screenX;
                if (screenX > maxX) maxX = screenX;
                if (screenY < minY) minY = screenY;
                if (screenY > maxY) maxY = screenY;
            }
            if (vertexCount == 0) return true;
            // A pixel is rasterized only when its center (+0.5) lies within the
            // vertices' hull; the slack covers float and subpixel-snap rounding.
            left = (int)Math.Clamp(Math.Ceiling(minX - 0.5 - DrawBoundsReach), 0, RAM.EFB_WIDTH);
            right = (int)Math.Clamp(Math.Floor(maxX - 0.5 + DrawBoundsReach) + 1, 0, RAM.EFB_WIDTH);
            top = (int)Math.Clamp(Math.Ceiling(minY - 0.5 - DrawBoundsReach), 0, RAM.EFB_HEIGHT);
            bottom = (int)Math.Clamp(Math.Floor(maxY - 0.5 + DrawBoundsReach) + 1, 0, RAM.EFB_HEIGHT);
            return true;
        }

        private static double Float(uint bits) => BitConverter.UInt32BitsToSingle(bits);

        // A FIFO record byte, or a guest main-RAM byte (indexed arrays, as the
        // shader's snapshot holds it). RAM with a pending EFB copy is not read.
        private static bool AttributeByte(byte* record, uint address, bool indexed, out uint value)
        {
            value = 0;
            if (!indexed) { value = record[address]; return true; }
            if (address >= RAM.SIZE_MAIN_RAM) return true;
            if (RAM.GpuPendingPages[address >> 12] != 0) return false;
            value = (RAM.MAIN_RAM[address >> 2] >> (int)(24 - (address & 3) * 8)) & 255u;
            return true;
        }

        private static bool AttributeNumber(byte* record, uint address, int format, bool indexed, out double number)
        {
            number = 0;
            int width = format <= 1 ? 1 : format <= 3 ? 2 : 4;
            uint bits = 0;
            for (int i = 0; i < width; i++)
            {
                if (!AttributeByte(record, address + (uint)i, indexed, out uint value)) return false;
                bits = bits << 8 | value;
            }
            number = format switch
            {
                0 => bits,
                1 => (sbyte)bits,
                2 => bits,
                3 => (short)bits,
                _ => BitConverter.UInt32BitsToSingle(bits)
            };
            return true;
        }
    }
}
