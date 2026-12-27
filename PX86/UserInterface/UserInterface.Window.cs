using System;
using System.Threading;

namespace PX86
{
    public sealed partial class UserInterface
    {
        private static int windowClassSerial;
        private IntPtr owner;
        private IntPtr hwnd;
        private int surfaceWidth;
        private int surfaceHeight;
        private int dockX = int.MinValue;
        private int dockY = int.MinValue;
        private int hoveredControl = -1;
        private int windowThreadManagedId;
        private bool pointerCaptured;
        private bool trackingPointer;
        private IntPtr arrowCursor;
        private IntPtr handCursor;
        private int wheelRemainder;
        private const uint AnimationTimerId = 0x86;
        private const uint AnimationIntervalMs = 8;
        private readonly UIAnimationClock animationClock = new UIAnimationClock();
        private long nextAnimationTicks;
        private bool exitActive;
        private UIVulkan? uiVulkan;

        // Called only by the GS host's existing Win32 window thread.
        internal void Attach(IntPtr parentWindow, Action hostNotifier)
        {
            Detach();

            if (parentWindow == IntPtr.Zero)
            {
                return;
            }

            owner = parentWindow;
            fileDialogOwner = parentWindow;
            Volatile.Write(ref windowThreadManagedId, Environment.CurrentManagedThreadId);

            lock (stateLock)
            {
                notifyHost = hostNotifier;
            }

            WNDCLASS wc = new WNDCLASS();
            wc.lpfnWndProc = windowProc;
            wc.hInstance = GetModuleHandle(null);
            arrowCursor = LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW);
            handCursor = LoadCursor(IntPtr.Zero, (IntPtr)IDC_HAND);
            wc.hCursor = arrowCursor;
            wc.lpszClassName = "PX86UserInterface_" + Interlocked.Increment(ref windowClassSerial);

            if (RegisterClass(ref wc) == 0)
            {
                throw new InvalidOperationException("Could not register the UI overlay window class.");
            }

            // Vulkan owns the visible UI surface. No layered/GDI presentation.
            hwnd = CreateWindowEx(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                wc.lpszClassName, "PX86 UI", WS_POPUP, 0, 0, 1, 1,
                owner, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
                throw new InvalidOperationException("Could not create the Vulkan UI surface.");
            fileDialogOverlay = hwnd;

            // This popup receives menu timers and file-dialog messages. The UI
            // presents to the console's host HWND so game/window capture uses
            // the same output window; renderer resources remain initialized.
            Dock();
            Sync();
        }

        internal void Detach()
        {
            // Closing the GS host can destroy the overlay without a Hide()/Exit().
            // Persist the active page before its window and state are discarded.
            if (displayedVisible && activePage != null)
            {
                activePage.OnCloseRequested();
                displayedVisible = false;
            }

            if (pointerCaptured)
            {
                pointerCaptured = false;
                ReleaseCapture();
            }

            if (hwnd != IntPtr.Zero)
            {
                KillTimer(hwnd, new UIntPtr(AnimationTimerId));
                ShowWindow(hwnd, SW_HIDE);
                DestroyWindow(hwnd);
                hwnd = IntPtr.Zero;
            }

            uiVulkan?.Dispose();
            uiVulkan = null;

            lock (stateLock)
            {
                notifyHost = null;
            }

            owner = IntPtr.Zero;
            fileDialogOwner = IntPtr.Zero;
            fileDialogOverlay = IntPtr.Zero;
            Volatile.Write(ref windowThreadManagedId, 0);
            activePage = null;
            displayedVisible = false;
            lock (stateLock)
            {
                presentedPage = null;
                pagePresented.Reset();
            }
            surfaceWidth = 0;
            surfaceHeight = 0;
            dockX = int.MinValue;
            dockY = int.MinValue;
            hoveredControl = -1;
            pointerCaptured = false;
            wheelRemainder = 0;
            exitActive = false;
        }

