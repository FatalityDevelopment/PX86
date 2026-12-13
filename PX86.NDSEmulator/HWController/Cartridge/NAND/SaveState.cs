using System.IO;

namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class Cartridge
    {
        private void WriteNANDState(BinaryWriter w)
        {
            w.Write(nandWindow); w.Write(nandWriteAddress); w.Write(nandWriteLength);
            w.Write(nandBusyCycles); w.Write(nandWriteEnabled); w.Write(nandLocked);
            w.Write(nandWriteBuffer);
        }

        private void ReadNANDState(BinaryReader r)
        {
            nandWindow = r.ReadUInt32(); nandWriteAddress = r.ReadUInt32(); nandWriteLength = r.ReadInt32();
            nandBusyCycles = r.ReadInt32(); nandWriteEnabled = r.ReadBoolean(); nandLocked = r.ReadBoolean();
            if (nandWriteLength < 0 || nandWriteLength > 0x800 || (nandWriteLength & 3) != 0 || nandBusyCycles < 0 ||
                (nandWindow & (NANDWindowSize - 1)) != 0 ||
                (nandWriteAddress != 0 && (nandWriteAddress < nandBase || nandWriteAddress > NANDEnd - 0x800)))
                throw new InvalidDataException("Invalid NDS NAND cartridge state");
            r.BaseStream.ReadExactly(nandWriteBuffer);
        }
    }
}
