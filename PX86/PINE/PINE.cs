using System;

namespace PX86.PINE
{
    // Each console provides its own PINE adapter in its Debugger folder.
    // Completion is delivered through one callback, including for deferred operations.
    public interface IPINE
    {
        Action<byte, byte, byte[]>? PINECallback { get; set; }
        void ExecCall(byte command, byte[] data);
    }

    public static class PINE
    {
        private const int DefaultPort = 28011;
        private static bool enabled;
        private static int port;
        private static bool? launchEnabled;
        private static int? launchPort;

        public static IPINE? ActiveConsole => GameConsole.ActivePINE;
        public static bool IsRunning => Socket.IsRunning;
        internal static event Action? DebuggerChanged;

        // Bind the registered backends, or start an idle host with none registered.
        public static void Init(bool? enabledOverride = null, int? portOverride = null)
        {
            launchEnabled = enabledOverride;
            launchPort = portOverride;
            GameConsole.RegisterPINECallback(PINECallback);
            Configure();
        }

        // Called after System Settings Apply commits to Settings.cfg.
        // Only restart the listener when the effective enabled/port values changed.
        public static void Configure()
        {
            bool nextEnabled = launchEnabled ?? (Settings.GetString("debug_ipc_enabled") == "1");
            string? savedPort = Settings.GetString("debug_ipc_port");
            int nextPort = DefaultPort;
            if (!string.IsNullOrWhiteSpace(savedPort) && !int.TryParse(savedPort, out nextPort))
                nextPort = 0;
            if (launchPort.HasValue)
                nextPort = launchPort.Value;

            if (nextEnabled && (nextPort < 1 || nextPort > 65535))
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "PINE socket port is invalid.");
                Stop();
                return;
            }

            if (enabled == nextEnabled && port == nextPort && IsRunning == nextEnabled)
                return;

