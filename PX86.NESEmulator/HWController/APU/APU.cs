using PX86.NESEmulator.Memory;

namespace PX86.NESEmulator.HWController
{
    public sealed partial class APU
    {
        private static readonly byte[] LengthTable =
        [10,254,20,2,40,4,80,6,160,8,60,10,14,12,26,14,12,16,24,18,48,20,96,22,192,24,72,26,16,28,32,30];
        private static readonly int[] NoisePeriod = [4,8,16,32,64,96,128,160,202,254,380,508,762,1016,2034,4068];
        private static readonly int[] DMCPeriod = [428,380,340,320,286,254,226,214,190,160,142,128,106,84,72,54];
        private static readonly byte[] DutyPatterns = [0x01,0x03,0x0F,0xFC];
        private static readonly byte[] TriangleWave = [15,14,13,12,11,10,9,8,7,6,5,4,3,2,1,0,0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15];
        private readonly Bus bus;
        private sealed class Pulse
        {
            public int Timer, Period, Phase, Length, Envelope, EnvelopeClock, SweepClock;
            public byte Control, Sweep;
            public bool EnvelopeStart, SweepReload;
        }
        private readonly Pulse[] pulse = [new(), new()];
        private int triangleTimer, trianglePeriod, trianglePhase, triangleLength, triangleLinear, triangleReload;
        private byte triangleControl;
        private bool triangleReloadFlag;
        private int noiseTimer, noiseLength, noiseEnvelope, noiseEnvelopeClock;
        private byte noiseControl, noisePeriod;
        private bool noiseEnvelopeStart;
        private ushort noiseShift = 1;
        private int dmcTimer, dmcAddress, dmcRemaining, dmcBitCount, dmcValue;
        private byte dmcFlags, dmcStart, dmcLength, dmcShift;
        private byte dmcBuffer;
        private bool dmcBufferEmpty = true, dmcSilent = true;
        public long DMARequestCycle = -1;
        public int DMAAddress => dmcAddress;
        private int frameCycle, frameStep;
        private int frameResetDelay;
        private bool frameMode5, frameInhibit, frameIRQ, dmcIRQ;
        private int samplePhase;
        private double capacitor;
        public int Volume = 100;
        public Action<short,short>? Output;
        public bool IRQ => frameIRQ || dmcIRQ;

        public APU(Bus memory) { bus = memory; }
        public void Reset()
        {
            for (int i = 0; i < pulse.Length; i++) pulse[i] = new Pulse();
            triangleTimer = trianglePeriod = trianglePhase = triangleLength = triangleLinear = triangleReload = 0;
            triangleControl = 0;
            triangleReloadFlag = false;
            noiseTimer = noiseLength = noiseEnvelope = noiseEnvelopeClock = 0;
            noiseControl = noisePeriod = 0;
            noiseEnvelopeStart = false;
            noiseShift = 1;
            dmcTimer = dmcAddress = dmcRemaining = dmcBitCount = dmcValue = 0;
            dmcFlags = dmcStart = dmcLength = dmcShift = 0;
            dmcBuffer = 0;
            dmcBufferEmpty = dmcSilent = true;
            dmcBitCount = 8;
            DMARequestCycle = -1;
            enabled = 0;
            frameCycle = frameStep = samplePhase = 0;
            frameResetDelay = 0;
            frameMode5 = frameInhibit = frameIRQ = dmcIRQ = false;
            capacitor = 0;
        }

        public byte ReadStatus()
        {
            int value = (pulse[0].Length > 0 ? 1 : 0) | (pulse[1].Length > 0 ? 2 : 0)
                | (triangleLength > 0 ? 4 : 0) | (noiseLength > 0 ? 8 : 0)
                | (dmcRemaining > 0 ? 16 : 0) | (frameIRQ ? 64 : 0) | (dmcIRQ ? 128 : 0);
            frameIRQ = false;
            return (byte)value;
        }

