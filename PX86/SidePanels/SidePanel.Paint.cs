using System;
using System.IO;
using System.Runtime.InteropServices;

namespace PX86
{
    public partial class SidePanel
    {
        // This is the shared Windows IDI_APPLICATION icon. Windows owns its handle;
        // do not call DestroyIcon() on it.
        private static readonly IntPtr DefaultWindowsIcon = LoadIcon(IntPtr.Zero, (IntPtr)32512);
        private IntPtr paintBuffer;
        private IntPtr paintBitmap;
        private IntPtr paintPrevious;
        private IntPtr hoverBuffer;
        private IntPtr hoverBitmap;
        private IntPtr hoverPrevious;
        private int paintWidth;
        private int paintHeight;
        private bool paintCacheDirty = true;

        private void Paint()
        {
            IntPtr dc = BeginPaint(hwnd, out PAINTSTRUCT paint);

            if (dc == IntPtr.Zero)
            {
                return;
            }

            GetClientRect(hwnd, out RECT bounds);
            RECT dirty = paint.rcPaint;
            IntPtr target = EnsurePaintBuffer(dc, bounds.right - bounds.left, bounds.bottom - bounds.top);

            if (target == IntPtr.Zero)
            {
                // Drawing directly is only a fallback for GDI allocation failure.
                PaintContent(dc, bounds, dirty, hovered);
            }
            else
            {
                if (paintCacheDirty)
                {
                    // PNG decoding, GDI+ blending, fonts, and captions are
                    // performed once per content/layout change, never on hover.
                    PaintContent(paintBuffer, bounds, bounds, -1);
                    PaintContent(hoverBuffer, bounds, bounds, -2);
                    paintCacheDirty = false;
                }

                // Hover normally requires only two tiny memory-to-window copies.
                BitBlt(dc, dirty.left, dirty.top, dirty.right - dirty.left, dirty.bottom - dirty.top, paintBuffer, dirty.left, dirty.top, 0x00CC0020);

                if (expanded && hovered >= 0 && hovered < displayedButtons.Count)
                {
                    RECT row = displayedButtons[hovered].Bounds;
                    RECT overlap = new RECT
                    {
                        left = Math.Max(row.left, dirty.left),
                        top = Math.Max(row.top, dirty.top),
                        right = Math.Min(row.right, dirty.right),
                        bottom = Math.Min(row.bottom, dirty.bottom)
                    };

                    if (overlap.right > overlap.left && overlap.bottom > overlap.top)
                    {
                        BitBlt(dc, overlap.left, overlap.top, overlap.right - overlap.left, overlap.bottom - overlap.top, hoverBuffer, overlap.left, overlap.top, 0x00CC0020);
                    }
                }
            }

            EndPaint(hwnd, ref paint);
        }

        private void PaintContent(IntPtr dc, RECT bounds, RECT dirty, int highlightIndex)
        {
            FillRect(dc, ref dirty, backgroundBrush);
            SetBkMode(dc, 1);

            if (expanded)
            {
                // Both modes have a header: full title or compact short title.
                paintedTitle = FullCaption ? Title ?? string.Empty : ShortTitle ?? string.Empty;
                RECT titleBounds = new RECT { left = 1, top = 1, right = expandedWidth - 1, bottom = 19 };
                if (Intersects(titleBounds, dirty))
                {
                    SelectObject(dc, titleFont);
                    SetTextColor(dc, ColorForeground);
                    HostText.Draw(dc, paintedTitle, titleBounds.left, titleBounds.top, titleBounds.right, titleBounds.bottom, HostText.Align.Center);

                    if (Pinned)
                    {
                        RECT measured = new RECT();
                        if (DrawText(dc, paintedTitle, -1, ref measured, DT_SINGLELINE | DT_CALCRECT) > 0)
                        {
                            int length = Math.Min(expandedWidth - 12, measured.right - measured.left);
                            int left = (expandedWidth - length) / 2;
                            RECT underline = new RECT { left = left, top = 20, right = left + length, bottom = 22 };
                            FillRect(dc, ref underline, underlineBrush);
                        }
                    }
                }

                for (int i = 0; i < displayedButtons.Count; i++)
                {
                    PanelButton button = displayedButtons[i];
                    RECT cell = button.Bounds;

                    if (cell.top < (FullCaption ? CaptionIconTop : IconOnlyTop) || cell.bottom > bounds.bottom - FooterInset || !Intersects(cell, dirty))
                    {
                        continue;
                    }

                    if ((highlightIndex == -2 || i == highlightIndex) && !button.Disabled)
                    {
                        FillRect(dc, ref cell, hoverBrush);
                    }

                    // Keep the icon slot and caption position unchanged.
                    RECT iconBounds = new RECT { left = cell.left, top = cell.top, right = cell.left + IconSize, bottom = cell.bottom };
                    DrawButtonIcon(dc, button, iconBounds);
                    if (button.Name == "Volume" && GameConsole.Audio.Muted)
                        DrawMutedSlash(dc, iconBounds);

                    if (FullCaption && !string.IsNullOrEmpty(button.Caption))
                    {
                        RECT captionBounds = new RECT { left = cell.left + IconSize + ButtonTextGap, top = cell.top, right = expandedWidth - CaptionRightPadding, bottom = cell.bottom };
                        SelectObject(dc, captionFont);
                        SetTextColor(dc, button.Disabled ? 0x008A8A8Au : ColorForeground);
                        HostText.Draw(dc, button.Caption, captionBounds.left, captionBounds.top, captionBounds.right, captionBounds.bottom, HostText.Align.Left);
                    }
                }
            }
        }

