using System;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace PX86
{
    // A console's shader and pipeline build during Init(), shown as one console line:
    //   [XBOX] Building shaders... 23%
    // A backend calls Begin before its renderer initializes and End after. In between, each
    // finished pipeline advances the line by its share. Outside a build the calls do nothing.
    // Shaders that load from their caches build nothing, and only get:
    //   [XBOX] Shaders already built
    public static class ShaderBuild
    {
        private static readonly object sync = new();
        private static string? console;
        private static double total, done;
        private static int shown;           // percent on the line, -1 before it is first drawn
        private static bool building;
        private static long started;

        // The build's share that is done, 0 to 1, also when everything loads from the caches.
        internal static volatile float Progress;

        // The driver keeps its own cache of compiled pipelines and does not say when it misses.
        // Loading everything takes a second or so: past this, it is compiling.
        private const double LoadingSeconds = 3;

        // One renderer's initialization as a build: its result, with the line completed.
        public static int Of(string name, double steps, Func<int> initialize)
        {
            int result = -2;
            Begin(name, steps);
            try { result = initialize(); }
            finally { End(result >= 0); }
            return result;
        }

        // 'steps' is the work ahead, in any unit the Step and Run calls then add up to.
        public static void Begin(string name, double steps)
        {
            lock (sync)
            {
                console = name;
                total = Math.Max(steps, 1);
                done = 0;
                shown = -1;
                building = false;
                Progress = 0;
                started = System.Diagnostics.Stopwatch.GetTimestamp();
            }
        }

        // A shader was not in the cache: from here on the line is drawn.
        public static void Building()
        {
            lock (sync) building = true;
            Step(0);
        }

        public static void Step(double steps = 1)
        {
            lock (sync)
            {
                if (console == null) return;
                done += steps;
                Progress = (float)Math.Clamp(done / total, 0, 1);
                building = building || System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds > LoadingSeconds;
                if (!building) return;
                // 100% belongs to End, once the renderer is ready.
                int percent = Math.Clamp((int)(done * 100 / total), 0, 99);
                if (percent <= shown) return;
                shown = percent;
                ConsoleOutput.PrintProgress(ConsoleColor.Cyan, $"[{console}] Building shaders... {percent}%");
            }
        }

        public static void End(bool succeeded)
        {
            lock (sync)
            {
                if (console == null) return;
                if (succeeded) Progress = 1;
                ConsoleOutput.PrintProgress(succeeded ? ConsoleColor.Cyan : ConsoleColor.Red, $"[{console}] " +
                    (!succeeded ? $"Building shaders... {Math.Max(shown, 0)}% Failed."
                    : building ? "Building shaders... 100% Done." : "Shaders already built"));
                ConsoleOutput.EndProgress();
                console = null;
            }
        }

        // Builds 'count' independent pipelines on up to 'threads' threads, in order: list the
        // slowest first, so none of them starts last and holds up the end. All of them together
        // advance the line by 'steps'. An exception in one is thrown here once the others stop.
        public static void Run(int count, int threads, double steps, Action<int> build)
        {
            if (count <= 0) { Step(steps); return; }
            Step(0);
            int next = 0;
            ExceptionDispatchInfo? failure = null;
            void Work()
            {
                try
                {
                    for (int i; Volatile.Read(ref failure) == null && (i = Interlocked.Increment(ref next) - 1) < count;)
                    {
                        build(i);
                        Step(steps / count);
                    }
                }
                catch (Exception exception)
                {
                    Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(exception), null);
                }
            }
            var workers = new Thread[Math.Clamp(Math.Min(count, threads), 1, Environment.ProcessorCount) - 1];
            for (int i = 0; i < workers.Length; i++)
            {
                workers[i] = new Thread(Work) { Name = "Shader build", IsBackground = true };
                workers[i].Start();
            }
            Work();
            foreach (Thread worker in workers) worker.Join();
            failure?.Throw();
        }
    }
}
