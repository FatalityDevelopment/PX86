using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.HWController
{
    public partial class SMPC
    {
        // Appended to the hardware payload in format 2; keep the original
        // SMPC block layout intact for older save states.
        internal void DumpAcquisitionState(BinaryWriter writer)
        {
            writer.Write(peripheralWindowOpen);
            writer.Write(previousAcquisitionMode);
        }

        internal void LoadAcquisitionState(BinaryReader reader)
        {
            peripheralWindowOpen = reader.ReadBoolean();
            previousAcquisitionMode = reader.ReadByte();
            peripheralTimeouts = 0;
        }

        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(SF);
            writer.Write(SR);
            writer.Write(COMREG);
            writer.Write(PDR1);
            writer.Write(PDR2);
            writer.Write(DDR1);
            writer.Write(DDR2);
            writer.Write(IOSEL);
            writer.Write(EXLE);
            writer.Write(continueBit);
            writer.Write(AreaCode);
            writer.Write(remaining);
            writer.Write(peripheralContinuation);
            writer.Write(peripheralPending);
            writer.Write(peripheralWaitVBlank);
            writer.Write(resetDisabled);
            writer.Write(clockSet);
            writer.Write(SlaveEnabled);
            writer.Write(SoundEnabled);
            writer.Write(MemoryMarshal.AsBytes(IREG.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(commandParameters.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(OREG.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(SMEM.AsSpan()));
            writer.Write(clockOffset.Ticks);
        }

        internal void LoadState(BinaryReader reader)
        {
            SF = reader.ReadByte();
            SR = reader.ReadByte();
            COMREG = reader.ReadByte();
            PDR1 = reader.ReadByte();
            PDR2 = reader.ReadByte();
            DDR1 = reader.ReadByte();
            DDR2 = reader.ReadByte();
            IOSEL = reader.ReadByte();
            EXLE = reader.ReadByte();
            continueBit = reader.ReadByte();
            AreaCode = reader.ReadByte();
            remaining = reader.ReadInt32();
            peripheralContinuation = reader.ReadBoolean();
            peripheralPending = reader.ReadBoolean();
            peripheralWaitVBlank = reader.ReadBoolean();
            resetDisabled = reader.ReadBoolean();
            clockSet = reader.ReadBoolean();
            SlaveEnabled = reader.ReadBoolean();
            SoundEnabled = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(IREG.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(commandParameters.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(OREG.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(SMEM.AsSpan()));
            clockOffset = TimeSpan.FromTicks(reader.ReadInt64());
            retainedDirty = true;
            Error = string.Empty;

        }
    }
}
