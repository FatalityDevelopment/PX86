using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace PX86.GCEmulator.HWController
{
    // Music the drive plays by itself: blocks of 32 bytes, 28 stereo samples of ADPCM each,
    // taken at the rate of the audio interface.
    public static partial class DI
    {
        private const int StreamBlockBytes = 32;
        private const int StreamBlockSamples = 28;

        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct StreamState
        {
            public ulong Position;
            public ulong Start;
            public ulong NextStart;
            public uint Length;
            public uint NextLength;
            public uint Enabled;
            public uint Playing;
            public uint StopAtEnd;
            public uint Sample; // Next in the block; StreamBlockSamples when it is used up.
            public fixed int History[4];
            public fixed short Block[StreamBlockSamples * 2];
        }

        private static StreamState stream;
        // Host staging: the part of the disc the blocks come from.
        private static readonly byte[] streamData = new byte[0x8000];
        private static long streamDataOffset = -1;

        public static bool Streaming => stream.Playing != 0;

        public static void ResetStream(bool enabled)
        {
            stream = default;
            stream.Enabled = enabled ? 1u : 0u;
            stream.Sample = StreamBlockSamples;
            streamDataOffset = -1;
        }

        // Error code of the command, 0 when it was accepted.
        private static uint StreamCommand()
        {
            if (Disc == null) return 0x023A00;
            if (DriveStatus == 4) return 0x020400;
            if (DriveStatus == 5) return 0x020401;
            uint part = (PendingCommand >> 16) & 0xFF;
            if ((PendingCommand >> 24) == 0xE4)
            {
                stream.Enabled = part & 1;
                if (stream.Enabled == 0) stream.Playing = stream.StopAtEnd = 0;
                return 0;
            }
            if (stream.Enabled == 0) return 0x052401;
            if ((PendingCommand >> 24) == 0xE2)
            {
                Memory.RAM.HW_REGS[IMMEDIATE] = part switch
                {
                    0 => stream.Playing,
                    1 => (uint)((stream.Position & ~0x7FFFUL) >> 2),
                    2 => (uint)(stream.Start >> 2),
                    3 => stream.Length,
                    _ => 0
                };
                return part > 3 ? 0x052400u : 0;
            }
            if (part == 1)
            {
                stream.Playing = stream.StopAtEnd = 0;
                return 0;
            }
            if (part != 0) return 0x052400;
            if (PendingOffset == 0 && PendingReadLength == 0)
            {
                stream.StopAtEnd = 1;
                return 0;
            }
            if (PendingOffset > (ulong)Disc.Length || PendingReadLength > (ulong)Disc.Length - PendingOffset) return 0x052100;
            if (stream.StopAtEnd != 0) return 0;
            stream.NextStart = PendingOffset;
            stream.NextLength = PendingReadLength;
            if (stream.Playing == 0)
            {
                stream.Playing = 1;
                NextTrack();
            }
            return 0;
        }

        private static unsafe void NextTrack()
        {
            stream.Position = stream.Start = stream.NextStart;
            stream.Length = stream.NextLength;
            stream.Sample = StreamBlockSamples;
            for (int i = 0; i < 4; i++) stream.History[i] = 0;
        }

        public static unsafe bool NextStreamSample(out short left, out short right)
        {
            left = right = 0;
            if (stream.Playing == 0) return false;
            if (stream.Sample == StreamBlockSamples)
            {
                if (stream.Position >= stream.Start + stream.Length)
                {
                    if (stream.StopAtEnd != 0 || stream.NextLength == 0)
                    {
                        stream.Playing = stream.StopAtEnd = 0;
                        return false;
                    }
                    NextTrack();
                }
                DecodeBlock();
            }
            left = stream.Block[stream.Sample * 2];
            right = stream.Block[stream.Sample * 2 + 1];
            stream.Sample++;
            return true;
        }

        private static unsafe void DecodeBlock()
        {
            Span<byte> block = stackalloc byte[StreamBlockBytes];
            block.Clear();
            ReadStream((long)stream.Position, block);
            for (int channel = 0; channel < 2; channel++)
            {
                int header = block[channel], shift = header & 15;
                int first = stream.History[channel * 2], second = stream.History[channel * 2 + 1];
                for (int i = 0; i < StreamBlockSamples; i++)
                {
                    int bits = channel == 0 ? block[4 + i] & 15 : block[4 + i] >> 4;
                    int prediction = (header >> 4) switch
                    {
                        1 => first * 0x3C,
                        2 => first * 0x73 - second * 0x34,
                        3 => first * 0x62 - second * 0x37,
                        _ => 0
                    };
                    prediction = Math.Clamp((prediction + 0x20) >> 6, -0x200000, 0x1FFFFF);
                    second = first;
                    first = (((short)(bits << 12) >> shift) << 6) + prediction;
                    stream.Block[i * 2 + channel] = (short)Math.Clamp(first >> 6, short.MinValue, short.MaxValue);
                }
                stream.History[channel * 2] = first;
                stream.History[channel * 2 + 1] = second;
            }
            stream.Position += StreamBlockBytes;
            stream.Sample = 0;
        }

        private static void ReadStream(long offset, Span<byte> block)
        {
            if (Disc == null || offset > Disc.Length - block.Length) return;
            while (block.Length > 0)
            {
                long part = offset - offset % streamData.Length;
                if (streamDataOffset != part)
                {
                    streamDataOffset = -1;
                    try
                    {
                        Disc.Read(part, streamData.AsSpan(0, (int)Math.Min(streamData.Length, Disc.Length - part)));
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException)
                    {
                        return;
                    }
                    streamDataOffset = part;
                }
                int from = (int)(offset - part), count = Math.Min(block.Length, streamData.Length - from);
                streamData.AsSpan(from, count).CopyTo(block);
                block = block[count..];
                offset += count;
            }
        }
    }
}
