using System;
using System.IO;

namespace PX86.GBAEmulator.HWController
{
    public sealed unsafe partial class DMAC
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(active);
            writer.Write(HasPending);
            foreach (var value in source) writer.Write(value);
            foreach (var value in destination) writer.Write(value);
            foreach (var value in pending) writer.Write(value);
            foreach (var value in remaining) writer.Write(value);
            foreach (var value in transferControl) writer.Write(value);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            active = reader.ReadBoolean();
            HasPending = reader.ReadBoolean();
            for (int i = 0; i < source.Length; i++) source[i] = reader.ReadUInt32();
            for (int i = 0; i < destination.Length; i++) destination[i] = reader.ReadUInt32();
            for (int i = 0; i < pending.Length; i++) pending[i] = reader.ReadBoolean();
            for (int i = 0; i < remaining.Length; i++)
                remaining[i] = stream.Position < stream.Length ? reader.ReadInt32() : 0;
            for (int i = 0; i < transferControl.Length; i++)
            {
                transferControl[i] = stream.Position < stream.Length ? reader.ReadInt32() : 0;
                int control = transferControl[i];
                bool sound = i is 1 or 2 && (control & 0x3000) == 0x3000;
                int alignment = sound || (control & 0x400) != 0 ? 4 : 2;
                transferBits[i] = alignment * 8;
                sourceStep[i] = ((control >> 7) & 3) switch
                {
                    0 => alignment,
                    1 => -alignment,
                    _ => 0
                };
                destinationStep[i] = sound ? 0 : ((control >> 5) & 3) switch
                {
                    0 or 3 => alignment,
                    1 => -alignment,
                    _ => 0
                };
            }
            // A restored transfer resumes through Run; no managed call remains active.
            active = false;
            for (int i = 0; i < remaining.Length; i++)
                HasPending |= remaining[i] != 0;
        }
    }
}
