using System.Runtime.InteropServices;
using PX86.PS1Emulator.GPU;

namespace PX86.PS1Emulator.HWController
{
    public sealed unsafe partial class GPU
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(Status);
            writer.Write(DisplayStart);
            writer.Write(HorizontalRange);
            writer.Write(VerticalRange);
            writer.Write(TextureWindow);
            writer.Write(DrawAreaStart);
            writer.Write(DrawAreaEnd);
            writer.Write(DrawOffset);
            writer.Write(drawMode);
            writer.Write(readLatch);
            writer.Write(DotClocks);
            writer.Write(HBlanks);
            writer.Write(lineVertex);
            writer.Write(lineColor);
            writer.Write(nextLineColor);
            writer.Write(lineCommand);
            writer.Write(uploadDestination);
            writer.Write(clockRemainder);
            // Retain the version-7 layout; the old draw countdown is no longer used.
            writer.Write(0L);
            writer.Write(0L);
            writer.Write(horizontal);
            writer.Write(line);
            writer.Write(field);
            writer.Write(packetCount);
            writer.Write(packetLength);
            writer.Write(uploadWords);
            writer.Write(uploadCount);
            writer.Write(uploadPixels);
            writer.Write(uploadStart);
            writer.Write(uploadWidth);
            writer.Write(uploadHeight);
            writer.Write(downloadIndex);
            writer.Write(Frames);
            writer.Write(polyline);
            writer.Write(gouraudLine);
            writer.Write(lineColorPending);
            writer.Write(textureDisableAllowed);
            writer.Write(downloadPending);
            writer.Write(downloadIssued);
            writer.Write(false); // Legacy timed-download completion flag.
            writer.Write(MemoryMarshal.AsBytes(packet.AsSpan()));
            writer.Write(upload.Length);
            writer.Write(MemoryMarshal.AsBytes(upload.AsSpan()));
            writer.Write(download.Length);
            writer.Write(MemoryMarshal.AsBytes(download.AsSpan()));
            writer.Write(drawFIFO.Count);
            foreach (var job in drawFIFO)
            {
                PS1Vulkan.Draw draw = job.Command;
                writer.Write(new ReadOnlySpan<byte>(&draw, sizeof(PS1Vulkan.Draw)));
                writer.Write(job.Data?.Length ?? -1);
                if (job.Data != null)
                    writer.Write(MemoryMarshal.AsBytes(job.Data.AsSpan()));
            }
        }

        internal void LoadState(BinaryReader reader)
        {
            Status = reader.ReadUInt32();
            DisplayStart = reader.ReadUInt32();
            HorizontalRange = reader.ReadUInt32();
            VerticalRange = reader.ReadUInt32();
            TextureWindow = reader.ReadUInt32();
            DrawAreaStart = reader.ReadUInt32();
            DrawAreaEnd = reader.ReadUInt32();
            DrawOffset = reader.ReadUInt32();
            drawMode = reader.ReadUInt32();
            readLatch = reader.ReadUInt32();
            DotClocks = reader.ReadUInt32();
            HBlanks = reader.ReadUInt32();
            lineVertex = reader.ReadUInt32();
            lineColor = reader.ReadUInt32();
            nextLineColor = reader.ReadUInt32();
            lineCommand = reader.ReadUInt32();
            uploadDestination = reader.ReadUInt32();
            clockRemainder = reader.ReadInt64();
            reader.ReadInt64(); // Legacy draw countdown.
            reader.ReadInt64(); // Legacy fractional draw clocks.
            horizontal = reader.ReadInt32();
            line = reader.ReadInt32();
            field = reader.ReadInt32();
            packetCount = reader.ReadInt32();
            packetLength = reader.ReadInt32();
            uploadWords = reader.ReadInt32();
            uploadCount = reader.ReadInt32();
            uploadPixels = reader.ReadInt32();
            uploadStart = reader.ReadInt32();
            uploadWidth = reader.ReadInt32();
            uploadHeight = reader.ReadInt32();
            downloadIndex = reader.ReadInt32();
            Frames = reader.ReadUInt64();
            polyline = reader.ReadBoolean();
            gouraudLine = reader.ReadBoolean();
            lineColorPending = reader.ReadBoolean();
            textureDisableAllowed = reader.ReadBoolean();
            downloadPending = reader.ReadBoolean();
            downloadIssued = reader.ReadBoolean();
            downloadSerial = 0; // Never restore a host Vulkan submission ticket.
            bool downloadCompleting = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(packet.AsSpan()));
            int size = reader.ReadInt32();
            if (size < 0 || size > 1024 * 512)
                throw new InvalidDataException("Invalid GPU upload.");
            upload = new uint[size];
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(upload.AsSpan()));
            size = reader.ReadInt32();
            if (size < 0 || size > 1024 * 512)
                throw new InvalidDataException("Invalid GPU download.");
            download = new uint[size];
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(download.AsSpan()));
            int jobs = reader.ReadInt32();
            if (jobs < 0 || jobs > 0x100000)
                throw new InvalidDataException("Invalid GPU command FIFO.");
            drawFIFO.Clear();
            for (int i = 0; i < jobs; i++)
            {
                PS1Vulkan.Draw draw = default;
                reader.BaseStream.ReadExactly(new Span<byte>(&draw, sizeof(PS1Vulkan.Draw)));
                size = reader.ReadInt32();
                if (size < -1 || size > 1024 * 512 || (draw.Kind > 8 && draw.Kind != 10 && draw.Kind != 11))
                    throw new InvalidDataException("Invalid GPU command.");
                uint[]? data = size < 0 ? null : new uint[size];
                if (data != null)
                    reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));
                drawFIFO.Enqueue((draw, data));
            }
            // Older saves allocated the download array when C0 was decoded,
            // rather than when it entered execution. Only an active transfer
            // owns this storage in the current GPU command pipeline.
            if (downloadCompleting && download.Length != 0)
            {
                // The saved C0 operation was already submitted to Vulkan.
                // Its data becomes available through the ordinary ordered readback.
                downloadIssued = true;
                Status |= 0x08000000u;
            }
            if (!downloadIssued)
            {
                download = Array.Empty<uint>();
                downloadIndex = 0;
                downloadPending = false;
            }
            TimerClockCount = 0;
            if (horizontal is < 0 or > 3413 || line is < 0 or > 314 || field is < 0 or > 1 ||
                packetCount < 0 || packetCount > packet.Length || packetLength < 0 || packetLength > packet.Length ||
                uploadCount < 0 || uploadCount > upload.Length || downloadIndex < 0 || downloadIndex > download.Length)
                throw new InvalidDataException("Invalid GPU state.");
        }
    }
}
