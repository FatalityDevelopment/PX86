using System;
using System.Threading;

namespace PX86.Menus
{
    /// <summary>
    /// PX86's startup sequence. The animation, logo reveal, and indefinite warm-up
    /// hold belong to this page alone. The assembly fragments are generated from
    /// the embedded clean logo; no old blue-background animation frames are used.
    /// </summary>
    public sealed class StartupSplash : UIPage
    {
        internal const string LogoAsset = "Resources/PlainLogo3.png";
        private const int RevealFrames = 54;
        private const double RevealFrameRate = 60.0;
        private const double RevealDuration = RevealFrames / RevealFrameRate;
        private const int CanvasWidth = 640;
        private const int CanvasHeight = 448;
        private const int FragmentSize = 16;

        private double animationTime;
        private int[]? logoArtwork;
        private bool[]? visibleLogoTiles;
        private readonly MenuFog fog = new();

        public StartupSplash() : base("StartupSplash", "PX86")
        {
            DrawFrame = false;
            OpaqueBackground = true;
        }

        public override void OnShow()
        {
            animationTime = 0.0;
            if (logoArtwork == null)
                LoadCleanLogo();
        }

        public override bool WantsAnimation()
        {
            return true;
        }

        public override int AnimationMinimumDelayMs() => 16;

        public override bool IsAnimationComplete() => Volatile.Read(ref animationTime) >= RevealDuration;

        public override void OnAnimationFrame(double elapsedSeconds, double deltaSeconds)
        {
            Volatile.Write(ref animationTime, Math.Max(0.0, elapsedSeconds));
        }

        private void LoadCleanLogo()
        {
            if (!UIImages.TryReadEmbeddedPixels(LogoAsset, out int[] source, out int width, out int height) || width != 1536 || height != 1024)
                return;

            // Downsample 2:1 and center the VISIBLE alpha bounds, rather than
            // the PNG canvas. PlainLogo3's visible art is centered near
            // (759,496), so its 640x448 placement needs offsets (-59,-24).
            // Premultiply before filtering to avoid dark transparent fringes.
            int[] scaled = new int[CanvasWidth * CanvasHeight];
            for (int y = 0; y < CanvasHeight; y++)
            {
                int sy = (y + 24) * 2;
                if (sy < 0 || sy + 1 >= height)
                    continue;

                for (int x = 0; x < CanvasWidth; x++)
                {
                    int sx = (x + 59) * 2;
                    if (sx < 0 || sx + 1 >= width)
                        continue;

                    int aSum = 0, rSum = 0, gSum = 0, bSum = 0;
                    for (int py = 0; py < 2; py++)
                    {
                        for (int px = 0; px < 2; px++)
                        {
                            int color = source[(sy + py) * width + sx + px];
                            int a = (int)((uint)color >> 24);
                            aSum += a;
                            rSum += ((color >> 16) & 255) * a;
                            gSum += ((color >> 8) & 255) * a;
                            bSum += (color & 255) * a;
                        }
                    }
                    if (aSum != 0)
                    {
                        scaled[y * CanvasWidth + x] = (((aSum + 2) / 4) << 24) | ((rSum / aSum) << 16) | ((gSum / aSum) << 8) | (bSum / aSum);
                    }
                }
            }
            logoArtwork = scaled;
            int tilesWide = CanvasWidth / FragmentSize;
            bool[] visible = new bool[tilesWide * (CanvasHeight / FragmentSize)];
            for (int y = 0; y < CanvasHeight; y++)
                for (int x = 0; x < CanvasWidth; x++)
                    if ((uint)scaled[y * CanvasWidth + x] >> 24 != 0)
                        visible[(y / FragmentSize) * tilesWide + x / FragmentSize] = true;
            visibleLogoTiles = visible;
        }

        private static float Hash(int x, int y, uint seed)
        {
            unchecked
            {
                uint value = (uint)x * 374761393u + (uint)y * 668265263u + seed * 2246822519u;
                value = (value ^ (value >> 13)) * 1274126177u;
                return (value & 0x00FFFFFFu) / 16777215.0f;
            }
        }

        public override void Draw(UIRenderContext canvas)
        {
            fog.Draw(canvas, ConsoleLibrary.GetDefaultBackColor(1));
            DrawGpuFragments(canvas, (float)animationTime);
        }

        // The complete logo, as the sequence leaves it.
        internal void DrawLogo(UIRenderContext canvas) => DrawGpuFragments(canvas, (float)RevealDuration);

        private void DrawGpuFragments(UIRenderContext canvas, float time)
        {
            if (logoArtwork == null || visibleLogoTiles == null) return;
            float revealTime = MathF.Min(time, (float)RevealDuration);
            for (int top = 0; top < CanvasHeight; top += FragmentSize)
            {
                for (int left = 0; left < CanvasWidth; left += FragmentSize)
                {
                    int tx = left / FragmentSize;
                    int ty = top / FragmentSize;
                    if (!visibleLogoTiles[ty * (CanvasWidth / FragmentSize) + tx]) continue;
                    float begin = 0.04f + Hash(tx, ty, 461u) * 0.48f;
                    float progress = Math.Clamp((revealTime - begin) / 0.34f, 0.0f, 1.0f);
                    if (progress <= 0) continue;
                    progress = progress * progress * (3.0f - 2.0f * progress);
                    float remaining = (1.0f - progress) * (1.0f - progress);
                    int dx = (int)((Hash(tx, ty, 809u) * 2.0f - 1.0f) * 260.0f * remaining);
                    int dy = (int)((100.0f + Hash(tx, ty, 1229u) * 220.0f) * remaining);

                    var source = new UIRect(left, top, FragmentSize, FragmentSize);
                    var destination = new UIRect(left + dx, top + dy, FragmentSize, FragmentSize);
                    canvas.DrawPixelsFragment(logoArtwork, CanvasWidth, CanvasHeight, source, destination, progress);

                    if (time < RevealDuration && progress < 0.95f && Hash(tx, ty, 1973u) > 0.76f)
                    {
                        float strength = MathF.Sin(progress * MathF.PI);
                        canvas.Glow(new UIRect(left + dx - 3, top + dy - 3, 22, 22), 0x00FFFFFF, strength);
                    }
                }
            }
        }
    }
}
