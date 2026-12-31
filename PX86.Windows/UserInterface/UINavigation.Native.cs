using System;
using System.Runtime.InteropServices;

namespace PX86
{
    public sealed partial class UserInterface
    {
        // The exit confirmation is a native dialog: pass the controller on as its keys.
        private static void AnswerExitDialog(IntPtr dialog, NavigationCommand command)
        {
            const uint WM_KEYDOWN = 0x0100, WM_COMMAND = 0x0111;
            const int IDNO = 7;
            if (command == NavigationCommand.Back)
            {
                PostMessage(dialog, WM_COMMAND, (IntPtr)IDNO, IntPtr.Zero);
                return;
            }
            int key = command switch
            {
                NavigationCommand.Select => 0x0D,
                NavigationCommand.Left or NavigationCommand.Up => 0x25,
                _ => 0x27
            };
            IntPtr button = GetFocus();
            PostMessage(button == IntPtr.Zero ? dialog : button, WM_KEYDOWN, (IntPtr)key, IntPtr.Zero);
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetFocus();

        [DllImport("user32.dll", EntryPoint = "PostMessageW")]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    }
}
