using System;
using PX86.Menus;

namespace PX86
{
    // The Cheat Codes page in a running game's own window.
    public sealed partial class UserInterface
    {
        private readonly CheatCodesMenu cheatCodes;
        private readonly UINavigator cheatNavigator = new();
        private readonly Input.MenuInput cheatKeys = new();

        internal void OpenInGameCheats(string console, string file, IntPtr window, Action close, Action changed)
        {
            cheatNavigator.PointerReleased();
            cheatNavigator.PointerLeft();
            cheatCodes.OpenInGame(GameConsole.ActiveType, console, file, ActiveGameName, window, close, changed);
        }

        internal void CloseInGameCheats() => cheatCodes.Leave();
        internal bool PollInGameCheats() => cheatCodes.Poll();

        internal UIVulkanCanvas BuildCheatCodesFrame(int width, int height)
        {
            settingsOverlayCanvas.Reset(width, height);
            UIRenderContext canvas = new(settingsOverlayCanvas, width, height);
            cheatNavigator.Prepare(cheatCodes, canvas);
            cheatCodes.Draw(canvas);
            cheatNavigator.Draw(canvas);
            return settingsOverlayCanvas;
        }

        internal void CheatCodesPress(int width, int height, int x, int y)
        {
            cheatNavigator.PointerPressed(cheatCodes, x, y, width, height);
            cheatCodes.OnPointerDown(new UIRenderContext(IntPtr.Zero, width, height), x, y);
        }

        internal void CheatCodesRelease(int width, int height, int x, int y)
        {
            cheatNavigator.PointerReleased();
            cheatCodes.OnPointerUp(new UIRenderContext(IntPtr.Zero, width, height), x, y);
        }

        // True when the picture changes.
        internal bool CheatCodesPointer(int width, int height, int x, int y, bool dragging)
        {
            UIRenderContext canvas = new(IntPtr.Zero, width, height);
            if (x < 0) cheatNavigator.PointerLeft();
            else if (!cheatNavigator.PointerMoved(x, y)) return false;
            return dragging ? cheatCodes.OnPointerMove(canvas, x, y) : cheatNavigator.PointerChanges(cheatCodes, canvas);
        }

        internal void CheatCodesWheel(int width, int height, int x, int y, int steps) =>
            cheatCodes.OnMouseWheel(new UIRenderContext(IntPtr.Zero, width, height), x, y, steps);

        internal void CheatCodesKey(int width, int height, int key, bool control)
        {
            if (!control && !cheatCodes.HasTextFocus && cheatKeys.FromKey(key) is var command && command != NavigationCommand.None)
            {
                swallowCheatCharacter = true;
                cheatNavigator.Navigate(cheatCodes, command, width, height);
                return;
            }
            swallowCheatCharacter = false;
            cheatCodes.OnHostKeyDown(key, control);
        }

        // The character message of a key that moved the focus is not text.
        private bool swallowCheatCharacter;

        internal void CheatCodesCharacter(char character)
        {
            if (!swallowCheatCharacter) cheatCodes.OnHostCharacter(character);
        }
    }
}
