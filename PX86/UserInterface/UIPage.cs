using System;
using System.Collections.Generic;

namespace PX86
{
    /// <summary>
    /// Base class for a named, independent UI page. The page constructor builds its controls.
    /// Menu layout uses host-independent coordinates that map to the full client rectangle on each axis.
    /// </summary>
    public abstract class UIPage
    {
        public readonly string Name;
        public string Title;

        // Pages decide whether to use the common panel and cover the display.
        public bool DrawFrame = true;
        public bool OpaqueBackground = false;

        internal readonly List<UIControl> Controls = new();

        protected UIPage(string name, string title)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Page name is required.", nameof(name));
            }

            Name = name;
            Title = title;
        }

        protected void Add(UIControl control)
        {
            if (control == null)
            {
                throw new ArgumentNullException(nameof(control));
            }

            Controls.Add(control);
        }


        // Individual pages may override these as new functionality is added.
        public virtual void OnShow()
        {
        }

        public virtual void OnHide()
        {
        }

        // Hide()/Exit() may be requested just before the host stops processing
        // UI messages. Pages can persist their state before the fade completes.
        public virtual void OnCloseRequested()
        {
        }

        // The host drives only pages that request animation. Other menus remain idle.
        public virtual bool WantsAnimation()
        {
            return false;
        }

        // Continuous visuals such as fog do not count as a finite animation.
        // Pages with an opening sequence override this to report completion.
        public virtual bool IsAnimationComplete() => true;

        // Minimum time between host-side animation frames. A menu can opt into
        // the native timer's full cadence without speeding up other pages.
        public virtual int AnimationMinimumDelayMs() => 16;

        public virtual void OnAnimationFrame(double elapsedSeconds, double deltaSeconds)
        {
        }

        // Coordinates are physical host-client pixels. The render context maps
        // virtual menu rectangles to the actual window size for hit testing.
        // Popover input has priority over underlying buttons in the host controls list.
        public virtual bool BlocksUnderlyingControls => false;
        public virtual bool OnOverlayPointerDown(UIRenderContext canvas, int x, int y) => false;
        public virtual bool IsOverlayInteractiveAt(UIRenderContext canvas, int x, int y) => false;
        public virtual bool OnPointerDown(UIRenderContext canvas, int x, int y) => false;
        public virtual bool OnPointerMove(UIRenderContext canvas, int x, int y) => false;
        public virtual bool OnPointerUp(UIRenderContext canvas, int x, int y) => false;
        public virtual bool OnPointerHover(UIRenderContext canvas, int x, int y) => false;
        public virtual void OnPointerCancel() { }
        public virtual bool IsInteractiveAt(UIRenderContext canvas, int x, int y) => false;

        // Positive wheel steps scroll toward the previous item.
        public virtual bool OnMouseWheel(UIRenderContext canvas, int x, int y, int steps) => false;

        // Host keyboard input is used only by pages with active text fields.
        public virtual bool OnHostKeyDown(int key, bool controlDown) => false;
        public virtual bool OnHostKeyUp(int key) => false;
        public virtual bool OnHostCharacter(char character) => false;

        // Queried by the host window so keyboard input can be queued to the
        // independent UI thread without synchronously waiting for drawing.
        public virtual bool CapturesHostKeyboard() => false;

        // ---- Highlight and keyboard/controller navigation (see UINavigator) ----

        // The page's selectable regions, in drawing order. Buttons are added by the host.
        internal virtual void CollectTargets(List<UITarget> targets) { }
        // Popups report a higher layer; each layer keeps its own focus.
        internal virtual int NavigationLayer => 0;
        // A popup owns the input: the buttons beneath it are not selectable.
        internal virtual bool NavigationModal => false;
        internal virtual (object Owner, int Part)? DefaultFocus => null;
        internal virtual (object Owner, int Part)? TakeFocusRequest() => null;
        internal virtual void OnNavigationFocus(object owner, int part) { }
        // Return true when the page handled the command itself.
        internal virtual bool OnNavigate(UITarget focus, NavigationCommand command) => false;
        internal virtual void OnNavigateBack(object? owner) { }
        // What is highlighted this frame, for targets the page lights up itself.
        internal ((object Owner, int Part) Id, float Strength, bool Focused)? Highlight;
        // A controller cannot type: it finishes or cancels the edit.
        internal virtual void OnNavigateText(NavigationCommand command) => OnHostKeyDown(command switch
        {
            NavigationCommand.Back => 0x1B,
            NavigationCommand.Left => 0x25,
            NavigationCommand.Right => 0x27,
            _ => 0x0D
        }, false);
        // A text field is being edited: the keyboard types instead of navigating.
        internal virtual bool HasTextFocus => false;
        // The next key or pad press is being recorded.
        internal virtual bool HasInputCapture => false;

        // Page-specific visuals live in their own menu file, not the UI manager.
        public virtual void Draw(UIRenderContext canvas)
        {
        }

        // Popovers/dialogs draw above the page's normal controls.
        public virtual void DrawOverlay(UIRenderContext canvas)
        {
        }
    }
}