        private static bool Intersects(RECT a, RECT b)
        {
            return a.left < b.right && a.right > b.left && a.top < b.bottom && a.bottom > b.top;
        }

        private IntPtr EnsurePaintBuffer(IntPtr dc, int width, int height)
        {
            if (paintBuffer != IntPtr.Zero && hoverBuffer != IntPtr.Zero && paintWidth == width && paintHeight == height) return paintBuffer;

            ReleasePaintBuffer();
            if (width <= 0 || height <= 0) return IntPtr.Zero;

            paintBuffer = CreateCompatibleDC(dc);
            if (paintBuffer == IntPtr.Zero) return IntPtr.Zero;

            paintBitmap = CreateCompatibleBitmap(dc, width, height);
            if (paintBitmap == IntPtr.Zero)
            {
                ReleasePaintBuffer();
                return IntPtr.Zero;
            }

            paintPrevious = SelectObject(paintBuffer, paintBitmap);

            hoverBuffer = CreateCompatibleDC(dc);
            if (hoverBuffer == IntPtr.Zero)
            {
                ReleasePaintBuffer();
                return IntPtr.Zero;
            }

            hoverBitmap = CreateCompatibleBitmap(dc, width, height);
            if (hoverBitmap == IntPtr.Zero)
            {
                ReleasePaintBuffer();
                return IntPtr.Zero;
            }

            hoverPrevious = SelectObject(hoverBuffer, hoverBitmap);
            paintWidth = width;
            paintHeight = height;
            paintCacheDirty = true;
            return paintBuffer;
        }

        private void ReleasePaintBuffer()
        {
            if (paintBuffer != IntPtr.Zero && paintPrevious != IntPtr.Zero) SelectObject(paintBuffer, paintPrevious);
            if (paintBitmap != IntPtr.Zero) DeleteObject(paintBitmap);
            if (paintBuffer != IntPtr.Zero) DeleteDC(paintBuffer);
            if (hoverBuffer != IntPtr.Zero && hoverPrevious != IntPtr.Zero) SelectObject(hoverBuffer, hoverPrevious);
            if (hoverBitmap != IntPtr.Zero) DeleteObject(hoverBitmap);
            if (hoverBuffer != IntPtr.Zero) DeleteDC(hoverBuffer);

            paintBuffer = IntPtr.Zero;
            paintBitmap = IntPtr.Zero;
            paintPrevious = IntPtr.Zero;
            hoverBuffer = IntPtr.Zero;
            hoverBitmap = IntPtr.Zero;
            hoverPrevious = IntPtr.Zero;
            paintWidth = 0;
            paintHeight = 0;
            paintCacheDirty = true;
        }

