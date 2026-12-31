using System;
using Vortice.Vulkan;

namespace PX86
{
    // The host owns the native window. Console projects borrow its render surface
    // through this class, without holding a reference to UserInterface or its pages.
    // Vulkan, D3D, OpenGL, etc. remain responsibilities of each console renderer.
    public sealed class GraphicsSystem
    {
        private readonly Window window;

        public GraphicsSystem(Window window)
        {
            this.window = window ?? throw new ArgumentNullException(nameof(window));
            GameConsole.Recorder.Cursor = window.CapturedCursor;
        }

        // The window is created on a separate thread, so the native handles
        // must be resolved when used, not captured in the constructor.
        public IntPtr WindowHandle => window.WindowHandle;
        public (int Width, int Height) GetClientSize() => window.GetClientSize();

        // The surface of this window, made by the part of the system PX86 is built for.
        public static string SurfaceExtension => VulkanSurface.Extension;
        public VkResult CreateSurface(VkInstanceApi api, out VkSurfaceKHR surface) =>
            VulkanSurface.Create(api, window.WindowHandle, out surface);

        // The picture as presented: its pixels and the proportions it is shown in.
        public void FitPicture(int width, int height, int shapeWidth, int shapeHeight) =>
            window.FitPicture(width, height, shapeWidth, shapeHeight);

        // Link callbacks as part of console initialization, not through static
        // namespace lookups. The host window forwards native events as-is.
        public void LinkResize(Action? callback) => window.OnSurfaceResized = callback;
        public void LinkInput(Action<int, IntPtr, bool>? keyDown, Action<int, IntPtr>? keyUp, Action? focusLost, Action<IntPtr, uint, IntPtr, IntPtr>? mouse)
        {
            window.OnKeyDown = keyDown;
            window.OnKeyUp = keyUp;
            window.OnFocusLost = focusLost;
            window.OnMouseMessage = mouse;
        }

        public bool LinkPhysicalShift(Action<string, bool>? callback) => window.LinkPhysicalShift(callback);

        // Register only while the game uses the mouse. The hit test selects
        // where to draw its reticle, which can be smaller than the window.
        // gameArea covers the whole rendered game image (default: the reticle
        // area); pointer motion outside it reveals the full-screen side panel.
        public void LinkGameCursor(Func<int, int, bool>? callback, bool stylus = false, Func<int, int, bool>? gameArea = null)
        {
            window.GameCursorStylus = stylus;
            window.OnGameArea = callback == null ? null : gameArea ?? callback;
            window.OnGameCursor = callback;
        }

        // The console owns the panel; this host only attaches its native window.
        public void SetSidePanel(SidePanel? panel) => window.SetSidePanel(panel);

        public void SetTitle(string title) => window.SetTitle(title);
        public void SetCaptionRates(string rates) => window.SetCaptionRates(rates);
        public void SetCaptionPlaying(string playing) => window.SetCaptionPlaying(playing);
        public void SetMetrics(string metrics) => window.SetMetrics(metrics);
        public void ShowMetrics() => window.ShowMetrics();
        public void HideMetrics() => window.HideMetrics();
        public void HideDebugger() => window.HideDebugger();

        // The host unlinks console-specific input and resize callbacks;
        // neither the native window nor the independent UI overlay is destroyed.
        public void ClearConsoleCallbacks() => window.ClearConsoleCallbacks();
    }
}
