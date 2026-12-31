namespace PX86.XBOXEmulator.HWController
{
    // The hard disk as the debugger sees it (Debugger/Storage.cs).
    public sealed partial class IDE
    {
        // What is attached now; Folder: a FATX folder disk, else a raw image. Path null: nothing.
        internal (string? Path, bool Folder, long Size) HardDisk =>
            folderDisk is { } folder ? (folder.RootPath, true, hddLength) : hdd is { } image ? (image.Name, false, hddLength) : (null, false, 0);

        // A flush asked for by another thread while the console runs: the emulation thread owns the
        // disk, and does it between slices.
        private volatile bool flushPending;
        private bool flushed;
        private readonly ManualResetEventSlim flushDone = new();
        internal bool FlushPending => flushPending;
        internal void ServiceFlush()
        {
            flushed = FlushMedia();
            flushPending = false;
            flushDone.Set();
        }

        // Another thread. running: whether the emulation thread still turns.
        internal bool RequestFlush(Func<bool> running)
        {
            flushDone.Reset();
            flushPending = true;
            long deadline = Environment.TickCount64 + 5000;
            while (running() && Environment.TickCount64 < deadline)
            {
                if (flushDone.IsSet) return flushed;
                Thread.SpinWait(16);
            }
            if (!flushPending) return flushed;
            flushPending = false;
            if (!running()) return FlushMedia();
            LastError = "The console did not reach a point to flush at.";
            return false;
        }
    }
}