            Stop();
            port = nextPort;
            enabled = nextEnabled;
            if (enabled)
                Start();
        }

        public static bool Start()
        {
            if (!enabled || port < 1 || port > 65535)
                return false;
            if (Socket.IsRunning)
                return true;

            if (!Socket.Start(port))
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to open PINE socket on port " + port);
                return false;
            }
            ConsoleOutput.PrintLine(ConsoleColor.Green, "PINE listening on 127.0.0.1:" + port);
            return true;
        }

        public static void Stop()
        {
            Socket.Stop();
        }

        // Sole completion callback registered with every console through GameConsole.
        private static void PINECallback(byte command, byte status, byte[] data)
        {
            Socket.Complete(command, status, data);
            if (status != Commands.IPC_OK) return;
            switch (command)
            {
                case Commands.MsgWrite8:
                case Commands.MsgWrite16:
                case Commands.MsgWrite32:
                case Commands.MsgWrite64:
                case Commands.MsgSetBreakpoint:
                case Commands.MsgClearBreakpoint:
                case Commands.MsgClearAllBreakpoints:
                case Commands.MsgSetRegister:
                case Commands.MsgLoadState:
                case Commands.MsgLoadStateFile:
                case Commands.MsgStep:
                case Commands.MsgStepInto:
                case Commands.MsgStepOver:
                case Commands.MsgStepOut:
                case Commands.MsgReset:
                    DebuggerChanged?.Invoke();
                    break;
            }
        }

        // Application-level commands are independent of any active/running console.
        // All handlers deliberately remain unimplemented in this pass.
        private static bool DispatchHost(byte command, byte[] data)
        {
            switch (command)
            {
                case Commands.HostGetConsole:
                case Commands.HostListConsoles:
                case Commands.HostSwitchConsole:
                case Commands.HostNavigate:
                case Commands.HostGetSettings:
                case Commands.HostSetSettings:
                case Commands.HostLoadGame:
                case Commands.HostStartConsole:
                case Commands.HostStopConsole:
                    return false;
                default:
                    return false;
            }
        }

        // PINE protocol parsing is shared. Each console decodes its own command arguments.
        private static bool DispatchConsole(byte command, byte[] data)
        {
            IPINE? backend = ActiveConsole;
            if (backend == null)
                return false;

            switch (command)
            {
                case Commands.MsgRead8:
                case Commands.MsgRead16:
                case Commands.MsgRead32:
                case Commands.MsgRead64:
                case Commands.MsgWrite8:
                case Commands.MsgWrite16:
                case Commands.MsgWrite32:
                case Commands.MsgWrite64:
                case Commands.MsgVersion:
                case Commands.MsgSaveState:
                case Commands.MsgLoadState:
                case Commands.MsgTitle:
                case Commands.MsgID:
                case Commands.MsgUUID:
                case Commands.MsgGameVersion:
                case Commands.MsgStatus:
                case Commands.MsgGetProgramCounter:
                case Commands.MsgPause:
                case Commands.MsgResume:
                case Commands.MsgStep:
                case Commands.MsgSetBreakpoint:
                case Commands.MsgClearBreakpoint:
                case Commands.MsgClearAllBreakpoints:
                case Commands.MsgGetRegisters:
                case Commands.MsgGetRegister:
                case Commands.MsgSetRegister:
                case Commands.MsgGetEEThreads:
                case Commands.MsgGetIOPThreads:
                case Commands.MsgGetModules:
                case Commands.MsgGetStack:
                case Commands.MsgStepInto:
                case Commands.MsgStepOver:
                case Commands.MsgStepOut:
                case Commands.MsgGetSymbol:
                case Commands.MsgSaveStateFile:
                case Commands.MsgLoadStateFile:
                case Commands.MsgReset:
                case Commands.MsgFrameAdvance:
                case Commands.MsgGetFPS:
                case Commands.MsgSetLimiterMode:
                case Commands.MsgListBreakpoints:
                case Commands.MsgDisassemble:
                case Commands.MsgListFunctions:
                case Commands.MsgGetSymbolByName:
                case Commands.MsgListGlobals:
                case Commands.MsgGetLocals:
                case Commands.MsgAddWatch:
                case Commands.MsgRemoveWatch:
                case Commands.MsgListWatches:
                case Commands.MsgClearAllWatches:
                case Commands.MsgSaveScreenshot:
                case Commands.MsgPadGetState:
                case Commands.MsgPadSetButton:
                case Commands.MsgPadSetAnalog:
                case Commands.MsgPadSetState:
                case Commands.MsgPadGetType:
                case Commands.MsgNetGetStatus:
                case Commands.MsgNetCapture:
                case Commands.MsgNetRecvCapture:
                case Commands.MsgNetInject:
                case Commands.MsgNetInjectTx:
                case Commands.MsgNetDisassemble:
                case Commands.MsgNetSetFilter:
                case Commands.MsgNetGetStats:
                case Commands.MsgGSStreamGetPort:
                case Commands.MsgGSStreamGetStatus:
                case Commands.MsgGSStreamPing:
                case Commands.MsgSetAudioMuted:
                case Commands.MsgGetAudioState:
                    backend.ExecCall(command, data);
                    return true;
                default:
                    return false;
            }
        }

        internal static bool Dispatch(byte command, byte[] data)
        {
            switch (command)
            {
                case Commands.HostGetConsole:
                case Commands.HostListConsoles:
                case Commands.HostSwitchConsole:
                case Commands.HostNavigate:
                case Commands.HostGetSettings:
                case Commands.HostSetSettings:
                case Commands.HostLoadGame:
                case Commands.HostStartConsole:
                case Commands.HostStopConsole:
                    return DispatchHost(command, data);
                case Commands.MsgRead8:
                case Commands.MsgRead16:
                case Commands.MsgRead32:
                case Commands.MsgRead64:
                case Commands.MsgWrite8:
                case Commands.MsgWrite16:
                case Commands.MsgWrite32:
                case Commands.MsgWrite64:
                case Commands.MsgVersion:
                case Commands.MsgSaveState:
                case Commands.MsgLoadState:
                case Commands.MsgTitle:
                case Commands.MsgID:
                case Commands.MsgUUID:
                case Commands.MsgGameVersion:
                case Commands.MsgStatus:
                case Commands.MsgGetProgramCounter:
                case Commands.MsgPause:
                case Commands.MsgResume:
                case Commands.MsgStep:
                case Commands.MsgSetBreakpoint:
                case Commands.MsgClearBreakpoint:
                case Commands.MsgClearAllBreakpoints:
                case Commands.MsgGetRegisters:
                case Commands.MsgGetRegister:
                case Commands.MsgSetRegister:
                case Commands.MsgGetEEThreads:
                case Commands.MsgGetIOPThreads:
                case Commands.MsgGetModules:
                case Commands.MsgGetStack:
                case Commands.MsgStepInto:
                case Commands.MsgStepOver:
                case Commands.MsgStepOut:
                case Commands.MsgGetSymbol:
                case Commands.MsgSaveStateFile:
                case Commands.MsgLoadStateFile:
                case Commands.MsgReset:
                case Commands.MsgFrameAdvance:
                case Commands.MsgGetFPS:
                case Commands.MsgSetLimiterMode:
                case Commands.MsgListBreakpoints:
                case Commands.MsgDisassemble:
                case Commands.MsgListFunctions:
                case Commands.MsgGetSymbolByName:
                case Commands.MsgListGlobals:
                case Commands.MsgGetLocals:
                case Commands.MsgAddWatch:
                case Commands.MsgRemoveWatch:
                case Commands.MsgListWatches:
                case Commands.MsgClearAllWatches:
                case Commands.MsgSaveScreenshot:
                case Commands.MsgPadGetState:
                case Commands.MsgPadSetButton:
                case Commands.MsgPadSetAnalog:
                case Commands.MsgPadSetState:
                case Commands.MsgPadGetType:
                case Commands.MsgNetGetStatus:
                case Commands.MsgNetCapture:
                case Commands.MsgNetRecvCapture:
                case Commands.MsgNetInject:
                case Commands.MsgNetInjectTx:
                case Commands.MsgNetDisassemble:
                case Commands.MsgNetSetFilter:
                case Commands.MsgNetGetStats:
                case Commands.MsgGSStreamGetPort:
                case Commands.MsgGSStreamGetStatus:
                case Commands.MsgGSStreamPing:
                case Commands.MsgSetAudioMuted:
                case Commands.MsgGetAudioState:
                    return DispatchConsole(command, data);
                default:
                    return false;
            }
        }
    }
}
