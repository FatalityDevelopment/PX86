using PX86;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.HWController.X86;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController
{
    public partial class HWController
    {
        public static HWController instance;

        internal Dmac dmac;
        internal Sif sif;
        internal Spr spr;
        internal Sio sio;
        internal Sio2 sio2;
        internal Dev9 dev9;
        internal Intc intc;
        internal IOP_Intc iopintc;
        internal EETimers eeTimers;
        internal IOPTimers iopTimers;
        internal Dmac_IOP dmac_iop;
        internal Cdvd cdvd;
        internal SPU2 spu2;
        internal Dram dram;
        internal Vif vif;
        internal Gif gif;
        internal IPU ipu;
        internal HardwareEventScheduler events;

        internal FileIO FILEIO { get; private set; }

        public PX86.PS2Emulator.EE.EE ee;
        public PX86.PS2Emulator.IOP.IOP iop;

        public HWController(ref PX86.PS2Emulator.EE.EE Ee, ref PX86.PS2Emulator.IOP.IOP Iop)
        {

            instance = this;
            CycleClock.Start();

            ee = Ee;
            iop = Iop;

            // Event queue must exist before any hardware module can schedule delayed work.
            // Some DMA/IPU/CDVD paths can arm callbacks during module construction or
            // immediately after partial hardware initialization, so do not leave this
            // until the end of the constructor.
            events = new HardwareEventScheduler();

            dmac = new Dmac(this);
            spr = new Spr(this);
            sif = new Sif(this);
            sio = new Sio(this);
            sio2 = new Sio2(this);
            dev9 = new Dev9(this);
            intc = new Intc(this);
            iopintc = new IOP_Intc(this);
            eeTimers = new EETimers(this);
            iopTimers = new IOPTimers(this);
            dmac_iop = new Dmac_IOP(this);
            // CDVD NVRAM initialization reads rom0:ROMVER through FILEIO.
            // Construct FILEIO before CDVD so the drive can select the correct NVM layout
            // and apply a loaded RAM.NVM image instead of silently staying on constructor defaults.
            FILEIO = new FileIO();
            cdvd = new Cdvd(this);
            spu2 = new SPU2(this);
            dram = new Dram(this);
            vif = new Vif(this);
            gif = new Gif(this);
            ipu = new IPU(this);
            Ohci.Initialize();
        }

        public void Reset()
        {
            // Reset is a cold-boot boundary. The EE/IOP runners must already be
            // stopped; none of the native device callbacks may still be executing.

            // VIF owns both VUs, including the optional VU1 worker. Stop the worker
            // and invalidate its programs before resetting their DMA/GIF endpoints.
            vif.Reset();
            gif.Reset();

            // Card writes are persistent. Finish them before removing the old
            // event callbacks that would otherwise flush them on a later tick.
            sio2.FlushDirectoryWritesForStateLoad();
            events.Clear();

            // Clear guest-writable volatile memory in place. BIOS, expansion kernel,
            // NVM, attached disks, memory-card backing and JIT memory addresses stay.
            PX86.PS2Emulator.Memory.PageRelease.Clear(RAM.EE);
            PX86.PS2Emulator.Memory.PageRelease.Clear(RAM.IOP);
            PX86.PS2Emulator.Memory.PageRelease.Clear(RAM.EE_EXPANSION_RAM);
            Array.Clear(RAM.EE_SCRATCHPAD);
            Array.Clear(RAM.IOP_SCRATCHPAD);
            PX86.PS2Emulator.Memory.PageRelease.Clear(RAM.IOP_KSEG3);
            PX86.PS2Emulator.Memory.PageRelease.Clear(RAM.IOP_ISC);
            PX86.PS2Emulator.Memory.PageRelease.Clear(RAM.PS1_EXPANSION);
            Array.Clear(RAM.HW_REGS);
            Array.Clear(RAM.IOP_HW_REGS);
            Array.Clear(RAM.IOP_SIF);
            Array.Clear(RAM.GS_REGS);
            Array.Clear(RAM.DEV9);
            Array.Clear(RAM.CONFIG_REGS);
            PX86.PS2Emulator.Memory.PageRelease.Clear(RAM.KSEG3);
            Array.Clear(RAM._0BC1);

            // Restore module latches/default registers in constructor order.
            // DMA handlers and all pinned/native allocations remain installed.
            dmac.Reset();
            spr.Reset();
            sif.Reset();
            sio.Reset();
            sio2.Reset();
            dev9.Reset();
            intc.Reset();
            iopintc.Reset();
            eeTimers.Reset();
            iopTimers.Reset();
            dmac_iop.Reset();
            cdvd.Reset();
            spu2.Reset();
            dram.Reset();
            ipu.ColdReset();
            Ohci.Reset();

            iopRemainderCycles = 0;
            CycleClock.Reset();
        }

        private uint iopRemainderCycles = 0;

        public unsafe void SystemAdvance(uint eeCycles, uint iopCycles, uint eeBudget, uint iopBudget, uint spu2Cycles, uint cdvdRtcCycles)
        {
            // The EE chain has returned: no compiled EE block is running or on the stack, so
            // the places its recompiles parked become free.
            JITx86.JITx86ExecutableMemory.RecycleParkedEeBlocks();

            // VIF's view of the pass: see Vif.InScheduler. Restored at the bottom.
            bool outerScheduler = Vif.InScheduler;
            Vif.SchedulerSliceStart = unchecked(ee.CPr[9] - eeCycles);
            Vif.InScheduler = true;

            // Native VU sync diagnostics are recorded entirely by emitted code. Drain them
            // only after control has returned to the managed scheduler; the VU hot path
            // never calls a print/helper.
            if (PX86.PS2Emulator.VU.VU1.VU1.NativeSyncTraceEnabled)
                PX86.PS2Emulator.VU.VU1.VU1.instance?.DrainNativeSyncTrace();

            // Retire the previous event epoch before devices can schedule work in this one.
            AdvanceEvents();

            // Host networking is polled synchronously with the emulator only while
            // the host backend is actually connected. No DEV9/network presence/helper
            // chain belongs in this per-loop path.
            if (dev9.networkConnected)
                dev9.CheckNetworkQueue();

            // Ungated: the timers take the current COUNT even when none is counting, so a
            // timer a write starts later in the slice counts only from that write.
            eeTimers.Advance();

            iopTimers.Advance();

            if (dmac.HasPumpWork)
                dmac.Advance();

            if (dmac_iop.HasPumpWork)
                dmac_iop.Advance();

            // GIF is an independently-running consumer.  In particular an XGKICK
            // transfer may remain active after VU1 has reached E/T/D and stopped when
            // PATH1 hit the 16-qword admission window.  AdvanceQueuedPaths drains the
            // existing GIF work first, then PumpDetachedXgkick publishes one further
            // admission-sized batch.  Without a regular GIF cadence that detached
            // transfer has no caller once VU1 is no longer executing and can deadlock
            // a later VIF MSCAL waiting for the previous VU/GIF transaction to retire.
            gif.AdvanceQueuedPaths(eeCycles);

            
            uint totalIopCycles = iopCycles + iopRemainderCycles;
            uint cdvdTicks = totalIopCycles / 1125;
            iopRemainderCycles = totalIopCycles % 1125;
            
            cdvd.AdvanceRtcCrystalTicks(cdvdRtcCycles); //cdvdTicks);

            Vif.InScheduler = outerScheduler;
        }

        public void EETick()
        {
            AdvanceEvents();
            cdvd.Advance(1);

            eeTimers.Tick();
            dmac.Advance();
            iopTimers.AdvanceSynchronized(1);
        }

        public void IOPTick()
        {
            IOPTick(1);
        }

        public void IOPTick(uint cycles)
        {
            // Legacy direct IOP-domain advance. The caller's cycle count is already
            // in the PS2 IOP clock domain.
            dmac_iop.Advance();
            sio2.Advance(cycles);
            spu2.Advance((int)Math.Min(cycles, int.MaxValue));
        }
        public void AdvanceEvents()
        {
            HardwareEventScheduler scheduler = events;
            if (scheduler == null)
            {
                scheduler = new HardwareEventScheduler();
                events = scheduler;
            }

            if (scheduler.PendingCount != 0)
                scheduler.Advance();
        }


        internal void ScheduleEvent(uint delayTicks, Action callback)
        {
            if (callback == null)
                return;

            HardwareEventScheduler scheduler = events;
            if (scheduler == null)
            {
                scheduler = new HardwareEventScheduler();
                events = scheduler;
            }

            scheduler.Schedule(delayTicks, callback);
        }

        internal void ScheduleEvent(uint delayTicks, Action<ulong> callback, ulong state)
        {
            if (callback == null)
                return;

            HardwareEventScheduler scheduler = events;
            if (scheduler == null)
            {
                scheduler = new HardwareEventScheduler();
                events = scheduler;
            }

            scheduler.Schedule(delayTicks, callback, state);
        }

        //========================================================================== Subsystems
        internal abstract class HWModule
        {
            protected readonly HWController hw;

            protected HWModule(HWController HW)
            {
                this.hw = HW;
            }

        }
    }
}
