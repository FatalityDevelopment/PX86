using System;
using System.IO;

namespace PX86.GBAEmulator.HWController
{
    public sealed unsafe partial class PPU
    {
        private const int StateLineBytes = LineStride + 0x18000;

        // The lines of the current frame already recorded: only they are shown.
        private int RecordedLines => line >= ScreenHeight ? 0 : line + (dot >= 960 ? 1 : 0);

        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(line);
            writer.Write(dot);
            writer.Write(Frames);
            byte[] saved = new byte[StateLineBytes];
            fixed (byte* frame = FrameState)
                for (int row = 0; row < ScreenHeight; row++)
                {
                    if (row < RecordedLines)
                    {
                        new ReadOnlySpan<byte>(frame + row * LineStride, LineStride).CopyTo(saved);
                        uint* pages = (uint*)(frame + PageTableOffset) + row * LinePages;
                        for (int page = 0; page < LinePages; page++)
                            new ReadOnlySpan<byte>(frame + PagesOffset + pages[page] * PageSize, PageSize).CopyTo(saved.AsSpan(LineStride + page * PageSize));
                    }
                    else
                        Array.Clear(saved);
                    writer.Write(saved);
                }
            foreach (var value in ReferenceX) writer.Write(value);
            foreach (var value in ReferenceY) writer.Write(value);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            line = reader.ReadInt32();
            dot = reader.ReadInt32();
            Frames = reader.ReadUInt64();
            storedPages = 0;
            byte[] saved = new byte[StateLineBytes];
            fixed (byte* frame = FrameState, input = saved)
                for (int row = 0; row < ScreenHeight; row++)
                {
                    reader.BaseStream.ReadExactly(saved);
                    if (row >= RecordedLines)
                        continue;
                    Buffer.MemoryCopy(input, frame + row * LineStride, LineStride, LineStride);
                    StoreMemory(frame, row, input + 0x80, input + 0x480, input + LineStride);
                }
            for (int i = 0; i < ReferenceX.Length; i++) ReferenceX[i] = reader.ReadInt32();
            for (int i = 0; i < ReferenceY.Length; i++) ReferenceY[i] = reader.ReadInt32();
        }
    }
}
