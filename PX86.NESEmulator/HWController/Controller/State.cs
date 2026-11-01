using System;
using System.IO;

namespace PX86.NESEmulator.HWController
{
    public sealed partial class Controller
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
                writer.Write(strobe);
                writer.Write(buttons);
                writer.Write(shift);

            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
                strobe = reader.ReadBoolean();
                reader.ReadExactly(buttons);
                reader.ReadExactly(shift);
                ReleaseZapper();

        }
    }
}
