using System.IO;

namespace PX86.N64Emulator.HWController
{
    public sealed partial class Cartridge
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write((int)SaveType);
            w.Write(Dirty);
            w.Write(Save);
            w.Write(FlashMode);
            w.Write(FlashStatusValue);
            w.Write(FlashOffset);
            w.Write(FlashDmaStart);
            w.Write(FlashPage);
        }
        internal void ReadState(BinaryReader r, int version)
        {
            SaveType = (SaveKind)r.ReadInt32();
            Dirty = r.ReadBoolean();
            r.BaseStream.ReadExactly(Save);
            if (version >= 15)
            {
                FlashMode = r.ReadByte();
                FlashStatusValue = r.ReadUInt64();
                FlashOffset = r.ReadUInt32();
                FlashDmaStart = r.ReadUInt32();
                r.BaseStream.ReadExactly(FlashPage);
            }
        }
    }
}
