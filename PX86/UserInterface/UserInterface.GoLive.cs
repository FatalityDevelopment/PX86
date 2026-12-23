using PX86.Menus;

namespace PX86
{
    // Go Live, drawn in the same in-game popup and with the same controls as Settings.
    public sealed partial class UserInterface
    {
        private UIRect GoLiveConfirm => GoLive.Live ? new(112, GoLive.FooterTop + 31, 136, 28) : new(257, GoLive.FooterTop + 31, 106, 28);
        private UIRect GoLiveEnd => new(253, GoLive.FooterTop + 31, 110, 28);
        private UIRect GoLiveCancel => new(368, GoLive.FooterTop + 31, 96, 28);
        internal const int GoLiveConfirmButton = 1, GoLiveCancelButton = 2, GoLiveEndButton = 3;
        internal readonly GoLivePage GoLive = new();
        private readonly List<UITarget> goLiveTargets = new();
        private UITarget? goLiveHover;

        // The panel is smaller than a full page, drawn at the same scale.
        internal static UIRenderContext GoLiveContext(UIVulkanCanvas? target, float scale) =>
            new(target, (int)Math.Round(640 * scale), (int)Math.Round(448 * scale));

        // Returns true when the highlighted region changed. A negative position clears it.
        internal bool GoLivePointer(UIRenderContext canvas, int x, int y)
        {
            UITarget? next = null;
            if (x >= 0 && y >= 0)
            {
                goLiveTargets.Clear();
                GoLive.CollectSettingsTargets(goLiveTargets);
                for (int i = goLiveTargets.Count - 1; i >= 0 && next == null; i--)
                {
                    UITarget target = goLiveTargets[i];
                    if ((target.Use & UITargetUse.Pointer) != 0 && canvas.HitTest(target.Bounds, x, y) &&
                        (target.Clip is not { } clip || canvas.HitTest(clip, x, y))) next = target;
                }
            }
            bool changed = next is { } now ? !now.Is(goLiveHover?.Id) || now.Bounds.Y != goLiveHover?.Bounds.Y : goLiveHover != null;
            goLiveHover = next;
            return changed;
        }

        internal int HitGoLiveButton(UIRenderContext canvas, int x, int y) =>
            canvas.HitTest(GoLiveCancel, x, y) ? GoLiveCancelButton :
            GoLive.Live && canvas.HitTest(GoLiveEnd, x, y) ? GoLiveEndButton :
            GoLive.CanConfirm && canvas.HitTest(GoLiveConfirm, x, y) ? GoLiveConfirmButton : -1;

        // Returns true when the page is done.
        internal bool PressGoLiveButton(int button)
        {
            if (button == GoLiveCancelButton) return true;
            bool live = GoLive.Live;
            if (button == GoLiveEndButton) GameConsole.Recorder.EndStream();
            else GoLive.Confirm();
            return live;
        }

        internal UIVulkanCanvas BuildGoLiveFrame(int width, int height, float scale, int hovered)
        {
            settingsOverlayCanvas.Reset(width, height);
            UIRenderContext canvas = GoLiveContext(settingsOverlayCanvas, scale);
            canvas.Fill(new UIRect(0, 0, 640, 448), 0x00231B14);
            DrawGoLive(canvas, hovered);
            return settingsOverlayCanvas;
        }

        private void DrawGoLive(UIRenderContext canvas, int hovered)
        {
            int footer = GoLive.FooterTop;
            canvas.Fill(new UIRect(2, 2, GoLivePage.LayoutWidth - 4, GoLive.LayoutHeight - 4), 0x002C241E);
            canvas.DrawText(GoLive.Caption, new UIRect(24, 12, 250, 30), 15, true, 0x00F5F5F5, true);
            canvas.DrawTextRight(GoLive.Channel, new UIRect(275, 14, 188, 28), 12, false, 0x00EFB06A);
            canvas.DrawLine(20, 47, 464, 47, 0x0066503A);
            for (int i = 0; i < 8; i++) GoLive.OnSettingsAnimationFrame(0.1);
            GoLive.DrawSettings(canvas);
            GoLive.DrawSettingsOverlay(canvas);
            if (goLiveHover is { } hover) canvas.DrawHighlight(hover.Bounds, hover.Clip, 1, false);
            canvas.DrawText(GoLive.Status, new UIRect(24, footer, 440, 22), 11, false, 0x00EFB06A, true);
            canvas.DrawLine(20, footer + 26, 464, footer + 26, 0x0066503A);
            canvas.DrawButton(GoLive.ConfirmLabel, GoLiveConfirm, hovered == GoLiveConfirmButton, GoLive.CanConfirm, UIRenderContext.PanelButton);
            if (GoLive.Live) canvas.DrawButton("End Stream", GoLiveEnd, hovered == GoLiveEndButton, true, UIRenderContext.PanelButton);
            canvas.DrawButton(GoLive.Live ? "Close" : "Cancel", GoLiveCancel, hovered == GoLiveCancelButton, true, UIRenderContext.PanelButton);
        }

        internal void ShowGoLive()
        {
            GoLive.Open("", GameConsole.ActiveType, () => { });
            Show(GoLiveMenu.PageName);
        }

        // The same panel over the library.
        private sealed class GoLiveMenu : UIPage
        {
            internal const string PageName = "GoLive";
            private static readonly object ButtonTarget = new();
            private readonly UserInterface ui;
            private int hovered = -1, pressed = -1;
            private GoLivePage Page => ui.GoLive;
            private float X => (640 - GoLivePage.LayoutWidth) / 2;
            private float Y => (448 - Page.LayoutHeight) / 2;

