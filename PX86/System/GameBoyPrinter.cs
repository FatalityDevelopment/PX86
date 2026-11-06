using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace PX86
{
    // Nintendo Game Boy Printer packet protocol; output is a virtual PNG, never a host print job.
    public sealed class GameBoyPrinter
    {
        private readonly byte[] payload = new byte[65536];
        private readonly MemoryStream image = new(128 * 1024);
        private int state, command, compression, length, position, checksum, receivedChecksum;
        private int bits, incoming, response, nextResponse;
        private byte status;
        private int printSequence;
        public string ConsoleName = "GameBoy";
        public string OutputDirectory => Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName, "Printer");

        public void Reset()
        {
            state = command = compression = length = position = checksum = receivedChecksum = 0;
            bits = incoming = response = nextResponse = 0;
            status = 0;
            image.SetLength(0);
        }

        public bool Clock(bool outgoing)
        {
            bool bit = (response & 0x80) != 0;
            response = (response << 1) & 255;
            incoming = (incoming << 1) | (outgoing ? 1 : 0);
            if (++bits == 8)
            {
                Parse((byte)incoming);
                bits = incoming = 0;
                response = nextResponse;
                nextResponse = 0;
            }
            return bit;
        }

        private void Parse(byte value)
        {
            switch (state)
            {
                case 0:
                    if (value == 0x88) state = 1;
                    return;
                case 1:
                    state = value == 0x33 ? 2 : value == 0x88 ? 1 : 0;
                    return;
                case 2:
                    command = value;
                    checksum = value;
                    state = 3;
                    return;
                case 3:
                    compression = value;
                    checksum += value;
                    state = 4;
                    return;
                case 4:
                    length = value;
                    checksum += value;
                    state = 5;
                    return;
                case 5:
                    length |= value << 8;
                    checksum += value;
                    position = 0;
                    state = length > 0 ? 6 : 7;
                    return;
                case 6:
                    payload[position++] = value;
                    checksum += value;
                    if (position == length) state = 7;
                    return;
                case 7:
                    receivedChecksum = value;
                    state = 8;
                    return;
                case 8:
                    receivedChecksum |= value << 8;
                    status = (byte)((receivedChecksum == (checksum & 0xffff)) ? (status & ~1) : (status | 1));
                    if ((status & 1) == 0) Execute();
                    nextResponse = 0x81;
                    state = 9;
                    return;
                case 9:
                    nextResponse = status;
                    state = 10;
                    return;
                case 10:
                    state = 0;
                    return;
            }
        }

        private void Execute()
        {
            switch (command)
            {
                case 1: // Initialize; discard an unfinished strip.
                case 8: // Break.
                    image.SetLength(0);
                    status = 0;
                    break;
                case 4: // Data; tiles arrive in one or several packets.
                    if (compression == 0) Append(payload.AsSpan(0, length));
                    else if (compression == 1) Decompress();
                    break;
                case 2: // Print: the four parameters include palette in byte 2.
                    byte palette = length >= 3 ? payload[2] : (byte)0xE4;
                    int margin = length >= 2 ? payload[1] : 0;
                    SaveImage(palette, margin >> 4, margin & 15);
                    image.SetLength(0);
                    break;
                case 0x0F: // Inquire status.
                    break;
            }
        }

        private void Append(ReadOnlySpan<byte> bytes)
        {
            if (image.Length + bytes.Length > 128 * 1024) { status |= 0x10; return; }
            image.Write(bytes);
        }

        private void Decompress()
        {
            int offset = 0;
            while (offset < length)
            {
                int control = payload[offset++];
                int count = (control & 0x7F) + ((control & 0x80) != 0 ? 2 : 1);
                if ((control & 0x80) != 0)
                {
                    if (offset >= length) { status |= 0x10; return; }
                    byte value = payload[offset++];
                    if (image.Length + count > 128 * 1024) { status |= 0x10; return; }
                    for (int i = 0; i < count; i++) image.WriteByte(value);
                }
                else
                {
                    if (offset + count > length) { status |= 0x10; return; }
                    Append(payload.AsSpan(offset, count));
                    offset += count;
                }
            }
        }

        private void SaveImage(byte palette, int topMargin, int bottomMargin)
        {
            if (image.Length < 16) return;
            int tileRows = ((int)image.Length + 319) / 320;
            int width = 160, height = (tileRows + topMargin + bottomMargin) * 8;
            byte[] pixels = new byte[height * (width + 1)];
            byte[] tiles = image.GetBuffer();
            int bytes = (int)image.Length;
            for (int y = 0; y < height; y++)
            {
                int row = y * (width + 1);
                int printY = y - topMargin * 8;
                if (printY < 0 || printY >= tileRows * 8)
                {
                    pixels.AsSpan(row + 1, width).Fill(255);
                    continue;
                }
                for (int x = 0; x < width; x++)
                {
                    int offset = ((printY >> 3) * 20 + (x >> 3)) * 16 + (printY & 7) * 2;
                    int lo = offset < bytes ? tiles[offset] : 0;
                    int hi = offset + 1 < bytes ? tiles[offset + 1] : 0;
                    int bit = 7 - (x & 7);
                    int color = ((lo >> bit) & 1) | (((hi >> bit) & 1) << 1);
                    int shade = (palette >> (color * 2)) & 3;
                    pixels[row + x + 1] = (byte)(255 - shade * 85);
                }
            }

            try
            {
                Directory.CreateDirectory(OutputDirectory);
                string name = Path.Combine(OutputDirectory, "Print_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + "_" + (++printSequence).ToString("D4") + ".png");
                using FileStream file = File.Create(name);
                file.Write([137, 80, 78, 71, 13, 10, 26, 10]);
                byte[] header = new byte[13];
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), width);
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4, 4), height);
                header[8] = 8; // grayscale, 8 bits per pixel
                header[9] = 0;
                Chunk(file, "IHDR", header);
                using MemoryStream compressed = new();
                using (ZLibStream zlib = new(compressed, CompressionLevel.Fastest, true)) zlib.Write(pixels);
                Chunk(file, "IDAT", compressed.ToArray());
                Chunk(file, "IEND", []);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                status |= 0x10;
            }
        }

        private static void Chunk(Stream stream, string name, byte[] data)
        {
            Span<byte> header = stackalloc byte[8];
            BinaryPrimitives.WriteInt32BigEndian(header[..4], data.Length);
            for (int i = 0; i < 4; i++) header[4 + i] = (byte)name[i];
            stream.Write(header);
            stream.Write(data);
            uint crc = 0xFFFFFFFFu;
            for (int i = 4; i < 8; i++) crc = Crc(crc, header[i]);
            foreach (byte value in data) crc = Crc(crc, value);
            Span<byte> tail = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(tail, ~crc);
            stream.Write(tail);
        }

        private static uint Crc(uint crc, byte value)
        {
            crc ^= value;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0);
            return crc;
        }
    }
}
