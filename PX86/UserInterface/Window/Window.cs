using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PX86
{
    public sealed class Window
    {
        // A native modal loop must never dispatch input to the emulator or any
        // of the independently owned PX86 overlay windows.
        internal static int ModalDialogDepth;
        internal static bool ModalInputBlocked => Volatile.Read(ref ModalDialogDepth) != 0;

        private volatile bool enabled;
        public bool Enabled { get => enabled; private set => enabled = value; }
        public IntPtr WindowHandle => hwnd;

        public (int Width, int Height) GetClientSize()
        {
            if (hwnd != IntPtr.Zero && GetClientRect(hwnd, out RECT rect))
                return (rect.right - rect.left, rect.bottom - rect.top);
            return (width, height);
        }
        public IntPtr Handle => hwnd;
        public IntPtr HInstance => GetModuleHandle(null);
        private readonly ManualResetEventSlim closed = new(false);
        private readonly ManualResetEventSlim created = new(false);
        public void WaitForClose() => closed.Wait();

        // The emulator releases its GPU surface before the native window is destroyed.
        // The close request must never block the Win32 message thread.
        public void CompleteShutdown()
        {
            Interlocked.Exchange(ref shutdownRequested, 1);
            IntPtr window = hwnd;
            if (window != IntPtr.Zero)
                PostMessage(window, WM_FINISH_SHUTDOWN, IntPtr.Zero, IntPtr.Zero);
        }

        // Output-surface resize notification, independent of renderer API.
        public Action OnSurfaceResized;

        // The window only forwards native input and application exit requests.
        // Platform-specific handling is installed by the selected console.
        public Action<int, IntPtr, bool> OnKeyDown;
        public Action<int, IntPtr> OnKeyUp;
        private volatile Action<string, bool>? onPhysicalShift;
        private bool rawKeyboardRegistered;
        public Action OnFocusLost;
        public Action<IntPtr, uint, IntPtr, IntPtr> OnMouseMessage;
        public volatile Func<int, int, bool> OnGameCursor;
        internal bool GameCursorCrosshair;
        public Action OnBeforeProcessExit;
        public Action OnCloseRequested;

        private Thread thread;
        private IntPtr hwnd;
        private bool running;
        private int shutdownRequested;
        private readonly int width;
        private readonly int height;
        private readonly bool hidden;
        private WndProcDelegate wndProcThunk;
        private IntPtr gameReticleCursor;
        private IntPtr arrowCursor;
        private IntPtr crosshairCursor;
        private IntPtr windowIconLarge;
        private IntPtr windowIconSmall;
        private MetricsWindow metricsWindow;
        private DebuggerWindow? debuggerWindow;
        private SidePanel sidePanel;
        private SidePanel requestedPanel;
        private UserInterface? userInterface;
        private UserInterface? requestedUI;
        private readonly object uiLock = new();
        private readonly object panelLock = new();
        private WindowCaption captionRates;
        private WindowCaption captionPlaying;

        public Window(bool enabled, int width = 1024, int height = 768, bool hidden = false)
        {
            Enabled = enabled;
            this.width = width;
            this.height = height;
            this.hidden = hidden;
            if (!enabled)
                return;

            Settings.MetricsSettingsUpdated += OnMetricsSettingsUpdated;
            PX86.PINE.PINE.DebuggerChanged += OnDebuggerChanged;
            running = true;
            thread = new Thread(WindowThread);
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            // Console Init() needs a valid surface even when no UI page is shown.
            if (!created.Wait(TimeSpan.FromSeconds(10)) || hwnd == IntPtr.Zero)
                throw new InvalidOperationException("Could not create the PX86 render window.");
        }

        private const uint WM_FINISH_SHUTDOWN = 0x8008;
        private const uint WM_RESIZE_CLIENT = 0x8009;
        private int requestedClientWidth;
        private int requestedClientHeight;

        public void SetClientSize(int clientWidth, int clientHeight)
        {
            if (clientWidth < 320 || clientHeight < 200 || hwnd == IntPtr.Zero) return;
            Volatile.Write(ref requestedClientWidth, clientWidth);
            Volatile.Write(ref requestedClientHeight, clientHeight);
            PostMessage(hwnd, WM_RESIZE_CLIENT, IntPtr.Zero, IntPtr.Zero);
        }

        private const uint WM_TOGGLE_DEBUGGER = 0x8010;
        private const uint WM_REFRESH_DEBUGGER = 0x8011;
        private const uint WM_HIDE_DEBUGGER = 0x8012;
        private const uint WM_UPDATE_TOOLBAR = 0x8005;
        private const uint WM_UPDATE_USER_INTERFACE = 0x8006;
        private const uint WM_UPDATE_TITLE = 0x8001;
        private const uint WM_UPDATE_RATES = 0x8002;
        private const uint WM_UPDATE_PLAYING = 0x8004;
        private const uint WM_UPDATE_METRICS_TEXT = 0x8003;
        private const uint WM_UPDATE_METRICS_VISIBILITY = 0x8007;
        private const uint WM_UPDATE_METRICS_POSITION = 0x800A;

        private void OnMetricsSettingsUpdated()
        {
            IntPtr window = hwnd;
            if (window != IntPtr.Zero)
                PostMessage(window, WM_UPDATE_METRICS_POSITION, IntPtr.Zero, IntPtr.Zero);
        }
        private string pendingTitle;
        private string pendingRates;
        private string pendingPlaying;
        private string pendingMetrics;
        private volatile bool metricsRequestedVisible;
        private int titleMessagePending;
        private int ratesMessagePending;
        private int playingMessagePending;
        private int metricsMessagePending;

        public void SetTitle(string title)
        {
            if (hwnd != IntPtr.Zero && !string.IsNullOrEmpty(title))
            {
                Interlocked.Exchange(ref pendingTitle, title);
                if (Interlocked.Exchange(ref titleMessagePending, 1) == 0 &&
                    !PostMessage(hwnd, WM_UPDATE_TITLE, IntPtr.Zero, IntPtr.Zero))
                    Volatile.Write(ref titleMessagePending, 0);
            }
        }

        // Coalesce UI messages so the emulator thread never waits for GDI painting.
        public void SetCaptionRates(string rates)
        {
            if (hwnd == IntPtr.Zero)
                return;
            Interlocked.Exchange(ref pendingRates, rates);
            if (Interlocked.Exchange(ref ratesMessagePending, 1) == 0 &&
                !PostMessage(hwnd, WM_UPDATE_RATES, IntPtr.Zero, IntPtr.Zero))
                Volatile.Write(ref ratesMessagePending, 0);
        }

        public void SetCaptionPlaying(string playing)
        {
            if (hwnd == IntPtr.Zero)
                return;
            Interlocked.Exchange(ref pendingPlaying, playing);
            if (Interlocked.Exchange(ref playingMessagePending, 1) == 0 &&
                !PostMessage(hwnd, WM_UPDATE_PLAYING, IntPtr.Zero, IntPtr.Zero))
                Volatile.Write(ref playingMessagePending, 0);
        }

        // Any console may supply text. This window never computes emulator metrics.
        public void SetMetrics(string text)
        {
            Interlocked.Exchange(ref pendingMetrics, text);
            if (hwnd == IntPtr.Zero || !metricsRequestedVisible) return;
            if (Interlocked.Exchange(ref metricsMessagePending, 1) == 0 &&
                !PostMessage(hwnd, WM_UPDATE_METRICS_TEXT, IntPtr.Zero, IntPtr.Zero))
                Volatile.Write(ref metricsMessagePending, 0);
        }


        public bool LinkPhysicalShift(Action<string, bool>? callback)
        {
            if (callback == null)
            {
                onPhysicalShift = null;
                return false;
            }
            if (!rawKeyboardRegistered && hwnd != IntPtr.Zero)
            {
                RAWINPUTDEVICE device = new RAWINPUTDEVICE
                {
                    UsagePage = 1,
                    Usage = 6,
                    Target = hwnd
                };
                rawKeyboardRegistered = RegisterRawInputDevices(ref device, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            }
            onPhysicalShift = rawKeyboardRegistered ? callback : null;
            return rawKeyboardRegistered;
        }

        private unsafe void RoutePhysicalShift(IntPtr handle)
        {
            if (onPhysicalShift == null || ModalInputBlocked || userInterface?.IsVisible() == true)
                return;

            RAWINPUT input = default;
            uint size = (uint)sizeof(RAWINPUT);
            if (GetRawInputData(handle, 0x10000003, &input, ref size, (uint)sizeof(RAWINPUTHEADER)) != size ||
                size < (uint)sizeof(RAWINPUT) || input.Header.Type != 1)
                return;

            // E0/E1 Shift events are generated for NumPad navigation, not physical
            // Shift transitions. Only the unprefixed 0x2A/0x36 make/break codes count.
            if ((input.Keyboard.Flags & 0x06) != 0) return;
            if (input.Keyboard.MakeCode == 0x2A)
                onPhysicalShift("LeftShift", (input.Keyboard.Flags & 0x01) == 0);
            else if (input.Keyboard.MakeCode == 0x36)
                onPhysicalShift("RightShift", (input.Keyboard.Flags & 0x01) == 0);
        }

        public void ClearConsoleCallbacks()
        {
            OnFocusLost?.Invoke();
            onPhysicalShift = null;
            OnSurfaceResized = null;
            OnKeyDown = null;
            OnKeyUp = null;
            OnFocusLost = null;
            OnMouseMessage = null;
            OnGameCursor = null;
            SetCaptionPlaying(string.Empty);
            SetCaptionRates(string.Empty);
            SetMetrics(string.Empty);
        }

        public void ShowMetrics()
        {
            if (hidden) return;
            metricsRequestedVisible = true;
            if (hwnd != IntPtr.Zero) PostMessage(hwnd, WM_UPDATE_METRICS_VISIBILITY, IntPtr.Zero, IntPtr.Zero);
        }

        public void HideMetrics()
        {
            metricsRequestedVisible = false;
            if (hwnd != IntPtr.Zero) PostMessage(hwnd, WM_UPDATE_METRICS_VISIBILITY, IntPtr.Zero, IntPtr.Zero);
        }

        // The toolbar owns its icons, actions, appearance, and visibility.
        // We only provide native window ownership and UI-thread marshalling.
        public void SetSidePanel(SidePanel? panel)
        {
            if (hidden) return;
            lock (panelLock)
            {
                requestedPanel = panel;
            }

            NotifySidePanel();
        }

        public void HideDebugger()
        {
            IntPtr window = hwnd;
            if (window != IntPtr.Zero) PostMessage(window, WM_HIDE_DEBUGGER, IntPtr.Zero, IntPtr.Zero);
        }

        private void OnDebuggerChanged()
        {
            IntPtr window = hwnd;
            if (window != IntPtr.Zero)
                PostMessage(window, WM_REFRESH_DEBUGGER, IntPtr.Zero, IntPtr.Zero);
        }

        private void NotifySidePanel()
        {
            IntPtr window = hwnd;

            if (window != IntPtr.Zero)
            {
                PostMessage(window, WM_UPDATE_TOOLBAR, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private void RefreshSidePanel()
        {
            SidePanel requested;

            lock (panelLock)
            {
                requested = requestedPanel;
            }

            if (!ReferenceEquals(sidePanel, requested))
            {
                debuggerWindow?.Hide();
                sidePanel?.Detach();
                sidePanel = requested;
                if (sidePanel != null)
                {
                    sidePanel.DebuggerToggle = () => PostMessage(hwnd, WM_TOGGLE_DEBUGGER, IntPtr.Zero, IntPtr.Zero);
                    sidePanel.Attach(hwnd, NotifySidePanel);
                    sidePanel.SetButtonState("Debugger", 0);
                }
            }

            sidePanel?.Sync();
            userInterface?.BindSaveStatePanel(sidePanel);
        }

        // UI is a separate host overlay; only HWND lifetime is managed here.
        public void SetUserInterface(UserInterface? ui)
        {
            lock (uiLock)
            {
                requestedUI = ui;
            }

            NotifyUserInterface();
        }

        // Exit() uses this synchronous handoff so the UI has destroyed its
        // swapchain before an emulator starts presenting to the same HWND.
        internal void ReleaseUserInterfacePresentation()
        {
            IntPtr window = hwnd;
            if (window != IntPtr.Zero)
                SendMessage(window, WM_UPDATE_USER_INTERFACE, IntPtr.Zero, IntPtr.Zero);
        }

        private void NotifyUserInterface()
        {
            IntPtr window = hwnd;

            if (window != IntPtr.Zero)
            {
                PostMessage(window, WM_UPDATE_USER_INTERFACE, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private void RefreshUserInterface()
        {
            UserInterface? requested;

            lock (uiLock)
            {
                requested = requestedUI;
            }

            if (!ReferenceEquals(userInterface, requested))
            {
                userInterface?.Detach();
                userInterface = requested;
                userInterface?.Attach(hwnd, NotifyUserInterface);
                userInterface?.BindSaveStatePanel(sidePanel);
                userInterface?.BindGameTitleCaption(title => SetCaptionPlaying(title == null ? string.Empty : "[" + title + "]"));
            }

            userInterface?.Sync();
        }

        public void SetEnabled(bool enabled)
        {
            if (Enabled == enabled)
                return;

            Enabled = enabled;

            if (!enabled)
            {
                running = false;
                if (hwnd != IntPtr.Zero)
                    PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                return;
            }

            running = true;
            thread = new Thread(WindowThread);
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        private void WindowThread()
        {
            wndProcThunk = WndProc;

            WNDCLASS wc = new WNDCLASS();
            wc.lpfnWndProc = wndProcThunk;
            wc.hInstance = GetModuleHandle(null);
            wc.lpszClassName = "PX86MainWindow";
            wc.hbrBackground = GetStockObject(4); // BLACK_BRUSH
            arrowCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512); // IDC_ARROW
            crosshairCursor = LoadCursor(IntPtr.Zero, (IntPtr)32515); // IDC_CROSS
            wc.hCursor = arrowCursor;

            RegisterClass(ref wc);

            RECT rect = new RECT { left = 0, top = 0, right = width, bottom = height };
            AdjustWindowRectEx(ref rect, WS_OVERLAPPEDWINDOW, false, 0);
            int outerWidth = rect.right - rect.left;
            int outerHeight = rect.bottom - rect.top;

            hwnd = CreateWindowEx(0, wc.lpszClassName, "PX86 - Powered by Fatality",
                WS_OVERLAPPEDWINDOW | (hidden ? 0u : WS_VISIBLE), CW_USEDEFAULT, CW_USEDEFAULT,
                outerWidth, outerHeight, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                Enabled = false;
                running = false;
                created.Set();
                closed.Set();
                return;
            }

            if (hwnd != IntPtr.Zero)
            {
                int darkTitleBar = 1;
                if (DwmSetWindowAttribute(hwnd, 20, ref darkTitleBar, sizeof(int)) != 0)
                    DwmSetWindowAttribute(hwnd, 19, ref darkTitleBar, sizeof(int));
            }

            string exePath = Environment.ProcessPath;
            if (hwnd != IntPtr.Zero && !string.IsNullOrEmpty(exePath))
            {
                uint fileInfoSize = (uint)Marshal.SizeOf<SHFILEINFO>();
                if (SHGetFileInfo(exePath, 0, out SHFILEINFO smallInfo, fileInfoSize, SHGFI_ICON | SHGFI_SMALLICON) != IntPtr.Zero)
                    windowIconSmall = smallInfo.hIcon;
                if (SHGetFileInfo(exePath, 0, out SHFILEINFO largeInfo, fileInfoSize, SHGFI_ICON) != IntPtr.Zero)
                    windowIconLarge = largeInfo.hIcon;

                if (windowIconSmall != IntPtr.Zero)
                    SendMessage(hwnd, WM_SETICON, IntPtr.Zero, windowIconSmall);
                if (windowIconLarge != IntPtr.Zero)
                    SendMessage(hwnd, WM_SETICON, (IntPtr)1, windowIconLarge);
            }

            if (!hidden)
            {
                captionRates = new WindowCaption(hwnd);
                captionPlaying = new WindowCaption(hwnd, centered: true, rightOverlay: captionRates);
                bool captionActive = GetForegroundWindow() == hwnd;
                captionRates.SetActive(captionActive);
                captionPlaying.SetActive(captionActive);
                debuggerWindow = new DebuggerWindow(hwnd, () => sidePanel?.SetButtonState("Debugger", 0));
                metricsWindow = new MetricsWindow(hwnd);
                metricsWindow.SetText(Volatile.Read(ref pendingMetrics));
                if (metricsRequestedVisible) metricsWindow.Show();
                RefreshSidePanel();
                RefreshUserInterface();
            }
            created.Set();

            while (running && GetMessage(out MSG msg, IntPtr.Zero, 0, 0))
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);

                // Keep the host-side splash advancing even if frequent Vulkan
                // window messages defer low-priority WM_TIMER delivery.
                if (running)
                    userInterface?.AnimationStep();
            }


            captionPlaying?.Dispose();
            captionPlaying = null;
            captionRates?.Dispose();
            captionRates = null;
            debuggerWindow?.Dispose();
            debuggerWindow = null;
            metricsWindow?.Dispose();
            metricsWindow = null;
            Settings.MetricsSettingsUpdated -= OnMetricsSettingsUpdated;
            PX86.PINE.PINE.DebuggerChanged -= OnDebuggerChanged;
            sidePanel?.Detach();
            sidePanel = null;
            userInterface?.Detach();
            userInterface = null;
            hwnd = IntPtr.Zero;
            closed.Set();
            if (windowIconSmall != IntPtr.Zero)
            {
                DestroyIcon(windowIconSmall);
                windowIconSmall = IntPtr.Zero;
            }
            if (windowIconLarge != IntPtr.Zero)
            {
                DestroyIcon(windowIconLarge);
                windowIconLarge = IntPtr.Zero;
            }
        }
        private unsafe IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (ModalInputBlocked && (msg == WM_CLOSE ||
                (msg >= 0x0100 && msg <= 0x0109) || (msg >= 0x0200 && msg <= 0x020E)))
                return IntPtr.Zero;

            switch (msg)
            {
                case WM_RESIZE_CLIENT:
                    int clientWidth = Volatile.Read(ref requestedClientWidth);
                    int clientHeight = Volatile.Read(ref requestedClientHeight);
                    RECT sizeRect = new RECT { left = 0, top = 0, right = clientWidth, bottom = clientHeight };
                    if (AdjustWindowRectEx(ref sizeRect, WS_OVERLAPPEDWINDOW, false, 0))
                    {
                        if (!hidden) ShowWindow(hWnd, 9); // SW_RESTORE: keep hidden launch surfaces hidden.
                        SetWindowPos(hWnd, IntPtr.Zero, 0, 0, sizeRect.right - sizeRect.left, sizeRect.bottom - sizeRect.top,
                            SWP_NOZORDER | SWP_NOMOVE | SWP_NOACTIVATE);
                    }
                    return IntPtr.Zero;

                case WM_HIDE_DEBUGGER:
                    debuggerWindow?.Hide();
                    return IntPtr.Zero;
                case WM_REFRESH_DEBUGGER:
                    debuggerWindow?.RefreshAfterAction();
                    return IntPtr.Zero;
                case WM_TOGGLE_DEBUGGER:
                    if (debuggerWindow?.Visible == true) debuggerWindow.Hide();
                    else debuggerWindow?.Show();
                    sidePanel?.SetButtonState("Debugger", debuggerWindow?.Visible == true ? 1 : 0);
                    return IntPtr.Zero;
                case WM_UPDATE_TOOLBAR:
                    RefreshSidePanel();
                    return IntPtr.Zero;
                case WM_UPDATE_USER_INTERFACE:
                    RefreshUserInterface();
                    return IntPtr.Zero;
                case WM_UPDATE_TITLE:
                    Volatile.Write(ref titleMessagePending, 0);
                    string title = Interlocked.Exchange(ref pendingTitle, null);
                    if (title != null)
                        SetWindowText(hWnd, title);
                    return IntPtr.Zero;
                case WM_UPDATE_RATES:
                    Volatile.Write(ref ratesMessagePending, 0);
                    captionRates?.SetText(Interlocked.Exchange(ref pendingRates, null));
                    captionPlaying?.Reposition();
                    return IntPtr.Zero;
                case WM_UPDATE_PLAYING:
                    Volatile.Write(ref playingMessagePending, 0);
                    captionPlaying?.SetText(Interlocked.Exchange(ref pendingPlaying, null));
                    return IntPtr.Zero;
                case WM_UPDATE_METRICS_TEXT:
                    Volatile.Write(ref metricsMessagePending, 0);
                    metricsWindow?.SetText(Interlocked.Exchange(ref pendingMetrics, null));
                    return IntPtr.Zero;
                case WM_UPDATE_METRICS_POSITION:
                    metricsWindow?.Dock();
                    return IntPtr.Zero;
                case WM_UPDATE_METRICS_VISIBILITY:
                    if (metricsRequestedVisible)
                    {
                        metricsWindow?.Show();
                        string latestMetrics = Interlocked.Exchange(ref pendingMetrics, null);
                        if (latestMetrics != null) metricsWindow?.SetText(latestMetrics);
                    }
                    else metricsWindow?.Hide();
                    return IntPtr.Zero;

                // Native Windows caption dims when this window becomes inactive.
                // Apply the same activation state to the centered and right-hand overlays.
                case WM_NCACTIVATE:
                    bool active = wParam != IntPtr.Zero;
                    captionRates?.SetActive(active);
                    captionPlaying?.SetActive(active);
                    return DefWindowProc(hWnd, msg, wParam, lParam);

                case WM_INPUT:
                    RoutePhysicalShift(lParam);
                    return DefWindowProc(hWnd, msg, wParam, lParam);

                // Console-specific key mapping belongs to the selected renderer.
                case WM_KEYDOWN:
                case WM_SYSKEYDOWN:
                    if (userInterface?.HandleHostKeyDown((int)(wParam.ToInt64() & 0xFFFF), (GetKeyState(VK_CONTROL) & 0x8000) != 0) == true)
                        return IntPtr.Zero;
                    OnKeyDown?.Invoke((int)(wParam.ToInt64() & 0xFFFF), lParam, (GetKeyState(VK_CONTROL) & 0x8000) != 0);
                    return IntPtr.Zero;

                case WM_CHAR:
                    if (userInterface?.HandleHostCharacter((char)(wParam.ToInt64() & 0xFFFF)) == true)
                        return IntPtr.Zero;
                    break;

                case WM_KEYUP:
                case WM_SYSKEYUP:
                    if (userInterface?.HandleHostKeyUp((int)(wParam.ToInt64() & 0xFFFF)) == true) return IntPtr.Zero;
                    OnKeyUp?.Invoke((int)(wParam.ToInt64() & 0xFFFF), lParam);
                    return IntPtr.Zero;

                case 0x0008: // WM_KILLFOCUS
                    OnFocusLost?.Invoke();
                    return IntPtr.Zero;

                // ================= WINDOW MANAGEMENT =================
                case WM_ERASEBKGND:
                    // UI Vulkan paints directly to the host surface while a
                    // menu is visible; do not erase its frame with GDI.
                    if (userInterface?.IsVisible() == true)
                        return (IntPtr)1;
                    return DefWindowProc(hWnd, msg, wParam, lParam);

                case 0x0020: // WM_SETCURSOR
                    if (userInterface?.HandleHostPointer(msg, wParam, lParam) == true)
                        return (IntPtr)1;
                    if ((lParam.ToInt64() & 0xFFFF) == 1) // HTCLIENT
                    {
                        var gameCursor = OnGameCursor;
                        if (gameCursor != null && GetCursorPos(out POINT aim) &&
                            ScreenToClient(hWnd, ref aim) && gameCursor(aim.x, aim.y))
                        {
                            if (GameCursorCrosshair)
                            {
                                SetCursor(crosshairCursor);
                                return (IntPtr)1;
                            }
                            if (gameReticleCursor == IntPtr.Zero)
                            {
                                string cursorPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Resources", "Cursors", "AimReticle.cur");
                                gameReticleCursor = LoadImage(IntPtr.Zero, cursorPath, 2, 0, 0, 0x10);
                            }
                            SetCursor(gameReticleCursor != IntPtr.Zero ? gameReticleCursor : crosshairCursor);
                        }
                        else
                            SetCursor(arrowCursor);
                        return (IntPtr)1;
                    }
                    break;

                case 0x02A3: // WM_MOUSELEAVE
                case 0x0215: // WM_CAPTURECHANGED
                    if (userInterface?.HandleHostPointer(msg, wParam, lParam) == true)
                        return IntPtr.Zero;
                    OnMouseMessage?.Invoke(hWnd, msg, wParam, lParam);
                    break;

                case WM_SIZE:
                    captionRates?.Reposition();
                    captionPlaying?.Reposition();
                    metricsWindow?.Dock(true); // Only a GS resize updates metrics height.
                    sidePanel?.Dock();
                    userInterface?.Dock();
                    OnSurfaceResized?.Invoke();
                    return IntPtr.Zero;

                case WM_MOVE:
                    captionRates?.Reposition();
                    captionPlaying?.Reposition();
                    metricsWindow?.Dock();
                    sidePanel?.Dock();
                    userInterface?.Dock();
                    return IntPtr.Zero;

                case WM_PAINT:
                    PAINTSTRUCT ps;
                    BeginPaint(hWnd, out ps);
                    EndPaint(hWnd, ref ps);
                    userInterface?.HandleHostPaint();
                    return IntPtr.Zero;

                case WM_CLOSE:
                    if (Volatile.Read(ref shutdownRequested) != 0)
                        return IntPtr.Zero;

                    // Automation closes a hidden host without a confirmation dialog.
                    // Keep its surface alive until the console has released Vulkan.
                    if (hidden)
                    {
                        if (Interlocked.Exchange(ref shutdownRequested, 1) == 0)
                        {
                            Enabled = false;
                            OnCloseRequested?.Invoke();
                        }
                        return IntPtr.Zero;
                    }

                    if (running && ConfirmProcessExit(hWnd) != IDYES)
                        return IntPtr.Zero;

                    if (Interlocked.Exchange(ref shutdownRequested, 1) != 0)
                        return IntPtr.Zero;

                    // Explicit application exit is immediate. Do not hide the HWND,
                    // wait for emulator threads, or enter Vulkan teardown: a stalled
                    // renderer can keep the process alive after the user confirms Yes.
                    // Windows releases all process resources on termination.
                    TerminateProcess(GetCurrentProcess(), 0);
                    return IntPtr.Zero;

                case WM_FINISH_SHUTDOWN:
                    running = false;
                    DestroyWindow(hWnd);
                    return IntPtr.Zero;

                case WM_DESTROY:
                    if (gameReticleCursor != IntPtr.Zero)
                    {
                        DestroyCursor(gameReticleCursor);
                        gameReticleCursor = IntPtr.Zero;
                    }
                    running = false;
                    Enabled = false;
                    PostQuitMessage(0);
                    return IntPtr.Zero;

                // ================= MOUSE INPUTS =================
                case WM_MOUSE_WHEEL:
                    if (sidePanel?.HandleVolumeWheel(wParam) == true) return IntPtr.Zero;
                    if (userInterface?.HandleHostPointer(msg, wParam, lParam) == true) return IntPtr.Zero;
                    OnMouseMessage?.Invoke(hWnd, msg, wParam, lParam);
                    return IntPtr.Zero;

                case WM_MOUSE_MOVE:
                case WM_MOUSE_LBUTTONDOWN:
                case WM_MOUSE_LBUTTONUP:
                case WM_MOUSE_LBUTTONDBLCLK:
                case WM_MOUSE_RBUTTONDOWN:
                case WM_MOUSE_RBUTTONUP:
                case WM_MOUSE_RBUTTONDBLCLK:
                case WM_MOUSE_MBUTTONDOWN:
                case WM_MOUSE_MBUTTONUP:
                case WM_MOUSE_MBUTTONDBLCLK:
                case WM_MOUSE_XBUTTONDOWN:
                case WM_MOUSE_XBUTTONUP:
                case WM_MOUSE_XBUTTONDBLCLK:
                case WM_MOUSE_HWHEEL:
                    if (userInterface?.HandleHostPointer(msg, wParam, lParam) == true)
                        return IntPtr.Zero;
                    OnMouseMessage?.Invoke(hWnd, msg, wParam, lParam);
                    return IntPtr.Zero;
            }

            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        // MessageBox has no "center on owner" flag. Temporarily hook activation on
        // this window's UI thread and place the dialog at the owner's actual center.
        // The hook is removed as soon as the confirmation dialog closes.
        private int ConfirmProcessExit(IntPtr owner)
        {
            IntPtr hook = IntPtr.Zero;
            HookProc centerDialog = (code, dialog, data) =>
            {
                if (code == HCBT_ACTIVATE && GetWindowRect(owner, out RECT parentRect) && GetWindowRect(dialog, out RECT dialogRect))
                {
                    int x = parentRect.left + ((parentRect.right - parentRect.left) - (dialogRect.right - dialogRect.left)) / 2;
                    int y = parentRect.top + ((parentRect.bottom - parentRect.top) - (dialogRect.bottom - dialogRect.top)) / 2;
                    SetWindowPos(dialog, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
                return CallNextHookEx(hook, code, dialog, data);
            };

            hook = SetWindowsHookEx(WH_CBT, centerDialog, IntPtr.Zero, GetCurrentThreadId());
            Interlocked.Increment(ref ModalDialogDepth);
            try { return MessageBox(owner, "Are you sure you wish to close?", "PX86", MB_YESNO | MB_ICONQUESTION); }
            finally
            {
                Interlocked.Decrement(ref ModalDialogDepth);
                if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
                GC.KeepAlive(centerDialog);
            }
        }

        private const uint WM_MOUSE_MOVE = 0x0200;
        private const uint WM_MOUSE_LBUTTONDOWN = 0x0201;
        private const uint WM_MOUSE_LBUTTONUP = 0x0202;
        private const uint WM_MOUSE_LBUTTONDBLCLK = 0x0203;
        private const uint WM_MOUSE_RBUTTONDOWN = 0x0204;
        private const uint WM_MOUSE_RBUTTONUP = 0x0205;
        private const uint WM_MOUSE_RBUTTONDBLCLK = 0x0206;
        private const uint WM_MOUSE_MBUTTONDOWN = 0x0207;
        private const uint WM_MOUSE_MBUTTONUP = 0x0208;
        private const uint WM_MOUSE_MBUTTONDBLCLK = 0x0209;
        private const uint WM_MOUSE_WHEEL = 0x020A;
        private const uint WM_MOUSE_XBUTTONDOWN = 0x020B;
        private const uint WM_MOUSE_XBUTTONUP = 0x020C;
        private const uint WM_MOUSE_XBUTTONDBLCLK = 0x020D;
        private const uint WM_MOUSE_HWHEEL = 0x020E;

        private const uint WM_INPUT = 0x00FF;
        private const uint WM_KEYDOWN = 0x0100;
        private const uint WM_CHAR = 0x0102;
        private const uint WM_KEYUP = 0x0101;
        private const uint WM_SYSKEYDOWN = 0x0104;
        private const uint WM_SYSKEYUP = 0x0105;
        private const uint MAPVK_VSC_TO_VK_EX = 3;
        private const int VK_BACK = 0x08;
        private const int VK_RETURN = 0x0D;
        private const int VK_SHIFT = 0x10;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU = 0x12;
        private const int VK_LEFT = 0x25;
        private const int VK_UP = 0x26;
        private const int VK_RIGHT = 0x27;
        private const int VK_DOWN = 0x28;
        private const int VK_NUMPAD0 = 0x60;
        private const int VK_NUMPAD9 = 0x69;
        private const int VK_LSHIFT = 0xA0;
        private const int VK_RSHIFT = 0xA1;
        private const int VK_LCONTROL = 0xA2;
        private const int VK_RCONTROL = 0xA3;
        private const int VK_F1 = 0x70;
        private const int VK_F2 = 0x71;
        private const int VK_F4 = 0x73;
        private const int VK_F5 = 0x74;
        private const int VK_F6 = 0x75;
        private const int VK_F7 = 0x76;
        private const int VK_F8 = 0x77;
        private const int VK_F9 = 0x78;
        private const int VK_F10 = 0x79;
        private const int VK_F11 = 0x7A;
        private const int VK_F12 = 0x7B;
        private const int VK_SNAPSHOT = 0x2C;
        private const int VK_OEM_3 = 0xC0;

        private const int CW_USEDEFAULT = unchecked((int)0x80000000);
        private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
        private const uint WS_VISIBLE = 0x10000000;
        private const uint WM_PAINT = 0x000F;
        private const uint WM_ERASEBKGND = 0x0014;
        private const uint WM_NCACTIVATE = 0x0086;
        private const uint WM_SIZE = 0x0005;
        private const uint WM_MOVE = 0x0003;
        private const uint WM_CLOSE = 0x0010;
        private const uint MB_YESNO = 0x00000004;
        private const uint MB_ICONQUESTION = 0x00000020;
        private const int IDYES = 6;
        private const int WH_CBT = 5;
        private const int HCBT_ACTIVATE = 5;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint WM_DESTROY = 0x0002;
        private const uint WM_SETICON = 0x0080;
        private const uint SHGFI_ICON = 0x00000100;
        private const uint SHGFI_SMALLICON = 0x00000001;


        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left, top, right, bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WNDCLASS
        {
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort UsagePage;
            public ushort Usage;
            public uint Flags;
            public IntPtr Target;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER
        {
            public uint Type;
            public uint Size;
            public IntPtr Device;
            public IntPtr WParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWKEYBOARD
        {
            public ushort MakeCode;
            public ushort Flags;
            public ushort Reserved;
            public ushort VKey;
            public uint Message;
            public uint ExtraInformation;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUT
        {
            public RAWINPUTHEADER Header;
            public RAWKEYBOARD Keyboard;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int pt_x;
            public int pt_y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PAINTSTRUCT
        {
            public IntPtr hdc;
            public bool fErase;
            public int rcPaint_left;
            public int rcPaint_top;
            public int rcPaint_right;
            public int rcPaint_bottom;
            public bool fRestore;
            public bool fIncUpdate;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] rgbReserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x, y; }
        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT point);
        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hwnd, ref POINT point);
        [DllImport("user32.dll")]
        private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr name);
        [DllImport("user32.dll")]
        private static extern IntPtr SetCursor(IntPtr cursor);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadImage(IntPtr instance, string fileName, uint type, int width, int height, uint flags);
        [DllImport("user32.dll")]
        private static extern bool DestroyCursor(IntPtr cursor);

        [DllImport("user32.dll")]
        private static extern ushort RegisterClass(ref WNDCLASS lpWndClass);
        [DllImport("user32.dll")]
        private static extern bool AdjustWindowRectEx(ref RECT lpRect, uint dwStyle, bool bMenu, uint dwExStyle);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterRawInputDevices(ref RAWINPUTDEVICE devices, uint count, uint size);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern unsafe uint GetRawInputData(IntPtr handle, uint command, void* data, ref uint size, uint headerSize);
        [DllImport("user32.dll")]
        private static extern bool GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);
        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);
        [DllImport("user32.dll")]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int nExitCode);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBox(IntPtr hWnd, string lpText, string lpCaption, uint uType);
        [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProc callback, IntPtr module, uint threadId);
        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int command);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")]
        private static extern short GetKeyState(int nVirtKey);
        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetModuleHandle(string lpModuleName);
        [DllImport("gdi32.dll")]
        private static extern IntPtr GetStockObject(int fnObject);
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, out SHFILEINFO psfi, uint cbFileInfo, uint uFlags);
        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);
        [DllImport("user32.dll")]
        private static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT lpPaint);
        [DllImport("user32.dll")]
        private static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT lpPaint);
        [DllImport("user32.dll")]
        private static extern bool SetWindowText(IntPtr hWnd, string lpString);
    }
}
