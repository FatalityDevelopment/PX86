using System;
using System.Collections.Generic;
using PX86.Menus.ConsoleSettings;

namespace PX86.Menus
{
    // Shared glass frame, navigation and input for console and system settings.
    public abstract class SettingsMenuBase : UIPage
    {
        private const uint Background = 0x001F140D;
        private const uint Panel = 0x00302520;
        private const uint SelectedPanel = 0x00443931;
        private const uint MainText = 0x00F7F2EC;
        private const uint SecondaryText = 0x00CEBEAE;
        private const uint Divider = 0x00483B32;
        private readonly MainMenu mainMenu;
        private readonly UIButton backButton;
        private SettingsPage? selectedPage;

        protected SettingsMenuBase(string name, string title, MainMenu mainMenu, Action returnToLibrary) : base(name, title)
        {
            this.mainMenu = mainMenu;
            DrawFrame = false;
            OpaqueBackground = true;
            backButton = new UIButton("Back", new UIRect(500, 395, 108, 30), returnToLibrary) { MenuStyle = true };
            Add(backButton);
        }

        protected void SelectPage(SettingsPage? page, bool reload = true)
        {
            selectedPage?.OnDeselected();
            selectedPage = page;
            Controls.Clear();
            if (page != null)
            {
                if (reload) page.OnSelected();
                foreach (UIControl control in page.Controls) Add(control);
            }
            AddFooterButtons();
        }

        protected virtual void AddFooterButtons() => Add(backButton);

        public override void OnHide() => selectedPage?.OnDeselected();
        public override void OnCloseRequested() => selectedPage?.OnDeselected();

        public override bool OnPointerDown(UIRenderContext canvas, int x, int y) => selectedPage?.OnSettingsPointerDown(canvas, x, y) ?? false;
        public override bool OnPointerMove(UIRenderContext canvas, int x, int y) => selectedPage?.OnSettingsPointerMove(canvas, x, y) ?? false;
        public override bool OnPointerUp(UIRenderContext canvas, int x, int y) => selectedPage?.OnSettingsPointerUp(canvas, x, y) ?? false;
        public override void OnPointerCancel() => selectedPage?.OnSettingsPointerCancel();
        public override bool OnMouseWheel(UIRenderContext canvas, int x, int y, int steps) => selectedPage?.OnSettingsWheel(canvas, x, y, steps) ?? false;
        public override bool IsInteractiveAt(UIRenderContext canvas, int x, int y) => selectedPage?.IsSettingsInteractiveAt(canvas, x, y) ?? false;
        public override bool CapturesHostKeyboard() => selectedPage?.CapturesSettingsKeyboard() ?? false;
        public override bool OnHostKeyDown(int key, bool controlDown) => selectedPage?.OnSettingsKeyDown(key, controlDown) ?? false;
        public override bool OnHostKeyUp(int key) => selectedPage?.OnSettingsKeyUp(key) ?? false;
        public override bool OnHostCharacter(char character) => selectedPage?.OnSettingsCharacter(character) ?? false;

        internal override void CollectTargets(List<UITarget> targets) => selectedPage?.CollectSettingsTargets(targets);
        internal override int NavigationLayer => selectedPage?.SettingsNavigationLayer ?? 0;
        internal override bool NavigationModal => selectedPage?.SettingsNavigationLayer > 0;
        internal override (object Owner, int Part)? DefaultFocus => selectedPage?.SettingsDefaultFocus;
        internal override (object Owner, int Part)? TakeFocusRequest() => selectedPage?.TakeSettingsFocusRequest();
        internal override void OnNavigationFocus(object owner, int part) => selectedPage?.OnSettingsNavigationFocus(owner, part);
        internal override bool OnNavigate(UITarget focus, NavigationCommand command) => selectedPage?.OnSettingsNavigate(focus, command) ?? false;
        internal override void OnNavigateBack(object? owner) => backButton.Click();
        internal override bool HasTextFocus => selectedPage?.HasSettingsTextFocus ?? false;
        internal override bool HasInputCapture => selectedPage?.HasSettingsInputCapture ?? false;

        public override bool WantsAnimation() => true;
        public override int AnimationMinimumDelayMs() => 16;

        public override void OnAnimationFrame(double elapsedSeconds, double deltaSeconds) => selectedPage?.OnSettingsAnimationFrame(deltaSeconds);

        public override void DrawOverlay(UIRenderContext canvas) => selectedPage?.DrawSettingsOverlay(canvas);

        public override void Draw(UIRenderContext canvas)
        {
            mainMenu.Draw(canvas);
            foreach (UIControl control in mainMenu.Controls)
                if (control.Visible) control.Draw(canvas, false);

            canvas.BlurBackdrop(new UIRect(0, 0, 640, 448));
            canvas.Tint(new UIRect(0, 0, 640, 448), 0x00000000, 108);
            canvas.Tint(new UIRect(12, 10, 616, 427), Background, 213);
            canvas.Tint(new UIRect(15, 13, 610, 25), SelectedPanel, 67);
            canvas.DrawLine(12, 10, 628, 10, SecondaryText);
            canvas.DrawLine(12, 437, 628, 437, Divider);
            canvas.DrawLine(12, 11, 12, 437, Divider);
            canvas.DrawLine(628, 11, 628, 437, Divider);
            canvas.DrawLine(22, 40, 618, 40, Divider);
            canvas.DrawText((selectedPage?.Title ?? Title).ToUpperInvariant(), new UIRect(32, 15, 551, 21), 12, true, MainText, true);
            canvas.Tint(new UIRect(19, 44, 459, 380), Panel, 115);
            canvas.DrawLine(486, 46, 486, 425, Divider);
            canvas.DrawLine(501, 384, 607, 384, Divider);

            if (selectedPage == null)
                canvas.DrawText(Title + " Unavailable", new UIRect(46, 206, 415, 34), 17, false, SecondaryText);
            else
            {
                selectedPage.DrawSettings(canvas);
                selectedPage.Draw(canvas);
            }
        }
    }
}
