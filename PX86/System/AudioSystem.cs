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

        // Single emulation-thread producer and single WASAPI callback consumer.
        // The endpoint format follows each console's output sample rate.
        //
        // Emulators deliver PCM in bursts (one emulated frame at a time) while the
        // device drains it in periods, so the queue level swings by about a burst plus
        // a period. The consumer measures that swing, primes to it (again after any
        // underrun), and holds the lowest level near a small margin by playing up to
        // 0.5% faster or slower (linear interpolation). Rate drift between the
        // emulated clock and the device is absorbed the same way. Only a real backlog
        // (uncapped speed, resume) is cut, with a fade.
        private sealed class AudioOutput : WaveProvider32, IDisposable
        {
            private const int BufferFrames = 8192;
            private const int BufferMask = BufferFrames - 1;
            private const double MaximumRateAdjust = 0.005;
            private readonly int fadeFrames;
            private readonly AudioSystem owner;


            private readonly int startupFrames;
            private readonly int marginFrames;
            private readonly int maximumQueuedFrames;
            private readonly int retainedQueuedFrames;
            private readonly int windowFrames;
            private WasapiOut device = null!;


            private int flushRequested;
            private int recoveryFrames;
            private int underrunFrames;
            private float previousLeft;
            private float previousRight;
            private bool primed;
            private bool initialized;

            private int captured, lastWrite;
            private long silentFrames, silentTime;

            // Resampler: output lies between frames a and b at fraction phase.
            private bool haveFrames;
            private double phase;
            private double rate = 1.0;
            private double speed = 1.0;
            private int speedPercent = 100;
            private int speedPlayed, speedWritten;
            private float aLeft, aRight, bLeft, bRight;

            // Queue level over the current measurement window.
            private int windowHigh;
            private int windowLow = int.MaxValue;
            private int windowConsumed;
            private int swing;

            public readonly int SampleRate;

            public AudioOutput(AudioSystem owner, int sampleRate) : base(sampleRate, 2)
            {
                this.owner = owner;
                SampleRate = sampleRate;
                startupFrames = sampleRate / 100;        // Prime 10 ms on playback start.
                marginFrames = sampleRate * 8 / 1000;    // Lowest queue level to hold.
                maximumQueuedFrames = sampleRate * 120 / 1000;
                retainedQueuedFrames = sampleRate * 15 / 1000;
                windowFrames = sampleRate / 4;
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

            private void ResetWindow()
            {
                windowHigh = 0;
                windowLow = int.MaxValue;
                windowConsumed = 0;
            }

            // The level to fill before playing: the measured swing plus the margin.
            private int PrimeFrames() =>
                Math.Clamp(swing + marginFrames, startupFrames, maximumQueuedFrames / 2);

            // Under Turbo the console makes its sound faster or slower, and it is played at that pace.
            // A console that does not reach the speed, or has no limit, is played at what it makes.
            private void FollowTurbo(int write, int frames)
            {
                int percent = Turbo.Speed;
                if (percent != speedPercent)
                {
                    speedPercent = percent;
                    rate = speed = percent == Turbo.Unlimited ? 1.0 : percent / 100.0;
                    speedPlayed = 0;
                    speedWritten = write;
                    ResetWindow();
                    return;
                }
                if (percent is > 0 and <= 100) return;
                speedPlayed += frames;
                if (speedPlayed < windowFrames) return;
                double made = (write - speedWritten) / (double)speedPlayed;
                double wanted = percent == Turbo.Unlimited ? Turbo.FastestSpeed / 100.0 : percent / 100.0;
                double next = made < wanted * 0.97 ? Math.Max(made, 0.1) : wanted;
                speedPlayed = 0;
                speedWritten = write;
                if (Math.Abs(next - speed) <= speed * 0.02) return;
                rate = speed = next;
            }

            // A console can run without making sound: the media clock then follows the silence played.
            private void CountSilence(int write, int frames)
            {
                if (write != lastWrite)
                {
                    lastWrite = write;
                    silentFrames = silentTime = 0;
                    return;
                }
                silentFrames += frames;
                if (silentFrames < SampleRate / 4) return;
                long time = silentFrames * 48000 / SampleRate;
                Interlocked.Add(ref owner.captureBase, time - silentTime);
                silentTime = time;
            }

            private bool NextFrame(ref int read, int write, out float left, out float right)
            {
                if (!haveFrames)
                {
                    if (write - read < 2)
                    {
                        left = right = 0;
                        return false;
                    }
                    int first = owner.samples[read & BufferMask];
                    int second = owner.samples[(read + 1) & BufferMask];
                    read += 2;
                    windowConsumed += 2;
                    aLeft = (short)first;
                    aRight = (short)(first >> 16);
                    bLeft = (short)second;
                    bRight = (short)(second >> 16);
                    phase = 0;
                    haveFrames = true;
                }
                while (phase >= 1.0)
                {
                    if (read == write)
                    {
                        left = right = 0;
                        return false;
                    }
                    int stereo = owner.samples[read & BufferMask];
                    read++;
                    windowConsumed++;
                    aLeft = bLeft;
                    aRight = bRight;
                    bLeft = (short)stereo;
                    bRight = (short)(stereo >> 16);
                    phase -= 1.0;
                }
                float t = (float)phase;
                left = aLeft + (bLeft - aLeft) * t;
                right = aRight + (bRight - aRight) * t;
                phase += rate;
                return true;
            }

            public override int Read(float[] buffer, int offset, int sampleCount)
            {
                if (Interlocked.Exchange(ref flushRequested, 0) != 0)
                {
                    owner.NativeState->ReadFrame = Volatile.Read(ref owner.NativeState->WriteFrame);
                    primed = false;
                    recoveryFrames = 0;
                    underrunFrames = 0;
                    previousLeft = 0;
                    previousRight = 0;
                    haveFrames = false;
                    rate = speed;
                    swing = 0;
                    ResetWindow();
                }

                int read = owner.NativeState->ReadFrame;
                int write = Volatile.Read(ref owner.NativeState->WriteFrame);
                int available = write - read;
                FollowTurbo(write, sampleCount / 2);
                if (AudioTap.Reading && available > 0) AudioTap.Write(owner.samples, read, write, SampleRate);
                if (GameConsole.Recorder.Active && available > 0)
                {
                    int from = unchecked(captured - read) > 0 && unchecked(write - captured) >= 0 ? captured : read;
                    GameConsole.Recorder.Audio(owner.samples, from, write, SampleRate, owner.captureBase,
                        owner.Muted ? 0 : owner.Volume / 3276800f);
                    captured = write;
                }
                CountSilence(write, sampleCount / 2);

                // Bound host-device latency without disturbing the emulated DSP timeline.
                if (available > maximumQueuedFrames)
                {
                    int retain = Math.Max(retainedQueuedFrames, PrimeFrames());
                    Interlocked.Add(ref owner.DroppedPCMFrames, available - retain);
                    read = write - retain;
                    Volatile.Write(ref owner.NativeState->ReadFrame, read);
                    available = retain;
                    recoveryFrames = fadeFrames;
                    previousLeft = 0;
                    previousRight = 0;
                    haveFrames = false;
                    ResetWindow();
                }

                if (!primed && available >= PrimeFrames())
                {
                    primed = true;
                    recoveryFrames = fadeFrames;
                    ResetWindow();
                }
                if (primed && available > windowHigh)
                    windowHigh = available;

                int playbackStart = read;
                int end = offset + sampleCount;
                for (int i = offset; i + 1 < end; i += 2)
                {
                    float left;
                    float right;

                    if (primed && NextFrame(ref read, write, out left, out right))
                    {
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
                        if (primed)
                        {
                            // Ran dry: fade out, then wait for a full prime again.
                            Interlocked.Increment(ref owner.UnderrunEvents);
                            primed = false;
                            underrunFrames = fadeFrames;
                            // Grow the prime when a dry spell shows it was too small;
                            // completed windows bring it back to the measured swing.
                            swing = Math.Max(swing, windowHigh);
                            ResetWindow();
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

                owner.NativeState->ConsumedStereoFrames += unchecked((uint)(read - playbackStart));
                Volatile.Write(ref owner.NativeState->ReadFrame, read);

                if (primed)
                {
                    // The level left after this period is the window's low point.
                    int remaining = write - read;
                    if (remaining < windowLow)
                        windowLow = remaining;
                    if (windowConsumed >= windowFrames)
                    {
                        swing = Math.Max(0, windowHigh - windowLow);
                        // Remove the low point's distance from the margin over about two seconds.
                        double adjust = (windowLow - marginFrames) / (2.0 * SampleRate);
                        rate = speed * (1.0 + Math.Clamp(adjust, -MaximumRateAdjust, MaximumRateAdjust));
                        ResetWindow();
                    }
                }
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
