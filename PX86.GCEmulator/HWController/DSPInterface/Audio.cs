using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class DSPInterface
    {
        public static int WriteAudioControl(ushort value)
        {
            bool enabled = (RAM.HW_REGS[AUDIO_CONTROL] & 0x8000) != 0;
            RAM.HW_REGS[AUDIO_CONTROL] = value;
            if ((value & 0x8000) == 0)
            {
                AudioCycles = 0;
                AudioStartCycles = 0;
                return 0;
            }
            if (enabled) return 0;

            AudioAddress = RAM.HW_REGS[AUDIO_ADDRESS];
            AudioBlocks = (uint)value & 0x7FFF;
            AudioCycles = 0;
            // Initial AID notification is delayed from enable. The 200-cycle
            // startup delay is a compatibility approximation, not a measured
            // hardware latency. Subsequent reloads follow the sample clock.
            AudioStartCycles = 200;
            return SynchronizeAudioOutput();
        }

        public static int AdvanceAudio(ulong cycles)
        {
            if ((RAM.HW_REGS[AUDIO_CONTROL] & 0x8000) == 0) return 0;

            if (AudioStartCycles != 0)
            {
                if (cycles < AudioStartCycles)
                    AudioStartCycles -= cycles;
                else
                {
                    AudioStartCycles = 0;
                    RAM.HW_REGS[CONTROL] |= 8;
                    if ((RAM.HW_REGS[CONTROL] & 0x10) != 0)
                        PI.SetInterrupt(PI.IRQ.DSP);
                }
            }

            // One 32-byte DMA burst supplies eight signed stereo frames. DMAFR
            // selects the DSP rate independently of streaming playback/AISFR.
            ulong period = ((RAM.HW_REGS[AI.CONTROL] & 0x40) != 0 ? 15174UL : 10116UL) * 8;
            if (AudioCycles + cycles < period) { AudioCycles += cycles; return 0; }
            ulong blocks = cycles / period;
            AudioCycles += cycles % period;
            blocks += AudioCycles / period;
            AudioCycles %= period;
            while (blocks != 0)
            {
                if (AudioAddress > RAM.SIZE_MAIN_RAM - 32)
                {
                    LastError = $"DSP audio DMA address 0x{AudioAddress:X8} is outside main RAM.";
                    return Gekko.Gekko.HardwareUnavailable;
                }

                if (Output != null)
                {
                    RAM.ResolveGpuWrites(AudioAddress, 32);
                    if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(AudioAddress, 32, false);
                    int index = (int)(AudioAddress >> 2);
                    bool measurePcm = SystemMetrics.Enabled;
                    int nonzero = 0;
                    for (int i = 0; i < 8; i++)
                    {
                        // Guest DMA order is right, left. The shared PX86 host
                        // endpoint consumes left, right in host numeric order.
                        uint stereo = RAM.MAIN_RAM[index + i];
                        if (measurePcm && stereo != 0) nonzero++;
                        short left = (short)stereo, right = (short)(stereo >> 16);
                        AI.MixMusic(ref left, ref right);
                        Output(left, right);
                    }
                    if (measurePcm)
                    {
                        SystemMetrics.DspAudioFrames += 8;
                        SystemMetrics.DspAudioNonzeroFrames += (ulong)nonzero;
                    }
                }
                blocks--;
                if (AudioBlocks != 0)
                {
                    AudioAddress = (AudioAddress + 32) & 0x03FFFFE0;
                    AudioBlocks--;
                }
                if (AudioBlocks == 0)
                {
                    // Live address/count configure the next buffer. They cannot
                    // redirect the buffer that is currently being consumed.
                    AudioAddress = RAM.HW_REGS[AUDIO_ADDRESS];
                    AudioBlocks = RAM.HW_REGS[AUDIO_CONTROL] & 0x7FFF;
                    RAM.HW_REGS[CONTROL] |= 8;
                    if ((RAM.HW_REGS[CONTROL] & 0x10) != 0)
                        PI.SetInterrupt(PI.IRQ.DSP);
                }
            }
            return 0;
        }
    }
}
