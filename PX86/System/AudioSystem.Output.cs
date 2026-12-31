using System;
using System.Threading;

namespace PX86
{
    public sealed unsafe partial class AudioSystem
    {
        // Single emulation-thread producer and single device callback consumer.
        // The endpoint format follows each console's output sample rate.
        //
        // Emulators deliver PCM in bursts (one emulated frame at a time) while the
        // device drains it in periods, so the queue level swings by about a burst plus
        // a period. The consumer measures that swing, primes to it (again after any
        // underrun), and holds the lowest level near a small margin by playing up to
        // 0.5% faster or slower (linear interpolation). Rate drift between the
        // emulated clock and the device is absorbed the same way. Only a real backlog
        // (uncapped speed, resume) is cut, with a fade.
        private sealed partial class AudioOutput : IDisposable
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

            private int flushRequested;
            private int recoveryFrames;
            private int underrunFrames;
            private float previousLeft;
            private float previousRight;
            private bool primed;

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

            public AudioOutput(AudioSystem owner, int sampleRate)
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

            // Fills what the device plays next.
            private void Read(Span<float> buffer)
            {
                int sampleCount = buffer.Length;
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
                for (int i = 0; i + 1 < sampleCount; i += 2)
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
                    buffer[sampleCount - 1] = 0;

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
            }
        }
    }
}
