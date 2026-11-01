using PX86;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.HWController.Mpeg2;
using PX86.PS2Emulator.Memory;
using System;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    public sealed unsafe partial class IPU
    {
        // Debug only: print DMA3 destinations and all written values (both backends).

        public static IPU instance;

        // Runtime backend selector. This is host/backend state stored in the canonical
        // blittable IPUState tail, not a second managed copy. Both execution paths operate
        // on the same state allocation.
        public bool RunX86Mode
        {
            get => state != null && state->RunX86Mode != 0;
            private set => state->RunX86Mode = value ? (byte)1 : (byte)0;
        }

        public const uint CMD = Registers.CMD;
        public const uint CTRL = Registers.CTRL;
        public const uint BP = Registers.BP;
        public const uint TOP = Registers.TOP;
        public const uint FIFO_OUT = 0x7000;
        public const uint FIFO_IN = 0x7010;

        private const uint DMA3_FROM_IPU_BASE = 0xB000;
        private const uint DMA4_TO_IPU_BASE = 0xB400;

        // EE DMA scratchpad addressing: MADR bit 31 = SPR (transfer to/from the 16 KB EE
        // scratchpad), low 14 bits = scratchpad offset. Matches DMAC's DmaSprBit/DmaScratchMask.
        private const uint SprDmaBit = 0x80000000u;
        private const uint ScratchpadMask = 0x00003FFFu;

        internal readonly IPUState* state;
        internal readonly Registers registers;

        private readonly FIFO inputFifo;
        private readonly FIFO outputFifo;

        // Single MSB-first cursor over the input FIFO bitstream. All decode-side bit
        // consumption (VDEC/FDEC/SETIQ/SETVQ/BDEC/IDEC) flows through this so BP/TOP and
        // the qword draining stay consistent.
        private readonly Mpeg2BitReader bitReader;
        private readonly Mpeg2Decoder decoder;

        private Span<uint> vq => new Span<uint>(state->VqClut, 16);
        private Span<byte> quantMatrix => new Span<byte>(state->QuantMatrix, 64);

        // FIFO-underflow stall state: when FDEC/VDEC can't get their bits, the command is
        // held pending (IPU reports BUSY) and replayed when the EE feeds more bitstream.
        private uint pendingCommand { get => state->PendingCommand; set => state->PendingCommand = value; }
        private bool commandPending { get => state->CommandPending != 0; set => state->CommandPending = value ? (byte)1 : (byte)0; }
        // Reuses the existing serialized byte at IPUState.PendingNeedsFbAdvance. The old
        // FB-advance latch is no longer used; this byte now records that an IDEC/BDEC
        // command has been accepted but must not begin until the next HW scheduler tick.
        // Keeping the existing field preserves the canonical IPUState/native ABI layout.
        private bool deferredDecodeStart { get => state->PendingNeedsFbAdvance != 0; set => state->PendingNeedsFbAdvance = value ? (byte)1 : (byte)0; }
        private bool commandStalled { get => state->CommandStalled != 0; set => state->CommandStalled = value ? (byte)1 : (byte)0; }
        private uint lastCmdOp { get => state->LastCmdOp; set => state->LastCmdOp = value; }   // op of the most recent IPU_CMD write; gates ReadCmdDynamic (FDEC/VDEC latch, others peek)

        private bool inputDataRequested { get => state->InputDataRequested != 0; set => state->InputDataRequested = value ? (byte)1 : (byte)0; }

        private bool fbConsumed { get => state->FbConsumed != 0; set => state->FbConsumed = value ? (byte)1 : (byte)0; }

        // True while an IDEC/BDEC is held off because the fromIPU side isn't ready to take
        // output yet (see IsFromIpuDmaReadyForOutput). Only a command that has not begun
        // decoding is gated: once it is mid-macroblock with staged output, the gate must not
        // re-apply or the command could never drain through a partly-full FIFO.
        private bool decodeGatedOnOutput { get => state->DecodeGatedOnOutput != 0; set => state->DecodeGatedOnOutput = value ? (byte)1 : (byte)0; }

        // Re-entrancy latch for the synchronous resume. Every feed and drain runs the core
        // directly; while the core is running, its own output pushes wake DMA3 inline, DMA3
        // drains and calls back in here. The latch turns that nested call into "run one more
        // pass when the outer one returns" instead of a decode nested inside a decode.
        private bool inResume
        {
            get => state->InResume != 0;
            set => state->InResume = value ? (byte)1 : (byte)0;
        }

        private bool resumeRequested
        {
            get => state->ResumeRequested != 0;
            set => state->ResumeRequested = value ? (byte)1 : (byte)0;
        }

        // BDEC has two distinct phases in this implementation: the macroblock decode/output
        // phase, then the source-visible end-of-slice/start-code probe.  If the finish probe
        // needs more input, only that finish probe may be retried. Re-entering decoder.Bdec()
        // would decode/emit the same macroblock a second time and can wedge DMA3 after frame 0.
        private bool bdecFinishPending { get => state->BdecFinishPending != 0; set => state->BdecFinishPending = value ? (byte)1 : (byte)0; }
        private bool decodeTopPending { get => state->DecodeTopPending != 0; set => state->DecodeTopPending = value ? (byte)1 : (byte)0; }

        private bool vdecTopPending { get => state->VdecTopPending != 0; set => state->VdecTopPending = value ? (byte)1 : (byte)0; }
        private uint vdecPendingResult { get => state->VdecPendingResult; set => state->VdecPendingResult = value; }


        private readonly HWController hw;
        private readonly Action resumeDeferredDecodeStart;

        public IPU(HWController HW)
        {
            hw = HW;
            resumeDeferredDecodeStart = ResumeDeferredDecodeStart;

            nuint stateBytes = (nuint)sizeof(IPUState);
            nuint alignedStateBytes = (stateBytes + 63u) & ~63u;
            void* stateMem = NativeMemory.AlignedAlloc(alignedStateBytes, 64);
            if (stateMem == null)
                throw new OutOfMemoryException("Unable to allocate canonical IPU state.");
            state = (IPUState*)stateMem;
            new Span<byte>(state, sizeof(IPUState)).Clear();
            state->LastCmdOp = 0xFFu;

            // Build the native backend from C# x64 emitters. Each subsystem contributes its
            // own native sections into one linked module; no precompiled image/blob or C/C++
            // runtime is involved.
            IPUx86BuildContext x86 = IPUx86_Builder.Init(this);
            IPUx86_MMIOBuilder.Init(x86);
            BitReaderx86_Builder.Init(x86);
            MPEG2x86_Builder.Init(x86);
            CSCx86_Builder.Init(x86);
            DMAx86_Builder.Init(x86);
            IDCTx86_Builder.Init(x86);
            IPUX86Entrypoints x86Entries = IPUx86_Builder.Finish(this, x86);

            // Publish immutable raw addresses exactly once. The EE JIT caches/embeds these
            // values; it never calls a C# property or HW dispatcher to obtain them while
            // executing recompiled EE code.
            x86State = (nint)state;
            x86Read = x86Entries.Read32;
            x86Read64 = x86Entries.Read64;
            x86Read128 = x86Entries.Read128;
            x86Write = x86Entries.Write32;
            x86Write64 = x86Entries.Write64;
            x86Write128 = x86Entries.Write128;
            x86DmaTo = x86Entries.DmaTo;
            x86DmaFrom = x86Entries.DmaFrom;
            x86EventFlags = (nint)((byte*)state + IPUState.EventFlagsOffset);

            // Input FIFO is 8 qwords, matching real HW — so CTRL.IFC (which the game polls to
            // pace DMA4 feeding) is the value silicon reports, and DMA4 doesn't over-read the
            // stream ahead into an oversized buffer. All decode commands are input-re-entrant:
            // FDEC/VDEC and now BDEC checkpoint the bit cursor and stall on FIFO underflow,
            // resuming when the scheduled toIPU DMA feeds more. Do NOT enlarge.
            inputFifo = new FIFO(state, input: true);
            // Output FIFO is 8 qwords, matching real HW (so CTRL.OFC, which the game polls, is
            // the value silicon would report). The decoder produces a whole macroblock into a
            // staging buffer then trickles it here under back-pressure: when these 8 slots fill,
            // BDEC/IDEC/CSC stays BUSY and resumes as the fromIPU DMA drains. This works now
            // that the decode worker is event-SCHEDULED — the EE busy-polls while the scheduler
            // interleaves the worker and the DMA, so there's no synchronous deadlock.
            outputFifo = new FIFO(state, input: false);
            outputFifo.OnPush = Dmac.KickIpuFrom;
            inputFifo.OnLowWater = OnInputLowWater;
            bitReader = new Mpeg2BitReader(state, inputFifo.TryPop128);
            registers = new Registers(state);
            decoder = new Mpeg2Decoder(state, bitReader, registers, PushOutputQword);
            Reset(false);

            // The EE JIT may use x86State/x86Read/x86Write directly even while the C#
            // reference backend remains selected. Build-time code is already published above;
            // initialize only the unmanaged lookup tables here so the raw native ABI is ready
            // immediately after construction. This touches host-tail cache state only.
            InitializeX86();
            instance = this;
        }

        ~IPU()
        {
            // Native code is allocator-owned; only the instance state/tables belong here.
            if (state == null)
                return;
            IPUx86FreeTables(state);
            NativeMemory.AlignedFree(state);
        }

        // Output sink for the decoder; false = the 8-qword FIFO is full (back-pressure).
        private bool PushOutputQword(ulong lo, ulong hi) => outputFifo.Push128(lo, hi);

        public static void TraceConsumer(string s)
        {
        }

        /// <summary>
        /// Selects the IPU execution backend without changing architectural state.
        /// m == 0: managed/interpreted backend.
        /// m == 1: x86 backend.
        /// </summary>
        public void SwitchMode(int m)
        {
            if (m == 0)
            {
                RunX86Mode = false;
                return;
            }

            if (m == 1)
            {
                if (RunX86Mode)
                    return;

                bool wasReady = x86Ready;
                InitializeX86();

                // VqNearest is host-only x86 cache state. The interpreter can legally
                // execute SETVQ while x86 mode is disabled, so refresh only this derived
                // cache when returning to an already-initialized x86 backend.
                if (wasReady)
                    X86RebuildVq(state);

                uint dma3Chcr = RAM.HW_REGS[(DMA3_FROM_IPU_BASE + 0x00u) >> 2];
                uint dma3Qwc = RAM.HW_REGS[(DMA3_FROM_IPU_BASE + 0x20u) >> 2];
                state->FromIpuReady = ((dma3Chcr & 0x100u) != 0u && dma3Qwc != 0u) ? (byte)1 : (byte)0;

                RunX86Mode = true;
                return;
            }

            throw new ArgumentOutOfRangeException(nameof(m), m, "IPU mode must be 0 (interpreter) or 1 (x86).");
        }

        // Static EE HW read/write entry points. External callers stay unchanged; x86 mode
        // calls the native function pointer directly from these methods.
        public static uint Read32Static(uint offset)
        {
            IPU ipu = instance;
            if (ipu == null)
                return 0u;
            if (!ipu.RunX86Mode)
                return ipu.ReadRegister(offset);
            uint value = ipu.X86Read32(ipu.state, offset);
            uint events = ipu.state->EventFlags;
            if (events != 0)
            {
                ipu.state->EventFlags = 0;
                if ((events & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                if ((events & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                if ((events & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
            }
            return value;
        }

        public static uint Read32(uint offset)
        {
            IPU ipu = instance;
            if (ipu == null)
                return 0u;
            if (!ipu.RunX86Mode)
                return ipu.ReadRegister(offset);
            uint value = ipu.X86Read32(ipu.state, offset);
            uint events = ipu.state->EventFlags;
            if (events != 0)
            {
                ipu.state->EventFlags = 0;
                if ((events & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                if ((events & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                if ((events & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
            }
            return value;
        }

        // IPU_CMD and IPU_TOP are 64-bit registers (ps2tek: 8 bytes). Read them as a whole so the
        // high half (CMD.BUSY at bit 63; TOP's "<32 bits left" flag at bit 63) is correct — the
        // 32-bit path only fills the low word and leaves the high word stale.
        public static ulong Read64Static(uint offset)
        {
            IPU ipu = instance;
            if (ipu == null)
                return 0UL;
            if (!ipu.RunX86Mode)
                return ipu.ReadRegister64(offset);
            ulong value = ipu.X86Read64(ipu.state, offset);
            uint events = ipu.state->EventFlags;
            if (events != 0)
            {
                ipu.state->EventFlags = 0;
                if ((events & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                if ((events & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                if ((events & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
            }
            return value;
        }

        public ulong ReadRegister64(uint offset)
        {
            offset &= 0xFFFFu;
            switch (offset)
            {
                case CMD:  // low = DATA/window, bit 63 = the latched command-busy status bit
                    return ReadCmdDynamic() | (registers.CmdBusy ? 0x8000_0000_0000_0000UL : 0UL);
                case TOP:
                    return ReadTop64();
                case CTRL: // 32-bit value in the low word
                    return registers.Read(CTRL, EffectiveIfc, outputFifo.Count);
                case BP:   // 32-bit value in the low word
                    return ReadBpDynamic();
                case FIFO_OUT:
                    // Hardware FIFO ports are 128-bit only; narrow reads do not consume data.
                    return 0UL;
                default:
                    return RAM.HW_REGS[offset >> 2];
            }
        }

        private ulong ReadTop64()
        {
            ulong value = registers.Top;
            if (registers.TopBusy)
                value |= 0x8000_0000_0000_0000UL;
            return value;
        }

        public static void Write8(uint offset, byte value)
        {
            IPU ipu = instance;
            if (ipu == null)
                return;

            uint aligned = offset & ~3u;
            int shift = (int)((offset & 3u) * 8u);
            if (!ipu.RunX86Mode)
            {
                uint oldValue = ipu.ReadRegister(aligned);
                uint nextValue = (oldValue & ~(0xFFu << shift)) | ((uint)value << shift);
                ipu.WriteRegister(aligned, nextValue);
                return;
            }

            uint oldValueX86 = ipu.X86Read32(ipu.state, aligned);
            uint readEvents = ipu.state->EventFlags;
            if (readEvents != 0)
            {
                ipu.state->EventFlags = 0;
                if ((readEvents & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                if ((readEvents & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                if ((readEvents & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
            }
            uint nextValueX86 = (oldValueX86 & ~(0xFFu << shift)) | ((uint)value << shift);
            uint writeEvents = ipu.X86Write32(ipu.state, aligned, nextValueX86);
            if (writeEvents != 0)
            {
                ipu.state->EventFlags = 0;
                if ((writeEvents & IPUX86_EVENT_DECODE_START) != 0) ipu.hw.ScheduleEvent(1, ipu.resumeDeferredDecodeStart);
                if ((writeEvents & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                if ((writeEvents & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                if ((writeEvents & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
            }
        }

        public static void Write16(uint offset, ushort value)
        {
            IPU ipu = instance;
            if (ipu == null)
                return;

            uint aligned = offset & ~3u;
            int shift = (int)((offset & 2u) * 8u);
            if (!ipu.RunX86Mode)
            {
                uint oldValue = ipu.ReadRegister(aligned);
                uint nextValue = (oldValue & ~(0xFFFFu << shift)) | ((uint)value << shift);
                ipu.WriteRegister(aligned, nextValue);
                return;
            }

            uint oldValueX86 = ipu.X86Read32(ipu.state, aligned);
            uint readEvents = ipu.state->EventFlags;
            if (readEvents != 0)
            {
                ipu.state->EventFlags = 0;
                if ((readEvents & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                if ((readEvents & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                if ((readEvents & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
            }
            uint nextValueX86 = (oldValueX86 & ~(0xFFFFu << shift)) | ((uint)value << shift);
            uint writeEvents = ipu.X86Write32(ipu.state, aligned, nextValueX86);
            if (writeEvents != 0)
            {
                ipu.state->EventFlags = 0;
                if ((writeEvents & IPUX86_EVENT_DECODE_START) != 0) ipu.hw.ScheduleEvent(1, ipu.resumeDeferredDecodeStart);
                if ((writeEvents & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                if ((writeEvents & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                if ((writeEvents & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
            }
        }

        public static void Write32Static(uint offset, uint value)
        {
            IPU ipu = instance;
            if (ipu == null)
                return;
            if (!ipu.RunX86Mode)
            {
                ipu.WriteRegister(offset, value);
                return;
            }
            uint events = ipu.X86Write32(ipu.state, offset, value);
            if (events != 0)
            {
                ipu.state->EventFlags = 0;
                if ((events & IPUX86_EVENT_DECODE_START) != 0) ipu.hw.ScheduleEvent(1, ipu.resumeDeferredDecodeStart);
                if ((events & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                if ((events & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                if ((events & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
            }
        }

        public static void Write32(uint offset, uint value)
        {
            IPU ipu = instance;
            if (ipu == null)
                return;
            if (!ipu.RunX86Mode)
            {
                ipu.WriteRegister(offset, value);
                return;
            }
            uint events = ipu.X86Write32(ipu.state, offset, value);
            if (events != 0)
            {
                ipu.state->EventFlags = 0;
                if ((events & IPUX86_EVENT_DECODE_START) != 0) ipu.hw.ScheduleEvent(1, ipu.resumeDeferredDecodeStart);
                if ((events & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                if ((events & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                if ((events & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
            }
        }

        public static void Write64(uint offset, ulong value)
        {
            IPU ipu = instance;
            if (ipu == null)
                return;

            if (ipu.RunX86Mode)
            {
                uint events = ipu.X86Write64(ipu.state, offset, value);
                if (events != 0)
                {
                    ipu.state->EventFlags = 0;
                    if ((events & IPUX86_EVENT_DECODE_START) != 0) ipu.hw.ScheduleEvent(1, ipu.resumeDeferredDecodeStart);
                    if ((events & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                    if ((events & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                    if ((events & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
                }
                return;
            }

            offset &= 0xFFFFu;
            if (offset >= FIFO_IN && offset < FIFO_IN + 0x10)
            {
                // Hardware FIFO ports are 128-bit only. Do not turn a 64-bit store into
                // a zero-extended 128-bit FIFO entry.
                return;
            }
            uint lo = (uint)value;
            uint hi = (uint)(value >> 32);
            ipu.WriteRegister(offset + 0, lo);
            ipu.WriteRegister(offset + 4, hi);
        }

        public static void Write128(uint offset, ulong lo, ulong hi)
        {
            IPU ipu = instance;
            if (ipu == null)
                return;

            if (ipu.RunX86Mode)
            {
                uint events = ipu.X86Write128(ipu.state, offset, lo, hi);
                if (events != 0)
                {
                    ipu.state->EventFlags = 0;
                    if ((events & IPUX86_EVENT_DECODE_START) != 0) ipu.hw.ScheduleEvent(1, ipu.resumeDeferredDecodeStart);
                    if ((events & IPUX86_EVENT_IRQ) != 0) Intc.SetInterrupt(Intc.IRQ.IPU);
                    if ((events & IPUX86_EVENT_DMA_TO) != 0) Dmac.KickIpuTo();
                    if ((events & IPUX86_EVENT_DMA_FROM) != 0) Dmac.KickIpuFrom();
                }
                return;
            }

            offset &= 0xFFFFu;
            if (offset >= FIFO_IN && offset < FIFO_IN + 0x10)
            {
                ipu.WriteFifo128(lo, hi);
                return;
            }
            ipu.WriteRegister(offset + 0x00, (uint)lo);
            ipu.WriteRegister(offset + 0x04, (uint)(lo >> 32));
            ipu.WriteRegister(offset + 0x08, (uint)hi);
            ipu.WriteRegister(offset + 0x0C, (uint)(hi >> 32));
        }

        public static bool DmaToIpuStatic(uint madr, uint qwc, uint chcr)
        {
            return instance?.DmaToIpu(madr, qwc, chcr, qwc) ?? false;
        }

        public static bool DmaToIpuStatic(uint madr, uint qwc, uint chcr, uint qwcBudget)
        {
            return instance?.DmaToIpu(madr, qwc, chcr, qwcBudget) ?? false;
        }

        public static bool DmaFromIpuStatic(uint madr, uint qwc, uint chcr)
        {
            return instance?.DmaFromIpu(madr, qwc, chcr, qwc) ?? false;
        }

        public static bool DmaFromIpuStatic(uint madr, uint qwc, uint chcr, uint qwcBudget)
        {
            return instance?.DmaFromIpu(madr, qwc, chcr, qwcBudget) ?? false;
        }

        private void OnInputLowWater()
        {
            inputDataRequested = true;
            Dmac.KickIpuTo();
        }

        private void MarkInputWriteAccepted()
        {
            if (inputFifo.Count >= inputFifo.Capacity)
                inputDataRequested = false;
        }

        internal static bool IsInputDataRequested()
            => instance != null && instance.inputDataRequested;

        public void Reset()
        {
            Reset(true);
        }

        // A new machine boot is not the guest's CTRL.RST soft reset. It must
        // clear decoder tables and must not manufacture an IPU interrupt/DMA.
        internal void ColdReset()
        {
            Reset(false);
        }

        private void Reset(bool softReset)
        {
            inputFifo.Reset();
            outputFifo.Reset();
            bitReader.Reset();
            // Real hardware's CTRL.RST soft reset only clears the DC predictors when the
            // picture was already programmed for 8-bit intra-DC precision; at any other
            // precision a mid-stream reset leaves them alone (every genuine decode start —
            // BDEC's DCR bit, IDEC's own slice-start reset — still resets them
            // unconditionally, since that IS the documented per-picture contract; only this
            // specific CTRL.RST path is precision-gated). Sample the precision BEFORE
            // registers.Reset() below wipes the latched CTRL options back to 0. Cold
            // construction (softReset=false) always resets them, matching a freshly
            // powered-on decoder with nothing programmed yet.
            bool resetDcPredictors = !softReset || registers.IntraDcPrecision == 0;
            registers.Reset(preserveOptions: softReset);
            if (resetDcPredictors)
                decoder.ResetDcPredictors();
            decoder.ResetEmit();
            decoder.SetThreshold(0);
            if (!softReset)
                vq.Clear();
            commandPending = false;
            commandStalled = false;
            deferredDecodeStart = false;
            decodeGatedOnOutput = false;
            inResume = false;
            resumeRequested = false;
            fbConsumed = false;
            decoder.FbConsumed = false;
            bdecFinishPending = false;
            decodeTopPending = false;
            vdecTopPending = false;
            vdecPendingResult = 0;
            lastCmdOp = 0xFFu;
            inputDataRequested = false;
            Commit();

            if (softReset)
            {
                Intc.SetInterrupt(Intc.IRQ.IPU);

                inputDataRequested = true;
                Dmac.KickIpuTo();
            }
        }

    }
}
