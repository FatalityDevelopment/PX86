using System;

namespace PX86
{
    // Builds the pipelines of every console ahead of its first game, one console after another.
    // The menu starts and stops it and shows the entries; the host thread, which owns the
    // consoles, runs it. A console is initialized for its build, which leaves the finished
    // pipelines in the caches, and shuts down again to give its memory back.
    internal static class PipelineBuild
    {
        internal const string Command = "build_pipelines";
        internal enum State { Waiting, Building, Done, Failed }

        internal sealed class Entry(Consoles type, string name)
        {
            internal readonly Consoles Type = type;
            internal readonly string Name = name;
            internal volatile State State;
            internal float Progress => State switch { State.Building => ShaderBuild.Progress, State.Done => 1, _ => 0 };
        }

        internal static Entry[] Entries { get; private set; } = [];
        internal static volatile bool Running, Stopping;

        // The list as it is before a build. One that still runs is kept.
        internal static void Prepare()
        {
            if (!Running) Entries = GameConsole.RegisteredConsoles().Where(console => GameConsole.CheckProcessor(console.Type) == 0)
                .Select(console => new Entry(console.Type, console.Name)).ToArray();
        }

        internal static bool Start()
        {
            if (Running) return true;
            Stopping = false;
            Running = true;
            // Not from the result alone: the build may already be over when this returns.
            bool sent = CrossThreadCMD.SendUI(Command);
            if (!sent) Running = false;
            return sent;
        }

        // The console that is being built is still completed.
        internal static void Stop() => Stopping = true;

        internal static void Run(GraphicsSystem graphics, Func<bool> open)
        {
            try
            {
                foreach (Entry entry in Entries)
                {
                    if (Stopping || !open()) return;
                    if (GameConsole.IsInitialized(entry.Type)) { entry.State = State.Done; continue; }
                    ShaderBuild.Progress = 0;
                    entry.State = State.Building;
                    entry.State = Build(entry, graphics) ? State.Done : State.Failed;
                }
            }
            finally { Running = false; }
        }

        // One that fails does not keep the others from theirs. Its first start tries again and says why.
        private static bool Build(Entry entry, GraphicsSystem graphics)
        {
            try
            {
                // The pipelines come before what else a console needs, such as a BIOS file that is gone.
                bool built = GameConsole.EnsureInitialized(entry.Type) == 0 || ShaderBuild.Progress >= 1;
                GameConsole.ShutDown(entry.Type);
                graphics.ClearConsoleCallbacks();
                graphics.LinkResize(null);
                return built;
            }
            catch (Exception exception)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, $"The pipelines of the {entry.Name} were not built: {exception.Message}");
                return false;
            }
            finally { GameConsole.ReleaseMemory(shutDown: true); }
        }
    }
}
