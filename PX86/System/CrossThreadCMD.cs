using System.Runtime.CompilerServices;

namespace PX86
{
    // Two independent single-slot mailboxes. Producer writes payload before the
    // volatile ready/command field; consumer reads it before acknowledging.
    public static class CrossThreadCMD
    {
        // UI -> host core. UI_MSG_READY is published LAST by the UI producer.
        public static volatile string UI_MSG = "";
        public static volatile string UI_FILE_NAME = "";
        public static volatile string UI_GAME_TITLE = "";
        public static volatile int UI_STATE_SLOT = -1;
        public static volatile bool UI_MSG_READY;
        // Wakes the host core for it, which otherwise only looks every few milliseconds.
        internal static readonly System.Threading.AutoResetEvent UISignal = new(false);
        // A resumed session can hit a breakpoint before the caller sees Running.
        internal static int ResumeCompletions;
        // Counted before the paused console runs on: ahead of the completions, a console still marked
        // paused has not begun, or has just stopped and is on its way out.
        internal static int ResumeStarts;
        // UI commands the owner thread has finished (a launch finishes when its game stops).
        internal static int UICompletions;
        // The owner thread is on one of them (a launch being prepared shows no running game yet).
        internal static volatile bool UIHandling;
        private static volatile bool UI_ACK_PENDING;
        private static volatile bool UI_ACK_READY;
        private static volatile bool UI_ACK_SUCCESS;

        // Only media operations require a completion result before the next disc command.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Ack(bool success)
        {
            UI_ACK_SUCCESS = success;
            UI_ACK_READY = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ReadAck(out bool success)
        {
            success = false;
            if (!UI_ACK_PENDING || !UI_ACK_READY) return false;
            success = UI_ACK_SUCCESS;
            UI_ACK_READY = false;
            UI_ACK_PENDING = false;
            return true;
        }

        // A state reply must identify the exact operation, even when the same
        // slot is overwritten. The ordinary UI commands need no completion.
        private sealed record StateRequest(IConsoleBackend Owner, string Path, bool Save)
        {
            internal readonly TaskCompletionSource<bool> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        private static StateRequest? pendingState;

        internal static Task<bool>? QueueState(IConsoleBackend owner, string path, bool save, bool paused)
        {
            var request = new StateRequest(owner, path, save);
            if (Interlocked.CompareExchange(ref pendingState, request, null) != null) return null;
            if (SendState(path, save, paused)) return request.Result.Task;
            Interlocked.CompareExchange(ref pendingState, null, request);
            return null;
        }

        // A paused console reads no GameCMD: its thread waits in the host core, which does the transfer at once.
        internal static bool SendState(string path, bool save, bool paused) => paused
            ? SendUI(save ? "save_paused" : "load_paused", path) : SendGame(save ? CMD.SaveState : CMD.LoadState, path);

        // One sent just as the console paused.
        internal static void FinishState(IConsoleBackend console)
        {
            if (GameCMD is not ((int)CMD.SaveState or (int)CMD.LoadState)) return;
            bool save = GameCMD == (int)CMD.SaveState;
            string path = GameMSG;
            GameCMD = (int)CMD.None;
            TransferPaused(console, path, save);
        }

        internal static void TransferPaused(IConsoleBackend console, string path, bool save)
        {
            bool done = TransferState(console, path, save);
            ConsoleOutput.PrintLine(done ? ConsoleColor.Green : ConsoleColor.Red, $"State {(save ? "save" : "load")} {(done ? "completed" : "failed")}: {path}");
        }

        internal static void CancelState(Task<bool> task)
        {
            var request = Volatile.Read(ref pendingState);
            if (request?.Result.Task == task) Interlocked.CompareExchange(ref pendingState, null, request);
        }

        public static bool TransferState(IConsoleBackend owner, string path, bool save)
        {
            var request = Volatile.Read(ref pendingState);
            bool reply = request != null && ReferenceEquals(request.Path, path) && request.Save == save;
            bool success = false;
            try
            {
                if (reply && owner != request!.Owner) return false;
                // A concurrent debugger read or step must see a complete state.
                lock (UnifiedMemory.PageLock)
                    return success = owner.TransferState(path, save);
            }
            finally
            {
                if (save)
                {
                    if (success) owner.SidePanel.SaveStateComplete();
                    else owner.SidePanel.SaveStateFailed();
                }
                if (reply)
                {
                    Interlocked.CompareExchange(ref pendingState, null, request);
                    request!.Result.TrySetResult(success);
                }
            }
        }

        // UI -> running console. GameCMD is published LAST by the producer.
        public enum CMD
        {
            None,
            SaveState,
            LoadState,
            MemoryDump,
            DumpCompare,
            DumpCompare2,
            DumpCompare3,
            RecordSession,
            SwapEeMode,
            SendKeyboardInput,
            Stop,
            Resume,
            Restart,
            Restarted,
            Pause,
            Exit,
            EjectSwapDisc,
            HotSwapDisc,
            ControllerPadState,
            ControllerAnalogMode
        }
        public static volatile string GameMSG = "";
        public static volatile int GameCMD;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool SendUI(string message, string fileName = "", string gameTitle = "", int stateSlot = -1)
        {
            bool discOperation = message == "insert_game" || message == "eject_game";
            if (UI_MSG_READY || (discOperation && UI_ACK_PENDING)) return false;
            UI_FILE_NAME = fileName ?? "";
            UI_GAME_TITLE = gameTitle ?? "";
            UI_STATE_SLOT = stateSlot;
            UI_MSG = message ?? "";
            if (discOperation)
            {
                UI_ACK_READY = false;
                UI_ACK_PENDING = true;
            }
            UI_MSG_READY = true;
            UISignal.Set();
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool SendGame(CMD command, string message = "")
        {
            if (GameCMD != (int)CMD.None) return false;
            GameMSG = message ?? "";
            GameCMD = (int)command;
            return true;
        }
    }
}