        internal void Dock()
        {
            // A minimized owner reports a 0x0 client and hides this owned popup;
            // keep the docked size until WM_SIZE restores it.
            if (hwnd == IntPtr.Zero || owner == IntPtr.Zero || IsIconic(owner) || !GetClientRect(owner, out RECT bounds))
            {
                return;
            }

            int width = Math.Max(1, bounds.right - bounds.left);
            int height = Math.Max(1, bounds.bottom - bounds.top);

            // The overlay is an owned popup using SCREEN coordinates. The render
            // client starts below the title bar, not at the outer window origin.
            POINT origin = new POINT();

            if (!ClientToScreen(owner, ref origin))
            {
                throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error(), "Could not locate the GS render client.");
            }

            bool resized = width != surfaceWidth || height != surfaceHeight;
            bool moved = origin.x != dockX || origin.y != dockY;

            if (!resized && !moved)
            {
                return;
            }

            surfaceWidth = width;
            surfaceHeight = height;
            dockX = origin.x;
            dockY = origin.y;

            // Win32 retains the existing layered-window bitmap when its position
            // changes. Never regenerate or upload splash/menu pixels on WM_MOVE.
            uint flags = SWP_NOACTIVATE | SWP_NOZORDER;

            if (!resized)
            {
                flags |= SWP_NOSIZE;
            }

            if (!SetWindowPos(hwnd, IntPtr.Zero, origin.x, origin.y, width, height, flags))
            {
                throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error(), "Could not dock the UI overlay.");
            }

            // The owner's WM_MOVE still runs inside Windows' modal move loop,
            // even when our outer message pump is paused by a window drag.
            if (moved && !resized && displayedVisible && nextAnimationTicks != 0)
                AnimationStep();

