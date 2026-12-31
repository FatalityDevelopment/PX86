using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace PX86
{
    public partial class SidePanel
    {
        // Native tooltips use the user's Windows theme, font, positioning, and
        // hover delay. No STATIC popup windows or custom text measurements.
        private readonly List<TOOLINFO> tooltipTools = new();

        private void CreateNativeTooltip(IntPtr instance)
        {
            INITCOMMONCONTROLSEX controls = new INITCOMMONCONTROLSEX();
            controls.dwSize = (uint)Marshal.SizeOf<INITCOMMONCONTROLSEX>();
            controls.dwICC = ICC_WIN95_CLASSES;
            InitCommonControlsEx(ref controls);

            tooltip = CreateWindowEx(WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, "tooltips_class32", string.Empty, WS_POPUP | TTS_ALWAYSTIP | TTS_NOPREFIX, 0, 0, 0, 0, hwnd, IntPtr.Zero, instance, IntPtr.Zero);
        }

        // This runs on the GS UI thread after buttons are laid out. Every tool's
        // hover rectangle matches its icon row, and captions never duplicate text.
        private void RefreshNativeTooltips()
        {
            ClearNativeTooltips();

            if (tooltip == IntPtr.Zero || !visible || !expanded || FullCaption)
            {
                return;
            }

            for (int i = 0; i < displayedButtons.Count; i++)
            {
                PanelButton button = displayedButtons[i];

                if (string.IsNullOrWhiteSpace(button.Caption))
                {
                    continue;
                }

                if (button.Bounds.top < IconOnlyTop || button.Bounds.bottom <= button.Bounds.top)
                {
                    continue;
                }

                TOOLINFO info = new TOOLINFO();
                info.cbSize = (uint)Marshal.SizeOf<TOOLINFO>();
                // The SidePanel is a custom-drawn popup, so relay actual mouse
                // events explicitly instead of relying on tooltip auto-subclassing.
                info.uFlags = 0;
                info.hwnd = hwnd;
                info.uId = (UIntPtr)(uint)(i + 1);
                info.rect = button.Bounds;
                info.lpszText = Marshal.StringToHGlobalUni(button.Caption);

                if (SendMessage(tooltip, TTM_ADDTOOLW, IntPtr.Zero, ref info) != IntPtr.Zero)
                {
                    tooltipTools.Add(info);
                }
                else
                {
                    Marshal.FreeHGlobal(info.lpszText);
                }
            }
        }

        // The native tooltip window needs the original client mouse messages.
        // Forwarding them explicitly works with our own top-level Win32 WndProc.
        private void RelayNativeTooltipMouse(uint message, IntPtr wParam, IntPtr lParam)
        {
            if (tooltip == IntPtr.Zero || !visible || !expanded || FullCaption || tooltipTools.Count == 0)
            {
                return;
            }

            MSG msg = new MSG();
            msg.hwnd = hwnd;
            msg.message = message;
            msg.wParam = (UIntPtr)unchecked((ulong)wParam.ToInt64());
            msg.lParam = lParam;
            msg.time = unchecked((uint)GetMessageTime());
            GetCursorPos(out msg.pt);

            SendMessage(tooltip, TTM_RELAYEVENT, IntPtr.Zero, ref msg);
        }

        private void HideTooltip()
        {
            if (tooltip != IntPtr.Zero)
            {
                SendMessage(tooltip, TTM_POP, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private void ClearNativeTooltips()
        {
            HideTooltip();

            foreach (TOOLINFO entry in tooltipTools)
            {
                TOOLINFO info = entry;
                SendMessage(tooltip, TTM_DELTOOLW, IntPtr.Zero, ref info);
                Marshal.FreeHGlobal(info.lpszText);
            }

            tooltipTools.Clear();
        }

        private void DestroyNativeTooltip()
        {
            ClearNativeTooltips();

            if (tooltip != IntPtr.Zero)
            {
                DestroyWindow(tooltip);
                tooltip = IntPtr.Zero;
            }
        }
    }
}
