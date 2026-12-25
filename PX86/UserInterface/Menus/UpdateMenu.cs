using System;
using System.Collections.Generic;
using PX86.Menus.ConsoleSettings;

namespace PX86.Menus
{
    // What changed in the new version; long notes scroll.
    internal sealed class UpdateNotesPage : SettingsPage
    {
        protected override int ContentHeight => 236;
        internal UpdateNotesPage() : base(null, "Update") => LongText(() => UpdateCheck.Latest.Text);
    }

    // The automatic check found a new version: a panel over the library, once for each version.
    internal sealed class UpdateMenu : UIPage
    {
        internal const string PageName = "Update";
        internal const int DownloadButton = 1, CloseButton = 2;
        private static readonly object ButtonTarget = new();
        private const float Width = 484, Height = 372, X = (640 - Width) / 2, Y = (448 - Height) / 2;
        private static readonly UIRect Download = new(X + 257, Y + 332, 106, 28), CloseBounds = new(X + 368, Y + 332, 96, 28);

        private readonly MainMenu mainMenu;
        private readonly Action close;
        private readonly UpdateNotesPage notes = new();
        private int hovered = -1, pressed = -1;
        private bool failed;

        internal UpdateMenu(MainMenu mainMenu, Action close) : base(PageName, "Update")
        {
            this.mainMenu = mainMenu;
            this.close = close;
            DrawFrame = false;
            OpaqueBackground = true;
        }

        public override void OnShow()
        {
            hovered = pressed = -1;
            failed = false;
            notes.OnSettingsWheel(int.MaxValue / 1024); // From the top.
        }

        internal void Press(int button)
        {
            if (button == DownloadButton && !UpdateCheck.OpenDownload()) failed = true;
            else close();
        }

        private static int HitButton(UIRenderContext canvas, int x, int y) =>
            canvas.HitTest(CloseBounds, x, y) ? CloseButton : canvas.HitTest(Download, x, y) ? DownloadButton : -1;

        public override bool WantsAnimation() => true;
        public override void OnAnimationFrame(double elapsedSeconds, double deltaSeconds) => notes.OnSettingsAnimationFrame(deltaSeconds);

        public override bool OnPointerDown(UIRenderContext canvas, int x, int y)
        {
            pressed = HitButton(canvas, x, y);
            if (pressed < 0) notes.OnSettingsPointerDown(canvas.Offset(X, Y), x, y);
            return true;
        }
        public override bool OnPointerMove(UIRenderContext canvas, int x, int y) =>
            pressed < 0 && notes.OnSettingsPointerMove(canvas.Offset(X, Y), x, y);
        public override bool OnPointerUp(UIRenderContext canvas, int x, int y)
        {
            int button = pressed;
            pressed = -1;
            if (button < 0) notes.OnSettingsPointerUp(canvas.Offset(X, Y), x, y);
            else if (button == HitButton(canvas, x, y)) Press(button);
            return true;
        }
        public override void OnPointerCancel()
        {
            pressed = -1;
            notes.OnSettingsPointerCancel();
        }
        public override bool OnPointerHover(UIRenderContext canvas, int x, int y)
        {
            int before = hovered;
            hovered = HitButton(canvas, x, y);
            return hovered != before;
        }
        public override bool IsInteractiveAt(UIRenderContext canvas, int x, int y) =>
            HitButton(canvas, x, y) >= 0 || notes.IsSettingsInteractiveAt(canvas.Offset(X, Y), x, y);
        public override bool OnMouseWheel(UIRenderContext canvas, int x, int y, int steps) => notes.OnSettingsWheel(steps);

        internal override void CollectTargets(List<UITarget> targets)
        {
            targets.Add(new UITarget(ButtonTarget, DownloadButton, Download));
            targets.Add(new UITarget(ButtonTarget, CloseButton, CloseBounds));
        }
        internal override (object Owner, int Part)? DefaultFocus => (ButtonTarget, DownloadButton);
        // The two buttons are side by side, so up and down are free for the notes.
        internal override bool OnNavigate(UITarget focus, NavigationCommand command)
        {
            int steps = command switch
            {
                NavigationCommand.Up => 1, NavigationCommand.Down => -1,
                NavigationCommand.PageUp => 4, NavigationCommand.PageDown => -4,
                _ => 0
            };
            if (steps != 0) notes.OnSettingsWheel(steps);
            return steps != 0;
        }
        internal override void OnNavigateBack(object? owner) => close();

        public override void Draw(UIRenderContext canvas)
        {
            mainMenu.Draw(canvas);
            foreach (UIControl control in mainMenu.Controls)
                if (control.Visible) control.Draw(canvas, false);
            canvas.BlurBackdrop(new UIRect(0, 0, 640, 448));
            canvas.Tint(new UIRect(0, 0, 640, 448), 0x00000000, 108);
            canvas.Fill(new UIRect(X, Y, Width, Height), 0x00231B14);
            canvas.Fill(new UIRect(X + 2, Y + 2, Width - 4, Height - 4), 0x002C241E);

            canvas = canvas.Offset(X, Y);
            canvas.DrawText($"PX86 {UpdateCheck.Latest.Version} Is Available", new UIRect(24, 12, 300, 30), 15, true, 0x00F5F5F5, true);
            canvas.DrawTextRight("You have " + UpdateCheck.RunningVersion, new UIRect(323, 14, 140, 28), 12, false, 0x00EFB06A);
            canvas.DrawLine(20, 47, 464, 47, 0x0066503A);
            notes.DrawSettings(canvas);
            canvas.DrawText(failed ? "Your browser could not be opened. The download is on px86.net." : "Your settings, saves and games stay when you update.",
                new UIRect(24, 292, 440, 22), 11, false, 0x00EFB06A, true);
            canvas.DrawLine(20, 320, 464, 320, 0x0066503A);
            canvas = canvas.Offset(-X, -Y);
            canvas.DrawButton("Download", Download, hovered == DownloadButton, true, UIRenderContext.PanelButton);
            canvas.DrawButton("Close", CloseBounds, hovered == CloseButton, true, UIRenderContext.PanelButton);
        }
    }
}