            internal GoLiveMenu(UserInterface ui) : base(PageName, "Go Live")
            {
                this.ui = ui;
                DrawFrame = false;
                OpaqueBackground = true;
            }

            private void Close() => ui.Show("MainMenu");
            public override void OnHide()
            {
                hovered = pressed = -1;
                Page.Close();
            }

            public override bool WantsAnimation() => true;
            public override void OnAnimationFrame(double elapsedSeconds, double deltaSeconds)
            {
                Page.Poll();
                if (Page.Destination is not StreamDestination destination) return;
                GameConsole.Recorder.StartStream(destination);
                Close();
            }

            public override bool OnPointerDown(UIRenderContext canvas, int x, int y)
            {
                canvas = canvas.Offset(X, Y);
                pressed = ui.HitGoLiveButton(canvas, x, y);
                if (pressed < 0) Page.OnSettingsPointerDown(canvas, x, y);
                return true;
            }
            public override bool OnPointerMove(UIRenderContext canvas, int x, int y) =>
                pressed < 0 && Page.OnSettingsPointerMove(canvas.Offset(X, Y), x, y);
            public override bool OnPointerUp(UIRenderContext canvas, int x, int y)
            {
                canvas = canvas.Offset(X, Y);
                int button = pressed;
                pressed = -1;
                if (button < 0) Page.OnSettingsPointerUp(canvas, x, y);
                else if (button == ui.HitGoLiveButton(canvas, x, y) && ui.PressGoLiveButton(button)) Close();
                return true;
            }
            public override void OnPointerCancel()
            {
                pressed = -1;
                Page.OnSettingsPointerCancel();
            }
            public override bool OnPointerHover(UIRenderContext canvas, int x, int y)
            {
                int before = hovered;
                hovered = ui.HitGoLiveButton(canvas.Offset(X, Y), x, y);
                return hovered != before;
            }
            public override bool IsInteractiveAt(UIRenderContext canvas, int x, int y) =>
                ui.HitGoLiveButton(canvas.Offset(X, Y), x, y) >= 0 || Page.IsSettingsInteractiveAt(canvas.Offset(X, Y), x, y);
            public override bool OnMouseWheel(UIRenderContext canvas, int x, int y, int steps) => Page.OnSettingsWheel(steps);

            public override bool CapturesHostKeyboard() => Page.CapturesSettingsKeyboard();
            public override bool OnHostKeyDown(int key, bool controlDown) => Page.OnSettingsKeyDown(key, controlDown);
            public override bool OnHostKeyUp(int key) => Page.OnSettingsKeyUp(key);
            public override bool OnHostCharacter(char character) => Page.OnSettingsCharacter(character);

            private UIRect Placed(UIRect r) => new(r.X + X, r.Y + Y, r.Width, r.Height);
            internal override void CollectTargets(List<UITarget> targets)
            {
                Page.CollectSettingsTargets(targets);
                for (int i = 0; i < targets.Count; i++)
                {
                    UITarget t = targets[i];
                    targets[i] = new UITarget(t.Owner, t.Part, Placed(t.Bounds), t.Use, t.Clip is { } clip ? Placed(clip) : null,
                        Placed(t.Area), t.Column is { } column ? Placed(column) : null);
                }
                if (NavigationLayer > 0) return;
                if (Page.CanConfirm) targets.Add(new UITarget(ButtonTarget, GoLiveConfirmButton, Placed(ui.GoLiveConfirm)));
                if (Page.Live) targets.Add(new UITarget(ButtonTarget, GoLiveEndButton, Placed(ui.GoLiveEnd)));
                targets.Add(new UITarget(ButtonTarget, GoLiveCancelButton, Placed(ui.GoLiveCancel)));
            }
            internal override int NavigationLayer => Page.SettingsNavigationLayer;
            internal override bool NavigationModal => NavigationLayer > 0;
            internal override (object Owner, int Part)? DefaultFocus => Page.Live ? (ButtonTarget, GoLiveConfirmButton) : Page.SettingsDefaultFocus;
            internal override (object Owner, int Part)? TakeFocusRequest() => Page.TakeSettingsFocusRequest();
            internal override void OnNavigationFocus(object owner, int part)
            {
                if (!ReferenceEquals(owner, ButtonTarget)) Page.OnSettingsNavigationFocus(owner, part);
            }
            internal override bool OnNavigate(UITarget focus, NavigationCommand command) =>
                !ReferenceEquals(focus.Owner, ButtonTarget) && Page.OnSettingsNavigate(focus, command);
            internal override void OnNavigateBack(object? owner) => Close();
            internal override bool HasTextFocus => Page.HasSettingsTextFocus;

            public override void Draw(UIRenderContext canvas)
            {
                ui.mainMenu.Draw(canvas);
                foreach (UIControl control in ui.mainMenu.Controls)
                    if (control.Visible) control.Draw(canvas, false);
                canvas.BlurBackdrop(new UIRect(0, 0, 640, 448));
                canvas.Tint(new UIRect(0, 0, 640, 448), 0x00000000, 108);
                canvas.Fill(new UIRect(X, Y, GoLivePage.LayoutWidth, Page.LayoutHeight), 0x00231B14);
                ui.goLiveHover = null;
                ui.DrawGoLive(canvas.Offset(X, Y), hovered);
            }
        }
    }
}