            // Pixel contents only need recomposition when the drawing dimensions
            // actually change. Page switches and hover still repaint separately.
            if (resized && displayedVisible)
            {
                PublishOverlay();
            }
        }

        internal void Sync()
        {
            ApplyTrackingCommands();
            ApplyActiveGameTitle();
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            bool wantVisible;
            bool wantExit;
            UIPage? wantPage;

            lock (stateLock)
            {
                wantVisible = requestedVisible;
                wantExit = requestedExit;
                wantPage = requestedPage == null ? null : pages[requestedPage];
            }

            bool changing = displayedVisible != wantVisible || !ReferenceEquals(activePage, wantPage);

            if (!changing)
            {
                if (wantExit && displayedVisible && !exitActive)
                {
                    BeginExit();
                }
                else if (!wantExit && exitActive)
                {
                    // Show(currentPage) cancels an in-flight Exit(). Continue presenting the active Vulkan page.
                    exitActive = false;
        
                    if (activePage == null || !activePage.WantsAnimation())
                    {
                        KillTimer(hwnd, new UIntPtr(AnimationTimerId));
                    }

                    PublishOverlay();
                }

                return;
            }

            // The Win32 timer is owned by the overlay and runs on the existing GS
            // window thread. It must not outlive the currently visible page.
            KillTimer(hwnd, new UIntPtr(AnimationTimerId));
            nextAnimationTicks = 0;
            exitActive = false;

            if (pointerCaptured)
            {
                pointerCaptured = false;
                ReleaseCapture();
                activePage?.OnPointerCancel();
            }
            navigator.PointerReleased();
            trackingPointer = false; // The leave message goes elsewhere while a game is shown.

            if (displayedVisible && activePage != null)
            {
                activePage.OnHide();
            }

            activePage = wantPage;
            displayedVisible = wantVisible && wantPage != null;
            hoveredControl = -1;
            wheelRemainder = 0;

            if (displayedVisible)
            {
                // Prepare pixels while hidden, then show the ready surface.
                Dock();
                activePage!.OnShow();

                if (activePage.WantsAnimation())
                {
                    animationClock.Start();
                    activePage.OnAnimationFrame(0.0, 0.0);
                    nextAnimationTicks = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency * activePage.AnimationMinimumDelayMs() / 1000;
                }

                // The UI owns one persistent Vulkan device, pipeline and atlas.
                // Only the presentation swapchain is relinquished to a console.
                bool presentationReady = true;
                if (uiVulkan == null)
                {
                    UIVulkan renderer = new UIVulkan();
                    if (!renderer.Create(owner, surfaceWidth, surfaceHeight))
                    {
                        string error = renderer.FailureReason;
                        renderer.Dispose();
                        throw new InvalidOperationException("Vulkan UI initialization failed: " + error);
                    }
                    uiVulkan = renderer;
                }
                else
                {
                    presentationReady = uiVulkan.ResumePresentation(surfaceWidth, surfaceHeight);
                    if (!presentationReady && !IsIconic(owner))
                        ConsoleOutput.PrintLine(ConsoleColor.Red, "UI swapchain resume pending: " + uiVulkan.FailureReason);
                }
                if (presentationReady) PublishOverlay();

                // A Show() request is asynchronous. Acknowledge it only after
                // the complete first frame has been published and shown.
                lock (stateLock)
                {
                    if (presentationReady && requestedVisible && requestedPage == activePage.Name)
                    {
                        presentedPage = activePage.Name;
                        pagePresented.Set();
                    }
                }

                if (wantExit)
                {
                    BeginExit(false);
                }

                if ((activePage.WantsAnimation() || exitActive || !presentationReady) && SetTimer(hwnd, new UIntPtr(AnimationTimerId), AnimationIntervalMs, IntPtr.Zero) == UIntPtr.Zero)
                {
                    throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error(), "Could not start UI animation timer.");
                }
            }
            else
            {
                // One HWND cannot have two active Vulkan swapchains. Relinquish
                // presentation only; preserve the UI device, shaders, atlas,
                // command buffers and reusable managed workspace for the next menu.
                uiVulkan?.SuspendPresentation();
                persistentCanvas.Reset(surfaceWidth, surfaceHeight);
                UIRasterCache.ClearArtwork();
                // Only when PX86 is what the user is in: a launch asked for from elsewhere must not
                // take the keyboard from another program.
                if (GetForegroundWindow() == owner) SetFocus(owner);
            }
        }

        private void BeginExit(bool startTimer = true)
        {
            // Page transitions share one continuously animated Vulkan background.
            // Never fade it to black or render a CPU opacity pass.
            lock (stateLock)
            {
                requestedVisible = false;
                requestedExit = false;
            }
            Sync();
        }

        // The menu draws directly on the host HWND. Route the host's pointer
        // messages through the existing menu handlers instead of displaying a
        // second Vulkan popup just to receive input.
        internal bool HandleHostPointer(uint message, IntPtr wParam, IntPtr lParam)
        {
            if (!displayedVisible || activePage == null || hwnd == IntPtr.Zero)
                return false;

            WindowProc(hwnd, message, wParam, lParam);
            return true;
        }

        internal void HandleHostPaint()
        {
            if (displayedVisible && activePage != null)
                PublishOverlay();
        }

        private IntPtr WindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
        {
            if (Window.ModalInputBlocked && (message == WM_MOUSEACTIVATE ||
                (message >= 0x0100 && message <= 0x0109) ||
                (message >= 0x0200 && message <= 0x020E)))
                return message == WM_MOUSEACTIVATE ? (IntPtr)MA_NOACTIVATE : IntPtr.Zero;

            switch (message)
            {
                case WM_MOUSEACTIVATE:
                    // Keep clicks on the menu from activating this layered
                    // popup and changing focus away from the GS host window.
                    // MA_NOACTIVATE still delivers the mouse click.
                    return (IntPtr)MA_NOACTIVATE;

                case WM_SETCURSOR:
                    if ((lParam.ToInt64() & 0xFFFF) == HTCLIENT && displayedVisible && GetCursorPos(out POINT cursorPos) && ScreenToClient(owner, ref cursorPos))
                    {
                        UpdatePointerCursor(cursorPos.x, cursorPos.y);
                        return (IntPtr)1;
                    }
                    break;

                case WM_ERASEBKGND:
                    return (IntPtr)1;

                case WM_PAINT:
                    // An owned Vulkan popup can have its swapchain
                    // invalidated when the owner changes presentation state.
                    // Re-publish a complete frame rather than leave a stale frame.
                    IntPtr hdc = BeginPaint(window, out PAINTSTRUCT paint);
                    EndPaint(window, ref paint);
                    if (displayedVisible && !exitActive) PublishOverlay();
                    return IntPtr.Zero;

                case WM_TIMER:
                    if (wParam.ToInt64() == (long)AnimationTimerId)
                    {
                        AnimationStep();
                    }
                    return IntPtr.Zero;

                case WM_MOUSEMOVE:
                    if (displayedVisible && !exitActive)
                    {
                        int x = (short)(lParam.ToInt64() & 0xFFFF);
                        int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                        if (pointerCaptured)
                        {
                            // Animated pages sample the latest cursor position on their
                            // next frame. Do not repaint the entire layered window on
                            // every WM_MOUSEMOVE while dragging the scrollbar.
                            if (activePage?.WantsAnimation() != true &&
                                activePage?.OnPointerMove(new UIRenderContext(IntPtr.Zero, surfaceWidth, surfaceHeight), x, y) == true)
                                PublishOverlay();
                            SetCursor(handCursor);
                        }
                        else
                        {
                            UpdateHover(x, y);
                            UpdatePointerCursor(x, y);
                        }
                    }
                    return IntPtr.Zero;

                case WM_MOUSELEAVE:
                    trackingPointer = false;
                    navigator.PointerLeft();
                    hoveredControl = -1;
                    activePage?.OnPointerHover(new UIRenderContext(IntPtr.Zero, surfaceWidth, surfaceHeight), -1, -1);
                    if (!exitActive)
                    {
                        PublishOverlay();
                    }
                    return IntPtr.Zero;

                case WM_LBUTTONDOWN:
                    if (displayedVisible && !exitActive)
                    {
                        // The Vulkan menu popup intentionally does not take keyboard
                        // focus. Activate its GS host instead, so clicking the
                        // menu also focuses the application window.
                        if (owner != IntPtr.Zero)
                        {
                            if (GetForegroundWindow() != owner) SetForegroundWindow(owner);
                            SetFocus(owner);
                        }

                        int x = (short)(lParam.ToInt64() & 0xFFFF);
                        int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                        if (activePage != null) navigator.PointerPressed(activePage, x, y, surfaceWidth, surfaceHeight);
                        ActivateAt(x, y);
                        if (!pointerCaptured) navigator.PointerReleased();
                    }
                    return IntPtr.Zero;

                case WM_LBUTTONUP:
                    if (pointerCaptured)
                    {
                        int x = (short)(lParam.ToInt64() & 0xFFFF);
                        int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                        pointerCaptured = false;
                        navigator.PointerReleased();
                        ReleaseCapture();
                        // Include the mouse-up position even if no frame occurred
                        // between the last movement and releasing the button.
                        if (activePage?.WantsAnimation() == true)
                            activePage.OnPointerMove(new UIRenderContext(IntPtr.Zero, surfaceWidth, surfaceHeight), x, y);
                        if (activePage?.OnPointerUp(new UIRenderContext(IntPtr.Zero, surfaceWidth, surfaceHeight), x, y) == true)
                            RefreshPageAfterInput();
                        UpdateHover(x, y);
                        UpdatePointerCursor(x, y);
                    }
                    return IntPtr.Zero;

                case WM_CAPTURECHANGED:
                    if (pointerCaptured)
                    {
                        pointerCaptured = false;
                        navigator.PointerReleased();
                        activePage?.OnPointerCancel();
                        PublishOverlay();
                    }
                    return IntPtr.Zero;

                case WM_MOUSEWHEEL:
                    if (displayedVisible && !exitActive && activePage != null)
                    {
                        POINT mouse = new POINT
                        {
                            x = (short)(lParam.ToInt64() & 0xFFFF),
                            y = (short)((lParam.ToInt64() >> 16) & 0xFFFF)
                        };
                        if (ScreenToClient(owner, ref mouse))
                        {
                            wheelRemainder += (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                            int steps = wheelRemainder / 120;
                            wheelRemainder -= steps * 120;
                            if (steps != 0 && activePage.OnMouseWheel(
                                new UIRenderContext(IntPtr.Zero, surfaceWidth, surfaceHeight),
                                mouse.x, mouse.y, steps))
                            {
                                RefreshPageAfterInput();
                            }
                        }
                    }
                    return IntPtr.Zero;

                case WM_DESTROY:
                    if (displayedVisible && activePage != null)
                    {
                        activePage.OnCloseRequested();
                        displayedVisible = false;
                    }
                    return IntPtr.Zero;
            }

            return DefWindowProc(window, message, wParam, lParam);
        }

        // Win32 WM_TIMER is low priority and can be deferred by a busy message
        // queue. The GS host also calls this after dispatched messages, so the
        // animation continues even while its window receives frequent updates.
        internal void AnimationStep()
        {
            if (hwnd == IntPtr.Zero || !displayedVisible || activePage == null ||
                (!activePage.WantsAnimation() && !exitActive && (uiVulkan?.PresentationReady ?? false)))
            {
                return;
            }

            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now < nextAnimationTicks)
            {
                return;
            }

            nextAnimationTicks = now + System.Diagnostics.Stopwatch.Frequency * activePage.AnimationMinimumDelayMs() / 1000;

            // A selection can open a native dialog or leave this page.
            PollMenuController();
            if (!displayedVisible || activePage == null) return;

            if (uiVulkan != null && !uiVulkan.PresentationReady &&
                !uiVulkan.ResumePresentation(surfaceWidth, surfaceHeight))
                return;

            if (activePage.WantsAnimation())
            {
                // Cursor events arrive independently of the animation timer.
                // Read the current pointer once per frame so scrollbar dragging
                // follows the actual mouse without accumulating redraw latency.
                if (pointerCaptured && GetCursorPos(out POINT cursor) && ScreenToClient(owner, ref cursor))
                    activePage.OnPointerMove(new UIRenderContext(IntPtr.Zero, surfaceWidth, surfaceHeight), cursor.x, cursor.y);

                animationClock.Advance(out double elapsedSeconds, out double deltaSeconds);
                activePage.OnAnimationFrame(elapsedSeconds, deltaSeconds);
            }

            if (!exitActive && !activePage.WantsAnimation())
            {
                KillTimer(hwnd, new UIntPtr(AnimationTimerId));
            }

            // Keep the splash and fog repainting while the owner window moves.
            // Dock() repositions the surface; animation still draws at its own cadence.
            PublishOverlay();
            lock (stateLock)
            {
                if (requestedVisible && requestedPage == activePage.Name && uiVulkan?.PresentationReady == true)
                {
                    presentedPage = activePage.Name;
                    pagePresented.Set();
                }
            }
        }

        // GPU-only presentation; the UI never paints a full CPU bitmap.
        private void PublishOverlay()
        {
            if (hwnd == IntPtr.Zero || !displayedVisible || activePage == null || uiVulkan?.PresentationReady != true) return;
            PaintGpuOverlay(uiVulkan);
        }

        private void UpdateHover(int x, int y)
        {
            if (!trackingPointer)
            {
                TRACKMOUSEEVENT track = new TRACKMOUSEEVENT();
                track.cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<TRACKMOUSEEVENT>();
                track.dwFlags = TME_LEAVE;
                track.hwndTrack = owner;
                trackingPointer = TrackMouseEvent(ref track);
            }
            // A still mouse does not take the focus from the keyboard or controller.
            if (!navigator.PointerMoved(x, y) && navigator.Active) return;

            int next = HitButton(x, y);
            bool pageHoverChanged = activePage?.OnPointerHover(new UIRenderContext(IntPtr.Zero, surfaceWidth, surfaceHeight), x, y) == true;

            if (hoveredControl == next && !pageHoverChanged)
            {
                return;
            }

            hoveredControl = next;
            PublishOverlay();
        }

        private int HitButton(int x, int y)
        {
            if (activePage == null)
            {
                return -1;
            }

            var context = new UIRenderContext(IntPtr.Zero, surfaceWidth, surfaceHeight);
            if (activePage.BlocksUnderlyingControls || activePage.IsOverlayInteractiveAt(context, x, y)) return -1;
            var controls = activePage.Controls;

            for (int index = controls.Count - 1; index >= 0; index--)
            {
                UIControl control = controls[index];
                if ((control is UIButton || control is UIDropdown) && control.Visible && control.Enabled && context.HitTest(control.Bounds, x, y))
                {
                    return index;
                }
            }

            return -1;
        }

        internal bool HandleHostKeyDown(int key, bool controlDown, bool repeat, bool altDown)
        {
            if (!displayedVisible || exitActive || activePage == null) return false;
            if (NavigateByKey(key, controlDown, repeat, altDown)) return true;
            if (!activePage.OnHostKeyDown(key, controlDown)) return false;
            RefreshPageAfterInput();
            return true;
        }

        internal bool HandleHostKeyUp(int key)
        {
            if (!displayedVisible || exitActive || activePage == null || !activePage.CapturesHostKeyboard()) return false;
            if (!activePage.OnHostKeyUp(key)) return false;
            RefreshPageAfterInput();
            return true;
        }

        internal bool HandleHostCharacter(char character)
        {
            if (!displayedVisible || exitActive || activePage == null) return false;
            if (swallowCharacter) return true;
            if (!activePage.OnHostCharacter(character)) return false;
            RefreshPageAfterInput();
            return true;
        }

        private void ActivateAt(int x, int y)
        {
            if (activePage == null) return;
            var context = new UIRenderContext(IntPtr.Zero, surfaceWidth, surfaceHeight);
            if (activePage.OnOverlayPointerDown(context, x, y))
            {
                RefreshPageAfterInput();
                return;
            }
            int index = HitButton(x, y);
            int dialogs = Volatile.Read(ref Window.ModalDialogsOpened);

            if (index >= 0)
            {
                // This is a host UI callback on the GS Win32 thread. Emulator
                // mutations should be queued through the emulator command path.
                activePage.Controls[index].Click();
                RefreshPageAfterInput();
            }
            else if (activePage.OnPointerDown(
                new UIRenderContext(IntPtr.Zero, surfaceWidth, surfaceHeight), x, y))
            {
                // The dialog this click opened took the button release: nothing is held down now.
                if (dialogs != Volatile.Read(ref Window.ModalDialogsOpened)) activePage?.OnPointerCancel();
                else
                {
                    pointerCaptured = true;
                    SetCapture(owner);
                }
                RefreshPageAfterInput();
            }
        }

        private void UpdatePointerCursor(int x, int y)
        {
            UIRenderContext canvas = new UIRenderContext(IntPtr.Zero, surfaceWidth, surfaceHeight);
            bool interactive = activePage?.IsOverlayInteractiveAt(canvas, x, y) == true ||
                HitButton(x, y) >= 0 || activePage?.IsInteractiveAt(canvas, x, y) == true;
            SetCursor(interactive ? handCursor : arrowCursor);
        }

        private void RefreshPageAfterInput()
        {
            // Animated pages already repaint on the host window's 60 FPS tick.
            // Painting synchronously for every WM_KEYDOWN and WM_CHAR can draw
            // the entire fog/menu several times for a single typed character,
            // blocking the same window thread that processes keyboard input.
            // Also do not restart the animation clock on each keystroke.
            if (activePage?.WantsAnimation() == true) return;

            // Non-animated pages have no ongoing redraw tick.
            PublishOverlay();
        }
    }
}
