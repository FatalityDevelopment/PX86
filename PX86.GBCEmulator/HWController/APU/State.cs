using System.IO;

namespace PX86.GBCEmulator.HWController
{
    public sealed partial class APU 
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(sampleClock);
            writer.Write(sequencer);
            writer.Write(sweepTimer);
            writer.Write(sweepShadow);
            writer.Write(sweepEnabled);
            writer.Write(sweepNegated);
            writer.Write(noise);
            writer.Write(leftCapacitor);
            writer.Write(rightCapacitor);
            for (int i = 0; i < channels.Length; i++)
            {
                Channel channel = channels[i];
                writer.Write(channel.Enabled);
                writer.Write(channel.DAC);
                writer.Write(channel.LengthEnabled);
                writer.Write(channel.Length);
                writer.Write(channel.Timer);
                writer.Write(channel.Position);
                writer.Write(channel.Volume);
                writer.Write(channel.EnvelopeTimer);
            }
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            sampleClock = reader.ReadInt32();
            sequencer = reader.ReadInt32();
            sweepTimer = reader.ReadInt32();
            sweepShadow = reader.ReadInt32();
            sweepEnabled = reader.ReadBoolean();
            sweepNegated = reader.ReadBoolean();
            noise = reader.ReadUInt16();
            leftCapacitor = reader.ReadDouble();
            rightCapacitor = reader.ReadDouble();
            for (int i = 0; i < channels.Length; i++)
            {
                Channel channel = channels[i];
                channel.Enabled = reader.ReadBoolean();
                channel.DAC = reader.ReadBoolean();
                channel.LengthEnabled = reader.ReadBoolean();
                channel.Length = reader.ReadInt32();
                channel.Timer = reader.ReadInt32();
                channel.Position = reader.ReadInt32();
                channel.Volume = reader.ReadInt32();
                channel.EnvelopeTimer = reader.ReadInt32();
            }
        }
    }
}
