using System;
using System.Threading;
using System.Runtime.InteropServices;

namespace PX86
{
    // One host-owned output. Emulated sound hardware supplies native-rate
    // signed 16-bit stereo PCM; only this class owns the output and buffering.
    public sealed unsafe partial class AudioSystem
    {
        public const int CapacityFrames = 8192;
        public const int FrameMask = CapacityFrames - 1;
        public const int MaxQueuedFrames = CapacityFrames - 1;

        [StructLayout(LayoutKind.Explicit, Size = 0x20)]
        public struct NativeQueueState
        {
            [FieldOffset(0x00)] public int ReadFrame;
            [FieldOffset(0x04)] public int WriteFrame;
            [FieldOffset(0x08)] public uint DroppedStereoFrames;
            [FieldOffset(0x0C)] public uint UnderrunStereoFrames;
            [FieldOffset(0x10)] public uint PushedStereoFrames;
            [FieldOffset(0x14)] public uint ConsumedStereoFrames;
            [FieldOffset(0x18)] public uint DiscardedStereoFrames;
        }

        private readonly int[] samples = GC.AllocateArray<int>(CapacityFrames, pinned: true);
        private readonly NativeQueueState[] queue = GC.AllocateArray<NativeQueueState>(1, pinned: true);
        public readonly NativeQueueState* NativeState;
        public readonly int* Samples;
        private AudioOutput output = null!;
        internal int SampleRate => output?.SampleRate ?? 0;

        // Guest audio writes, including native producers, are the common
        // media clock. Preserve elapsed samples across a DAC rate change.
        private long captureBase;
        internal long CaptureTime
        {
            get
            {
                int rate = SampleRate;
                uint position = unchecked((uint)Volatile.Read(ref NativeState->WriteFrame));
                return Volatile.Read(ref captureBase) + (rate > 0 ? position * 48000L / rate : 0);
            }
        }

        public AudioSystem()
        {
            fixed (NativeQueueState* state = queue)
                NativeState = state;
            fixed (int* data = samples)
                Samples = data;
        }
        public int Result;
        public long DroppedPCMFrames;
        public long UnderrunEvents;
        private int volume = 100;
        private int muted;

        public int Volume
        {
            get => Volatile.Read(ref volume);
            set => Volatile.Write(ref volume, Math.Clamp(value, 0, 100));
        }
        public bool Muted
        {
            get => Volatile.Read(ref muted) != 0;
            set => Volatile.Write(ref muted, value ? 1 : 0);
        }
        public void SetConsoleVolume(string console)
        {
            Volume = int.TryParse(Settings.GetString("volume", console), out int setting) ? setting : 100;
            Muted = false;
        }


        // The running console restarts its game: a recording goes on in the same file. Holds
        // until audio opens again; End covers a restart that never gets there.
        private bool restarting;
        public void Restarting() => restarting = true;

        // Called when the active console starts or resumes. Device creation is
        // deferred until playback; registering inactive consoles never opens audio.
        public int Init(int sampleRate)
        {
            if (sampleRate <= 0)
            {
                Result = -2;
                return Result;
            }

            if (output != null && output.SampleRate == sampleRate)
            {
                restarting = false;
                Result = 0;
                return 0;
            }

            // Games can change their DAC rate in flight.
            long elapsed = CaptureTime;
            CloseEndpoint();
            DroppedPCMFrames = 0;
            *NativeState = default;
            Volatile.Write(ref captureBase, elapsed);
            UnderrunEvents = 0;
            AudioOutput next = new AudioOutput(this, sampleRate);
            int result = next.Init();
            if (result != 0)
            {
                GameConsole.Recorder.GameHalted();
                next.Dispose();
                Result = result;
                return result;
            }

            output = next;
            restarting = false;
            Result = 0;
            return 0;
        }

        public void Push(short left, short right)
        {
            if (output == null)
                return;
            int write = NativeState->WriteFrame;
            if (unchecked(write - Volatile.Read(ref NativeState->ReadFrame)) >= MaxQueuedFrames)
            {
                NativeState->DroppedStereoFrames++;
                return;
            }
            samples[write & FrameMask] = (ushort)left | (right << 16);
            Volatile.Write(ref NativeState->WriteFrame, unchecked(write + 1));
            NativeState->PushedStereoFrames++;
        }

        public void Clear()
        {
            if (output != null)
                output.Clear();
            else
                Volatile.Write(ref NativeState->ReadFrame, Volatile.Read(ref NativeState->WriteFrame));
        }

        public void Stop()
        {
            if (!restarting) GameConsole.Recorder.GameHalted();
            // The capture clock never runs backwards: a recording that goes on continues from here.
            long elapsed = CaptureTime;
            CloseEndpoint();
            Volatile.Write(ref captureBase, elapsed);
        }

        // The console gave control back to the host: paused, stopped or failed.
        internal void End()
        {
            restarting = false;
            Stop();
        }

        private void CloseEndpoint()
        {
            if (output == null)
                return;

            output.Dispose();
            output = null!;
        }
    }
}
