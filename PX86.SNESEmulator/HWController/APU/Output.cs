using System;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PX86.SNESEmulator.HWController
{
    // The DSP produces 32 kHz stereo PCM; WASAPI consumes it on the host audio clock.
    // The callback owns the queue's read position, and the SMP owns its write position.
    public sealed class AudioOutput : WaveProvider32, IDisposable
    {
        private const int SampleRate = 32000;
        private const int BufferFrames = 8192;
        private const int BufferMask = BufferFrames - 1;
        private const int StartupFrames = 320;
        private const int MaximumQueuedFrames = 960;
        private const int RetainedQueuedFrames = 480;
        private const int FadeFrames = 32;

        private readonly int[] samples = new int[BufferFrames];
        private WasapiOut device = null!;
        private int readFrame;
        private int writeFrame;
        private int flushRequested;
        private int recoveryFrames;
        private int underrunFrames;
        private float previousLeft;
        private float previousRight;
        private bool primed;
        private bool underrun;
        private bool initialized;
        public int Result;

        public AudioOutput() : base(SampleRate, 2)
        {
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
                Result = 0;
                return 0;
            }
            catch (Exception)
            {
                if (device != null)
                    device.Dispose();
                device = null!;
                Result = -2;
                return Result;
            }
        }

        public void Push(short left, short right)
        {
            int write = writeFrame;
            if (write - Volatile.Read(ref readFrame) >= BufferFrames - 1)
                return;

            samples[write & BufferMask] = (ushort)left | (right << 16);
            Volatile.Write(ref writeFrame, write + 1);
        }

        public void Clear()
        {
            Interlocked.Exchange(ref flushRequested, 1);
        }

        public override int Read(float[] buffer, int offset, int sampleCount)
        {
            if (Interlocked.Exchange(ref flushRequested, 0) != 0)
            {
                readFrame = Volatile.Read(ref writeFrame);
                primed = false;
                underrun = false;
                recoveryFrames = 0;
                underrunFrames = 0;
                previousLeft = 0;
                previousRight = 0;
            }

            int read = readFrame;
            int write = Volatile.Read(ref writeFrame);
            int available = write - read;

            // Bound host-device latency without disturbing the emulated DSP timeline.
            if (available > MaximumQueuedFrames)
            {
                read = write - RetainedQueuedFrames;
                Volatile.Write(ref readFrame, read);
                available = RetainedQueuedFrames;
                recoveryFrames = FadeFrames;
                previousLeft = 0;
                previousRight = 0;
            }

            if (!primed)
            {
                if (available < StartupFrames)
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
                    int stereo = samples[read & BufferMask];
                    read++;
                    left = (short)stereo;
                    right = (short)(stereo >> 16);

                    if (underrun)
                    {
                        underrun = false;
                        recoveryFrames = FadeFrames;
                        previousLeft = 0;
                        previousRight = 0;
                    }

                    if (recoveryFrames > 0)
                    {
                        float blend = (FadeFrames - recoveryFrames + 1) / (float)FadeFrames;
                        left *= blend;
                        right *= blend;
                        recoveryFrames--;
                    }
                }
                else
                {
                    if (!underrun)
                    {
                        underrun = true;
                        underrunFrames = FadeFrames;
                    }

                    if (underrunFrames > 0)
                    {
                        float fade = (underrunFrames - 1) / (float)FadeFrames;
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
                buffer[i] = left / 32768f;
                buffer[i + 1] = right / 32768f;
            }

            if ((sampleCount & 1) != 0)
                buffer[end - 1] = 0;

            Volatile.Write(ref readFrame, read);
            return sampleCount;
        }

        public void Dispose()
        {
            if (!initialized)
                return;

            initialized = false;
            device.Stop();
            device.Dispose();
            device = null!;
        }
    }
}
