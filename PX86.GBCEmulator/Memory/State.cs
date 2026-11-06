using System.IO;

namespace PX86.GBCEmulator.Memory
{
    public sealed partial class Bus 
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(ColorHardware);
            writer.Write(ColorMode);
            writer.Write(DoubleSpeed);
            writer.Write(BIOSMapped);
            writer.Write(Cycles);
            writer.Write(BaseCycles);
            writer.Write(InterruptEnable);
            writer.Write(InterruptFlags);
            writer.Write(speedPhase);
            writer.Write(serialClock);
            writer.Write(serialBits);
            writer.Write(serialOutgoing);
            writer.Write(Registers);
            writer.Write(ram.CPU_REGISTERS);
            writer.Write(ram.WRAM);
            writer.Write(ram.VRAM);
            writer.Write(ram.OAM);
            writer.Write(ram.HRAM);
            writer.Write(ram.Palette);
            writer.Write(SpeedSwitchCycles);
            writer.Write(SpeedSwitchPPUMode);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            ColorHardware = reader.ReadBoolean();
            ColorMode = reader.ReadBoolean();
            DoubleSpeed = reader.ReadBoolean();
            BIOSMapped = reader.ReadBoolean();
            Cycles = reader.ReadInt64();
            BaseCycles = reader.ReadInt64();
            InterruptEnable = reader.ReadByte();
            InterruptFlags = reader.ReadByte();
            speedPhase = reader.ReadInt32();
            serialClock = reader.ReadInt32();
            serialBits = reader.ReadInt32();
            serialOutgoing = reader.ReadByte();
            if (Link.Mode == GameLink.LinkMode.GameLink && Link.Connected)
            {
                if (serialAwaitReply) Link.CancelGB(serialRequestId);
                if (serialRequestPending) Link.ReplyGB(0xFF, serialPendingRequestId);
            }
            serialAwaitReply = serialExternalPending = serialExternalFast = false;
            serialRequestPending = false;
            serialExternalRemaining = 0;
            reader.BaseStream.ReadExactly(Registers);
            reader.BaseStream.ReadExactly(ram.CPU_REGISTERS);
            reader.BaseStream.ReadExactly(ram.WRAM);
            reader.BaseStream.ReadExactly(ram.VRAM);
            reader.BaseStream.ReadExactly(ram.OAM);
            reader.BaseStream.ReadExactly(ram.HRAM);
            reader.BaseStream.ReadExactly(ram.Palette);
            SpeedSwitchCycles = stream.Position < stream.Length ? reader.ReadInt32() : 0;
            SpeedSwitchPPUMode = stream.Position < stream.Length ? reader.ReadInt32() : 0;
        }
    }
}
