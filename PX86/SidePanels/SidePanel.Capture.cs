using System;
using System.IO;
using System.Runtime.InteropServices;

namespace PX86
{
    public partial class SidePanel
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetWindowDC(IntPtr hwnd);
        [DllImport("gdiplus.dll")]
        private static extern int GdipCreateBitmapFromHBITMAP(IntPtr bitmap, IntPtr palette, out IntPtr image);
        [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)]
        private static extern int GdipSaveImageToFile(IntPtr image, string filename, ref Guid encoder, IntPtr parameters);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreatePen(int style, int width, uint color);
        [DllImport("gdi32.dll")]
        private static extern IntPtr GetStockObject(int index);
        [DllImport("gdi32.dll")]
        private static extern bool Ellipse(IntPtr dc, int left, int top, int right, int bottom);
        [DllImport("gdi32.dll")]
        private static extern bool MoveToEx(IntPtr dc, int x, int y, IntPtr previous);
        [DllImport("gdi32.dll")]
        private static extern bool LineTo(IntPtr dc, int x, int y);

        private void DrawMutedSlash(IntPtr dc, RECT cell)
        {
            IntPtr pen = CreatePen(0, 2, 0x000000DD);
            IntPtr previous = SelectObject(dc, pen);
            IntPtr previousBrush = SelectObject(dc, GetStockObject(5)); // NULL_BRUSH
            int x = cell.left + 23;
            int y = cell.top + 21;
            Ellipse(dc, x - 6, y - 6, x + 7, y + 7);
            MoveToEx(dc, x - 5, y - 5, IntPtr.Zero);
            LineTo(dc, x + 5, y + 5);
            SelectObject(dc, previousBrush);
            SelectObject(dc, previous);
            DeleteObject(pen);
        }

        // System Settings > Gameplay > Screenshots; relative paths are under the application.
        internal static string NewScreenshotPath(string console)
        {
            string folder = Settings.GetString("gameplay_screenshot_folder") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(folder)) folder = "Screenshots";
            return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, folder, console + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".png"));
        }

        public bool CaptureScreenshot() => CaptureScreenshot(out _);

        internal bool CaptureScreenshot(out string savedPath)
        {
            savedPath = string.Empty;
            if (owner == IntPtr.Zero || !GetClientRect(owner, out RECT client))
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "Screenshot failed: game window is unavailable.");
                return false;
            }

            int width = client.right - client.left;
            int height = client.bottom - client.top;
            if (width <= 0 || height <= 0)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "Screenshot failed: invalid game window dimensions.");
                return false;
            }

            POINT origin = new POINT { x = client.left, y = client.top };
            if (!ClientToScreen(owner, ref origin))
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "Screenshot failed: could not locate the game window.");
                return false;
            }

            IntPtr screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "Screenshot failed: could not acquire the screen.");
                return false;
            }

            bool saved = false;
            IntPtr buffer = CreateCompatibleDC(screen);
            IntPtr bitmap = CreateCompatibleBitmap(screen, width, height);
            if (buffer == IntPtr.Zero || bitmap == IntPtr.Zero)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "Screenshot failed: could not allocate the capture surface.");
            }
            else
            {
                IntPtr previous = SelectObject(buffer, bitmap);
                bool captured = BitBlt(buffer, 0, 0, width, height, screen, origin.x, origin.y, 0x00CC0020);
                SelectObject(buffer, previous);

                if (!captured)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "Screenshot failed: screen capture was unsuccessful.");
                }
                else if (GdipCreateBitmapFromHBITMAP(bitmap, IntPtr.Zero, out IntPtr image) == 0)
                {
                    try
                    {
                        string path = NewScreenshotPath(volumeConsole);
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        Guid encoder = new Guid("557CF406-1A04-11D3-9A73-0000F81EF32E");
                        saved = GdipSaveImageToFile(image, path, ref encoder, IntPtr.Zero) == 0;
                        if (saved) savedPath = path;
                        if (saved)
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "Screenshot saved: " + path);
                        else
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "Screenshot failed to save: " + path);
                    }
                    catch (IOException ex)
                    {
                        ConsoleOutput.PrintLine(ConsoleColor.Red, "Screenshot failed: " + ex.Message);
                    }
                    catch (ArgumentException ex)
                    {
                        ConsoleOutput.PrintLine(ConsoleColor.Red, "Screenshot folder is invalid: " + ex.Message);
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        ConsoleOutput.PrintLine(ConsoleColor.Red, "Screenshot access denied: " + ex.Message);
                    }
                    GdipDisposeImage(image);
                }
                else
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "Screenshot failed: could not encode the captured image.");
                }
            }

            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (buffer != IntPtr.Zero) DeleteDC(buffer);
            ReleaseDC(IntPtr.Zero, screen);
            return saved;
        }
    }
}
