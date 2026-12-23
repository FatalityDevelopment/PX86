using System;
using System.Net;
using System.Threading;

namespace PX86
{
    // One self-rendered popup, following the existing Volume side-panel pattern.
    // Buttons, option selectors, and text fields are drawn and hit-tested here;
    // no native BUTTON, EDIT, STATIC, or other child controls are created.
    public partial class SidePanel
    {
        private const int LinkPopupWidth = 316;
        private const int LinkPopupHeight = 208;
        private const uint LinkWMClose = 0x0010;
        private const uint LinkWMKeyDown = 0x0100;
        private const uint LinkWMChar = 0x0102;
        private const uint LinkWMKillFocus = 0x0008;
        private const int LinkSelect = 1, PrinterSelect = 2, LinkIp = 3, LinkPort = 4;
        private const int LinkListen = 5, LinkConnect = 6, LinkDisconnect = 7, LinkClose = 8;
        private const uint LinkAccent = 0x00D59A58;
        private const uint LinkField = 0x00303030;
        private const uint LinkBorder = 0x00505050;
        private NativeWindowProc? linkWindowProc;
        private IntPtr linkPopup;
        private bool linkVisible;
        private int linkHovered, linkPressed, linkEditing, linkCaret;
        private bool linkAllSelected;
        private string linkIp = "127.0.0.1";
        private string linkPort = "8765";
        private string linkMessage = string.Empty;
        private GameLink.LinkStatus lastLinkStatus = (GameLink.LinkStatus)255;
        private GameLink.LinkMode lastLinkMode = (GameLink.LinkMode)255;
        private bool lastLinkConnected;
        private string lastLinkError = string.Empty;

        private void CreateLinkPopup(IntPtr instance)
        {
            linkWindowProc = LinkWindowProc;
            WNDCLASS windowClass = new()
            {
                lpfnWndProc = linkWindowProc,
                hInstance = instance,
                lpszClassName = "PX86GameLink_" + Interlocked.Increment(ref windowClassSerial),
                hCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512)
            };
            if (RegisterClass(ref windowClass) == 0) return;
            linkPopup = CreateWindowEx(WS_EX_TOOLWINDOW, windowClass.lpszClassName,
                "Game Link", WS_POPUP, 0, 0, LinkPopupWidth, LinkPopupHeight,
                owner, IntPtr.Zero, instance, IntPtr.Zero);
            UpdateLinkPopup(true);
        }

        private void ToggleLinkPopup()
        {
            if (linkPopup == IntPtr.Zero) return;
            if (linkVisible) { HideLinkPopup(); return; }
            HideVolumePopup();
            if (statePanelOpen) CloseStatePopup();
            linkVisible = true;
            linkEditing = 0;
            linkPressed = linkHovered = 0;
            SetExpanded(true);
            UpdateLinkPopup(true);
            DockLinkPopup();
        }

