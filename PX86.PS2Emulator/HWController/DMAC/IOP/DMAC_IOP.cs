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
        private static readonly Action<object> CompleteAtomicRequestCallback = CompleteAtomicRequestEvent;
        private static readonly Action<int> TryStartNextRequestCallback = TryStartNextRequestEvent;

        private static void CompleteAtomicRequestEvent(object state)
        {
            Dmac_IOP d = instance;
            DmaRequest request = state as DmaRequest;
            if (d == null || request == null)
                return;

            int channel = request.Channel;
            if (d.activeRequests[channel] != request)
                return;

            d.CompleteActiveRequest(request);
            d.StartNextRequestAfterCompletion(channel);
        }

        private static void TryStartNextRequestEvent(int channel)
        {
            instance?.TryStartNextRequest(channel);
        }


        internal sealed class DmaRequest
        {
            public ulong Sequence;
            public int Channel;
            public uint Madr;
            public uint Bcr;
            public uint Chcr;
            public uint Tadr;
            public bool Started;
            public bool ForceCompleteOnly;
            public bool CompletionScheduled;
            public bool DeviceArmed;
            public ulong RemainingBytes;
        }

        private readonly Queue<DmaRequest>[] pending = CreateQueues(13);
        private readonly DmaRequest[] activeRequests = new DmaRequest[13];
        private readonly Stack<DmaRequest> requestPool = new Stack<DmaRequest>(13 * 4);
        private uint activePumpMask;
        private uint pendingStartMask;
        private readonly ulong[] dmaByteCredit = new ulong[13];
        private ulong nextSequence;
        private readonly bool[] completeInstant = new bool[13];
        private readonly int[] completeDelay = new int[13];



        private bool cdvdDmaActive;
        private uint cdvdDmaMadr;

        public const uint CHCR_START = 0x01000000u;

        public const uint DPCR = 0x0F0;
        public const uint DICR = 0x0F4;
        public const uint DPCR2 = 0x570;
        public const uint DICR2 = 0x574;
        public const uint DMACEN = 0x578;
        public const uint DMACINTEN = 0x57C;

        public const uint DMA_ICR = 0x0F4;
        public const uint DMA_ICR2 = 0x574;

        private static uint dmacEnable = 0x00000001u;
        private static uint dmacInten = 0x00000001u;
        private readonly bool[] dmaActive = new bool[13];
        private readonly uint[] dmaGeneration = new uint[13];

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private DmaRequest RentRequest()
        {
            return requestPool.Count != 0 ? requestPool.Pop() : new DmaRequest();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void ReturnRequest(DmaRequest request)
        {
            if (request == null)
                return;
            request.Sequence = 0;
            request.Channel = 0;
            request.Madr = 0;
            request.Bcr = 0;
            request.Chcr = 0;
            request.Tadr = 0;
            request.Started = false;
            request.ForceCompleteOnly = false;
            request.CompletionScheduled = false;
            request.DeviceArmed = false;
            request.RemainingBytes = 0;
            requestPool.Push(request);
        }

        private static Queue<DmaRequest>[] CreateQueues(int count)
        {
            Queue<DmaRequest>[] queues = new Queue<DmaRequest>[count];

            for (int i = 0; i < queues.Length; i++)
                queues[i] = new Queue<DmaRequest>(4);

            return queues;
        }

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

            // Avoid first-use GC pressure when several channels arm together.
            for (int i = 0; i < 52; i++)
                requestPool.Push(new DmaRequest());

            RAM.IOP_HW_REGS[DMACEN >> 2] = dmacEnable;
            RAM.IOP_HW_REGS[DMACINTEN >> 2] = dmacInten;

            RegisterDefaultChannelHandlers();
        }

        public void Reset()
        {
            ClearRequestsForStateLoad();
            activePumpMask = 0;
            pendingStartMask = 0;
            nextSequence = 0;
            cdvdDmaActive = false;
            cdvdDmaMadr = 0;

            Array.Clear(dmaActive);
            Array.Clear(dmaGeneration);
            Array.Clear(dmaByteCredit);
            Array.Clear(atomicResumeScheduled);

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
