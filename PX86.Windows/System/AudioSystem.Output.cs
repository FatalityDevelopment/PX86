using System;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PX86
{
    public sealed unsafe partial class AudioSystem
    {
        private sealed partial class AudioOutput
        {
            private WasapiOut? device;

            private sealed class Source(AudioOutput output) : WaveProvider32(output.SampleRate, 2)
            {
                public override int Read(float[] buffer, int offset, int sampleCount)
                {
                    output.Read(buffer.AsSpan(offset, sampleCount));
                    return sampleCount;
                }
            }

            public int Init()
            {
                try
                {
                    device = new WasapiOut(AudioClientShareMode.Shared, true, 10);
                    device.Init(new Source(this));
                    device.Play();
                    return 0;
                }
                catch (Exception)
                {
                    device?.Dispose();
                    device = null;
                    return -2;
                }
            }

            public void Dispose()
            {
                if (device == null) return;
                device.Stop();
                device.Dispose();
                device = null;
            }
        }
    }
}
