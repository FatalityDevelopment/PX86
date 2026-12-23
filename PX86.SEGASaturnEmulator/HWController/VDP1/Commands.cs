using PX86.SEGASaturnEmulator.GPU;
using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class VDP1
    {
        private const int PacketWords = SaturnVulkan.VDP1PacketWords;
        private const int PacketCapacity = 256;
        private readonly uint[] packets = new uint[PacketCapacity * PacketWords];
        private int packetCount;

        private void StartDraw()
        {
            if (drawing) registers[9] = registers[10];
            registers[8] &= 1;
            registers[10] = 0;
            commandAddress = drawCycles = 0;
            returnAddress = -1;
            drawing = true;
        }

        private int FlushDraws()
        {
            if (packetCount == 0) return 0;
            int result = FlushFramebufferWrites();
            if (result < 0) return result;
            result = Renderer.QueueVDP1Draw(writes, VRAMBase, packets, packetCount);
            if (result < 0) { Error = Renderer.ErrorContext; return result; }
            packetCount = 0;
            writes.Clear();
            return 0;
        }

        private Span<uint> Packet(int kind, int address, int left, int top, int right, int bottom)
        {
            Span<uint> packet = packets.AsSpan(packetCount++ * PacketWords, PacketWords);
            packet.Clear();
            packet[0] = (uint)kind;
            packet[1] = (uint)address;
            packet[2] = (uint)FrameWidth;
            packet[3] = (uint)PixelBytes;
            packet[4] = (uint)left;
            packet[5] = (uint)top;
            packet[6] = (uint)right;
            packet[7] = (uint)bottom;
            return packet;
        }

        private int Erase(int address)
        {
            int unit = PixelBytes == 1 ? 16 : 8;
            int left = ((registers[4] >> 9) & 63) * unit;
            int top = registers[4] & 511;
            int right = ((registers[5] >> 9) & 127) * unit - 1;
            int bottom = registers[5] & 511;
            // Hardware reduces an invalid erase rectangle to one dot in
            // normal/high-resolution modes (eight in rotation/HDTV).
            if (right < left || bottom < top)
            {
                right = left + (TVMode >= 2 ? 7 : 0);
                bottom = top;
            }
            right = Math.Min(FrameWidth - 1, right);
            bottom = Math.Min(FrameHeight - 1, bottom);
            if (left > right || top > bottom) return 0;
            Span<uint> packet = Packet(3, address, left, top, right, bottom);
            packet[11] = registers[3];
            return FlushDraws();
        }

        // Consume command tables according to the emulated device clock, not
        // the host presentation rate. The current primitive is atomic at this
        // granularity; later commands are not fetched after ENDR.
        public int Advance(int cycles)
        {
            if (!drawing) return 0;
            drawCycles -= cycles;
            while (drawing && drawCycles <= 0)
            {
                int result = DecodeCommand();
                if (result < 0) return result;
                if (packetCount == PacketCapacity)
                {
                    result = FlushDraws();
                    if (result < 0) return result;
                }
            }
            return 0;
        }

        private int DecodeCommand()
        {
            Span<uint> words = stackalloc uint[16];
            byte* p = RAM.VDP1_VRAM;
            for (int i = 0; i < 16; i++)
            {
                int address = (commandAddress + i * 2) & 0x7FFFF;
                words[i] = (uint)(p[address] << 8 | p[address + 1]);
            }
            registers[10] = (ushort)(commandAddress >> 3);
            uint ctrl = words[0];
            drawCycles += 16;
            if ((ctrl & 0x8000) != 0)
            {
                int result = FlushDraws();
                if (result < 0) return result;
                drawing = false;
                registers[8] |= 2;
                scu.RaiseInterrupt(13);
                return 0;
            }
            int type = (int)(ctrl & 15);
            if ((ctrl & 0x4000) == 0)
            {
                // Sign-extend the command's 11-bit coordinate values.
                Span<int> xy = stackalloc int[8];
                for (int i = 0; i < 8; i++) xy[i] = (int)(words[6 + i] << 21) >> 21;
                switch (type)
                {
                    case 8: case 11: // user clipping
                        userLeft = xy[0]; userTop = xy[1]; userRight = xy[4]; userBottom = xy[5];
                        break;
                    case 9: // system clipping
                        systemX = xy[4]; systemY = xy[5];
                        break;
                    case 10: // local coordinate
                        localX = xy[0]; localY = xy[1];
                        break;
                    case 0: case 1: case 2: case 3: case 4: case 5: case 6: case 7:
                        int primitive = type == 3 ? 2 : type == 7 ? 5 : type;
                        int result = DecodePrimitive(primitive, words, xy);
                        if (result < 0) return result;
                        break;
                    default:
                        // An unknown drawing command aborts the VDP1 list, not
                        // the console. Do not signal a successful END fetch.
                        int flush = FlushDraws();
                        if (flush < 0) return flush;
                        drawing = false;
                        return 0;
                }
            }
            int next = (commandAddress + 0x20) & 0x7FFFF;
            // CMDLINK bits 1:0 are not connected to command address selection.
            switch ((ctrl >> 12) & 3)
            {
                case 1: next = (int)(words[1] << 3) & 0x7FFE0; break;
                case 2:
                    if (returnAddress < 0) returnAddress = next;
                    next = (int)(words[1] << 3) & 0x7FFE0;
                    break;
                case 3:
                    if (returnAddress >= 0) { next = returnAddress; returnAddress = -1; }
                    break;
            }
            commandAddress = next;
            return 0;
        }

        private int DecodePrimitive(int type, Span<uint> words, Span<int> xy)
        {
            uint mode = words[2];
            uint ctrl = words[0];
            int texWidth = (int)((words[5] >> 8) & 63) * 8;
            int texHeight = (int)(words[5] & 255);
            if (type < 4 && (texWidth == 0 || texHeight == 0)) return 0;
            // Color modes 6 and 7 do not exist. A list without an end runs on into whatever
            // follows it in VRAM, so any command word can come up here.
            if (type < 4 && ((mode >> 3) & 7) > 5) return 0;
            if (type == 0)
            {
                xy[2] = xy[0] + texWidth - 1; xy[3] = xy[1];
                xy[4] = xy[2]; xy[5] = xy[1] + texHeight - 1;
                xy[6] = xy[0]; xy[7] = xy[5];
            }
            else if (type == 1)
            {
                int zoom = (int)((ctrl >> 8) & 15);
                if (zoom != 0)
                {
                    // Each axis has its own zoom point; one without it spans its two coordinates.
                    int horizontal = zoom & 3, vertical = zoom >> 2;
                    int width = xy[2] + 1, height = xy[3] + 1;
                    if ((horizontal != 0 && width <= 0) || (vertical != 0 && height <= 0)) return 0;
                    if (horizontal != 0)
                    {
                        xy[0] -= horizontal == 2 ? width / 2 : horizontal == 3 ? width - 1 : 0;
                        xy[4] = xy[0] + width - 1;
                    }
                    if (vertical != 0)
                    {
                        xy[1] -= vertical == 2 ? height / 2 : vertical == 3 ? height - 1 : 0;
                        xy[5] = xy[1] + height - 1;
                    }
                }
                xy[2] = xy[4]; xy[3] = xy[1]; xy[6] = xy[0]; xy[7] = xy[5];
            }
            else if (type == 6)
            {
                xy[4] = xy[2]; xy[5] = xy[3]; xy[6] = xy[0]; xy[7] = xy[1];
            }
            int left = int.MaxValue, top = int.MaxValue, right = int.MinValue, bottom = int.MinValue;
            for (int i = 0; i < 8; i += 2)
            {
                xy[i] += localX; xy[i + 1] += localY;
                left = Math.Min(left, xy[i]); top = Math.Min(top, xy[i + 1]);
                right = Math.Max(right, xy[i]); bottom = Math.Max(bottom, xy[i + 1]);
            }
            left = Math.Max(left, 0); top = Math.Max(top, 0);
            right = Math.Min(right, Math.Min(systemX, FrameWidth - 1));
            bool doubleDensity = (registers[1] & 8) != 0;
            bottom = Math.Min(bottom, Math.Min(systemY, (doubleDensity ? FrameHeight * 2 : FrameHeight) - 1));
            if ((mode & 0x600) == 0x400)
            {
                left = Math.Max(left, userLeft); top = Math.Max(top, userTop);
                right = Math.Min(right, userRight); bottom = Math.Min(bottom, userBottom);
            }
            if (left > right || top > bottom) return 0;
            // Bounds in the packet describe physical framebuffer rows. Vertices and
            // clipping coordinates remain in the guest's logical drawing space.
            int fieldTop = top, fieldBottom = bottom;
            if (doubleDensity)
            {
                int parity = (registers[1] >> 2) & 1;
                int first = top + ((top ^ parity) & 1);
                int last = bottom - ((bottom ^ parity) & 1);
                if (first > last) return 0;
                fieldTop = first >> 1;
                fieldBottom = last >> 1;
            }
            Span<uint> packet = Packet(1, DrawAddress, left, fieldTop, right, fieldBottom);
            packet[8] = (uint)type; packet[9] = mode; packet[10] = ctrl; packet[11] = words[3];
            packet[12] = words[4] << 3; packet[13] = (uint)texWidth; packet[14] = (uint)texHeight;
            packet[15] = words[14] << 3;
            for (int i = 0; i < 8; i++) packet[16 + i] = unchecked((uint)xy[i]);
            packet[24] = unchecked((uint)userLeft); packet[25] = unchecked((uint)userTop);
            packet[26] = unchecked((uint)userRight); packet[27] = unchecked((uint)userBottom);
            // Double-density drawing selects one of the two field lines.
            packet[28] = (uint)(registers[1] & 0x1C);
            // Initial command/pixel time model; no dependence on host GPU speed.
            drawCycles += type >= 5 ? Math.Max(right - left, bottom - top) + 1 :
                (right - left + 1) * (fieldBottom - fieldTop + 1);
            return 0;
        }
    }
}
