using PX86.SEGADreamcastEmulator.Memory;
using SH4Processor = PX86.SEGADreamcastEmulator.SH4.SH4;
using ARM7Processor = PX86.SEGADreamcastEmulator.ARM7.ARM7;

namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class HWController
    {
        public readonly SH4Processor sh4;
        public readonly ARM7Processor arm7;

        public static HWController instance = null!;

        public readonly HardwareEventScheduler events;

        public readonly Ccn ccn;
        public readonly Ubc ubc;
        public readonly Bsc bsc;
        public readonly Cpg cpg;
        public readonly Dmac dmac;
        public readonly Intc intc;
        public readonly Rtc rtc;
        public readonly Serial serial;
        public readonly SH4Timers timers;
        public readonly Holly holly;
        public readonly PVR.PVR pvr;
        public readonly Maple maple;
        public readonly GDROM gdrom;
        public readonly AICA aica;
        public readonly Flash flash;
        public readonly Modem modem;
        public readonly DiscImage disc = new();

        public string Error { get; private set; } = string.Empty;
        private bool failed;
        // The system reset itself (SB_SFRES) during the last slice; cleared by whoever acts on it.
        public bool Restarted;

        public HWController(SH4Processor sh4, ARM7Processor arm7)
        {
            instance = this;
            this.sh4 = sh4;
            this.arm7 = arm7;
            // The event queue exists before any module can schedule work.
            events = new HardwareEventScheduler();
            ccn = new Ccn(this);
            ubc = new Ubc(this);
            bsc = new Bsc(this);
            cpg = new Cpg(this);
            dmac = new Dmac(this);
            intc = new Intc(this);
            rtc = new Rtc(this);
            serial = new Serial(this);
            timers = new SH4Timers(this);
            holly = new Holly(this);
            pvr = new PVR.PVR(this);
            maple = new Maple(this);
            gdrom = new GDROM(this, disc);
            aica = new AICA(this);
            flash = new Flash(this);
            modem = new Modem(this);
            sh4.tlb.hw = this;
            arm7.tlb.hw = this;
        }

        // Device-side failure: stops the CPU slice and the run loop.
        public int Fail(string message)
        {
            if (!failed) Error = message;
            failed = true;
            return SH4Processor.HardwareUnavailable;
        }

        public void Reset()
        {
            Error = string.Empty;
            failed = false;
            Restarted = false;
            RAM.Bytes(RAM.MAIN_RAM).Clear();
            RAM.Bytes(RAM.AICA_RAM).Clear();
            SoftReset();
        }

        // Power-on / SB_SFRES reset of the processors and devices; memory keeps its contents.
        private void SoftReset()
        {
            events.Clear();
            sh4.Reset();
            arm7.Reset();
            ResetOnChip();
            holly.Reset();
            pvr.Reset();
            maple.Reset();
            gdrom.Reset();
            aica.Reset();
            flash.Reset();
            Debugger.Debugger.ReapplyBreakpoints();
        }

        // The SH4's own modules.
        internal void ResetOnChip()
        {
            ccn.Reset();
            ubc.Reset();
            bsc.Reset();
            dmac.Reset();
            cpg.Reset();
            rtc.Reset();
            intc.Reset();
            timers.Reset();
            serial.Reset();
        }

        // Device time for the SH4 clocks of the slice that just ran.
        public int SystemAdvance(long cycles)
        {
            // The SH4 chain has returned: no compiled block is running, so the places its
            // recompiles parked become free.
            SH4.JITx86.JITx86ExecutableMemory.RecycleParkedSH4Blocks();
            if (holly.resetRequested)
            {
                holly.resetRequested = false;
                SoftReset();
                Restarted = true;
                return 0;
            }
            events.Advance(sh4.runState->Cycle);
            return failed ? SH4Processor.HardwareUnavailable : 0;
        }
    }
}