        private void HideLinkPopup()
        {
            linkVisible = false;
            linkEditing = linkPressed = linkHovered = 0;
            linkAllSelected = false;
            if (linkPopup != IntPtr.Zero) ShowWindow(linkPopup, SW_HIDE);
            if (owner != IntPtr.Zero && GetFocus() == linkPopup) SetFocus(owner);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetFocus();

        private void DockLinkPopup()
        {
            if (!linkVisible || linkPopup == IntPtr.Zero || hwnd == IntPtr.Zero) return;
            if (!visible || IsIconic(owner)) { ShowWindow(linkPopup, SW_HIDE); return; }
            if (!GetWindowRect(hwnd, out RECT panel)) return;
            int index = displayedButtons.FindIndex(button => button.Name == "GameLink");
            int top = index >= 0 ? displayedButtons[index].Bounds.top : 62;
            int x = dockRight ? panel.left - LinkPopupWidth : panel.right;
            int y = panel.top + top;
            SetWindowPos(linkPopup, hwnd, x, y, LinkPopupWidth, LinkPopupHeight, SWP_NOACTIVATE);
            if (!IsWindowVisible(linkPopup)) ShowWindow(linkPopup, SW_SHOWNOACTIVATE);
        }

        private void UpdateLinkPopup(bool force = false)
        {
            GameLink link = GameConsole.Link;
            GameLink.LinkStatus status = link.Status;
            GameLink.LinkMode mode = link.Mode;
            bool connected = link.Connected;
            string error = link.LastError;
            if (!force && status == lastLinkStatus && mode == lastLinkMode &&
                connected == lastLinkConnected && error == lastLinkError) return;
            lastLinkStatus = status;
            lastLinkMode = mode;
            lastLinkConnected = connected;
            lastLinkError = error;
            SetButtonState("GameLink", connected ? 1 : 0);
            if (linkPopup != IntPtr.Zero) InvalidateRect(linkPopup, IntPtr.Zero, false);
        }

        private static bool LinkContains(int x, int y, int left, int top, int right, int bottom) =>
            x >= left && x < right && y >= top && y < bottom;

        private int LinkHit(int x, int y)
        {
            bool printer = GameConsole.Link.Mode == GameLink.LinkMode.Printer;
            bool gba = SaveStateConsoleName == "GameBoy Advance";
            if (LinkContains(x, y, 14, 10, 151, 41)) return LinkSelect;
            if (!gba && LinkContains(x, y, 158, 10, 302, 41)) return PrinterSelect;
            if (printer) return LinkContains(x, y, 204, 163, 302, 196) ? LinkClose : 0;
            if (LinkContains(x, y, 70, 56, 302, 85)) return LinkIp;
            if (LinkContains(x, y, 70, 92, 179, 121)) return LinkPort;
            if (LinkContains(x, y, 204, 163, 302, 196)) return LinkClose;
            GameLink.LinkStatus status = GameConsole.Link.Status;
            if (status is GameLink.LinkStatus.Listening or GameLink.LinkStatus.Connecting or GameLink.LinkStatus.Connected)
                return LinkContains(x, y, 14, 163, 197, 196) ? LinkDisconnect : 0;
            if (LinkContains(x, y, 14, 163, 102, 196)) return LinkListen;
            if (LinkContains(x, y, 109, 163, 197, 196)) return LinkConnect;
            return 0;
        }

        private static void LinkFill(IntPtr dc, int left, int top, int right, int bottom, IntPtr brush)
        {
            RECT rect = new() { left = left, top = top, right = right, bottom = bottom };
            FillRect(dc, ref rect, brush);
        }

        private static void LinkText(IntPtr dc, string text, int x, int y, int right, int bottom, bool center = false)
        {
            HostText.Draw(dc, text, x, y, right, bottom, center ? HostText.Align.Center : HostText.Align.Left);
        }

        private void PaintLinkPopup(IntPtr window)
        {
            IntPtr dc = BeginPaint(window, out PAINTSTRUCT paint);
            if (dc == IntPtr.Zero) return;
            RECT background = new() { left = 0, top = 0, right = LinkPopupWidth, bottom = LinkPopupHeight };
            FillRect(dc, ref background, backgroundBrush);
            SetBkMode(dc, 1);
            SelectObject(dc, captionFont);
            GameLink link = GameConsole.Link;
            bool printer = link.Mode == GameLink.LinkMode.Printer;
            bool gba = SaveStateConsoleName == "GameBoy Advance";
            bool active = link.Status is GameLink.LinkStatus.Listening or GameLink.LinkStatus.Connecting or GameLink.LinkStatus.Connected;
            IntPtr fieldBrush = CreateSolidBrush(LinkField);
            IntPtr borderBrush = CreateSolidBrush(LinkBorder);
            IntPtr accentBrush = CreateSolidBrush(LinkAccent);
            try
            {
                // Option buttons are part of the panel artwork, not Win32 radio buttons.
                LinkFill(dc, 14, 10, 151, 41, printer ? fieldBrush : hoverBrush);
                LinkFill(dc, 158, 10, 302, 41, printer ? hoverBrush : fieldBrush);
                if (!printer) LinkFill(dc, 14, 39, 151, 41, accentBrush);
                else LinkFill(dc, 158, 39, 302, 41, accentBrush);
                SelectObject(dc, captionFont);
                SetTextColor(dc, ColorForeground);
                LinkText(dc, "Game Link", 14, 10, 151, 40, true);
                SetTextColor(dc, gba ? ColorMuted : ColorForeground);
                LinkText(dc, "Printer", 158, 10, 302, 40, true);
                SetTextColor(dc, ColorForeground);

                if (!printer)
                {
                    LinkText(dc, "IP:", 16, 57, 66, 85);
                    LinkText(dc, "Port:", 16, 93, 66, 121);
                    PaintLinkField(dc, 70, 56, 302, 85, linkIp, LinkIp, fieldBrush, borderBrush, accentBrush);
                    PaintLinkField(dc, 70, 92, 179, 121, linkPort, LinkPort, fieldBrush, borderBrush, accentBrush);
                }
                else
                {
                    LinkText(dc, "Virtual printer connected", 16, 55, 300, 81);
                    LinkText(dc, "Output: Devices/Consoles/", 16, 82, 300, 104);
                    LinkText(dc, SaveStateConsoleName + "/Printer/*.png", 16, 105, 300, 127);
                }

                string message = !string.IsNullOrEmpty(linkMessage) ? linkMessage :
                    printer ? "Printer ready" : link.Status switch
                    {
                        GameLink.LinkStatus.Listening => "Listening for peer...",
                        GameLink.LinkStatus.Connecting => "Connecting...",
                        GameLink.LinkStatus.Connected => "Game Link connected",
                        _ => string.IsNullOrEmpty(link.LastError) ? "Disconnected" : link.LastError
                    };
                SetTextColor(dc, link.Connected ? LinkAccent : ColorMuted);
                LinkText(dc, message, 16, 128, 300, 151);
                SetTextColor(dc, ColorForeground);

                if (!printer)
                {
                    if (active)
                        PaintLinkButton(dc, "Disconnect", 14, 163, 197, 196, LinkDisconnect, borderBrush, accentBrush);
                    else
                    {
                        PaintLinkButton(dc, "Listen", 14, 163, 102, 196, LinkListen, borderBrush, accentBrush);
                        PaintLinkButton(dc, "Connect", 109, 163, 197, 196, LinkConnect, borderBrush, accentBrush);
                    }
                }
                PaintLinkButton(dc, "Close", 204, 163, 302, 196, LinkClose, borderBrush, accentBrush);
            }
            finally
            {
                DeleteObject(fieldBrush);
                DeleteObject(borderBrush);
                DeleteObject(accentBrush);
                EndPaint(window, ref paint);
            }
        }

        private void PaintLinkButton(IntPtr dc, string text, int left, int top, int right, int bottom,
            int id, IntPtr border, IntPtr accent)
        {
            LinkFill(dc, left, top, right, bottom, id == linkPressed ? accent :
                id == linkHovered ? hoverBrush : border);
            LinkFill(dc, left + 1, top + 1, right - 1, bottom - 1,
                id == linkPressed ? hoverBrush : backgroundBrush);
            SetTextColor(dc, ColorForeground);
            LinkText(dc, text, left, top, right, bottom, true);
        }

        private void PaintLinkField(IntPtr dc, int left, int top, int right, int bottom,
            string value, int id, IntPtr field, IntPtr border, IntPtr accent)
        {
            LinkFill(dc, left, top, right, bottom, linkEditing == id ? accent : border);
            LinkFill(dc, left + 1, top + 1, right - 1, bottom - 1, field);
            SetTextColor(dc, ColorForeground);
            if (linkEditing == id && linkAllSelected)
                LinkFill(dc, left + 5, top + 5, right - 5, bottom - 5, hoverBrush);
            // While typing, the field follows the cursor instead of making the text smaller.
            int first = 0;
            if (linkEditing == id)
            {
                int caret = Math.Clamp(linkCaret, 0, value.Length), room = right - left - 14, end = value.Length;
                while (first < caret && HostText.Width(dc, value[first..caret]) > room) first++;
                while (end > caret && HostText.Width(dc, value[first..end]) > room) end--;
                value = value[..end];
            }
            LinkText(dc, value[first..], left + 7, top + 2, right - 7, bottom - 2);
            if (linkEditing == id && !linkAllSelected)
            {
                // Text input and its caret are rendered in the same GDI pass as the UI.
                string prefix = linkAllSelected ? "" : value[first..Math.Clamp(linkCaret, first, value.Length)];
                RECT measure = new();
                DrawText(dc, prefix, -1, ref measure, DT_CALCRECT | DT_SINGLELINE);
                int caretX = Math.Min(right - 6, left + 7 + measure.right - measure.left);
                LinkFill(dc, caretX, top + 7, caretX + 1, bottom - 6, accent);
            }
        }

        private void LinkAction(int action)
        {
            GameLink link = GameConsole.Link;
            linkMessage = string.Empty;
            switch (action)
            {
                case LinkSelect: link.SelectMode(GameLink.LinkMode.GameLink); break;
                case PrinterSelect:
                    if (SaveStateConsoleName != "GameBoy Advance") link.SelectMode(GameLink.LinkMode.Printer);
                    break;
                case LinkListen:
                case LinkConnect:
                    if (!int.TryParse(linkPort, out int port) || port is < 1 or > 65535)
                    {
                        linkMessage = "Invalid port (1-65535)";
                        break;
                    }
                    if (action == LinkListen)
                    {
                        if (!link.Listen(port)) linkMessage = link.LastError;
                    }
                    else if (!IPAddress.TryParse(linkIp, out _) || !link.Connect(linkIp, port))
                        linkMessage = "Invalid IP address or port";
                    break;
                case LinkDisconnect: link.Disconnect(); break;
                case LinkClose: HideLinkPopup(); break;
            }
            UpdateLinkPopup(true);
            if (action != LinkClose && owner != IntPtr.Zero && GetFocus() == linkPopup)
            {
                SetForegroundWindow(owner);
                SetFocus(owner);
            }
        }

        private void LinkInputCharacter(char character)
        {
            if (linkEditing is not (LinkIp or LinkPort)) return;
            string input = linkEditing == LinkIp ? linkIp : linkPort;
            if (character == '\b')
            {
                if (linkAllSelected) { input = ""; linkCaret = 0; }
                else if (linkCaret > 0)
                {
                    input = input.Remove(linkCaret - 1, 1);
                    linkCaret--;
                }
            }
            else if (character >= ' ' &&
                (linkEditing == LinkPort ? char.IsAsciiDigit(character) :
                    char.IsAsciiDigit(character) || character is '.' or ':' or '%' or 'a' or 'b' or 'c' or 'd' or 'e' or 'f' or 'A' or 'B' or 'C' or 'D' or 'E' or 'F'))
            {
                if (linkAllSelected) { input = ""; linkCaret = 0; }
                if (input.Length < (linkEditing == LinkPort ? 5 : 45))
                {
                    input = input.Insert(linkCaret, character.ToString());
                    linkCaret++;
                }
            }
            linkAllSelected = false;
            if (linkEditing == LinkIp) linkIp = input;
            else linkPort = input;
            linkMessage = string.Empty;
            InvalidateRect(linkPopup, IntPtr.Zero, false);
        }

        private IntPtr LinkWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
        {
            if (Window.ModalInputBlocked && (message == WM_MOUSEACTIVATE ||
                (message >= 0x0100 && message <= 0x0109) ||
                (message >= 0x0200 && message <= 0x020E)))
                return message == WM_MOUSEACTIVATE ? (IntPtr)3 : IntPtr.Zero;
            switch (message)
            {
                case WM_MOUSEMOVE:
                {
                    int x = (short)(lParam.ToInt64() & 0xFFFF);
                    int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    int next = LinkHit(x, y);
                    if (linkHovered != next)
                    {
                        linkHovered = next;
                        InvalidateRect(window, IntPtr.Zero, false);
                    }
                    return IntPtr.Zero;
                }
                case WM_LBUTTONDOWN:
                {
                    int x = (short)(lParam.ToInt64() & 0xFFFF);
                    int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    linkPressed = LinkHit(x, y);
                    if (linkPressed is LinkIp or LinkPort)
                    {
                        linkEditing = linkPressed;
                        linkAllSelected = true;
                        linkCaret = (linkEditing == LinkIp ? linkIp : linkPort).Length;
                        SetFocus(window);
                    }
                    else { linkEditing = 0; linkAllSelected = false; }
                    SetCapture(window);
                    InvalidateRect(window, IntPtr.Zero, false);
                    return IntPtr.Zero;
                }
                case WM_LBUTTONUP:
                {
                    int x = (short)(lParam.ToInt64() & 0xFFFF);
                    int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    int action = linkPressed;
                    linkPressed = 0;
                    if (GetCapture() == window) ReleaseCapture();
                    if (action > 0 && action == LinkHit(x, y) && action is not (LinkIp or LinkPort))
                        LinkAction(action);
                    InvalidateRect(window, IntPtr.Zero, false);
                    return IntPtr.Zero;
                }
                case WM_CAPTURECHANGED:
                    linkPressed = 0;
                    return IntPtr.Zero;
                case LinkWMKeyDown:
                {
                    int key = wParam.ToInt32();
                    if (key == 0x1B) { HideLinkPopup(); return IntPtr.Zero; }
                    if (key == 0x09)
                    {
                        linkEditing = linkEditing == LinkIp ? LinkPort : LinkIp;
                        linkCaret = (linkEditing == LinkIp ? linkIp : linkPort).Length;
                        linkAllSelected = true;
                    }
                    else if (linkEditing != 0)
                    {
                        string input = linkEditing == LinkIp ? linkIp : linkPort;
                        if (key == 0x41 && (GetAsyncKeyState(0x11) & 0x8000) != 0)
                            linkAllSelected = true;
                        else if (key == 0x24) { linkCaret = 0; linkAllSelected = false; }
                        else if (key == 0x23) { linkCaret = input.Length; linkAllSelected = false; }
                        else if (key == 0x25) { linkCaret = Math.Max(0, linkCaret - 1); linkAllSelected = false; }
                        else if (key == 0x27) { linkCaret = Math.Min(input.Length, linkCaret + 1); linkAllSelected = false; }
                        else if (key == 0x2E)
                        {
                            if (linkAllSelected) { input = ""; linkCaret = 0; }
                            else if (linkCaret < input.Length) input = input.Remove(linkCaret, 1);
                            linkAllSelected = false;
                            if (linkEditing == LinkIp) linkIp = input;
                            else linkPort = input;
                        }
                        else if (key == 0x0D && GameConsole.Link.Status == GameLink.LinkStatus.Disconnected)
                            LinkAction(LinkConnect);
                    }
                    InvalidateRect(window, IntPtr.Zero, false);
                    return IntPtr.Zero;
                }
                case LinkWMChar:
                    LinkInputCharacter((char)wParam.ToInt32());
                    return IntPtr.Zero;
                case LinkWMKillFocus:
                    linkEditing = 0;
                    linkAllSelected = false;
                    InvalidateRect(window, IntPtr.Zero, false);
                    return IntPtr.Zero;
                case LinkWMClose:
                    HideLinkPopup();
                    return IntPtr.Zero;
                case WM_PAINT:
                    PaintLinkPopup(window);
                    return IntPtr.Zero;
                case WM_ERASEBKGND: return (IntPtr)1;
            }
            return DefWindowProc(window, message, wParam, lParam);
        }

        private void DestroyLinkPopup()
        {
            HideLinkPopup();
            if (linkPopup != IntPtr.Zero) DestroyWindow(linkPopup);
            linkPopup = IntPtr.Zero;
        }
    }
}
