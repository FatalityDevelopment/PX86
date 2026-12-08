using PX86.PS1Emulator.Memory;
using PX86.PS1Emulator.GPU;
using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.HWController
{
    public sealed partial class GPU
    {
        private bool textureDisableAllowed;

        private int GP0(uint value)
        {
            //---------------------------------------------------------------------------------------------------------------- CPU to VRAM transfer
            if (uploadWords != 0)
            {
                upload[uploadCount++] = value;
                uploadWords--;
                if (uploadCount == upload.Length)
                    return Upload();
                return 0;
            }

            //---------------------------------------------------------------------------------------------------------------- Polyline continuation
            if (polyline)
            {
                if ((value & 0xF000F000u) == 0x50005000u && (!gouraudLine || lineColorPending))
                {
                    polyline = false;
                    return 0;
                }
                if (gouraudLine && lineColorPending)
                {
                    nextLineColor = value;
                    lineColorPending = false;
                    return 0;
                }
                int result = Line(lineCommand, lineVertex, value, lineColor, nextLineColor);
                lineVertex = value;
                lineColor = nextLineColor;
                lineColorPending = gouraudLine;
                return result;
            }

            //---------------------------------------------------------------------------------------------------------------- Command assembly
            if (packetCount == 0)
            {
                uint command = value >> 24;
                GP0Packets++;
                switch (command)
                {
                    case 0x00:
                    case 0x01:
                    case >= 0x04 and <= 0x1E:
                    case 0xE0:
                    case >= 0xE7 and <= 0xEF:
                        return 0;
                    case 0x03:
                        // Unknown one-word operation: v2 hardware queues it, with
                        // no known drawing or VRAM side effect.
                        drawFIFO.Enqueue((new PS1Vulkan.Draw { Kind = 11 }, null));
                        return 0;
                    case 0x02:
                        packetLength = 3;
                        break;
                    case 0x1F:
                        drawFIFO.Enqueue((new PS1Vulkan.Draw { Kind = 10 }, null));
                        return 0;
                    case >= 0x20 and <= 0x3F:
                    {
                        int vertices = (command & 8) != 0 ? 4 : 3;
                        packetLength = 1 + vertices;
                        if ((command & 4) != 0)
                            packetLength += vertices;
                        if ((command & 16) != 0)
                            packetLength += vertices - 1;
                        break;
                    }
                    case >= 0x40 and <= 0x5F:
                        packetLength = (command & 16) != 0 ? 4 : 3;
                        break;
                    case >= 0x60 and <= 0x7F:
                        packetLength = 2;
                        if ((command & 4) != 0)
                            packetLength++;
                        if ((command & 24) == 0)
                            packetLength++;
                        break;
                    case >= 0x80 and <= 0x9F:
                        packetLength = 4;
                        break;
                    case >= 0xA0 and <= 0xDF:
                        packetLength = 3;
                        break;
                    case 0xE1:
                        drawMode = value & 0x3FFF;
                        Status = (Status & ~0x000087FFu) | (value & 0x7FFu);
                        if (textureDisableAllowed)
                            Status |= (value & 0x800) << 4;
                        return 0;
                    case 0xE2:
                        TextureWindow = value & 0xFFFFF;
                        return 0;
                    case 0xE3:
                        DrawAreaStart = value & 0x7FFFF;
                        return 0;
                    case 0xE4:
                        DrawAreaEnd = value & 0x7FFFF;
                        return 0;
                    case 0xE5:
                        DrawOffset = value & 0x3FFFFF;
                        return 0;
                    case 0xE6:
                        Status = (Status & ~0x1800u) | ((value & 3) << 11);
                        return 0;
                    default:
                        LastError = $"Unsupported GP0 command {value:X8}.";
                        return Processor.NotImplementedYet;
                }
            }

            packet[packetCount++] = value;
            if (packetCount != packetLength)
                return 0;
            packetCount = 0;

            //---------------------------------------------------------------------------------------------------------------- Complete command
            uint op = packet[0] >> 24;
            switch (op)
            {
                case 0x02:
                {
                    var draw = new PS1Vulkan.Draw
                    {
                        Kind = 3,
                        Mode = Status,
                        C0 = packet[0],
                        Destination = packet[1] & 0x01FF03F0,
                        Width = ((int)(packet[2] & 1023) + 15) & ~15,
                        Height = (int)((packet[2] >> 16) & 511)
                    };
                    if (draw.Width == 0 || draw.Height == 0)
                        return 0;
                    drawFIFO.Enqueue((draw, null));
                    return 0;
                }
                case >= 0x20 and <= 0x3F:
                    return Polygon(op);

                case >= 0x40 and <= 0x5F:
                {
                    bool shaded = (op & 16) != 0;
                    uint v1 = packet[1];
                    uint v2 = packet[shaded ? 3 : 2];
                    uint c1 = packet[0];
                    uint c2 = shaded ? packet[2] : c1;
                    int result = Line(op, v1, v2, c1, c2);
                    if ((op & 8) != 0)
                    {
                        polyline = true;
                        gouraudLine = shaded;
                        lineColorPending = shaded;
                        lineCommand = op;
                        lineVertex = v2;
                        lineColor = nextLineColor = c2;
                    }
                    return result;
                }
                case >= 0x60 and <= 0x7F:
                    return Rectangle(op);

                case >= 0x80 and <= 0x9F:
                {
                    var draw = new PS1Vulkan.Draw
                    {
                        Kind = 5,
                        Mode = Status,
                        Source = packet[1] & 0x01FF03FF,
                        Destination = packet[2] & 0x01FF03FF,
                        Width = ((int)(packet[3] - 1) & 1023) + 1,
                        Height = ((int)((packet[3] >> 16) - 1) & 511) + 1
                    };
                    drawFIFO.Enqueue((draw, null));
                    draw.Kind = 6;
                    drawFIFO.Enqueue((draw, null));
                    return 0;
                }
                case >= 0xA0 and <= 0xBF:
                    uploadDestination = packet[1] & 0x01FF03FF;
                    uploadWidth = ((int)(packet[2] - 1) & 1023) + 1;
                    uploadHeight = ((int)((packet[2] >> 16) - 1) & 511) + 1;
                    uploadPixels = uploadWidth * uploadHeight;
                    uploadWords = (uploadPixels + 1) / 2;
                    uploadCount = uploadStart = 0;
                    upload = new uint[Math.Min(8192, uploadWords)];
                    return 0;

                case >= 0xC0 and <= 0xDF:
                {
                    int w = ((int)(packet[2] - 1) & 1023) + 1;
                    int h = ((int)((packet[2] >> 16) - 1) & 511) + 1;
                    int words = (w * h + 1) / 2;
                    int pitch = Math.Min(1024, words);
                    var draw = new PS1Vulkan.Draw
                    {
                        Kind = 7,
                        Source = packet[1] & 0x01FF03FF,
                        TransferWidth = (uint)w,
                        TransferHeight = (uint)h,
                        Width = pitch,
                        Height = (words + pitch - 1) / pitch
                    };
                    drawFIFO.Enqueue((draw, null));
                    return 0;
                }
            }
            return Processor.UnknownInstruction;
        }

        private int Upload()
        {
            int pixels = Math.Min(uploadCount * 2, uploadPixels - uploadStart);
            if (pixels <= 0)
                return 0;
            int pitch = Math.Min(1024, pixels);
            var draw = new PS1Vulkan.Draw
            {
                Kind = 4,
                Mode = Status,
                Destination = uploadDestination,
                TransferWidth = (uint)uploadWidth,
                TransferHeight = (uint)uploadHeight,
                Start = (uint)uploadStart,
                Count = (uint)pixels,
                Width = pitch,
                Height = (pixels + pitch - 1) / pitch
            };
            drawFIFO.Enqueue((draw, upload));
            uploadStart += pixels;
            uploadCount = 0;
            upload = uploadWords == 0 ? Array.Empty<uint>() : new uint[Math.Min(8192, uploadWords)];
            return 0;
        }
    }
}
