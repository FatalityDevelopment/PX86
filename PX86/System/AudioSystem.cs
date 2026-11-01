using System;
using System.Threading;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PX86
{
    // One host-owned WASAPI endpoint. Emulated sound hardware supplies native-rate
    // signed 16-bit stereo PCM; only this class owns Windows output and buffering.
    public sealed unsafe class AudioSystem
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
                Result = 0;
                return 0;
            }

            Stop();
            DroppedPCMFrames = 0;
            *NativeState = default;
            UnderrunEvents = 0;
            AudioOutput next = new AudioOutput(this, sampleRate);
            int result = next.Init();
            if (result != 0)
            {
                next.Dispose();
                Result = result;
                return result;
            }

            output = next;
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
            if (output == null)
                return;

            output.Dispose();
            output = null!;
        }

        // Single emulation-thread producer and single WASAPI callback consumer.
        // The endpoint format follows each console's output sample rate.
        private sealed class AudioOutput : WaveProvider32, IDisposable
        {
            private const int BufferFrames = 8192;
            private const int BufferMask = BufferFrames - 1;
            private readonly int fadeFrames;
            private readonly AudioSystem owner;


            private readonly int startupFrames;
            private readonly int maximumQueuedFrames;
            private readonly int retainedQueuedFrames;
            private WasapiOut device = null!;


            private int flushRequested;
            private int recoveryFrames;
            private int underrunFrames;
            private float previousLeft;
            private float previousRight;
            private bool primed;
            private bool underrun;
            private bool initialized;

            public readonly int SampleRate;

            public AudioOutput(AudioSystem owner, int sampleRate) : base(sampleRate, 2)
            {
                this.owner = owner;
                SampleRate = sampleRate;
                startupFrames = sampleRate / 100;        // Prime 10 ms on playback start.
                maximumQueuedFrames = sampleRate * 30 / 1000;
                retainedQueuedFrames = sampleRate * 15 / 1000;
                fadeFrames = Math.Max(1, sampleRate / 1000);
            }

            public int Init()
            {
                if (initialized)
                    return 0;

                try
                {
                    device = new WasapiOut(AudioClientShareMode.Shared, true, 10);
                    device.Init(this);
                    device.Play();
                    initialized = true;
                    return 0;
                }
                catch (Exception)
                {
                    if (device != null)
                        device.Dispose();
                    device = null!;
                    return -2;
                }
            }

            public void Clear()
            {
                Interlocked.Exchange(ref flushRequested, 1);
            }

            public override int Read(float[] buffer, int offset, int sampleCount)
            {
                if (Interlocked.Exchange(ref flushRequested, 0) != 0)
                {
                    owner.NativeState->ReadFrame = Volatile.Read(ref owner.NativeState->WriteFrame);
                    primed = false;
                    underrun = false;
                    recoveryFrames = 0;
                    underrunFrames = 0;
                    previousLeft = 0;
                    previousRight = 0;
                }

                int read = owner.NativeState->ReadFrame;
                int write = Volatile.Read(ref owner.NativeState->WriteFrame);
                int available = write - read;

                // Bound host-device latency without disturbing the emulated DSP timeline.
                if (available > maximumQueuedFrames)
                {
                    Interlocked.Add(ref owner.DroppedPCMFrames, available - retainedQueuedFrames);
                    read = write - retainedQueuedFrames;
                    Volatile.Write(ref owner.NativeState->ReadFrame, read);
                    available = retainedQueuedFrames;
                    recoveryFrames = fadeFrames;
                    previousLeft = 0;
                    previousRight = 0;
                }

                if (!primed)
                {
                    if (available < startupFrames)
                    {
                        Array.Clear(buffer, offset, sampleCount);
                        return sampleCount;
                    }

                    primed = true;
                }

                int end = offset + sampleCount;
                for (int i = offset; i + 1 < end; i += 2)
                {
                    float left;
                    float right;

                    if (read != write)
                    {
                        int stereo = owner.samples[read & BufferMask];
                        read++;
                        left = (short)stereo;
                        right = (short)(stereo >> 16);

                        if (underrun)
                        {
                            underrun = false;
                            recoveryFrames = fadeFrames;
                            previousLeft = 0;
                            previousRight = 0;
                        }

                        if (recoveryFrames > 0)
                        {
                            float blend = (fadeFrames - recoveryFrames + 1) / (float)fadeFrames;
                            left *= blend;
                            right *= blend;
                            recoveryFrames--;
                        }
                    }
                    else
                    {
                        if (!underrun)
                        {
                            Interlocked.Increment(ref owner.UnderrunEvents);
                            underrun = true;
                            underrunFrames = fadeFrames;
                        }

                        if (underrunFrames > 0)
                        {
                            float fade = (underrunFrames - 1) / (float)fadeFrames;
                            left = previousLeft * fade;
                            right = previousRight * fade;
                            underrunFrames--;
                        }
                        else
                        {
                            left = 0;
                            right = 0;
                        }
                    }

                    previousLeft = left;
                    previousRight = right;
                    // Apply user gain after emulated mixing, once, with no amplification.
                    float gain = owner.Muted ? 0f : owner.Volume / 100f;
                    buffer[i] = left / 32768f * gain;
                    buffer[i + 1] = right / 32768f * gain;
                }

                if ((sampleCount & 1) != 0)
                    buffer[end - 1] = 0;

                Volatile.Write(ref owner.NativeState->ReadFrame, read);
                return sampleCount;
            }

            public void Dispose()
            {
                if (device == null)
                    return;

                if (initialized)
                    device.Stop();
                device.Dispose();
                device = null!;
                initialized = false;
            }
        }
    }
}


