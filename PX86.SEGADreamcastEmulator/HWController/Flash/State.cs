using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed partial class Flash
    {
        public byte[] DumpState()
        {
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream);
            writer.Put(RAM.FLASH);
            WriteState(writer);
            return stream.ToArray();
        }

        public void LoadState(byte[] stateData)
        {
            using MemoryStream stream = new(stateData, false);
            using BinaryReader reader = new(stream);
            reader.Get(RAM.FLASH);
            ReadState(reader);
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid Flash state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Write(cycle); writer.Write(eraseSetup); writer.Write(programArmed); writer.Write(IdMode);
        }

        internal void ReadState(BinaryReader reader)
        {
            cycle = reader.ReadInt32(); eraseSetup = reader.ReadBoolean(); programArmed = reader.ReadBoolean(); IdMode = reader.ReadBoolean();
            // The restored flash contents differ from the persisted copy.
            Dirty = true;
        }
    }
}
