using System;
using System.IO;

namespace PX86.SNESEmulator.HWController
{
    public sealed partial class DSP
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(cycleRemainder);
            writer.Write(noise);
            writer.Write(dspCounter);
            writer.Write(echoPosition);
            writer.Write(echoLength);
            writer.Write(pendingKeyOn);
            writer.Write(keyPhase);
            foreach (int value in echoLeft) writer.Write(value);
            foreach (int value in echoRight) writer.Write(value);
            foreach (Voice voice in voices)
            {
                writer.Write(voice.channel);
                writer.Write(voice.address);
                writer.Write(voice.loop);
                writer.Write(voice.index);
                writer.Write(voice.pitch);
                writer.Write(voice.sampleBefore3);
                writer.Write(voice.previous);
                writer.Write(voice.previous2);
                writer.Write(voice.envelope);
                writer.Write(voice.hiddenEnvelope);
                writer.Write(voice.phase);
                writer.Write(voice.stage);
                writer.Write(voice.header);
                writer.Write(voice.enabled);
                writer.Write(voice.keyDelay);
                writer.Write(voice.sampleBefore);
                writer.Write(voice.sampleBefore2);
                writer.Write(voice.decodedOnce);
                foreach (short sample in voice.decoded) writer.Write(sample);
            }
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            cycleRemainder = reader.ReadInt32();
            noise = reader.ReadInt32();
            dspCounter = reader.ReadInt32();
            echoPosition = reader.ReadInt32();
            echoLength = reader.ReadInt32();
            pendingKeyOn = reader.ReadByte();
            keyPhase = reader.ReadBoolean();
            for (int i = 0; i < echoLeft.Length; i++) echoLeft[i] = reader.ReadInt32();
            for (int i = 0; i < echoRight.Length; i++) echoRight[i] = reader.ReadInt32();
            foreach (Voice voice in voices)
            {
                voice.channel = reader.ReadInt32();
                voice.address = reader.ReadInt32();
                voice.loop = reader.ReadInt32();
                voice.index = reader.ReadInt32();
                voice.pitch = reader.ReadInt32();
                voice.sampleBefore3 = reader.ReadInt32();
                voice.previous = reader.ReadInt32();
                voice.previous2 = reader.ReadInt32();
                voice.envelope = reader.ReadInt32();
                voice.hiddenEnvelope = reader.ReadInt32();
                voice.phase = reader.ReadInt32();
                voice.stage = reader.ReadInt32();
                voice.header = reader.ReadInt32();
                voice.enabled = reader.ReadBoolean();
                voice.keyDelay = reader.ReadInt32();
                voice.sampleBefore = reader.ReadInt16();
                voice.sampleBefore2 = reader.ReadInt16();
                voice.decodedOnce = reader.ReadBoolean();
                for (int i = 0; i < voice.decoded.Length; i++) voice.decoded[i] = reader.ReadInt16();
            }
        }
    }
}
