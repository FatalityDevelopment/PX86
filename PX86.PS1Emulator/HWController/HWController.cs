using PX86.PS1Emulator.Memory;
using PX86.PS1Emulator.GPU;
using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.HWController
{
    public sealed unsafe partial class HWController
    {
        public readonly Processor cpu;
        public readonly Timers timers;
        public readonly DMAC dmac;
        public readonly CDROM cdrom;
        public readonly GPU gpu;
        public readonly SIO sio;
        public readonly SPU spu;
        public readonly MDEC mdec;
        public const int Clock = 33868800;
        public string LastError = string.Empty;

        public HWController(Processor processor, PS1Vulkan renderer)
        {
            cpu = processor;
            gpu = new GPU(renderer);
            timers = new Timers(gpu);
            cdrom = new CDROM();
            sio = new SIO();
            spu = new SPU();
            spu.Init();
            mdec = new MDEC();
            dmac = new DMAC(processor, cdrom, gpu, spu, mdec);
        }

        public void Reset()
        {
            LastError = string.Empty;
            new Span<uint>(RAM.HW_REGS, (int)(RAM.SIZE_HW_REGS / 4)).Clear();
            new Span<uint>(RAM.CACHE_CONTROL, (RAM.SIZE_CACHE_CONTROL / 4)).Clear();
            new Span<uint>(RAM.SCRATCHPAD, (int)(RAM.SIZE_SCRATCHPAD / 4)).Clear();
            RAM.HW_REGS[0] = 0x1F000000;
            RAM.HW_REGS[1] = 0x1F802000;
            gpu.Reset();
            timers.Reset();
            dmac.Reset();
            cdrom.Reset();
            sio.Reset();
            spu.Reset();
            mdec.Reset();
        }

        public int SystemAdvance(long cycles)
        {
            bool metrics = SystemMetrics.Enabled;
            long phase = metrics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

            //------------------------------------------------------------------- GPU
            uint dmaBudget = (uint)cycles;
            int result = gpu.Advance(cycles, dmac, ref dmaBudget);
            if (result < 0)
            {
                LastError = gpu.LastError;
                return result;
            }
            if (metrics)
                phase = SystemMetrics.Mark(ref SystemMetrics.Gpu, -1, phase);

            //------------------------------------------------------------------- Timers
            result = timers.Advance(cycles);
            if (result < 0)
            {
                LastError = timers.LastError;
                return result;
            }
            if (metrics)
                phase = SystemMetrics.Mark(ref SystemMetrics.Timers, -1, phase);

            //------------------------------------------------------------------- CD-ROM
            result = cdrom.Advance(cycles);
            if (result < 0)
            {
                LastError = cdrom.LastError;
                return result;
            }
            if (metrics)
                phase = SystemMetrics.Mark(ref SystemMetrics.Cdrom, -1, phase);

            //------------------------------------------------------------------- SIO
            sio.Advance(cycles);

            if (metrics)
                phase = SystemMetrics.Mark(ref SystemMetrics.Sio, -1, phase);

            //------------------------------------------------------------------- SPU
            spu.Advance(cycles, cdrom);

            if (metrics)
                phase = SystemMetrics.Mark(ref SystemMetrics.Spu, -1, phase);

            //------------------------------------------------------------------- MDEC
            mdec.Advance(cycles);

            //------------------------------------------------------------------- DMA
            result = dmac.Advance(cycles, dmaBudget);
            if (result < 0)
            {
                LastError = dmac.LastError;
                return result;
            }
            if (metrics)
                SystemMetrics.Mark(ref SystemMetrics.Dma, -1, phase);

            return 0;
        }
    }
}
