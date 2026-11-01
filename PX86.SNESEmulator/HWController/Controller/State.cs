using System;
using System.IO;

namespace PX86.SNESEmulator.HWController
{
    public sealed partial class Controller
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(strobe);
            foreach (var value in Buttons) writer.Write(value);
            foreach (var value in AutoResult) writer.Write(value);
            foreach (var value in latched) writer.Write(value);
            foreach (var value in position) writer.Write(value);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            strobe = reader.ReadBoolean();
            for (int i = 0; i < Buttons.Length; i++) Buttons[i] = reader.ReadUInt16();
            for (int i = 0; i < AutoResult.Length; i++) AutoResult[i] = reader.ReadUInt16();
            for (int i = 0; i < latched.Length; i++) latched[i] = reader.ReadUInt16();
            for (int i = 0; i < position.Length; i++) position[i] = reader.ReadInt32();
        }
    }
}
