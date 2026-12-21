namespace PX86.XBOXEmulator.HWController
{
    // Host output of the APU's PCM stream. The MCPX APU (GP, or EP when the
    // encoder runs) writes the analog PCM ring that the ACI PCM channel plays.
    // Emulated, the ACI read position and the APU write position keep the
    // phase the guest driver gave them at stream start, and a driver that
    // starts the ACI at the ring base while the EP's first output arrives a
    // few blocks later (e.g. a 0x600-byte cursor lead, first EP output
    // ~546 frames in) leaves the reader ahead of the writer for good: every 256-frame
    // EP block then lands partly on samples already played, which sounds as
    // loud static until the game restarts the stream. The host therefore hears
    // the bytes the APU writes into the ring, in write order, through a short
    // jitter buffer, as a hardware monitor of the APU output would. All guest
    // visible ACI state (positions, descriptors, interrupts) still follows the
    // ring reads in Sample. A ring the APU does not feed (CPU-written PCM)
    // keeps playing the samples the ACI reads.
    public sealed unsafe partial class AC97
    {
        private const int MonitorBytes = 1 << 16;           // 16384 stereo frames
        private const int MonitorPrime = 512 * 4;           // start latency: two EP blocks
        private const int MonitorLimit = 4096 * 4;          // drop back to the prime level beyond this
        private const ulong MonitorTimeout = 4096;          // frames without an APU write: ring playback
        private readonly byte[] monitor = new byte[MonitorBytes];
        private int monitorRead, monitorCount;
        private bool monitorPlaying;
        private ulong monitorFrame, monitorLastWrite = ulong.MaxValue;
        private uint ringStart, ringEnd; // byte range of the PCM descriptor buffers

        private void ResetMonitor()
        {
            monitorRead = monitorCount = 0; monitorPlaying = false;
            monitorLastWrite = ulong.MaxValue;
        }

        // The PCM descriptor buffers, recomputed when a descriptor is loaded.
        private void UpdateRing(byte* memory)
        {
            uint start = uint.MaxValue, end = 0;
            for (uint i = 0; i < 32; i++)
            {
                uint descriptor = pcm.BDL + i * 8;
                if (descriptor < pcm.BDL || descriptor > Memory.RAM.SIZE_RAM - 8) break;
                uint address = *(uint*)(memory + descriptor) & ~1u, length = *(ushort*)(memory + descriptor + 4);
                if (length != 0 && (ulong)address + length * 2 <= Memory.RAM.SIZE_RAM)
                { start = Math.Min(start, address); end = Math.Max(end, address + length * 2); }
                if (i == pcm.LVI) break;
            }
            if (end > start) { ringStart = start; ringEnd = end; }
        }

        // APU DMA wrote guest RAM [target, target + count): keep what lands in the ring.
        internal void MonitorWrite(uint target, byte* bytes, int count)
        {
            if ((pcm.Control & 1) == 0 || ringEnd <= ringStart) return;
            ulong first = Math.Max(target, ringStart), last = Math.Min((ulong)target + (uint)count, ringEnd);
            if (last <= first) return;
            if (monitorLastWrite == ulong.MaxValue || monitorFrame - monitorLastWrite >= MonitorTimeout) ResetMonitor();
            monitorLastWrite = monitorFrame;
            for (ulong at = first; at < last; at++)
            {
                if (monitorCount == MonitorBytes) { monitorRead = (monitorRead + 4) & (MonitorBytes - 1); monitorCount -= 4; }
                monitor[(monitorRead + monitorCount) & (MonitorBytes - 1)] = bytes[at - target];
                monitorCount++;
            }
        }

        // One host frame for a frame the ACI played; false: play the ring sample.
        private bool MonitorFrame(out short left, out short right)
        {
            left = right = 0;
            if (monitorLastWrite == ulong.MaxValue || monitorFrame - monitorLastWrite >= MonitorTimeout) return false;
            if (monitorCount > MonitorLimit)
            {
                int drop = (monitorCount - MonitorPrime) & ~3;
                monitorRead = (monitorRead + drop) & (MonitorBytes - 1); monitorCount -= drop;
            }
            if (!monitorPlaying) monitorPlaying = monitorCount >= MonitorPrime;
            if (!monitorPlaying || monitorCount < 4) { monitorPlaying = false; return true; } // underrun: silence, prime again
            int at = monitorRead;
            left = (short)(monitor[at] | monitor[(at + 1) & (MonitorBytes - 1)] << 8);
            right = (short)(monitor[(at + 2) & (MonitorBytes - 1)] | monitor[(at + 3) & (MonitorBytes - 1)] << 8);
            monitorRead = (at + 4) & (MonitorBytes - 1); monitorCount -= 4;
            return true;
        }
    }
}
