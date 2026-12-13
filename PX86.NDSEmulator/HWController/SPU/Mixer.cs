using System.Numerics;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class SPU
    {
        public int Advance(int cycles)
        {
            // Sound timers count at half the ARM7 clock. Split at actual timer
            // events, so capture and playback observe the same sample timeline.
            while (cycles > 0)
            {
                int elapsed = Math.Min(cycles, 1024 - outputCycles);
                {
                    for (uint active = activeChannels; active != 0; active &= active - 1)
                        elapsed = Math.Min(elapsed, channels[BitOperations.TrailingZeroCount(active)].Remaining);
                    for (int i = 0; i < 2; i++)
                        if ((captures[i].Control & 0x80) != 0)
                            elapsed = Math.Min(elapsed, captures[i].Remaining);
                    for (uint active = activeChannels; active != 0; active &= active - 1)
                    {
                        int i = BitOperations.TrailingZeroCount(active);
                        ref Channel c = ref channels[i];
                        c.Remaining -= elapsed;
                        if (c.Remaining != 0) continue;
                        c.Remaining = 2 * (65536 - c.Timer);
                        int result = AdvanceChannel(i, ref c);
                        if (result < 0) return result;
                        if ((c.Control & 0x80000000) == 0) activeChannels &= ~(1u << i);
                    }
                    for (int i = 0; i < 2; i++)
                    {
                        ref Capture c = ref captures[i];
                        if ((c.Control & 0x80) == 0) continue;
                        c.Remaining -= elapsed;
                        if (c.Remaining != 0) continue;
                        c.Remaining = 2 * (65536 - channels[i * 2 + 1].Timer);
                        int result = CaptureSample(i, ref c);
                        if (result < 0) return result;
                    }
                }
                cycles -= elapsed;
                outputCycles += elapsed;
                if (outputCycles != 1024) continue;
                outputCycles = 0;
                if (speakerEnabled && (control & 0x8000) != 0)
                {
                    Mix(out int left, out int right, out int ch1, out int ch3);
                    left = ((control >> 8) & 3) switch { 1 => ch1, 2 => ch3, 3 => ch1 + ch3, _ => left };
                    right = ((control >> 10) & 3) switch { 1 => ch1, 2 => ch3, 3 => ch1 + ch3, _ => right };
                    int volume = control & 127;
                    if (volume == 127) volume = 128;
                    Left = (short)((Math.Clamp(((left * volume) >> 13) + bias, 0, 1023) - 512) << 6);
                    Right = (short)((Math.Clamp(((right * volume) >> 13) + bias, 0, 1023) - 512) << 6);
                }
                else Left = Right = 0;
                GameConsole.Audio.Push(Left, Right);
            }
            return 0;
        }

        private static int ChannelOutput(ref Channel c)
        {
            int volume = (int)(c.Control & 127);
            if (volume == 127) volume = 128;
            int divider = (int)((c.Control >> 8) & 3);
            return ((c.Sample * volume) >> 7) >> (divider == 3 ? 4 : divider);
        }

        private void Mix(out int left, out int right, out int ch1, out int ch3)
        {
            left = right = 0;
            ch1 = ChannelOutput(ref channels[1]);
            ch3 = ChannelOutput(ref channels[3]);
            for (int i = 0; i < 16; i++)
            {
                ref Channel c = ref channels[i];
                if (i == 1 && ((control & 0x1000) != 0 || (captures[0].Control & 0x81) == 0x81)) continue;
                if (i == 3 && ((control & 0x2000) != 0 || (captures[1].Control & 0x81) == 0x81)) continue;
                int sample = ChannelOutput(ref c);
                if (i == 0 && (c.Control & 0x80000000) != 0 && (captures[0].Control & 0x81) == 0x81 && (control & 0x1000) == 0) sample += ch1;
                if (i == 2 && (c.Control & 0x80000000) != 0 && (captures[1].Control & 0x81) == 0x81 && (control & 0x2000) == 0) sample += ch3;
                int pan = (int)((c.Control >> 16) & 127);
                if (pan == 127) pan = 128;
                left += (sample * (128 - pan)) >> 7;
                right += (sample * pan) >> 7;
            }
        }

        private int CaptureSample(int index, ref Capture c)
        {
            int sample;
            if ((c.Control & 2) != 0)
            {
                int a = ChannelOutput(ref channels[index * 2]);
                int b = ChannelOutput(ref channels[index * 2 + 1]);
                sample = (c.Control & 1) != 0 ? (short)(a + b) : a < 0 && b < 0 ? -32768 : a;
            }
            else
            {
                Mix(out int left, out int right, out _, out _);
                sample = Math.Clamp(index == 0 ? left : right, -32768, 32767);
            }
            bool pcm8 = (c.Control & 8) != 0;
            ErrorAddress = c.Destination + (uint)c.Offset;
            int result = tlb.TLB_Write(ErrorAddress, pcm8 ? 8 : 16, pcm8 ? (byte)(sample >> 8) : (ushort)sample);
            if (result < 0) return result;
            c.Offset += pcm8 ? 1 : 2;
            if (c.Offset >= Math.Max(1, (int)c.Length) * 4)
            {
                c.Offset = 0;
                if ((c.Control & 4) != 0) c.Control &= 0x7F;
            }
            return 0;
        }
    }
}