        public void Write(int address, byte value)
        {
            int offset = address - 0x4000;
            if (offset < 8)
            {
                Pulse p = pulse[offset >> 2];
                switch (offset & 3)
                {
                    case 0: p.Control = value; break;
                    case 1: p.Sweep = value; p.SweepReload = true; break;
                    case 2: p.Period = (p.Period & 0x700) | value; break;
                    case 3:
                        p.Period = (p.Period & 0xFF) | ((value & 7) << 8);
                        p.Phase = 0;
                        p.EnvelopeStart = true;
                        if ((enabled & (1 << (offset >> 2))) != 0) p.Length = LengthTable[value >> 3];
                        break;
                }
                return;
            }
            switch (address)
            {
                case 0x4008: triangleControl = value; break;
                case 0x400A: trianglePeriod = (trianglePeriod & 0x700) | value; break;
                case 0x400B:
                    trianglePeriod = (trianglePeriod & 0xFF) | ((value & 7) << 8);
                    if ((enabled & 4) != 0) triangleLength = LengthTable[value >> 3];
                    triangleReloadFlag = true;
                    break;
                case 0x400C: noiseControl = value; break;
                case 0x400E: noisePeriod = value; break;
                case 0x400F:
                    if ((enabled & 8) != 0) noiseLength = LengthTable[value >> 3];
                    noiseEnvelopeStart = true;
                    break;
                case 0x4010: dmcFlags = value; if ((value & 0x80) == 0) dmcIRQ = false; break;
                case 0x4011: dmcValue = value & 127; break;
                case 0x4012: dmcStart = value; break;
                case 0x4013: dmcLength = value; break;
                case 0x4015:
                    enabled = value;
                    if ((value & 1) == 0) pulse[0].Length = 0;
                    if ((value & 2) == 0) pulse[1].Length = 0;
                    if ((value & 4) == 0) triangleLength = 0;
                    if ((value & 8) == 0) noiseLength = 0;
                    if ((value & 16) == 0)
                    {
                        dmcRemaining = 0;
                        DMARequestCycle = -1;
                    }
                    else if (dmcRemaining == 0)
                    {
                        RestartDMC();
                        if (dmcBufferEmpty)
                            DMARequestCycle = (bus.Cycles + 4) & ~1L;
                    }
                    dmcIRQ = false;
                    break;
                case 0x4017:
                    frameMode5 = (value & 0x80) != 0;
                    frameInhibit = (value & 0x40) != 0;
                    if (frameInhibit) frameIRQ = false;
                    frameResetDelay = (bus.Cycles & 1) == 0 ? 3 : 4;
                    break;
            }
        }
        private byte enabled;
        private void RestartDMC()
        {
            dmcAddress = 0xC000 + (dmcStart << 6);
            dmcRemaining = (dmcLength << 4) + 1;
        }

