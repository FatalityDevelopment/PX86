using System;
using System.IO;

namespace PX86.NESEmulator.HWController
{
    public sealed partial class APU
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
                writer.Write(triangleTimer);
                writer.Write(trianglePeriod);
                writer.Write(trianglePhase);
                writer.Write(triangleLength);
                writer.Write(triangleLinear);
                writer.Write(triangleReload);
                writer.Write(triangleControl);
                writer.Write(triangleReloadFlag);
                writer.Write(noiseTimer);
                writer.Write(noiseLength);
                writer.Write(noiseEnvelope);
                writer.Write(noiseEnvelopeClock);
                writer.Write(noiseControl);
                writer.Write(noisePeriod);
                writer.Write(noiseEnvelopeStart);
                writer.Write(noiseShift);
                writer.Write(dmcTimer);
                writer.Write(dmcAddress);
                writer.Write(dmcRemaining);
                writer.Write(dmcBitCount);
                writer.Write(dmcValue);
                writer.Write(dmcFlags);
                writer.Write(dmcStart);
                writer.Write(dmcLength);
                writer.Write(dmcShift);
                writer.Write(frameCycle);
                writer.Write(frameStep);
                writer.Write(frameMode5);
                writer.Write(frameInhibit);
                writer.Write(frameIRQ);
                writer.Write(dmcIRQ);
                writer.Write(samplePhase);
                writer.Write(capacitor);
                writer.Write(enabled);
            foreach (Pulse p in pulse)
            {
                writer.Write(p.Timer);
                writer.Write(p.Period);
                writer.Write(p.Phase);
                writer.Write(p.Length);
                writer.Write(p.Envelope);
                writer.Write(p.EnvelopeClock);
                writer.Write(p.SweepClock);
                writer.Write(p.Control);
                writer.Write(p.Sweep);
                writer.Write(p.EnvelopeStart);
            }
            writer.Write(frameResetDelay);
            foreach (Pulse p in pulse) writer.Write(p.SweepReload);
            writer.Write(dmcBuffer);
            writer.Write(dmcBufferEmpty);
            writer.Write(dmcSilent);
            writer.Write(DMARequestCycle);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
                triangleTimer = reader.ReadInt32();
                trianglePeriod = reader.ReadInt32();
                trianglePhase = reader.ReadInt32();
                triangleLength = reader.ReadInt32();
                triangleLinear = reader.ReadInt32();
                triangleReload = reader.ReadInt32();
                triangleControl = reader.ReadByte();
                triangleReloadFlag = reader.ReadBoolean();
                noiseTimer = reader.ReadInt32();
                noiseLength = reader.ReadInt32();
                noiseEnvelope = reader.ReadInt32();
                noiseEnvelopeClock = reader.ReadInt32();
                noiseControl = reader.ReadByte();
                noisePeriod = reader.ReadByte();
                noiseEnvelopeStart = reader.ReadBoolean();
                noiseShift = reader.ReadUInt16();
                dmcTimer = reader.ReadInt32();
                dmcAddress = reader.ReadInt32();
                dmcRemaining = reader.ReadInt32();
                dmcBitCount = reader.ReadInt32();
                dmcValue = reader.ReadInt32();
                dmcFlags = reader.ReadByte();
                dmcStart = reader.ReadByte();
                dmcLength = reader.ReadByte();
                dmcShift = reader.ReadByte();
                frameCycle = reader.ReadInt32();
                frameStep = reader.ReadInt32();
                frameMode5 = reader.ReadBoolean();
                frameInhibit = reader.ReadBoolean();
                frameIRQ = reader.ReadBoolean();
                dmcIRQ = reader.ReadBoolean();
                samplePhase = reader.ReadInt32();
                capacitor = reader.ReadDouble();
                enabled = reader.ReadByte();
            foreach (Pulse p in pulse)
            {
                p.Timer = reader.ReadInt32();
                p.Period = reader.ReadInt32();
                p.Phase = reader.ReadInt32();
                p.Length = reader.ReadInt32();
                p.Envelope = reader.ReadInt32();
                p.EnvelopeClock = reader.ReadInt32();
                p.SweepClock = reader.ReadInt32();
                p.Control = reader.ReadByte();
                p.Sweep = reader.ReadByte();
                p.EnvelopeStart = reader.ReadBoolean();
            }
            frameResetDelay = stream.Position < stream.Length ? reader.ReadInt32() : 0;
            foreach (Pulse p in pulse)
                p.SweepReload = stream.Position < stream.Length && reader.ReadBoolean();
            dmcBuffer = stream.Position < stream.Length ? reader.ReadByte() : (byte)0;
            dmcBufferEmpty = stream.Position >= stream.Length || reader.ReadBoolean();
            dmcSilent = stream.Position < stream.Length ? reader.ReadBoolean() : dmcBitCount == 0;
            DMARequestCycle = stream.Position < stream.Length ? reader.ReadInt64() : -1;
            if (dmcBitCount == 0) dmcBitCount = 8;
        }
    }
}
