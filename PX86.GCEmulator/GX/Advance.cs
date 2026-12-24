using System.Diagnostics;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        public int Advance(ulong cycles)
        {
            bool metrics = SystemMetrics.Enabled;
            int result;
            // A deferred EFB copy resolved outside the renderer failed there.
            if (Memory.RAM.GpuResolveError < 0)
            {
                result = Memory.RAM.GpuResolveError;
                Memory.RAM.GpuResolveError = 0;
                return result;
            }

            if (resolveReadyThrough != 0)
            {
                result = ResolveReadyCopies();
                if (result < 0) return result;
            }

            if (RenderScaleChanged)
            {
                result = UpdateRenderScale();
                if (result < 0) return result;
            }

            // Preserve FIFO ordering: pending CPU EFB writes retire before
            // the normal CP FIFO drain. No work or stopwatch on empty epochs.
            if (pendingEfbWrites.Count != 0)
            {
                long started = metrics ? Stopwatch.GetTimestamp() : 0;
                result = DrainEfbWrites();
                if (metrics) SystemMetrics.Mark(ref SystemMetrics.Gx, -1, started);
                if (result < 0) return result;
            }

            // The ordinary idle state is by far the most common one across
            // 2,048-cycle slices. Do not enter CP or time a no-op FIFO drain.
            if ((Memory.RAM.HW_REGS[HWController.CP.STATUS_CONTROL] & 1) != 0 &&
                (Memory.RAM.HW_REGS[HWController.CP.FIFO_DISTANCE] != 0 ||
                 HWController.CP.ReadPosition != 32 || HWController.CP.ListRemaining != 0))
            {
                long started = metrics ? Stopwatch.GetTimestamp() : 0;
                result = HWController.CP.Advance();
                if (metrics) SystemMetrics.Mark(ref SystemMetrics.Cp, -1, started);
                if (result < 0)
                {
                    ErrorContext = HWController.CP.LastError;
                    return result;
                }
            }

            if (HWController.PE.EfbReadPending)
            {
                uint address = HWController.PE.EfbReadAddress;
                result = ReadEfbPixel((int)((address >> 2) & 1023), (int)((address >> 12) & 1023),
                    (address & 0x400000) != 0, out uint pixel);
                if (result < 0) return result;
                HWController.PE.EfbReadValue = pixel;
                HWController.PE.EfbReadReady = true;
                HWController.PE.EfbReadPending = false;
            }

            long viStart = metrics ? Stopwatch.GetTimestamp() : 0;
            HWController.VI.Advance(cycles);
            if (metrics) SystemMetrics.Mark(ref SystemMetrics.Vi, -1, viStart);

            // VI can queue a field during Advance. Process it in this same
            // slice, but never enter Vulkan presentation when no field is due.
            if (!frameQueued && !dirty) return 0;
            long presentStart = metrics ? Stopwatch.GetTimestamp() : 0;
            result = PresentPending();
            if (metrics) SystemMetrics.Mark(ref SystemMetrics.Present, -1, presentStart);
            return result;
        }
    }
}
