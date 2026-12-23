using System.IO;
using PX86.SEGAGenesisEmulator.Memory;
using M68000Processor = PX86.SEGAGenesisEmulator.M68000.M68000;
using Z80Processor = PX86.SEGAGenesisEmulator.Z80.Z80;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed unsafe partial class HWController : IDisposable
    {
        public readonly Cartridge cartridge = new();
        public readonly Controller controller = new();
        public readonly CPUIO cpuio = new();
        public readonly VDP vdp = new();
        public readonly SN76489 psg = new();
        public readonly YM2612 ym2612 = new();
        public Action<short, short>? AudioOutput;
        public const int AudioRate = 48000;
        private long audioRemainder;
        private int audioSynchronizedCount;
        public readonly M68000Processor m68000;
        public readonly Z80Processor z80;
        public string LastError = string.Empty;

        public HWController(M68000Processor m68000, Z80Processor z80)
        {
            this.m68000 = m68000;
            this.z80 = z80;
            m68000.Init();
            z80.Init();
            m68000.vdp = vdp;
            vdp.tlb = m68000.tlb;
            z80.vdp = vdp;
            z80.cpuio = cpuio;
            m68000.tlb.Init(m68000, z80, z80.tlb, cartridge, cpuio, controller, vdp, psg, ym2612, this);
            z80.tlb.Init(m68000, z80, m68000.tlb, cartridge, cpuio, controller, vdp, psg, ym2612, this);
            m68000.cartridge = cartridge;
        }

        public int LoadROM(Stream stream, string romDataDirectory)
        {
            int result = cartridge.LoadROM(stream, romDataDirectory);
            if (result < 0)
            {
                LastError = cartridge.Error;
                return result;
            }
            m68000.tlb.InitializeCartridge();
            return 0;
        }

        public int Reset()
        {
            LastError = string.Empty;
            new Span<byte>(RAM.MainRAM, RAM.SIZE_MAIN_RAM).Clear();
            new Span<byte>(RAM.Z80_RAM, RAM.SIZE_Z80_RAM).Clear();
            cpuio.Reset(cartridge.PAL, cartridge.Overseas);
            cartridge.Reset();
            controller.Reset();
            vdp.Reset(cartridge.PAL);
            psg.Reset();
            ym2612.Reset();
            audioRemainder = 0;
            audioSynchronizedCount = 0;
            if (cartridge.ROMSize == 0)
            {
                LastError = "Genesis cartridge is not loaded.";
                return -2;
            }
            z80.Reset();
            z80.synchronizedCount = 0;
            cpuio.ResetPending = false;
            return m68000.Reset();
        }

        public int SystemAdvance(int masterCycles)
        {
            Debugger.MemoryWatches.Cpu = -1;
            if (cpuio.ResetPending)
            {
                // The guest's Z80 reset leaves the breakpoint cache (and the watches) set.
                int breakpoints = z80.BreakpointCount;
                z80.Reset();
                z80.BreakpointCount = breakpoints;
                ym2612.Reset();
                cpuio.ResetPending = false;
            }
            controller.Advance(masterCycles);
            int result = vdp.Synchronize(masterCycles);
            if (result < 0)
            {
                LastError = "Genesis VDP DMA source access failed.";
                return result;
            }
            vdp.NextEvent -= vdp.SynchronizedCount;
            vdp.SynchronizedCount = 0;
            SynchronizeAudio(masterCycles);
            audioSynchronizedCount = 0;
            return 0;
        }

        internal void SynchronizeAudio(int masterCycles)
        {
            int remaining = masterCycles - audioSynchronizedCount;
            if (remaining <= 0)
                return;

            audioSynchronizedCount = masterCycles;
            // Advance both sound devices between successive PCM sample boundaries.
            while (remaining > 0)
            {
                int clocks = (int)((cpuio.MasterClock - audioRemainder + AudioRate - 1) / AudioRate);
                clocks = Math.Min(clocks, remaining);
                psg.Advance(clocks);
                ym2612.Advance(clocks);
                remaining -= clocks;
                audioRemainder += (long)clocks * AudioRate;
                if (audioRemainder >= cpuio.MasterClock)
                {
                    audioRemainder -= cpuio.MasterClock;
                    int sample = psg.Sample();
                    AudioOutput?.Invoke((short)Math.Clamp(ym2612.Left + sample, short.MinValue, short.MaxValue),
                        (short)Math.Clamp(ym2612.Right + sample, short.MinValue, short.MaxValue));
                }
            }
        }

        public void Dispose()
        {
            cartridge.Dispose();
        }
    }
}
