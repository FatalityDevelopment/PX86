using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace PX86
{
    // Raw GameCube optical images. GCM has a disc header and FST, not ISO-9660.
    // This shared reader owns host I/O only; DI owns commands, DMA and interrupts.
    public sealed class GCM : IDisposable
    {
        private readonly FileStream? stream;
        private readonly RvzImage? rvz;
        public readonly string PathName;
        public readonly long Length;
        public readonly byte[] Header = new byte[0x440];
        public readonly uint DOLOffset;
        public readonly uint FSTOffset;
        public readonly uint FSTSize;
        public readonly uint FSTMaxSize;
        public readonly string Title;

        public GCM(string path)
        {
            PathName = Path.GetFullPath(path);
            if (Path.GetExtension(PathName).Equals(".rvz", StringComparison.OrdinalIgnoreCase)) rvz = new RvzImage(PathName);
            else stream = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                Length = rvz?.Length ?? stream!.Length;
                Read(0, Header);
                if (BinaryPrimitives.ReadUInt32BigEndian(Header.AsSpan(0x1C)) != 0xC2339F3D)
                    throw new InvalidDataException("The image has no GameCube disc header.");
                DOLOffset = BinaryPrimitives.ReadUInt32BigEndian(Header.AsSpan(0x420));
                FSTOffset = BinaryPrimitives.ReadUInt32BigEndian(Header.AsSpan(0x424));
                FSTSize = BinaryPrimitives.ReadUInt32BigEndian(Header.AsSpan(0x428));
                FSTMaxSize = BinaryPrimitives.ReadUInt32BigEndian(Header.AsSpan(0x42C));
                if (DOLOffset < Header.Length || (ulong)DOLOffset + 0x100 > (ulong)Length ||
                    FSTSize > FSTMaxSize || (ulong)FSTOffset + FSTSize > (ulong)Length)
                    throw new InvalidDataException("The GameCube disc boot offsets exceed the image.");
                int titleLength = Array.IndexOf(Header, (byte)0, 0x20, 0x3E0);
                Title = Encoding.ASCII.GetString(Header, 0x20, (titleLength < 0 ? 0x400 : titleLength) - 0x20);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Read(long offset, Span<byte> destination)
        {
            if (offset < 0 || offset > Length || destination.Length > Length - offset)
                throw new EndOfStreamException("GameCube disc read exceeds the image.");
            if (rvz != null)
            {
                rvz.Read(offset, destination);
                return;
            }
            int done = 0;
            while (done < destination.Length)
            {
                int read = RandomAccess.Read(stream!.SafeFileHandle, destination[done..], offset + done);
                if (read == 0)
                    throw new EndOfStreamException("GameCube disc image ended during a read.");
                done += read;
            }
        }

        public void Dispose()
        {
            stream?.Dispose();
            rvz?.Dispose();
        }
    }
}
