using System;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Dmac_IOP
    {
        // A request's state, in native memory: the channel's active request and the
        // requests queued behind it live in IopDmacState, shared by the managed DMAC and
        // the emitted one (IopDmacNative).
        [StructLayout(LayoutKind.Explicit, Size = RequestSize)]
        internal struct IopDmaRequestNative
        {
            [FieldOffset(0x00)] public ulong Sequence;
            [FieldOffset(0x08)] public int Channel;
            [FieldOffset(0x0C)] public uint Madr;
            [FieldOffset(0x10)] public uint Bcr;
            [FieldOffset(0x14)] public uint Chcr;
            [FieldOffset(0x18)] public uint Tadr;
            [FieldOffset(0x1C)] public int Started;
            [FieldOffset(0x20)] public int ForceCompleteOnly;
            [FieldOffset(0x24)] public int CompletionScheduled;
            [FieldOffset(0x28)] public int DeviceArmed;
            [FieldOffset(0x30)] public ulong RemainingBytes;
        }

        internal const int RequestSize = 0x38;
        internal const int Channels = 13;
        // The requests a channel can hold queued behind its active one. A start needs
        // STR's rising edge, which needs the channel to have completed or been stopped
        // (stopping clears the queue), and repeated arms are filtered as duplicates: the
        // queue holds one or two in practice.
        internal const int PendingCapacity = 8;

        // The DMAC's whole state but its registers (IOP_HW_REGS): blittable, shared by the
        // managed DMAC and emitted code, saved field by field in the established layout.
        [StructLayout(LayoutKind.Sequential)]
        internal struct IopDmacState
        {
            public fixed byte Active[Channels * RequestSize];
            public fixed byte Pending[Channels * PendingCapacity * RequestSize];
            public fixed int PendingHead[Channels];
            public fixed int PendingCount[Channels];
            public uint ActiveMask;                     // the channel's Active block is its request
            public uint ActivePumpMask;
            public uint PendingStartMask;
            public uint DmacEnable;
            public uint DmacInten;
            public int CdvdDmaActive;
            public uint CdvdDmaMadr;
            public int Pad;
            public ulong NextSequence;
            public fixed ulong ByteCredit[Channels];
            public fixed int CompleteDelay[Channels];
            public fixed uint DmaGeneration[Channels];
            public fixed byte CompleteInstant[Channels];
            public fixed byte DmaActive[Channels];
            public fixed byte AtomicResumeScheduled[Channels];
        }

        // Its own holder, so the block exists before any static view over it is built.
        private static class StateBlock
        {
            internal static readonly IopDmacState* P = (IopDmacState*)NativeMemory.AllocZeroed((nuint)sizeof(IopDmacState));
        }
        internal static IopDmacState* S => StateBlock.P;

        private static IopDmaRequestNative* ActiveBlock(int channel) => (IopDmaRequestNative*)S->Active + channel;
        private static IopDmaRequestNative* PendingBlock(int channel, int index) =>
            (IopDmaRequestNative*)S->Pending + channel * PendingCapacity + ((S->PendingHead[channel] + index) & (PendingCapacity - 1));

        // A channel's request: a handle on its block, carrying the sequence it was taken
        // at, so a handle to a request that has since ended compares unequal to the next.
        internal readonly struct DmaRequest : IEquatable<DmaRequest>
        {
            internal readonly IopDmaRequestNative* N;
            private readonly ulong taken;

            internal DmaRequest(IopDmaRequestNative* n)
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
            public uint Bcr { get => N->Bcr; set => N->Bcr = value; }
            public uint Chcr { get => N->Chcr; set => N->Chcr = value; }
            public uint Tadr { get => N->Tadr; set => N->Tadr = value; }
            public bool Started { get => N->Started != 0; set => N->Started = value ? 1 : 0; }
            public bool ForceCompleteOnly { get => N->ForceCompleteOnly != 0; set => N->ForceCompleteOnly = value ? 1 : 0; }
            public bool CompletionScheduled { get => N->CompletionScheduled != 0; set => N->CompletionScheduled = value ? 1 : 0; }
            public bool DeviceArmed { get => N->DeviceArmed != 0; set => N->DeviceArmed = value ? 1 : 0; }
            public ulong RemainingBytes { get => N->RemainingBytes; set => N->RemainingBytes = value; }
        }

        // The channel's active request, or a null handle.
        private static DmaRequest Active(int channel) =>
            (S->ActiveMask & (1u << channel)) != 0 ? new DmaRequest(ActiveBlock(channel)) : default;

        private static void ClearActive(int channel)
        {
            S->ActiveMask &= ~(1u << channel);
            *ActiveBlock(channel) = default;
        }

        private static int PendingCount(int channel) => S->PendingCount[channel];

        private static void Enqueue(int channel, in IopDmaRequestNative request)
        {
            int count = S->PendingCount[channel];
            if (count == PendingCapacity)
                throw new InvalidOperationException($"IOP DMA{channel} request queue overflow");
            S->PendingCount[channel] = count + 1;
            *PendingBlock(channel, count) = request;
        }

        // The oldest queued request becomes the channel's active one.
        private static DmaRequest DequeueToActive(int channel)
        {
            IopDmaRequestNative* block = ActiveBlock(channel);
            *block = *PendingBlock(channel, 0);
            S->PendingHead[channel] = (S->PendingHead[channel] + 1) & (PendingCapacity - 1);
            S->PendingCount[channel]--;
            S->ActiveMask |= 1u << channel;
            return new DmaRequest(block);
        }

        private static void ClearPending(int channel)
        {
            S->PendingHead[channel] = 0;
            S->PendingCount[channel] = 0;
        }

        // Typed views of the per-channel arrays, so the call sites index them as before.
        private readonly struct ByteFlags
        {
            private readonly byte* p;
            public ByteFlags(byte* p) { this.p = p; }
            public bool this[int i] { get => p[i] != 0; set => p[i] = value ? (byte)1 : (byte)0; }
            public int Length => Channels;
            public void Clear() => new Span<byte>(p, Channels).Clear();
        }

        private readonly struct Ints<T> where T : unmanaged
        {
            private readonly T* p;
            public Ints(T* p) { this.p = p; }
            public ref T this[int i] => ref p[i];
            public int Length => Channels;
            public void Clear() => new Span<T>(p, Channels).Clear();
        }
    }
}
