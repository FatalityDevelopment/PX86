using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Dmac_IOP
    {
        // Central IOP DMA timing controls. 0 = same-call completion; N = N SystemAdvance ticks.
        public const ulong TICK_BANDWIDTH_BYTES = 33554432ul;//1024ul;
        public const int DEFAULT_SCHEDULED_DELAY = 0;
        public const uint NEXT_REQUEST_START_DELAY_TICKS = 0u;
        public const int SPU2_CORE0_COMPLETION_DELAY_TICKS = 0;
        public const int SPU2_CORE1_COMPLETION_DELAY_TICKS = 0;
        public const int SIF0_COMPLETION_DELAY_TICKS = 1;
        public const int SIF1_COMPLETION_DELAY_TICKS = 1;
        public const int SIO2_TX_MIN_COMPLETION_DELAY_TICKS = 1;
        public const int SIO2_RX_MIN_COMPLETION_DELAY_TICKS = 1;
        public const uint SIO2_TX_WORDS_PER_COMPLETION_TICK = 4096u;
        public const uint SIO2_RX_WORDS_PER_COMPLETION_TICK = 1024u;
        public const uint CDVD_DATA_READY_DELAY_TICKS = 0u;
        public const uint CDVD_ABORT_COMPLETION_DELAY_TICKS = 1u;
        private readonly HWController hw;
        public static Dmac_IOP instance;


        private static uint activePumpMask { get => S->ActivePumpMask; set => S->ActivePumpMask = value; }
        private static uint pendingStartMask { get => S->PendingStartMask; set => S->PendingStartMask = value; }
        private static ulong nextSequence { get => S->NextSequence; set => S->NextSequence = value; }
        private static readonly Ints<ulong> dmaByteCredit = new Ints<ulong>(S->ByteCredit);
        private static readonly ByteFlags completeInstant = new ByteFlags(S->CompleteInstant);
        private static readonly Ints<int> completeDelay = new Ints<int>(S->CompleteDelay);

        private static bool cdvdDmaActive { get => S->CdvdDmaActive != 0; set => S->CdvdDmaActive = value ? 1 : 0; }
        private static uint cdvdDmaMadr { get => S->CdvdDmaMadr; set => S->CdvdDmaMadr = value; }

        public const uint CHCR_START = 0x01000000u;

        public const uint DPCR = 0x0F0;
        public const uint DICR = 0x0F4;
        public const uint DPCR2 = 0x570;
        public const uint DICR2 = 0x574;
        public const uint DMACEN = 0x578;
        public const uint DMACINTEN = 0x57C;

        public const uint DMA_ICR = 0x0F4;
        public const uint DMA_ICR2 = 0x574;

        private static uint dmacEnable { get => S->DmacEnable; set => S->DmacEnable = value; }
        private static uint dmacInten { get => S->DmacInten; set => S->DmacInten = value; }
        private static readonly ByteFlags dmaActive = new ByteFlags(S->DmaActive);
        private static readonly Ints<uint> dmaGeneration = new Ints<uint>(S->DmaGeneration);

        public Dmac_IOP(HWController HW)
        {
            hw = HW;
            instance = this;
            atomicResumeEvent = AtomicResumeEvent;

            for (int i = 0; i < completeInstant.Length; i++)
            {
                completeInstant[i] = true;
                completeDelay[i] = DEFAULT_SCHEDULED_DELAY;
            }

            // Cross-domain / device DMA completions default to scheduled visibility.
            // Tune these at runtime with SetCompletionMode(channel, instant, delay).
            SetCompletionMode(4, instant: false, delay: SPU2_CORE0_COMPLETION_DELAY_TICKS);   // SPU2 core0
            SetCompletionMode(7, instant: false, delay: SPU2_CORE1_COMPLETION_DELAY_TICKS);   // SPU2 core1
            SetCompletionMode(9, instant: false, delay: SIF0_COMPLETION_DELAY_TICKS);   // SIF0 IOP side
            SetCompletionMode(10, instant: false, delay: SIF1_COMPLETION_DELAY_TICKS);  // SIF1 IOP side
            SetCompletionMode(11, instant: false, delay: SIO2_TX_MIN_COMPLETION_DELAY_TICKS);  // SIO2 TX
            SetCompletionMode(12, instant: false, delay: SIO2_RX_MIN_COMPLETION_DELAY_TICKS);  // SIO2 RX

            for (int i = 0; i < dmaActive.Length; i++)
            {
                dmaActive[i] = false;
                dmaGeneration[i] = 0;
            }
            dmacEnable = 1u;
            dmacInten = 1u;

            RAM.IOP_HW_REGS[DMACEN >> 2] = dmacEnable;
            RAM.IOP_HW_REGS[DMACINTEN >> 2] = dmacInten;

            RegisterDefaultChannelHandlers();
            IopDmacNative.Build(hw.iop);
            // The native event kinds, named in save states by the managed callbacks.
            HardwareEventScheduler.RegisterNativeAlias(IopDmacNative.CompleteEventKind, CompleteScheduledEvent);
            HardwareEventScheduler.RegisterNativeAlias(IopDmacNative.AtomicResumeEventKind, atomicResumeEvent);
            // SIF sits between the two DMACs: its native handshakes and channel handlers.
            SifNative.Build();
        }

        public void Reset()
        {
            ClearRequestsForStateLoad();
            activePumpMask = 0;
            pendingStartMask = 0;
            nextSequence = 0;
            cdvdDmaActive = false;
            cdvdDmaMadr = 0;

            dmaActive.Clear();
            dmaGeneration.Clear();
            dmaByteCredit.Clear();
            atomicResumeScheduled.Clear();

            for (int i = 0; i < completeInstant.Length; i++)
            {
                completeInstant[i] = true;
                completeDelay[i] = DEFAULT_SCHEDULED_DELAY;
            }

            SetCompletionMode(4, instant: false, delay: SPU2_CORE0_COMPLETION_DELAY_TICKS);
            SetCompletionMode(7, instant: false, delay: SPU2_CORE1_COMPLETION_DELAY_TICKS);
            SetCompletionMode(9, instant: false, delay: SIF0_COMPLETION_DELAY_TICKS);
            SetCompletionMode(10, instant: false, delay: SIF1_COMPLETION_DELAY_TICKS);
            SetCompletionMode(11, instant: false, delay: SIO2_TX_MIN_COMPLETION_DELAY_TICKS);
            SetCompletionMode(12, instant: false, delay: SIO2_RX_MIN_COMPLETION_DELAY_TICKS);

            dmacEnable = 1u;
            dmacInten = 1u;
            RAM.IOP_HW_REGS[DMACEN >> 2] = dmacEnable;
            RAM.IOP_HW_REGS[DMACINTEN >> 2] = dmacInten;
        }

        // Default mode/handler wiring for the 13 IOP DMAC channels, matching real
        // hardware behavior for each device. This is the ONLY place that assigns a
        // channel's mode -- SetChannelMode/SetHandler are public/internal precisely
        // so any channel can be freely reassigned here or from anywhere else at
        // runtime.
    }
}