        private void DrawButtonIcon(IntPtr dc, PanelButton button, RECT cell)
        {
            int size = Math.Min(IconSize, cell.bottom - cell.top);
            int x = cell.left + (IconSize - size) / 2;
            if (button.NativeImage != IntPtr.Zero)
            {
                if (GdipCreateFromHDC(dc, out IntPtr graphics) == 0)
                {
                    GdipSetInterpolationMode(graphics, 7); // high quality bicubic
                    GdipSetPixelOffsetMode(graphics, 4); // half a pixel
                    GdipDrawImageRectI(graphics, button.NativeImage, x, cell.top, size, size);
                    GdipDeleteGraphics(graphics);
                }

                return;
            }

            IntPtr iconHandle = button.NativeIcon != IntPtr.Zero ? button.NativeIcon : button.Icon is IntPtr hIcon ? hIcon : IntPtr.Zero;

            if (iconHandle != IntPtr.Zero)
            {
                DrawIconEx(dc, x, cell.top, iconHandle, size, size, 0, IntPtr.Zero, 3);
                return;
            }

            string icon = button.Icon as string ?? string.Empty;

            // Missing or unreadable image paths must not be drawn as literal text.
            // Use the shared default application icon provided by Windows instead.
            if (button.Icon is IntPtr || string.IsNullOrWhiteSpace(icon) || IsImagePath(icon))
            {
                if (DefaultWindowsIcon != IntPtr.Zero)
                {
                    DrawIconEx(dc, x, cell.top, DefaultWindowsIcon, size, size, 0, IntPtr.Zero, 3);
                }

                return;
            }

            // Non-path strings are Segoe MDL2 Assets glyphs.
            SelectObject(dc, glyphFont);
            SetTextColor(dc, button.StateIndex == 1 && button.Name is "Record" or "Stream" ? 0x005050FFu : ColorForeground);
            DrawText(dc, icon, -1, ref cell, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
        }

        private static bool IsImagePath(string icon)
        {
            // A path stays a path even when the file is absent.
            if (icon.IndexOf('/') >= 0 || icon.IndexOf('\\') >= 0)
            {
                return true;
            }

            string extension = Path.GetExtension(icon);
            return extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".ico", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".gif", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".webp", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".svg", StringComparison.OrdinalIgnoreCase);
        }

        private void LoadImage(PanelButton button)
        {
            if (button.Icon is not string path)
            {
                return;
            }

            // Embedded PNGs are decoded directly from the assembly. Nothing
            // is extracted to disk or copied to the output directory.
            if (gdiplusToken != IntPtr.Zero && LoadEmbeddedImage(button, path)) return;
            if (!File.Exists(path)) return;

            string extension = Path.GetExtension(path);

            if (extension.Equals(".ico", StringComparison.OrdinalIgnoreCase))
            {
                button.NativeIcon = LoadImage(IntPtr.Zero, Path.GetFullPath(path), 1, 28, 28, 0x10);
                return;
            }

            if (gdiplusToken == IntPtr.Zero)
            {
                return;
            }

            if (!extension.Equals(".png", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".bmp", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".gif", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (GdipLoadImageFromFile(Path.GetFullPath(path), out IntPtr image) == 0)
            {
                button.NativeImage = image;
            }
        }

        private bool LoadEmbeddedImage(PanelButton button, string path)
        {
            if (!IsImagePath(path)) return false;

            string suffix = path.Replace('/', '.').Replace('\\', '.');
            var assembly = typeof(SidePanel).Assembly;

            foreach (string name in assembly.GetManifestResourceNames())
            {
                if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;

                using Stream? resource = assembly.GetManifestResourceStream(name);
                if (resource == null) return false;

                using MemoryStream bytes = new MemoryStream();
                resource.CopyTo(bytes);
                byte[] data = bytes.ToArray();
                if (data.Length == 0) return false;

                IntPtr stream = SHCreateMemStream(data, (uint)data.Length);
                if (stream == IntPtr.Zero) return false;

                if (GdipLoadImageFromStream(stream, out IntPtr image) == 0 && image != IntPtr.Zero)
                {
                    button.NativeImage = image;
                    button.NativeStream = stream;
                    return true;
                }

                Marshal.Release(stream);
                return false;
            }

            return false;
        }

        private void ReleaseImage(PanelButton button)
        {
            if (button.NativeImage != IntPtr.Zero)
            {
                GdipDisposeImage(button.NativeImage);
                button.NativeImage = IntPtr.Zero;
            }

            if (button.NativeStream != IntPtr.Zero)
            {
                Marshal.Release(button.NativeStream);
                button.NativeStream = IntPtr.Zero;
            }

            if (button.NativeIcon != IntPtr.Zero)
            {
                DestroyIcon(button.NativeIcon);
                button.NativeIcon = IntPtr.Zero;
            }
        }

    }
}
