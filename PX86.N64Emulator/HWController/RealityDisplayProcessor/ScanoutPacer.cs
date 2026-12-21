namespace PX86.N64Emulator.HWController
{
    // Presentation only. A full sync just before or after the VI interrupt can
    // turn a two-retrace render interval into alternating short and long holds.
    internal struct ScanoutPacer
    {
        private double? lastSync;
        private bool twoRetraces;
        private uint? origin;
        private ulong writes;
        private bool justDisplayed, queued;

        internal void FullSync(double retrace)
        {
            twoRetraces = lastSync.HasValue && retrace - lastSync.Value is >= 1.5 and < 2.5;
            lastSync = retrace;
        }

        // True means blit the existing VI image before overwriting it. The
        // image queued on an early swap is always shown next, even if another
        // swap arrives. A repeated scanout drains the queue without a drop.
        internal bool PresentPrevious(ulong retrace, uint address, ulong scanoutWrites, bool progressive)
        {
            bool swap = origin.HasValue && address != origin;
            bool inPlace = scanoutWrites != writes;
            bool early = swap && justDisplayed && progressive && !inPlace &&
                         twoRetraces && retrace - lastSync.GetValueOrDefault() < 2;
            bool previous = queued || early;
            justDisplayed = queued || (swap && !previous);
            queued = previous && (swap || inPlace);
            origin = address;
            writes = scanoutWrites;
            return previous;
        }
    }
}
