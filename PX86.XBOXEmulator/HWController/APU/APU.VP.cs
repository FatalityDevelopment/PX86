namespace PX86.XBOXEmulator.HWController
{
    public sealed partial class APU
    {
        private readonly uint[] methods = new uint[32], parameters = new uint[32];
        private int head, queued;
        private uint decodedMethod, decodedParameter, inSGE, outSGE, sslPage, hrtfEntry;
        private readonly uint[] submixHeadroom = new uint[32], hrtf = new uint[128 * 16];
        private readonly uint[] outBase = new uint[4], outLength = new uint[4];
        private readonly uint[] sslA = new uint[256], sslB = new uint[256];
        private readonly bool[] voiceLocked = new bool[256];
        private uint hrtfHeadroom, hrtfSubmix;
        // Retail 3944 initializes this five-entry configuration group as a unit.
        // The register values are retained; their tracking transfer functions
        // are not established by the available register documentation.
        private readonly uint[] tracking = new uint[5];
        private uint notifyContext, sslContext, notifyControl;
        private readonly byte[] streamIndex = new byte[256];
        private void ResetVP()
        {
            head = queued = 0;
            decodedMethod = decodedParameter = inSGE = outSGE = sslPage = hrtfEntry = hrtfHeadroom = hrtfSubmix = 0;
            Array.Clear(submixHeadroom); Array.Clear(hrtf); Array.Clear(outBase); Array.Clear(outLength);
            Array.Clear(sslA); Array.Clear(sslB); Array.Clear(voiceLocked);
            Array.Clear(tracking); Array.Clear(streamIndex); Array.Clear(streamSegment); Array.Clear(pitchPhase);
            Array.Clear(filterI1); Array.Clear(filterI2);
            Array.Clear(hrtfHistory); Array.Clear(hrtfLinear); Array.Clear(hrtfTaps); Array.Clear(hrtfReversed); Array.Clear(hrtfDelay); Array.Clear(hrtfPosition);
            Array.Clear(hrtfRevision); Array.Clear(hrtfVoiceRevision); Array.Fill(hrtfVoiceHandle, 0xFFFFu);
            notifyContext = sslContext = notifyControl = 0;
        }
        private int Enqueue(uint method, uint value)
        {
            if (queued == 32 || method == 0x10) return -2;
            int tail = (head + queued) & 31;
            methods[tail] = method; parameters[tail] = value; queued++;
            return 0;
        }
        private int VoiceRead(uint voice, uint offset, out uint value)
        {
            value = 0;
            ulong address = (ulong)registers[0x202C / 4] + voice * 128ul + offset;
            if (voice >= 256 || offset >= 128 || address > Memory.RAM.SIZE_RAM - 4 || (address & 3) != 0) return -2;
            int a = (int)address;
            if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess((uint)a, 4, false);
            Span<byte> m = ram.MainRAM;
            value = (uint)m[a] | (uint)m[a + 1] << 8 | (uint)m[a + 2] << 16 | (uint)m[a + 3] << 24;
            return 0;
        }
        private int VoiceWrite(uint voice, uint offset, uint mask, uint value)
        {
            if (VoiceRead(voice, offset, out uint old) < 0) return -2;
            ulong address = (ulong)registers[0x202C / 4] + voice * 128ul + offset;
            return WriteRAM(address, (old & ~mask) | (value & mask));
        }
        private int Notify(uint slot, byte status, bool voiceEvent)
        {
            // Each notifier is sixteen bytes, with status in its final byte.
            ulong address = (ulong)registers[0x115C / 4] + 16ul * slot + 15;
            if (registers[0x115C / 4] == 0 || address >= Memory.RAM.SIZE_RAM) return -2;
            uint aligned = (uint)address & ~3u;
            if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess(aligned, 4, false);
            Span<byte> m = ram.MainRAM;
            uint word = (uint)m[(int)aligned] | (uint)m[(int)aligned + 1] << 8 | (uint)m[(int)aligned + 2] << 16 | (uint)m[(int)aligned + 3] << 24;
            int shift = (int)(address & 3) * 8;
            if (WriteRAM(aligned, (word & ~(0xFFu << shift)) | ((uint)status << shift)) < 0) return -2;
            interruptStatus |= voiceEvent ? 0x60u : 0x20u;
            pic.SetInterrupt(PIC.IRQ.APU, IRQ);
            return 0;
        }
        private int VoiceOn(uint argument)
        {
            uint voice = argument & 0xFFFF;
            if (VoiceRead(voice, 0x54, out uint state) < 0) return -2;
            if ((argument >> 28) > 7 || ((argument >> 24) & 15) > 7) return -2;
            uint antecedent = registers[0x1118 / 4];
            uint list = antecedent >> 16 & 3;
            uint previous = antecedent & 0xFFFF;
            uint next;
            if ((state & (1u << 21)) == 0)
            {
                if (list != 0)
                {
                    uint top = 0x2054 + (list - 1) * 12;
                    next = registers[top / 4] & 0xFFFF;
                    if (next != 0xFFFF && next >= 256 || next == voice) return -2;
                    if (VoiceWrite(voice, 0x7C, 0xFFFF, next) < 0) return -2;
                    registers[top / 4] = voice;
                }
                else
                {
                    if (previous == voice || VoiceRead(previous, 0x7C, out uint link) < 0) return -2;
                    next = link & 0xFFFF;
                    if (next == voice || next != 0xFFFF && next >= 256) return -2;
                    if (VoiceWrite(voice, 0x7C, 0xFFFF, next) < 0 ||
                        VoiceWrite(previous, 0x7C, 0xFFFF, voice) < 0) return -2;
                }
            }
            uint ea = argument >> 28, ef = argument >> 24 & 15;
            uint eaCount = 0, efCount = 0;
            if (ea is 1 or 3)
            {
                if (VoiceRead(voice, ea == 1 ? 8u : 12u, out uint cfg) < 0) return -2;
                eaCount = ((cfg >> 12) & 0xFFF) << 4;
            }
            if (ef is 1 or 3)
            {
                if (VoiceRead(voice, ef == 1 ? 0x10u : 0x14u, out uint cfg) < 0) return -2;
                efCount = ((cfg >> 12) & 0xFFF) << 4;
            }
            streamIndex[voice] = 0; streamSegment[voice] = 0; pitchPhase[voice] = 0;
            filterI1[voice * 2] = filterI1[voice * 2 + 1] = 0;
            filterI2[voice * 2] = filterI2[voice * 2 + 1] = 0;
            if (voice < 64)
            {
                Array.Clear(hrtfHistory, (int)voice * 256, 256); Array.Clear(hrtfLinear, (int)voice * 512, 512);
                hrtfPosition[voice] = 0;
                hrtfVoiceHandle[voice] = 0xFFFF;
            }
            if (VoiceWrite(voice, 0x34, uint.MaxValue, eaCount | efCount << 16) < 0 ||
                VoiceWrite(voice, 0x58, 0xFFFFFF, 0) < 0) return -2;
            return VoiceWrite(voice, 0x54, 0xFF300000, (argument & 0xFF000000) | 0x00300000);
        }
        private int VoiceOff(uint voice)
        {
            if (VoiceRead(voice, 0x54, out uint state) < 0 || VoiceRead(voice, 4, out uint format) < 0) return -2;
            if (VoiceWrite(voice, 0x54, 1u << 21, 0) < 0) return -2;
            // VOICE_OFF changes ACTIVE, not the linked-list topology. The
            // synthesizer reports an idle voice to the FE; the guest's trap
            // handler owns unlinking, including current/next cursor repair.
            if ((state & (1u << 21)) == 0) return 0;
            uint notifier = 2 + voice * 4 + ((format & (1u << 24)) != 0 ? streamIndex[voice] : 0u);
            return Notify(notifier, 1, true);
        }
        private int VoiceRelease(uint voice)
        {
            if (VoiceRead(voice, 0x6C, out uint ea) < 0 || VoiceRead(voice, 0x18, out uint ef) < 0) return -2;
            if (VoiceWrite(voice, 0x34, uint.MaxValue, ((ea & 0xFFF) << 4) | ((ef & 0xFFF) << 20)) < 0) return -2;
            return VoiceWrite(voice, 0x54, 0xFF000000, 0x66000000);
        }
        private int Method(uint method, uint value)
        {
            uint voice = registers[0x1110 / 4];
            switch (method)
            {
                // 3944 uses 0x104 as an ordered front-end completion notification.
                // It is consumed only after every preceding FIFO entry.
                case 0x104:
                    if (value != 2) return -2;
                    return Notify(0, 1, false);
                case 0x10C: notifyControl = value & 1; return 0;
                case 0x120: registers[0x1118 / 4] = value & 0x3FFFF; return 0;
                case 0x124: return VoiceOn(value);
                case 0x128: return VoiceOff(value & 0xFFFF);
                case 0x12C: return VoiceRelease(value & 0xFFFF);
                case 0x160: if ((value & 0xFFFF) >= 128) return -2; hrtfEntry = value & 0xFFFF; return 0;
                case 0x180: notifyContext = value; return 0;
                case 0x18C: sslContext = value; return 0;
                case 0x190: if ((value & 63) != 0 || value >= 8192) return -2; sslPage = value; return 0;
                case >= 0x200 and < 0x280: submixHeadroom[(method - 0x200) / 4] = value & 7; return 0;
                case 0x280: hrtfHeadroom = value & 7; return 0;
                case 0x2A0: case 0x2A4: case 0x2A8: case 0x2AC: case 0x2B0:
                    tracking[(method - 0x2A0) / 4] = value & 0xFFF; return 0;
                case 0x2C0: hrtfSubmix = value & 0x1F1F1F1F; return 0;
                case 0x2F8: if (value >= 256) return -2; registers[0x1110 / 4] = value; return 0;
                case 0x2FC: if (voice >= 256) return -2; voiceLocked[voice] = (value & 1) != 0; return 0;
                case >= 0x300 and <= 0x318: return VoiceWrite(voice, method - 0x300, uint.MaxValue, value);
                case 0x31C: return VoiceWrite(voice, 0x1C, 0xFFFF, value);
                case 0x320: if (voice >= 256) return -2; sslA[voice] = value; return 0;
                case 0x35C: if (voice >= 256) return -2; sslB[voice] = value; return 0;
                // The retail voice configuration writes these two additional
                // words in the same offset convention as the target fields.
                case 0x350: case 0x370:
                case >= 0x360 and <= 0x36C: case 0x374: case 0x378:
                    return VoiceWrite(voice, method - 0x300, uint.MaxValue, value);
                case 0x37C: return VoiceWrite(voice, 0x7C, 0xFFFF0000, value);
                case 0x3A0: return VoiceWrite(voice, 0x20, 0xFFFFFF, value);
                case 0x3A4: return VoiceWrite(voice, 0x24, 0xFFFFFF, value);
                case 0x3D8: return VoiceWrite(voice, 0x58, 0xFFFFFF, value);
                case 0x3DC: return VoiceWrite(voice, 0x5C, 0xFFFFFF, value);
                case 0x140: return VoiceWrite(value & 0xFFFF, 0x54, 1u << 18, value & (1u << 18));
                case >= 0x400 and <= 0x43C:
                    uint coefficient = hrtfEntry * 16 + (method - 0x400) / 4;
                    if (hrtf[coefficient] != value)
                    { hrtf[coefficient] = value; hrtfRevision[hrtfEntry]++; }
                    return 0;
                case >= 0x600 and < 0x800:
                    return WriteRAM((ulong)registers[0x2034 / 4] + sslPage * 8ul + method - 0x600, value);
                case 0x804: inSGE = value; return 0;
                case 0x808: return WriteRAM((ulong)registers[0x2030 / 4] + inSGE * 8ul, value & 0xFFFFF000);
                case 0x1800: outSGE = value; return 0;
                case 0x1808: return WriteRAM((ulong)registers[0x2030 / 4] + outSGE * 8ul, value & 0xFFFFF000);
                case >= 0x1000 and < 0x1020:
                    if ((method & 4) == 0) outBase[(method - 0x1000) / 8] = value & 0x7FFF00;
                    else outLength[(method - 0x1000) / 8] = value & 0x7FFF00;
                    return 0;
                default: return -2;
            }
        }
    }
}
