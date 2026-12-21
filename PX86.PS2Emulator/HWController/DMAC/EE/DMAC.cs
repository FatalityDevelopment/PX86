using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Dmac
    {
        // Central EE DMA timing controls. 0 = same-call completion; N = N SystemAdvance ticks.
        public const ulong TICK_BANDWIDTH_BYTES = 16384ul;
        public const int DEFAULT_COMPLETION_DELAY_TICKS = 1;
        public const uint NEXT_REQUEST_START_DELAY_TICKS = 0u;
        public const int GIF_COMPLETION_DELAY_TICKS = 1;
        // Parked-channel fallback re-poll. Progress never waits on this: the IPU pump
        // (PumpIpu) runs the DMA3/DMA4 <-> core handshake to quiescence in-line.
        public const uint IPU_FROM_RETRY_DELAY_TICKS = 1u;
        public const uint IPU_TO_RETRY_DELAY_TICKS = 1u;
        public const uint SPR_FROM_RETRY_DELAY_TICKS = 0u;
        public const int SIF0_COMPLETION_DELAY_TICKS = 1;
        public const int SIF1_COMPLETION_DELAY_TICKS = 1;
        public const uint VIF_DEFERRED_RESUME_DELAY_TICKS = 0u;
        private readonly HWController hw;
        public static Dmac instance;

        private static readonly Action ResumeIpuFromCallback = ResumeIpuFromEvent;
        private static readonly Action ResumeIpuToCallback = ResumeIpuToEvent;

        // Hardware DMAC arbitrates active channels in small bus slices. Channel 2 (GIF)
        // previously walked its ENTIRE source chain in one activation ("full enqueue"),
        // so while channel 1 (VIF1 DIRECT) sat stalled on FLUSH/FLUSHA, ch2 could push
        // every texture upload of a frame. Games that stream several textures through one
        // staging address and interleave upload->draw->upload->draw (e.g. via
        // 0x3BF700) then had all uploads land before any draw read them: only the last
        // survived and the earlier draws decoded the wrong bytes -> speckled garbage.
        // Slicing lets ch1 interleave, restoring the game's ordering.
        // OFF: DISPROVEN 2026-07-26. With slicing on, ch2 yielded correctly (repeated
        // DMAKICK ch2 in the draw dump) and the corruption was unchanged, because ch1 was
        // IDLE (D1_CHCR STR=0), not starved -- VIF1 moved 22 qwords while PATH3 moved
        // 48616. Arbitration was never the bottleneck. PS2_GIFSLICE=1 to re-enable.
        private const uint GIF_SLICE_RESUME_TICKS = 1;

        // The IPU channels' fallback re-polls: native event kinds; these are their names in
        // a save state (and what an event of that name runs).
        private static void ResumeIpuFromEvent() => ((delegate* unmanaged<ulong, void>)DmacNative.IpuFromEventEntry)(0);

        private static void ResumeIpuToEvent() => ((delegate* unmanaged<ulong, void>)DmacNative.IpuToEventEntry)(0);





        // A request's state, in native memory so the emitted VIF1 MFIFO walk reads and
        // writes the same copy the managed DMAC does. Pooled requests own their block for
        // the life of the process.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 0x60)]
        internal struct DmaRequestNative
        {
            [System.Runtime.InteropServices.FieldOffset(0x00)] public ulong Sequence;
            [System.Runtime.InteropServices.FieldOffset(0x08)] public int Channel;
            [System.Runtime.InteropServices.FieldOffset(0x0C)] public uint Madr;
            [System.Runtime.InteropServices.FieldOffset(0x10)] public uint Qwc;
            [System.Runtime.InteropServices.FieldOffset(0x14)] public uint Chcr;
            [System.Runtime.InteropServices.FieldOffset(0x18)] public uint Tadr;
            [System.Runtime.InteropServices.FieldOffset(0x1C)] public uint Sadr;
            [System.Runtime.InteropServices.FieldOffset(0x20)] public int Started;
            [System.Runtime.InteropServices.FieldOffset(0x24)] public int ForceCompleteOnly;
            [System.Runtime.InteropServices.FieldOffset(0x28)] public int CompletionScheduled;
            [System.Runtime.InteropServices.FieldOffset(0x2C)] public int DeviceArmed;
            [System.Runtime.InteropServices.FieldOffset(0x30)] public int ChainTerminalAfterPayload;
            [System.Runtime.InteropServices.FieldOffset(0x34)] public int HandlerExecuting;
            [System.Runtime.InteropServices.FieldOffset(0x38)] public int VifChainResume;
            [System.Runtime.InteropServices.FieldOffset(0x3C)] public int VifChainMfifoResume;
            [System.Runtime.InteropServices.FieldOffset(0x40)] public int VifChainSkipTte;
            [System.Runtime.InteropServices.FieldOffset(0x44)] public int VifChainPlainPayloadResume;
            [System.Runtime.InteropServices.FieldOffset(0x48)] public int VifChainPayloadResume;
            [System.Runtime.InteropServices.FieldOffset(0x4C)] public int VifChainDone;
            [System.Runtime.InteropServices.FieldOffset(0x50)] public int VifChainResumeScheduled;
            [System.Runtime.InteropServices.FieldOffset(0x54)] public uint VifChainChcr;
            [System.Runtime.InteropServices.FieldOffset(0x58)] public uint VifChainTagAddr;
        }

        // A channel's request: a handle on the channel's block in DmacState. The EE DMAC has
        // no per-channel command FIFO (QueueDMA refuses a start while one is active or
        // queued), so each channel owns exactly one block; the handle carries the sequence it
        // was taken at, so a handle to a request that has since ended compares unequal to
        // the channel's next one.
        internal readonly unsafe struct DmaRequest : IEquatable<DmaRequest>
        {
            internal readonly DmaRequestNative* N;
            private readonly ulong taken;

            internal DmaRequest(DmaRequestNative* n)
            {
                N = n;
                taken = n != null ? n->Sequence : 0;
            }

            public bool IsNull => N == null;

            public bool Equals(DmaRequest other) => N == other.N && taken == other.taken;
            public override bool Equals(object obj) => obj is DmaRequest other && Equals(other);
            public override int GetHashCode() => ((nint)N).GetHashCode() ^ taken.GetHashCode();
            public static bool operator ==(DmaRequest a, DmaRequest b) => a.Equals(b);
            public static bool operator !=(DmaRequest a, DmaRequest b) => !a.Equals(b);

            public ulong Sequence { get => N->Sequence; set => N->Sequence = value; }
            public int Channel { get => N->Channel; set => N->Channel = value; }
            public uint Madr { get => N->Madr; set => N->Madr = value; }
            public uint Qwc { get => N->Qwc; set => N->Qwc = value; }
            public uint Chcr { get => N->Chcr; set => N->Chcr = value; }
            public uint Tadr { get => N->Tadr; set => N->Tadr = value; }
            public uint Sadr { get => N->Sadr; set => N->Sadr = value; }
            public bool Started { get => N->Started != 0; set => N->Started = value ? 1 : 0; }
            public bool ForceCompleteOnly { get => N->ForceCompleteOnly != 0; set => N->ForceCompleteOnly = value ? 1 : 0; }
            public bool CompletionScheduled { get => N->CompletionScheduled != 0; set => N->CompletionScheduled = value ? 1 : 0; }
            public bool DeviceArmed { get => N->DeviceArmed != 0; set => N->DeviceArmed = value ? 1 : 0; }
            public bool ChainTerminalAfterPayload { get => N->ChainTerminalAfterPayload != 0; set => N->ChainTerminalAfterPayload = value ? 1 : 0; }
            // Set for the whole duration of a channel handler that walks a cursor the
            // handler itself writes back only at the end (VIF's chain walk, the IPU
            // channels' MADR/QWC accounting). A device can wake its own channel from
            // inside that walk -- a 0-tick event runs in-line -- and a second entry would
            // restart the transfer from the stale registers the first entry has not
            // committed yet. ResumeChannel refuses to re-enter while this is set.
            public bool HandlerExecuting { get => N != null && N->HandlerExecuting != 0; set => N->HandlerExecuting = value ? 1 : 0; }
            public bool VifChainResume { get => N != null && N->VifChainResume != 0; set => N->VifChainResume = value ? 1 : 0; }
            public bool VifChainMfifoResume { get => N->VifChainMfifoResume != 0; set => N->VifChainMfifoResume = value ? 1 : 0; }
            public bool VifChainSkipTte { get => N->VifChainSkipTte != 0; set => N->VifChainSkipTte = value ? 1 : 0; }
            public bool VifChainPlainPayloadResume { get => N->VifChainPlainPayloadResume != 0; set => N->VifChainPlainPayloadResume = value ? 1 : 0; }
            public bool VifChainPayloadResume { get => N->VifChainPayloadResume != 0; set => N->VifChainPayloadResume = value ? 1 : 0; }
            public bool VifChainDone { get => N->VifChainDone != 0; set => N->VifChainDone = value ? 1 : 0; }
            public bool VifChainResumeScheduled { get => N->VifChainResumeScheduled != 0; set => N->VifChainResumeScheduled = value ? 1 : 0; }
            public uint VifChainChcr { get => N->VifChainChcr; set => N->VifChainChcr = value; }
            public uint VifChainTagAddr { get => N->VifChainTagAddr; set => N->VifChainTagAddr = value; }
        }

        // The DMAC's whole state but its registers (HW_REGS) and DmacRuntimeState: blittable,
        // shared by the managed DMAC and emitted code, saved as it stands.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        internal unsafe struct DmacState
        {
            public fixed byte Blocks[10 * 0x60];        // DmaRequestNative per channel
            public uint ActiveMask;                     // the channel's block is its active request
            public uint PendingMask;                    // ... a queued start
            public uint ActivePumpMask;
            public uint PendingStartMask;
            public int StallControl;
            public int StallDrain;
            public ulong NextSequence;
            public ulong LastPumpBudgetBytes;
            public fixed ulong ByteCredit[10];
            public fixed int CompletionDelay[10];
            public fixed uint TerminalResumeChcr[10];
            public fixed uint TerminalResumeTadr[10];
            public fixed byte ScheduledCompletion[10];
            public fixed byte DmaActive[10];
            public fixed byte TerminalResumeRetired[10];
            public fixed byte AtomicResumeScheduled[10];
            public byte Ipu3ResumeScheduled;
            public byte Ipu4ResumeScheduled;
            public byte IpuPumpActive;
            public byte IpuPumpWant3;
            public byte IpuPumpWant4;
            public byte GifDrainWait;
            public byte GifDmaAwaitingPath3Retirement;
            public byte GifDmaFinishAfterRetirement;
        }

        internal static readonly DmacState* S =
            (DmacState*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(DmacState));

        private static DmaRequestNative* Block(int channel) => (DmaRequestNative*)S->Blocks + channel;

        // Typed views of DmacState's per-channel arrays, so the call sites index them as before.
        internal readonly unsafe struct FlagView
        {
            private readonly byte* p;
            internal FlagView(byte* p) => this.p = p;
            public bool this[int i] { get => p[i] != 0; set => p[i] = (byte)(value ? 1 : 0); }
            public int Length => 10;
            public void Clear() => System.Runtime.InteropServices.NativeMemory.Clear(p, 10);
            internal byte* Pointer => p;
        }

        internal readonly unsafe struct View<T> where T : unmanaged
        {
            private readonly T* p;
            internal View(T* p) => this.p = p;
            public ref T this[int i] => ref p[i];
            public int Length => 10;
            public void Clear() => System.Runtime.InteropServices.NativeMemory.Clear(p, (nuint)(10 * sizeof(T)));
            internal T* Pointer => p;
        }

        // The DMAC state the emitted VIF1 MFIFO walk reads and writes: each channel's active
        // request (its native block), the MFIFO drain channel, D_ENABLE, the last VIF1
        // transfer's range, the qwords sent to each device and each channel's count of
        // queued requests. One copy, addressed by the managed members of the same names.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 0x120)]
        internal unsafe struct DmacRuntimeState
        {
            [System.Runtime.InteropServices.FieldOffset(0x00)] public fixed ulong Active[10];
            [System.Runtime.InteropServices.FieldOffset(0x50)] public int MfifoDrainChannel;
            [System.Runtime.InteropServices.FieldOffset(0x54)] public uint Enable;
            [System.Runtime.InteropServices.FieldOffset(0x58)] public uint LastVif1TransferMadr;
            [System.Runtime.InteropServices.FieldOffset(0x5C)] public uint LastVif1TransferQwc;
            [System.Runtime.InteropServices.FieldOffset(0x60)] public fixed ulong QwordsToDevice[10];
            [System.Runtime.InteropServices.FieldOffset(0xB0)] public fixed int PendingCount[10];
            // Set by the emitted walk when it hands a tag back (return 3): the managed
            // handler runs the tag loop on from that tag with that CHCR.
            [System.Runtime.InteropServices.FieldOffset(0xD8)] public int WalkHandover;
            [System.Runtime.InteropServices.FieldOffset(0xDC)] public uint HandoverTagAddr;
            [System.Runtime.InteropServices.FieldOffset(0xE0)] public uint HandoverChcr;
            // The metrics window's VIF/GIF all-at-once transfer statistics (RecordVifGifAllAtOnce-
            // TransferBytes), also kept by the emitted VIF1 CheckQueue resume.
            [System.Runtime.InteropServices.FieldOffset(0x100)] public ulong MaxVifGifAllAtOnceBytes;
            [System.Runtime.InteropServices.FieldOffset(0x108)] public ulong VifGifOverBudgetCount;
            [System.Runtime.InteropServices.FieldOffset(0x110)] public ulong VifGifOd1Count;
            [System.Runtime.InteropServices.FieldOffset(0x118)] public ulong VifGifOd2Count;
        }

        // pending[channel]: a start queued behind the channel (while the DMAC is disabled),
        // the channel's block with its PendingMask bit; its count also in
        // DmacRuntimeState.PendingCount (the emitted walk reads it).
        internal readonly struct PendingQueue
        {
            private readonly int channel;
            public PendingQueue(int channel) => this.channel = channel;
            public int Count => (int)((S->PendingMask >> channel) & 1u);
            public void Enqueue(DmaRequest request)
            {
                S->PendingMask |= 1u << channel;
                Native->PendingCount[channel] = 1;
            }
            public DmaRequest Dequeue()
            {
                S->PendingMask &= ~(1u << channel);
                Native->PendingCount[channel] = 0;
                return new DmaRequest(Block(channel));
            }
            public DmaRequest Peek() => new DmaRequest(Block(channel));
        }

        internal readonly struct PendingQueueTable
        {
            public PendingQueue this[int channel] => new PendingQueue(channel);
        }

        internal static readonly DmacRuntimeState* Native =
            (DmacRuntimeState*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(DmacRuntimeState));

        // activeRequests[channel]: the channel's block while its ActiveMask bit is set, each
        // assignment also publishing it in DmacRuntimeState.Active (the emitted walk's view).
        internal readonly struct ActiveRequestTable
        {
            public int Length => 10;
            public DmaRequest this[int channel]
            {
                get => (S->ActiveMask & (1u << channel)) != 0 ? new DmaRequest(Block(channel)) : default;
                set
                {
                    if (value.IsNull)
                    {
                        S->ActiveMask &= ~(1u << channel);
                        Native->Active[channel] = 0;
                    }
                    else
                    {
                        S->ActiveMask |= 1u << channel;
                        Native->Active[channel] = (ulong)value.N;
                    }
                }
            }
        }

        private readonly PendingQueueTable pending = new PendingQueueTable();
        private readonly ActiveRequestTable activeRequests = new ActiveRequestTable();
        private const uint PumpableChannelMask = (1u << 7) | (1u << 8) | (1u << 9);
        private uint activePumpMask { get => S->ActivePumpMask; set => S->ActivePumpMask = value; }
        private uint pendingStartMask { get => S->PendingStartMask; set => S->PendingStartMask = value; }

        private View<ulong> dmaByteCredit = new View<ulong>(S->ByteCredit);
        private ulong nextSequence { get => S->NextSequence; set => S->NextSequence = value; }
        private FlagView scheduledCompletion = new FlagView(S->ScheduledCompletion);
        private View<int> completionDelay = new View<int>(S->CompletionDelay);



        public const uint CHCR_START = 0x00000100;

        private const uint DMA0_BASE = 0x8000;
        private const uint DMA1_BASE = 0x9000;
        private const uint DMA2_BASE = 0xA000;
        private const uint DMA3_BASE = 0xB000;
        private const uint DMA4_BASE = 0xB400;
        private const uint DMA5_BASE = 0xC000; // SIF0: IOP -> EE
        private const uint DMA6_BASE = 0xC400; // SIF1: EE -> IOP
        private const uint DMA7_BASE = 0xC800; // SIF2
        private const uint DMA8_BASE = 0xD000;
        private const uint DMA9_BASE = 0xD400;

        private const uint CHCR = 0x00;
        private const uint MADR = 0x10;
        private const uint QWC = 0x20;
        private const uint TADR = 0x30;
        private const uint ASR0 = 0x40;
        private const uint ASR1 = 0x50;
        private const uint SADR = 0x80;

        private const uint DMA_MODE_NORMAL = 0;
        private const uint DMA_MODE_CHAIN = 1;
        private const uint DMA_MODE_INTERLEAVE = 2;
        private const uint DMA_MODE_UNDEFINED = 3;

        private const uint DMAC_STAT_SIS = 1u << 13;
        private const uint DMAC_STAT_MEIS = 1u << 14;
        private const uint DMAC_STAT_SIM = 1u << 29;
        private const uint DMAC_STAT_MEIM = 1u << 30;
        private const int STS_FROM_IPU = 3;
        private const int STD_VIF1 = 1;
        private const int STD_GIF = 2;
        private const int STD_SIF1 = 3;

        private const uint DMAC_ENABLE_RESET = 0x00001201u;
        private uint enable { get => Native->Enable; set => Native->Enable = value; }

        private bool DmaGloballyDisabled => (enable & 0x10000u) != 0 || (RAM.HW_REGS[0xE000 >> 2] & 1u) == 0;
        internal static bool DeviceTransfersEnabled => instance != null && !instance.DmaGloballyDisabled;

        // The VIF1 channel handler is walking the chain right now (see ExecuteQueuedVu).
        internal static bool Vif1HandlerExecuting => instance != null && instance.activeRequests[1].HandlerExecuting;

        private int mfifoDrainChannel { get => Native->MfifoDrainChannel; set => Native->MfifoDrainChannel = value; }
        private int stallControl { get => S->StallControl; set => S->StallControl = value; }
        private int stallDrain { get => S->StallDrain; set => S->StallDrain = value; }

        private FlagView dmaActive = new FlagView(S->DmaActive);

        // CHCR[31:16] contains the most recently consumed source-chain tag.
        // After an END/REFE tag with QWC=0, repeated low-half STR writes can
        // otherwise re-arm a "new" DMA using the old terminal tag and stale TADR.
        private FlagView terminalResumeRetired = new FlagView(S->TerminalResumeRetired);
        private View<uint> terminalResumeChcr = new View<uint>(S->TerminalResumeChcr);
        private View<uint> terminalResumeTadr = new View<uint>(S->TerminalResumeTadr);
        private static ulong* qwordsToDeviceCount => Native->QwordsToDevice;
        private ulong maxVifGifAllAtOnceTransferBytes { get => Native->MaxVifGifAllAtOnceBytes; set => Native->MaxVifGifAllAtOnceBytes = value; }
        private ulong vifGifOverBudgetTransferCount { get => Native->VifGifOverBudgetCount; set => Native->VifGifOverBudgetCount = value; }
        private ulong vifGifOd1TransferCount { get => Native->VifGifOd1Count; set => Native->VifGifOd1Count = value; }
        private ulong vifGifOd2TransferCount { get => Native->VifGifOd2Count; set => Native->VifGifOd2Count = value; }
        // The divided budget RecordVifGifAllAtOnceTransferBytes tests OD2 against: channels
        // 3-9 are the pumpable ones it counts.
        internal const ulong VifGifOd1Bytes = DiagnosticEeDmaPumpBudgetBytes;
        internal const ulong VifGifOd2Bytes = DiagnosticEeDmaPumpBudgetBytes / 7ul;
        // Sized for the largest transfer one DMA request can carry (QWC is 16 bits), once,
        // so the copy path never allocates.
        private ulong[] dmaQwordCopyBuffer = new ulong[0x10000 * 2];
        private readonly uint[] dmaDiscardBuffer = GC.AllocateArray<uint>(1024, pinned: true);
        private const ulong DiagnosticEeDmaPumpBudgetBytes = 2048ul * 8ul;
        private ulong lastEeDmaPumpBudgetBytes { get => S->LastPumpBudgetBytes; set => S->LastPumpBudgetBytes = value; }

        // The channel's block, cleared, for a new request.
        private static DmaRequest TakeBlock(int channel)
        {
            System.Runtime.InteropServices.NativeMemory.Clear(Block(channel), (nuint)sizeof(DmaRequestNative));
            return new DmaRequest(Block(channel));
        }

        // A request that left its channel: its block cleared.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void ReturnRequest(DmaRequest request)
        {
            if (request.IsNull)
                return;
            System.Runtime.InteropServices.NativeMemory.Clear(request.N, (nuint)sizeof(DmaRequestNative));
        }

        // The per-channel flags the emitted SPR kick writes (all pinned for the instance's life).
        internal void PublishChannelFlags(out byte* active, out byte* terminalRetired, out byte* atomicResume,
            out ulong* byteCredit, out byte* scheduled)
        {
            active = S->DmaActive;
            terminalRetired = S->TerminalResumeRetired;
            atomicResume = S->AtomicResumeScheduled;
            byteCredit = S->ByteCredit;
            scheduled = S->ScheduledCompletion;
        }

        public Dmac(HWController HW)
        {
            hw = HW;
            instance = this;
            System.Runtime.InteropServices.NativeMemory.Clear(S, (nuint)sizeof(DmacState));
            for (int i = 0; i < activeRequests.Length; i++)
                activeRequests[i] = default;
            lastEeDmaPumpBudgetBytes = DiagnosticEeDmaPumpBudgetBytes;
            mfifoDrainChannel = -1;
            atomicResumeEvent = AtomicResumeEvent;
            enable = DMAC_ENABLE_RESET;
            RAM.HW_REGS[0xF520 >> 2] = enable;

            // VIF/GIF retain deferred completion. SPR8/9 are fully atomic in this
            // scheduler: Spr completes the entire payload before returning, so keeping
            // CHCR.STR asserted until the next main-loop tick creates a false busy
            // window that can swallow a legitimate back-to-back SPR kick issued later
            // in the same EE run slice. Publish SPR completion immediately.
            for (int i = 0; i < scheduledCompletion.Length; i++)
            {
                scheduledCompletion[i] = i <= 2;
                completionDelay[i] = i == 2 ? GIF_COMPLETION_DELAY_TICKS : DEFAULT_COMPLETION_DELAY_TICKS;
            }

            for (int i = 0; i < dmaActive.Length; i++)
                dmaActive[i] = false;

            RegisterDefaultChannelHandlers();
            DmacNative.Build();
            DmacNative.BuildSprChannels();
            // The native DMAC's event kinds, named in save states by the managed callbacks.
            HardwareEventScheduler.RegisterNativeAlias(DmacNative.CompleteEventKind, CompleteScheduledEvent);
            HardwareEventScheduler.RegisterNativeAlias(DmacNative.AtomicResumeEventKind, atomicResumeEvent);
            DmacNative.BuildIpuChannels();
            HardwareEventScheduler.RegisterNativeActionAlias(DmacNative.IpuFromEventKind, ResumeIpuFromCallback);
            HardwareEventScheduler.RegisterNativeActionAlias(DmacNative.IpuToEventKind, ResumeIpuToCallback);
        }

        public void Reset()
        {
            // Drop all in-flight transactions. The scheduler is cleared by HWController
            // before this, so no completion from the previous game may fire again.
            ClearRequestsForStateLoad();
            activePumpMask = 0;
            pendingStartMask = 0;
            nextSequence = 0;
            mfifoDrainChannel = -1;
            stallControl = 0;
            stallDrain = 0;
            gifDrainWait = false;
            gifDmaAwaitingPath3Retirement = false;
            gifDmaFinishAfterRetirement = false;

            dmaActive.Clear();
            dmaByteCredit.Clear();
            atomicResumeScheduled.Clear();
            terminalResumeRetired.Clear();
            terminalResumeChcr.Clear();
            terminalResumeTadr.Clear();
            System.Runtime.InteropServices.NativeMemory.Clear(qwordsToDeviceCount, 10 * sizeof(ulong));
            maxVifGifAllAtOnceTransferBytes = 0;
            vifGifOverBudgetTransferCount = 0;
            vifGifOd1TransferCount = 0;
            vifGifOd2TransferCount = 0;
            lastEeDmaPumpBudgetBytes = DiagnosticEeDmaPumpBudgetBytes;

            for (int i = 0; i < scheduledCompletion.Length; i++)
            {
                scheduledCompletion[i] = i <= 2;
                completionDelay[i] = i == 2 ? GIF_COMPLETION_DELAY_TICKS : DEFAULT_COMPLETION_DELAY_TICKS;
            }

            ipu3ResumeScheduled = false;
            ipu4ResumeScheduled = false;
            ipuPumpActive = false;
            ipuPumpWant3 = false;
            ipuPumpWant4 = false;

            // Channel handlers and their runtime-configured execution modes survive.
            // Only the guest-visible enable latch returns to its power-on value.
            enable = DMAC_ENABLE_RESET;
            RAM.HW_REGS[0xF520 >> 2] = enable;
            RAM.HW_REGS[0xF590 >> 2] = enable;
        }

        public void ListActiveChannels()
        {
            ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"  EE Active DMA Channels: ");
            for (int i = 0; i < dmaActive.Length; i++)
            {
                if (dmaActive[i])
                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[{i}] ");
            }
            ConsoleOutput.PrintLine(ConsoleColor.Yellow, "");
        }

        public void Tick()
        {
            Advance();
        }
        // Every channel is scheduled one of two ways: Atomic (call once per kick
        // with an effectively unbounded budget; if it can't finish immediately it
        // self-reschedules until it can -- VIF/GIF/IPU/SIF/CDVD-style backpressure)
        // or Pumped (spread across ticks, sharing a real per-tick byte budget with
        // every other Pumped channel in Advance()). This is a per-channel FLAG, not
        // a hardcoded classification -- SetChannelMode lets any channel be
        // reassigned freely at runtime. Every channel registers exactly ONE handler
        // via SetHandler, in ONE shape; ChannelMode alone decides how the DMAC calls
        // it. There is no separate "Atomic handler" vs "Pumped handler" to write or
        // convert between -- a handler never needs to know or care which mode it's
        // running under, and flipping a channel's mode never touches its handler.
        internal enum ChannelMode : byte { Atomic, Pumped }

        // Returns true once fully complete. byteBudget is however many bytes this
        // call may move: the real shared per-tick allocation when Pumped, or an
        // effectively unbounded amount when Atomic (an Atomic channel isn't
        // bus-budget-throttled -- real hardware doesn't share GIF/VIF/SIF bandwidth
        // with a Pumped OTC clear either). Returning false because the handler
        // genuinely cannot make more progress right now (a real async device wait,
        // not a budget shortfall) gets it retried automatically: by Advance()'s pump
        // sweep when Pumped, or by a self-scheduled one-tick retry when Atomic.
        internal delegate bool ChannelHandler(DmaRequest request, ref ulong byteBudget);

        private readonly ChannelMode[] channelMode = new ChannelMode[10];
        private readonly ChannelHandler[] handlers = new ChannelHandler[10];
        // Pinned: the emitted SPR kick (SprKickX86) leaves its channel's flags at rest.
        private FlagView atomicResumeScheduled = new FlagView(S->AtomicResumeScheduled);

        public void SetChannelMode(int channel, ChannelMode mode) => channelMode[channel] = mode;
        internal void SetHandler(int channel, ChannelHandler handler) => handlers[channel] = handler;

        private void ScheduleAtomicResume(int channel) => DmacNative.ScheduleAtomicResume(channel);

        private readonly Action<ulong> atomicResumeEvent;

        // The native DMAC's atomic-resume event kind; this is its name in save states.
        private void AtomicResumeEvent(ulong state) => DmacNative.AtomicResumeEvent(state);

        // The emitted VIF1 MFIFO walk (VIFx86Walk), published by VIFx86.Initialize: channel 1's
        // handler for the MFIFO drain, run by ResumeChannel below.
        internal static delegate* unmanaged<int> Vif1WalkX86;
        // The same walk for a source chain (not the MFIFO drain channel).
        internal static delegate* unmanaged<int> Vif1ChainWalkX86;

        [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void NativeFireMfifoEmpty() => instance.FireMfifoEmpty();

        [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void NativeScheduleVif1AtomicResume() => instance.ScheduleAtomicResume(1);

        internal static readonly nint NativeFireMfifoEmptyEntry = (nint)(delegate* unmanaged[Cdecl]<void>)&NativeFireMfifoEmpty;
        internal static readonly nint NativeScheduleVif1AtomicResumeEntry = (nint)(delegate* unmanaged[Cdecl]<void>)&NativeScheduleVif1AtomicResume;

        // The emitted VIF1 CheckQueue resume (VIFx86CheckQueue) ran ResumeChannel(1) as far as
        // the walk itself, which returned walked: the rest of it, as ResumeChannel goes on.
        [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void NativeVif1ResumeAfterWalk(int walked, ulong beforeDirect)
        {
            Dmac d = instance;
            DmaRequest request = d.activeRequests[1];
            ulong budget = ulong.MaxValue;
            byte traceChannel = DmaTrace.CurrentChannel;
            DmaTrace.CurrentChannel = 1;
            try
            {
                if (walked == 1 || walked == 2)
                {
                    d.RecordVifGifAllAtOnceTransferBytes((d.hw.vif.Vif1DirectQwordCount - beforeDirect) * 16ul);
                    if (walked == 2)
                        CompleteDMA(1);
                }
                else if (d.handlers[1](request, ref budget))
                    CompleteDMA(1);
            }
            catch (DmaBusErrorException)
            {
                d.AbortBusError(1);
            }
            DmaTrace.CurrentChannel = traceChannel;
        }

        internal static readonly nint NativeVif1ResumeAfterWalkEntry =
            (nint)(delegate* unmanaged[Cdecl]<int, ulong, void>)&NativeVif1ResumeAfterWalk;

        public void ResumeChannel(int channel) => DmacNative.Resume(channel);

        // The native DMAC's channel resume after its emitted part declined: the managed
        // handler, its completion, a bus error's abort.
        internal void RunHandlerOnlyFromNative(int channel)
        {
            DmaRequest request = activeRequests[channel];
            ChannelHandler handler = handlers[channel];
            if (handler == null)
                return;
            ulong budget = ulong.MaxValue;
            byte traceChannel = DmaTrace.CurrentChannel;
            DmaTrace.CurrentChannel = (byte)channel;
            try
            {
                if (handler(request, ref budget))
                    CompleteDMA(channel);
            }
            catch (DmaBusErrorException)
            {
                AbortBusError(channel);
            }
            DmaTrace.CurrentChannel = traceChannel;
        }

        // The native DMAC runs a managed device's handler: a start (the handler, its
        // completion, a bus error's abort), or a resume (VIF1's emitted walk first, as
        // ResumeChannel always ran it).
        internal void RunHandlerFromNative(int channel, bool resume)
        {
            DmaRequest request = activeRequests[channel];
            ChannelHandler handler = handlers[channel];
            if (handler == null)
            {
                if (!resume)
                    throw new InvalidOperationException($"EE DMA{channel} has no handler registered -- call SetHandler({channel}, ...) first.");
                return;
            }

            ulong budget = ulong.MaxValue;
            if (!resume)
            {
                try
                {
                    if (handler(request, ref budget))
                        CompleteDMA(channel);
                }
                catch (DmaBusErrorException)
                {
                    AbortBusError(channel);
                }
                return;
            }

            ulong beforeDirect = channel == 1 ? hw.vif.Vif1DirectQwordCount : 0;
            byte traceChannel = DmaTrace.CurrentChannel;
            DmaTrace.CurrentChannel = (byte)channel;
            try
            {
                // VIF1 runs the emitted walk, the MFIFO drain's or the source chain's; it
                // declines (0) before any write, or hands a tag back (3), and the managed
                // handler then runs.
                delegate* unmanaged<int> vif1Walk = Native->MfifoDrainChannel == 1 ? Vif1WalkX86 : Vif1ChainWalkX86;
                int walked = channel == 1 && vif1Walk != null ? vif1Walk() : 0;
                if (walked == 1 || walked == 2)
                {
                    RecordVifGifAllAtOnceTransferBytes((hw.vif.Vif1DirectQwordCount - beforeDirect) * 16ul);
                    if (walked == 2)
                        CompleteDMA(channel);
                }
                else if (handler(request, ref budget))
                    CompleteDMA(channel);
            }
            catch (DmaBusErrorException)
            {
                AbortBusError(channel);
            }
            DmaTrace.CurrentChannel = traceChannel;
        }

    }
}
