using System;
using PX86.PINE;

namespace PX86.GBASPEmulator.Debugger
{
    // Translates shared PINE operations into this console's Debugger calls.
    public sealed class PINE : IPINE
    {
        public Action<byte, byte, byte[]>? PINECallback { get; set; }

        public void ExecCall(byte command, byte[] data)
        {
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
                    // Not implemented; retain the opcode for future debugger dispatch.
                    break;
                default:
                    break;
            }

            PINECallback?.Invoke(command, Commands.IPC_FAIL, []);
        }
    }
}