        public void CompleteDMA(byte value)
        {
            DMARequestCycle = -1;
            dmcBuffer = value;
            dmcBufferEmpty = false;
            dmcAddress = dmcAddress == 0xFFFF ? 0x8000 : dmcAddress + 1;
            if (dmcRemaining > 0 && --dmcRemaining == 0)
            {
                if ((dmcFlags & 0x40) != 0) RestartDMC();
                else if ((dmcFlags & 0x80) != 0) dmcIRQ = true;
            }
        }
        private void ClockEnvelope(Pulse p)
        {
            if (p.EnvelopeStart)
            {
                p.EnvelopeStart = false;
                p.Envelope = 15;
                p.EnvelopeClock = (p.Control & 15) + 1;
            }
            else if (--p.EnvelopeClock <= 0)
            {
                p.EnvelopeClock = (p.Control & 15) + 1;
                if (p.Envelope > 0) p.Envelope--;
                else if ((p.Control & 0x20) != 0) p.Envelope = 15;
            }
        }
        private void ClockNoiseEnvelope()
        {
            if (noiseEnvelopeStart)
            {
                noiseEnvelopeStart = false;
                noiseEnvelope = 15;
                noiseEnvelopeClock = (noiseControl & 15) + 1;
            }
            else if (--noiseEnvelopeClock <= 0)
            {
                noiseEnvelopeClock = (noiseControl & 15) + 1;
                if (noiseEnvelope > 0) noiseEnvelope--;
                else if ((noiseControl & 0x20) != 0) noiseEnvelope = 15;
            }
        }
        private void FrameTick(bool half)
        {
            ClockEnvelope(pulse[0]);
            ClockEnvelope(pulse[1]);
            ClockNoiseEnvelope();
            if (triangleReloadFlag) triangleLinear = triangleControl & 127;
            else if (triangleLinear > 0) triangleLinear--;
            if ((triangleControl & 0x80) == 0) triangleReloadFlag = false;
            if (!half) return;
            foreach (Pulse p in pulse)
                if ((p.Control & 0x20) == 0 && p.Length > 0) p.Length--;
            if ((triangleControl & 0x80) == 0 && triangleLength > 0) triangleLength--;
            if ((noiseControl & 0x20) == 0 && noiseLength > 0) noiseLength--;
            for (int i = 0; i < 2; i++)
            {
                Pulse p = pulse[i];
                int shift = p.Sweep & 7;
                int delta = p.Period >> shift;
                int target = p.Period + ((p.Sweep & 8) != 0 ? -delta - (i == 0 ? 1 : 0) : delta);
                if (p.SweepClock == 0 && (p.Sweep & 0x80) != 0 && shift != 0 &&
                    p.Period >= 8 && target <= 0x7FF)
                    p.Period = Math.Max(0, target);

                if (p.SweepClock == 0 || p.SweepReload)
                {
                    p.SweepClock = (p.Sweep >> 4) & 7;
                    p.SweepReload = false;
                }
                else
                    p.SweepClock--;
            }
        }
        private void ClockFrame()
        {
            if (frameResetDelay > 0 && --frameResetDelay == 0)
            {
                frameCycle = frameStep = 0;
                if (frameMode5) FrameTick(true);
                return;
            }
            frameCycle++;
            if (!frameMode5 && !frameInhibit && frameCycle is >= 29828 and <= 29830)
                frameIRQ = true;
            int limit = frameMode5 ? 37282 : 29830;
            if (frameCycle == 7457 || frameCycle == 14913 || frameCycle == 22371 || (!frameMode5 && frameCycle == 29829) || (frameMode5 && frameCycle == 37281))
            {
                frameStep++;
                FrameTick(frameStep == 2 || frameStep == 4);
                if (!frameMode5 && frameStep == 4 && !frameInhibit) frameIRQ = true;
            }
            if (frameCycle >= limit) frameCycle = frameStep = 0;
        }
        public void Tick()
        {
            ClockFrame();
            if ((bus.Cycles & 1) == 0)
            {
                foreach (Pulse p in pulse)
                {
                    if (--p.Timer > 0) continue;
                    p.Timer = p.Period + 1;
                    p.Phase = (p.Phase + 1) & 7;
                }
                if (--noiseTimer <= 0)
                {
                    noiseTimer = NoisePeriod[noisePeriod & 15] / 2;
                    int tap = (noisePeriod & 0x80) != 0 ? 6 : 1;
                    noiseShift = (ushort)((noiseShift >> 1) | (((noiseShift ^ (noiseShift >> tap)) & 1) << 14));
                }
            }
            if (--triangleTimer <= 0)
            {
                triangleTimer = trianglePeriod + 1;
                if (triangleLength > 0 && triangleLinear > 0) trianglePhase = (trianglePhase + 1) & 31;
            }
            if (--dmcTimer <= 0)
            {
                dmcTimer = DMCPeriod[dmcFlags & 15];
                if (!dmcSilent)
                {
                    int step = (dmcShift & 1) != 0 ? 2 : -2;
                    if (dmcValue + step is >= 0 and <= 127) dmcValue += step;
                }
                dmcShift >>= 1;
                if (--dmcBitCount == 0)
                {
                    dmcBitCount = 8;
                    dmcSilent = dmcBufferEmpty;
                    if (!dmcBufferEmpty)
                    {
                        dmcShift = dmcBuffer;
                        dmcBufferEmpty = true;
                        if (dmcRemaining != 0)
                            DMARequestCycle = (bus.Cycles + 1) | 1L;
                    }
                }
            }
            samplePhase += 32768;
            if (samplePhase < 1789773) return;
            samplePhase -= 1789773;
            double sum = 0;
            for (int i = 0; i < 2; i++)
            {
                Pulse p = pulse[i];
                int delta = p.Period >> (p.Sweep & 7);
                int target = p.Period + ((p.Sweep & 8) != 0 ? -delta - (i == 0 ? 1 : 0) : delta);
                if (p.Length == 0 || p.Period < 8 || target > 0x7FF) continue;
                if (((DutyPatterns[p.Control >> 6] >> p.Phase) & 1) != 0)
                    sum += (p.Control & 0x10) != 0 ? p.Control & 15 : p.Envelope;
            }
            // Stopping the triangle sequencer holds its DAC at the last level.
            double triangle = TriangleWave[trianglePhase];
            double noise = noiseLength > 0 && (noiseShift & 1) == 0 ? ((noiseControl & 0x10) != 0 ? noiseControl & 15 : noiseEnvelope) : 0;
            double pulseOutput = sum == 0 ? 0 : 95.88 * sum / (8128.0 + 100.0 * sum);
            double tndInput = triangle / 8227.0 + noise / 12241.0 + dmcValue / 22638.0;
            double mixed = pulseOutput + (tndInput == 0 ? 0 : 159.79 * tndInput / (1.0 + 100.0 * tndInput));
            double filtered = mixed - capacitor;
            capacitor = mixed - filtered * 0.995;
            short sample = (short)Math.Clamp(filtered * 18000.0 * Volume / 100, short.MinValue, short.MaxValue);
            Output?.Invoke(sample, sample);
        }
    }
}
