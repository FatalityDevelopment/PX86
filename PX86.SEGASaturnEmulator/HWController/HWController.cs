using PX86.SEGASaturnEmulator.Memory;
using SH2Processor = PX86.SEGASaturnEmulator.SH2.SH2;
using M68000Processor = PX86.SEGASaturnEmulator.M68000.M68000;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class HWController
    {
        public readonly SH2Processor sh2Master;
        public readonly SH2Processor sh2Slave;
        public readonly M68000Processor m68000;

        public readonly SH2OnChip masterOnChip = new(false);
        public readonly SH2OnChip slaveOnChip = new(true);

        public readonly SCU scu = new();
        public readonly SMPC smpc;
        public readonly BackupRAM backupRAM = new();
        public readonly ExpansionRAM expansionRAM = new();

        public readonly VDP1 vdp1 = new();
        public readonly VDP2 vdp2 = new();
        public readonly DiscImage disc = new();
        public readonly CDBlock cdBlock;
        public readonly SCSP scsp;
        private long soundPhase;
        // Hardware profile selected when the firmware is loaded, not during CPU execution.
        public bool DevelopmentSwitchPort { get; internal set; }

        public HWController(SH2Processor sh2Master, SH2Processor sh2Slave, M68000Processor m68000)
        {
            this.sh2Master = sh2Master;
            this.sh2Slave = sh2Slave;
            this.m68000 = m68000;
            smpc = new SMPC(this);
            cdBlock = new CDBlock(disc, scu);
            scsp = new SCSP(scu, cdBlock);
            m68000.scsp = scsp;
            m68000.tlb.scsp = scsp;
            vdp2.scu = scu;
            vdp2.smpc = smpc;
            vdp2.vdp1 = vdp1;
            vdp1.scu = scu;
            sh2Master.tlb.hw = this;
            sh2Master.tlb.onChip = masterOnChip;
            sh2Slave.tlb.hw = this;
            sh2Slave.tlb.onChip = slaveOnChip;
        }

        // A sound advance a 68000 breakpoint stopped (soundResumeStep = 0: none): the clocks
        // left, the step it was in and the 68000 cycles of that step still to run.
        internal int soundResumeCycles, soundResumeStep;
        internal long soundResumeRun;

        public int AdvanceSound(int cycles)
        {
            uint clock = vdp2.Clock;
            bool resume = soundResumeStep != 0;
            if (resume) cycles = soundResumeCycles;
            while (cycles > 0)
            {
                int step;
                long soundCycles;
                if (resume)
                {
                    step = soundResumeStep;
                    soundCycles = soundResumeRun;
                    soundResumeStep = 0;
                    resume = false;
                }
                else
                {
                    step = Math.Min(cycles, scsp.CyclesUntilSample(clock));
                    soundPhase += (long)step * 11289600;
                    soundCycles = soundPhase / clock;
                    soundPhase %= clock;
                }
                if (smpc.SoundEnabled && soundCycles != 0)
                {
                    long result = m68000.RunX(soundCycles);
                    if (result == M68000Processor.BreakPointOperation)
                    {
                        soundResumeCycles = cycles;
                        soundResumeStep = step;
                        soundResumeRun = soundCycles - m68000.BreakpointClocks;
                        return (int)result;
                    }
                    if (result < 0) return (int)result;
                }
                int sampleResult = scsp.Advance(step, clock);
                if (sampleResult < 0) return sampleResult;
                cycles -= step;
            }
            return 0;
        }

        internal void ChangeClock(bool clock352)
        {
            // SMPC clock switching resets the video, system-control and sound
            // devices, not the CD block or the master's program/work RAM.
            vdp2.Clock352 = clock352;
            scu.Reset();
            scsp.Reset();
            soundPhase = 0;
            vdp1.Reset();
            vdp2.Reset(true);
            vdp2.Renderer?.Reset();
        }

        public int Reset(bool systemReset = false)
        {
            int result = sh2Master.tlb.TLB_Read(0, 32, out uint pc);
            if (result < 0) return result;
            result = sh2Master.tlb.TLB_Read(4, 32, out uint sp);
            if (result < 0) return result;

            expansionRAM.Reset(systemReset);
            new Span<byte>(RAM.LOW_RAM, RAM.SIZE_LOW_RAM).Clear();
            new Span<byte>(RAM.HIGH_RAM, RAM.SIZE_HIGH_RAM).Clear();
            new Span<byte>(RAM.SCSP_RAM, RAM.SIZE_SCSP_RAM).Clear();
            new Span<byte>(RAM.CD_BUFFER, RAM.SIZE_CD_BUFFER).Clear();
            new Span<byte>(RAM.SH2_MASTER_DATA_RAM, RAM.SIZE_SH2_DATA_RAM).Clear();
            new Span<byte>(RAM.SH2_SLAVE_DATA_RAM, RAM.SIZE_SH2_DATA_RAM).Clear();
            Array.Clear(RAM.M68000_REGISTERS);
            *m68000.runState = default;
            m68000.BusBusyClocks = 0;
            *m68000.SR = 0x2700;

            scu.Reset();
            cdBlock.Reset();
            scsp.Reset();
            soundPhase = 0;
            smpc.Reset(systemReset);
            vdp1.Reset();
            if (!systemReset) vdp2.Clock352 = false;
            vdp2.Reset(systemReset);
            sh2Master.Reset(pc, sp);
            sh2Slave.Reset(0, 0);
            sh2Slave.runState->Sleeping = true;
            vdp2.Renderer?.Reset();
            return 0;
        }
    }
}
