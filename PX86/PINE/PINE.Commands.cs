namespace PX86.PINE
{
    // Exact emulator-facing opcodes used by CodeDesigner.Ps2.Bridge/PineClient.cs.
    // 0x43 and 0x44 have no definitions in that client.
    // Host opcodes 0x80-0x88 are PX86 extensions; they are NOT CodeDesigner opcodes.
    public static class Commands
    {
        public const byte MsgRead8 = 0x00;
        public const byte MsgRead16 = 0x01;
        public const byte MsgRead32 = 0x02;
        public const byte MsgRead64 = 0x03;
        public const byte MsgWrite8 = 0x04;
        public const byte MsgWrite16 = 0x05;
        public const byte MsgWrite32 = 0x06;
        public const byte MsgWrite64 = 0x07;
        public const byte MsgVersion = 0x08;
        public const byte MsgSaveState = 0x09;
        public const byte MsgLoadState = 0x0A;
        public const byte MsgTitle = 0x0B;
        public const byte MsgID = 0x0C;
        public const byte MsgUUID = 0x0D;
        public const byte MsgGameVersion = 0x0E;
        public const byte MsgStatus = 0x0F;
        public const byte MsgGetProgramCounter = 0x10;
        public const byte MsgPause = 0x11;
        public const byte MsgResume = 0x12;
        public const byte MsgStep = 0x13;
        public const byte MsgSetBreakpoint = 0x14;
        public const byte MsgClearBreakpoint = 0x15;
        public const byte MsgClearAllBreakpoints = 0x16;
        public const byte MsgGetRegisters = 0x17;
        public const byte MsgGetRegister = 0x18;
        public const byte MsgSetRegister = 0x19;
        public const byte MsgGetEEThreads = 0x1A;
        public const byte MsgGetIOPThreads = 0x1B;
        public const byte MsgGetModules = 0x1C;
        public const byte MsgGetStack = 0x1D;
        public const byte MsgStepInto = 0x1E;
        public const byte MsgStepOver = 0x1F;
        public const byte MsgStepOut = 0x20;
        public const byte MsgGetSymbol = 0x21;
        public const byte MsgSaveStateFile = 0x22;
        public const byte MsgLoadStateFile = 0x23;
        public const byte MsgReset = 0x24;
        public const byte MsgFrameAdvance = 0x25;
        public const byte MsgGetFPS = 0x26;
        public const byte MsgSetLimiterMode = 0x27;
        public const byte MsgListBreakpoints = 0x28;
        public const byte MsgDisassemble = 0x29;
        public const byte MsgListFunctions = 0x2A;
        public const byte MsgGetSymbolByName = 0x2B;
        public const byte MsgListGlobals = 0x2C;
        public const byte MsgGetLocals = 0x2D;
        public const byte MsgAddWatch = 0x2E;
        public const byte MsgRemoveWatch = 0x2F;
        public const byte MsgListWatches = 0x30;
        public const byte MsgClearAllWatches = 0x31;
        public const byte MsgSaveScreenshot = 0x32;
        public const byte MsgPadGetState = 0x33;
        public const byte MsgPadSetButton = 0x34;
        public const byte MsgPadSetAnalog = 0x35;
        public const byte MsgPadSetState = 0x36;
        public const byte MsgPadGetType = 0x37;
        public const byte MsgNetGetStatus = 0x38;
        public const byte MsgNetCapture = 0x39;
        public const byte MsgNetRecvCapture = 0x3A;
        public const byte MsgNetInject = 0x3B;
        public const byte MsgNetInjectTx = 0x3C;
        public const byte MsgNetDisassemble = 0x3D;
        public const byte MsgNetSetFilter = 0x3E;
        public const byte MsgNetGetStats = 0x3F;
        public const byte MsgGSStreamGetPort = 0x40;
        public const byte MsgGSStreamGetStatus = 0x41;
        public const byte MsgGSStreamPing = 0x42;
        public const byte MsgSetAudioMuted = 0x45;
        public const byte MsgGetAudioState = 0x46;

        public const byte HostGetConsole = 0x80;
        public const byte HostListConsoles = 0x81;
        public const byte HostSwitchConsole = 0x82;
        public const byte HostNavigate = 0x83;
        public const byte HostGetSettings = 0x84;
        public const byte HostSetSettings = 0x85;
        public const byte HostLoadGame = 0x86;
        public const byte HostStartConsole = 0x87;
        public const byte HostStopConsole = 0x88;

        public const byte IPC_OK = 0x00;
        public const byte IPC_FAIL = 0xFF;
    }
}
