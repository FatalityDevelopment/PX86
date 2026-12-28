using System;
using System.Collections.Generic;

namespace PX86.Menus.ConsoleSettings
{
    // Shared settings controls. A null console targets Devices/System/Settings.cfg.
    public abstract partial class SettingsPage
    {
        public readonly string? ConsoleName;
        public readonly string Title;
        internal readonly List<UIControl> Controls = new();

        protected SettingsPage(string? consoleName, string title)
        {
            ConsoleName = consoleName;
            Title = title;
        }

        protected void Add(UIControl control) => Controls.Add(control);

        public virtual void Draw(UIRenderContext canvas) { }
    }

    // A console-specific page supplies the console name for scoped persistence.
    public abstract class ConsoleSettingsPage : SettingsPage
    {
        protected ConsoleSettingsPage(string consoleName, string title) : base(consoleName, title) { }

        private Window? hostWindow;

        // Console settings are registered by the UI, which owns the live window.
        internal void BindWindow(Window window) => hostWindow = window;

        internal Action<INetworkConfigurator>? NetworkConfiguratorRequested;
        protected void OpenNetworkConfigurator(INetworkConfigurator cards) => NetworkConfiguratorRequested?.Invoke(cards);

        protected (int Width, int Height) GetWindowClientSize() => hostWindow?.GetClientSize() ?? (0, 0);

        // Generate presentation sizes from the rendered image dimensions, not the host monitor.
        protected string[] BuildOutputSizes(int nativeWidth, int nativeHeight)
        {
            var sizes = new List<string> { "Fit to Window" };
            if (nativeWidth <= 0 || nativeHeight <= 0 || hostWindow == null)
                return sizes.ToArray();

            (int clientWidth, int clientHeight) = hostWindow.GetClientSize();

            for (int halfScale = 2; halfScale <= 80; halfScale++)
            {
                int scaledWidth = nativeWidth * halfScale / 2;
                int scaledHeight = nativeHeight * halfScale / 2;
                if (scaledWidth > clientWidth || scaledHeight > clientHeight)
                    break;

                string label = halfScale % 2 == 0 ? $"{halfScale / 2}x" : $"{halfScale / 2}.5x";
                sizes.Add(halfScale == 2 ? $"{nativeWidth}x{nativeHeight}" : $"{scaledWidth}x{scaledHeight} ({label})");
            }
            return sizes.ToArray();
        }

    }
}
