namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class PPUVulkan
    {
        public static void GetScreenBounds(int width, int height, int orientation, int halfScale, int screen,
            out int x, out int y, out int screenWidth, out int screenHeight)
        {
            bool horizontal = orientation is 1 or 2;
            bool reversed = orientation >= 2;
            int nativeWidth = horizontal ? 512 : 256;
            int nativeHeight = horizontal ? 192 : 384;
            int destinationWidth = width, destinationHeight = height;
            if ((long)width * nativeHeight > (long)height * nativeWidth)
                destinationWidth = Math.Max(0, (int)((long)height * nativeWidth / nativeHeight));
            else
                destinationHeight = Math.Max(0, (int)((long)width * nativeHeight / nativeWidth));
            if (halfScale >= 2 && nativeWidth * halfScale / 2 <= width && nativeHeight * halfScale / 2 <= height)
            {
                destinationWidth = nativeWidth * halfScale / 2;
                destinationHeight = nativeHeight * halfScale / 2;
            }

            // Two equal-size LCD rectangles, with one actual output pixel between them.
            // If the combined dimension is even, the remaining pixel stays in the outer margin.
            screenWidth = horizontal ? Math.Max(0, (destinationWidth - 1) / 2) : destinationWidth;
            screenHeight = horizontal ? destinationHeight : Math.Max(0, (destinationHeight - 1) / 2);
            int combinedWidth = horizontal ? screenWidth * 2 + 1 : screenWidth;
            int combinedHeight = horizontal ? screenHeight : screenHeight * 2 + 1;
            int position = reversed ? 1 - screen : screen;
            x = (width - combinedWidth) / 2 + (horizontal ? position * (screenWidth + 1) : 0);
            y = (height - combinedHeight) / 2 + (horizontal ? 0 : position * (screenHeight + 1));
        }

        // True over either rendered screen (the side panel opens from the margins around them).
        public bool IsOverScreens(int clientX, int clientY)
        {
            if (stopped || dirty || width <= 0 || height <= 0) return false;
            int orientation = Volatile.Read(ref screenOrientation), halfScale = Volatile.Read(ref outputHalfScale);
            for (int screen = 0; screen < 2; screen++)
            {
                GetScreenBounds(width, height, orientation, halfScale, screen, out int left, out int top, out int destW, out int destH);
                if (clientX >= left && clientY >= top && clientX < left + destW && clientY < top + destH) return true;
            }
            return false;
        }

        public bool MapPointer(int clientX, int clientY, out int x, out int y)
        {
            x = y = -1;
            if (stopped || dirty || width <= 0 || height <= 0) return false;
            GetScreenBounds(width, height, Volatile.Read(ref screenOrientation), Volatile.Read(ref outputHalfScale), 1,
                out int left, out int top, out int destW, out int destH);
            if (destW <= 0 || destH <= 0 || clientX < left || clientY < top ||
                clientX >= left + destW || clientY >= top + destH) return false;
            x = (clientX - left) * 256 / destW;
            y = (clientY - top) * 192 / destH;
            return true;
        }
    }
}
