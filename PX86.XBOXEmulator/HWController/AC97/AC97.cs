namespace PX86.XBOXEmulator.HWController
{
    // MCPX ACI: 48 kHz stereo PCM and S/PDIF DMA channels. The codec,
    // bus-master registers and MMIO/port aliases share a single device state.
    public sealed unsafe partial class AC97
    {
        public const uint MMIO_SIZE = 0x1000;
        private readonly Memory.RAM ram;
        private readonly PCI pci;
        private readonly PIC pic;
        private readonly ushort[] codec = new ushort[64];
        private readonly Channel pcm = new(), spdif = new();
        private uint control, sticky, digitalControl;
        private ulong phase;
        private bool linkReady;
        private ulong metricPCMFrames, metricPCMNonzero, metricDigitalSamples, metricPCMFullScale;
        private int metricPCMPeak;
        internal string ReadClippingMetrics() => $"  AC97 full-scale samples {metricPCMFullScale}";
        internal string ReadAudioMetrics()
        {
            string text = $"AC97 link {(linkReady ? 1 : 0)} BM {((pci.AC97Command & 4) != 0 ? 1 : 0)} CR {pcm.Control:X2} SR {pcm.Status:X4} CIV/LVI {pcm.CIV}/{pcm.LVI}\n" +
                $"  BDL {pcm.BDL:X8} addr {pcm.Address:X8} count {pcm.Count}\n" +
                $"  PCM frames {metricPCMFrames} nonzero {metricPCMNonzero} peak {metricPCMPeak} digital samples {metricDigitalSamples}";
            metricPCMFrames = metricPCMNonzero = metricDigitalSamples = metricPCMFullScale = 0; metricPCMPeak = 0;
            return text;
        }
        public string LastError { get; private set; } = string.Empty;
        private sealed class Channel
        {
            internal uint BDL, Address;
            internal ushort Count, Status;
            internal byte CIV, LVI, PIV, Control, First;
            internal bool Loaded, End, IOC, CountSeeded, Repeat;
            internal bool IRQ => (Status & 8) != 0 && (Control & 16) != 0 ||
                                 (Status & 4) != 0 && (Control & 4) != 0 ||
                                 (Status & 16) != 0 && (Control & 8) != 0;
            internal void Reset()
            {
                BDL = Address = 0; Count = 0; Status = 1;
                CIV = LVI = PIV = Control = First = 0; Loaded = End = IOC = CountSeeded = Repeat = false;
            }
        }
        private bool IRQ => pcm.IRQ || spdif.IRQ || (sticky & control & 1) != 0;
        public AC97(Memory.RAM memory, PCI bus, PIC controller) { ram = memory; pci = bus; pic = controller; }
        private void ResetCodec()
        {
            Array.Clear(codec);
            codec[0x26 / 2] = 0x000F; // analog supplies and converters ready
            codec[0x2C / 2] = 48000;
        }
        public void Reset()
        {
            pcm.Reset(); spdif.Reset(); ResetCodec(); ResetMonitor(); ResetLevel(); ringStart = ringEnd = 0;
            control = sticky = digitalControl = 0; phase = 0; linkReady = false;
            metricPCMFrames = metricPCMNonzero = metricDigitalSamples = metricPCMFullScale = 0; metricPCMPeak = 0;
            LastError = string.Empty;
            pic.SetInterrupt(PIC.IRQ.AC97, false);
        }
        private uint GlobalStatus => sticky | (linkReady ? 0x100u : 0) |
            (pcm.IRQ ? 0x40u : 0) | (spdif.IRQ ? 0x10u : 0);
        public int Read(uint offset, int width, out uint value)
        {
            value = 0;
            if (offset < 0x80)
            {
                if (width == 16 && (offset & 1) == 0) { value = codec[offset >> 1]; return 0; }
                if (width == 8) { value = (uint)(codec[offset >> 1] >> ((int)(offset & 1) * 8)) & 255; return 0; }
                return -2;
            }
            if (offset is >= 0x110 and <= 0x11B || offset is >= 0x170 and <= 0x17B)
            {
                Channel c = offset < 0x170 ? pcm : spdif;
                switch (offset & 15)
                {
                    case 0 when width == 32: value = c.BDL; return 0;
                    case 4 when width == 8: value = c.CIV; return 0;
                    case 4 when width == 16: value = (uint)(c.CIV | c.LVI << 8); return 0;
                    case 4 when width == 32: value = (uint)(c.CIV | c.LVI << 8 | c.Status << 16); return 0;
                    case 5 when width == 8: value = c.LVI; return 0;
                    case 6 when width is 8 or 16: value = c.Status; return 0;
                    case 7 when width == 8: value = (uint)(c.Status >> 8); return 0;
                    case 8 when width == 16: value = c.Count; return 0;
                    case 8 when width == 32: value = (uint)c.Count | ((uint)c.PIV << 16) | ((uint)c.Control << 24); return 0;
                    case 8 when width == 8: value = (byte)c.Count; return 0;
                    case 9 when width == 8: value = (uint)(c.Count >> 8); return 0;
                    case 10 when width == 8: value = c.PIV; return 0;
                    case 11 when width == 8: value = c.Control; return 0;
                    default: return -2;
                }
            }
            uint reg = offset & ~3u;
            int shift = (int)(offset & 3) * 8;
            uint mask = width switch { 8 => 0xFFu, 16 when shift <= 16 => 0xFFFFu, 32 when shift == 0 => uint.MaxValue, _ => 0 };
            if (mask == 0) return -2;
            switch (reg)
            {
                case 0x12C: value = control; break;
                case 0x130: value = GlobalStatus; break;
                case 0x134: value = linkReady ? 0u : 1u; break; // synchronous codec access, busy while link is in reset
                case 0x17C: value = digitalControl; break;
                default: return -2;
            }
            value = (value >> shift) & mask; return 0;
        }
        public int Write(uint offset, int width, uint value)
        {
            if (offset < 0x80)
            {
                // The Xbox codec is playback-only. Do not advertise optional
                // capture, variable-rate or mixer capabilities.
                if (width != 16 || (offset & 1) != 0) return -2;
                switch (offset)
                {
                    case 0: ResetCodec(); return 0;
                    // MCPX has no AC97 analog master/PCM mixer. Guest writes
                    // to these unimplemented mixer registers cannot mute DMA.
                    case 2: case 0x18: return 0;
                    case 0x26:
                        codec[offset >> 1] = (ushort)((value & 0xFF00) | 0xF);
                        return 0;
                    case 0x2A when value == 0: return 0;
                    case 0x2C when value == 48000: return 0;
                    default: return -2;
                }
            }
            if (offset is >= 0x110 and <= 0x11B || offset is >= 0x170 and <= 0x17B)
            {
                Channel c = offset < 0x170 ? pcm : spdif;
                switch (offset & 15)
                {
                    case 0 when width == 32: c.BDL = value & ~7u; c.Loaded = c.CountSeeded = false; return 0;
                    // MCPX permits software to seed CIV and remaining count;
                    // the retail ACI driver uses these when restoring a channel.
                    case 4 when width == 8:
                        c.CIV = c.First = (byte)(value & 31); c.PIV = (byte)((c.CIV + 1) & 31);
                        c.Loaded = c.End = c.CountSeeded = false;
                        c.Status &= 0xFFFD;
                        if ((c.Control & 1) != 0) c.Status &= 0xFFFE;
                        return 0;
                    case 5 when width == 8:
                        c.LVI = (byte)(value & 31);
                        if (c.End && (c.Control & 1) != 0)
                        {
                            c.CIV = c.First = c.PIV; c.PIV = (byte)((c.CIV + 1) & 31);
                            c.End = c.Loaded = false;
                            c.Status &= 0xFFFD;
                            if ((c.Control & 1) != 0) c.Status &= 0xFFFE;
                        }
                        return 0;
                    case 6 when width is 8 or 16:
                        c.Status &= (ushort)~(value & 0x1C);
                        pic.SetInterrupt(PIC.IRQ.AC97, IRQ); return 0;
                    case 8 when width == 16:
                        if (c.Loaded && value > c.Count) return -2;
                        if (c.Loaded) c.Address += ((uint)c.Count - value) * 2;
                        c.Count = (ushort)value; c.CountSeeded = !c.Loaded; return 0;
                    case 11 when width == 8:
                        if ((value & 2) != 0) { c.Reset(); if (c == pcm) ResetMonitor(); }
                        else
                        {
                            if (c == pcm && (c.Control & 1) == 0 && (value & 1) != 0) ResetMonitor(); // stream (re)start
                            c.Control = (byte)(value & 0x1D);
                            if ((c.Control & 1) != 0 && !c.End) c.Status &= 0xFFFE;
                            else c.Status |= 1;
                        }
                        pic.SetInterrupt(PIC.IRQ.AC97, IRQ); return 0;
                    default: return -2;
                }
            }
            int shift = (int)(offset & 3) * 8;
            uint mask = width switch { 8 => 0xFFu << shift, 16 when shift <= 16 => 0xFFFFu << shift, 32 when shift == 0 => uint.MaxValue, _ => 0 };
            if (mask == 0) return -2;
            value = (value << shift) & mask;
            switch (offset & ~3u)
            {
                case 0x12C:
                    control = ((control & ~mask) | value) & 0x3F;
                    if ((control & 2) == 0)
                    {
                        pcm.Reset(); spdif.Reset(); ResetCodec(); linkReady = false; phase = 0; ResetMonitor();
                    }
                    else if ((control & 8) == 0) linkReady = true;
                    else linkReady = false;
                    control &= ~4u; // warm-reset strobe self clears
                    pic.SetInterrupt(PIC.IRQ.AC97, IRQ); return 0;
                case 0x130: sticky &= ~(value & 0x8C01u); pic.SetInterrupt(PIC.IRQ.AC97, IRQ); return 0;
                case 0x17C: digitalControl = (digitalControl & ~mask) | value; return 0;
                default: return -2;
            }
        }
        private int Sample(Channel c, byte* memory, out short sample)
        {
            sample = 0;
            if ((c.Control & 1) == 0 || c.End || (c.Status & 1) != 0) return 0;
            if (!c.Loaded)
            {
                uint descriptor = c.BDL + (uint)c.CIV * 8;
                if (descriptor < c.BDL || descriptor > Memory.RAM.SIZE_RAM - 8) return -2;
                if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess(descriptor, 8, false);
                c.Address = *(uint*)(memory + descriptor) & ~1u;
                uint flags = *(uint*)(memory + descriptor + 4);
                c.IOC = (flags & 0x80000000u) != 0;
                // Firmware-derived MCPX cyclic descriptor behavior: the retail
                // ACI non-streaming driver sets bit 30 and leaves CIV/LVI alone
                // at buffer completion. Its software index wraps modulo BDL size.
                // The exact bit semantics require confirmation on physical MCPX.
                c.Repeat = (flags & 0x40000000u) != 0;
                ushort length = (ushort)flags;
                if (length == 0 || (ulong)c.Address + (uint)length * 2 > Memory.RAM.SIZE_RAM) return -2;
                if (c.CountSeeded)
                {
                    if (c.Count == 0 || c.Count > length) return -2;
                    c.Address += (uint)(length - c.Count) * 2;
                    c.CountSeeded = false;
                }
                else c.Count = length;
                if (c == pcm) UpdateRing(memory);
                if (c.CIV == c.LVI) c.Status |= 2;
                else c.Status &= 0xFFFD;
                c.Loaded = true;
                c.PIV = (byte)((c.CIV + 1) & 31);
            }
            if (c.Count == 0 || c.Address > Memory.RAM.SIZE_RAM - 2) return -2;
            if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess(c.Address, 2, false);
            sample = *(short*)(memory + c.Address);
            c.Address += 2;
            if (--c.Count == 0)
            {
                if (c.IOC) c.Status |= 8;
                if (c.CIV == c.LVI)
                {
                    c.Status |= 6;
                    if (c.Repeat)
                    {
                        // Continue the programmed list, rereading guest RAM on
                        // every pass as the APU updates the circular PCM buffer.
                        c.CIV = c.First;
                        c.PIV = (byte)((c.CIV + 1) & 31);
                        if (c.CIV != c.LVI) c.Status &= 0xFFFD;
                    }
                    else { c.Status |= 1; c.End = true; }
                }
                else { c.CIV = c.PIV; c.PIV = (byte)((c.CIV + 1) & 31); }
                c.Loaded = false;
                pic.SetInterrupt(PIC.IRQ.AC97, IRQ);
            }
            return 1;
        }
        // Debugger only: read the actual DMA descriptor and PCM ring without
        // changing playback position or issuing a guest MMIO access.
        internal string ReadAudioState()
        {
            string ChannelState(Channel c, string name)
            {
                string text = $"{name}: BDL={c.BDL:X8} CIV={c.CIV} LVI={c.LVI} PIV={c.PIV} CR={c.Control:X2} SR={c.Status:X4} PICB={c.Count} address={c.Address:X8} loaded={c.Loaded} end={c.End}";
                uint descriptor = c.BDL + (uint)c.CIV * 8;
                if (descriptor < c.BDL || descriptor > Memory.RAM.SIZE_RAM - 8) return text;
                byte* mem = (byte*)ram.MainAddress;
                uint address = *(uint*)(mem + descriptor) & ~1u, flags = *(uint*)(mem + descriptor + 4);
                int count = (ushort)flags;
                int peak = 0, nonzero = 0;
                if ((ulong)address + (uint)count * 2 <= Memory.RAM.SIZE_RAM)
                    for (int i = 0; i < count; i++)
                    {
                        int v = *(short*)(mem + address + i * 2);
                        if (v != 0) nonzero++;
                        peak = Math.Max(peak, Math.Abs(v));
                    }
                return text + $"\n  descriptor={descriptor:X8} buffer={address:X8} flags={flags:X8} nonzero={nonzero}/{count} peak={peak}";
            }
            return $"ACI link={linkReady} busmaster={(pci.AC97Command & 4) != 0} global={control:X8}/{GlobalStatus:X8} digital={digitalControl:X8}\n" +
                ChannelState(pcm, "PCM") + "\n" + ChannelState(spdif, "SPDIF");
        }
        public int Advance(int cycles)
        {
            if (!linkReady || (pci.AC97Command & 4) == 0 || ((pcm.Control | spdif.Control) & 1) == 0) return 0;
            phase += (ulong)(uint)cycles * 144000;
            ulong frames = phase / 2200000000UL;
            phase %= 2200000000UL;
            bool metrics = SystemMetrics.Enabled;
            fixed (byte* memory = ram.MainRAM)
            while (frames-- != 0)
            {
                monitorFrame++;
                int l = Sample(pcm, memory, out short left), r = Sample(pcm, memory, out short right);
                // Digital output has its own descriptor engine. Do not send an
                // encoded S/PDIF bitstream to the host as analog PCM.
                int dl = Sample(spdif, memory, out _), dr = Sample(spdif, memory, out _);
                if (l < 0 || r < 0 || dl < 0 || dr < 0)
                {
                    Channel failed = l < 0 || r < 0 ? pcm : spdif;
                    failed.Status |= 0x11; pic.SetInterrupt(PIC.IRQ.AC97, IRQ);
                    LastError = "Xbox AC97: invalid DMA descriptor or sample buffer."; return -2;
                }
                if (metrics) metricDigitalSamples += (uint)(dl + dr);
                if (l == 0 && r == 0) continue;
                if (MonitorFrame(out short heardLeft, out short heardRight)) { left = heardLeft; right = heardRight; }
                if (metrics)
                {
                    metricPCMFrames++;
                    if (left is short.MinValue or short.MaxValue) metricPCMFullScale++;
                    if (right is short.MinValue or short.MaxValue) metricPCMFullScale++;
                    if ((left | right) != 0) metricPCMNonzero++;
                    metricPCMPeak = Math.Max(metricPCMPeak, Math.Max(Math.Abs((int)left), Math.Abs((int)right)));
                }
                Level(ref left, ref right);
                GameConsole.Audio.Push(left, right);
            }
            return 0;
        }
    }
}
