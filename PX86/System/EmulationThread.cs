using System.Runtime.ExceptionServices;

namespace PX86
{
    // Work for the running console's own thread, done between two slices: the point where a pause
    // stops too, so the machine is whole and nothing else touches it. Whoever hands the work over
    // waits until it is done, so what it changed is there when the caller goes on.
    public static class EmulationThread
    {
        // Taken once, by whichever thread runs it.
        private sealed class Call(Action work)
        {
            private int taken;
            internal readonly ManualResetEventSlim Done = new();
            internal Exception? Error;
            internal bool Take() => Interlocked.Exchange(ref taken, 1) == 0;
            internal void Run()
            {
                serving = true;
                try { work(); }
                catch (Exception error) { Error = error; }
                finally { serving = false; }
                Done.Set();
            }
        }

        private static readonly object turn = new();
        private static volatile Call? waiting;
        [ThreadStatic] private static bool serving;

        // Whether this thread has the machine to itself although the console runs.
        public static bool Serving => serving;

        // The console's run loop tests this every slice and calls Serve.
        public static bool Waiting => waiting != null;
        public static void Serve()
        {
            Call? call = waiting;
            waiting = null;
            if (call?.Take() == true) call.Run();
        }

        // Runs `work` on the console's thread, or on this one once `stopped` says that no thread
        // runs the machine (it paused or closed meanwhile). An exception of the work is thrown here.
        public static void Run(Func<bool> stopped, Action work)
        {
            if (serving) { work(); return; }
            // The console's thread may need the memory pages while this one waits for it.
            int held = 0;
            while (Monitor.IsEntered(UnifiedMemory.PageLock)) { Monitor.Exit(UnifiedMemory.PageLock); held++; }
            Call call = new(work);
            try
            {
                lock (turn)
                {
                    long deadline = Environment.TickCount64 + 5000;
                    while (true)
                    {
                        if (stopped())
                        {
                            if (call.Take()) call.Run();
                            else while (!call.Done.IsSet) Thread.SpinWait(16);
                            break;
                        }
                        waiting = call; // posted again after it was taken, it does nothing
                        if (call.Done.IsSet) break;
                        Thread.SpinWait(16);
                        if (Environment.TickCount64 > deadline && call.Take())
                        {
                            waiting = null;
                            throw new InvalidOperationException("The console does not answer");
                        }
                    }
                    waiting = null;
                }
            }
            finally { while (held-- > 0) Monitor.Enter(UnifiedMemory.PageLock); }
            if (call.Error != null) ExceptionDispatchInfo.Throw(call.Error);
        }
    }
}
