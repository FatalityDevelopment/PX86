using System;
using PX86.Menus;

namespace PX86
{
    // The cheat codes of a running game, in the side panel's own window.
    public sealed partial class UserInterface
    {
        private readonly CheatCodesPanel cheatCodes = new();
        private readonly UINavigator cheatNavigator = new();
        private readonly Input.MenuInput cheatKeys = new();

        internal void OpenInGameCheats(string console, string file, Action close)
        {
            cheatNavigator.PointerReleased();
            cheatNavigator.PointerLeft();
            cheatCodes.Open(GameConsole.ActiveType, console, file, ActiveGameName, mainMenu.GamesOf(GameConsole.ActiveType), close);
        }

        internal void CloseInGameCheats() => cheatCodes.Leave();

        // The panel is smaller than a full page, drawn at the same scale.
        private static (int Width, int Height) CheatCodesPage(float scale) => ((int)Math.Round(640 * scale), (int)Math.Round(448 * scale));
        private static UIRenderContext CheatCodesContext(UIVulkanCanvas? target, float scale)
        {
            var (width, height) = CheatCodesPage(scale);
            return new(target, width, height);
        }

        internal UIVulkanCanvas BuildCheatCodesFrame(int width, int height, float scale)
        {
            settingsOverlayCanvas.Reset(width, height);
            UIRenderContext canvas = CheatCodesContext(settingsOverlayCanvas, scale);
            cheatNavigator.Prepare(cheatCodes, canvas);
            cheatCodes.Draw(canvas);
            cheatNavigator.Draw(canvas);
            return settingsOverlayCanvas;
        }

        internal void CheatCodesPress(float scale, int x, int y)
        {
            var (width, height) = CheatCodesPage(scale);
            cheatNavigator.PointerPressed(cheatCodes, x, y, width, height);
            cheatCodes.OnPointerDown(CheatCodesContext(null, scale), x, y);
        }

        internal void CheatCodesRelease(float scale, int x, int y)
        {
            cheatNavigator.PointerReleased();
            cheatCodes.OnPointerUp(CheatCodesContext(null, scale), x, y);
        }

        // True when the picture changes.
        internal bool CheatCodesPointer(float scale, int x, int y, bool dragging)
        {
            UIRenderContext canvas = CheatCodesContext(null, scale);
            if (x < 0) cheatNavigator.PointerLeft();
            else if (!cheatNavigator.PointerMoved(x, y)) return false;
            return dragging ? cheatCodes.OnPointerMove(canvas, x, y) : cheatNavigator.PointerChanges(cheatCodes, canvas);
        }

        internal void CheatCodesWheel(float scale, int x, int y, int steps) =>
            cheatCodes.OnMouseWheel(CheatCodesContext(null, scale), x, y, steps);

        internal void CheatCodesKey(float scale, int key, bool control)
        {
            if (!control && !cheatCodes.HasTextFocus && cheatKeys.FromKey(key) is var command && command != NavigationCommand.None)
            {
                var (width, height) = CheatCodesPage(scale);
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
