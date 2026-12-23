using PX86.Menus;

namespace PX86;

// What viewers see when there is nothing else to show: the PX86 logo over its fog, without
// sound. Drawn off screen by the capture worker, on a device of its own.
internal sealed class StreamScreen : IDisposable
{
    // The logo's visible middle within its picture.
    private const float LogoX = 759, LogoY = 496;
    private readonly MenuFog fog = new();
    private UIVulkan? renderer;
    private UIVulkanCanvas canvas = null!;
    private UIBitmap? logo;

    internal VulkanCapture Open(int width, int height)
    {
        renderer = new UIVulkan();
        if (!renderer.CreateOffscreen(width, height)) throw new NotSupportedException(renderer.FailureReason);
        canvas = new UIVulkanCanvas(width, height);
        if (UIImages.TryReadEmbeddedPixels(StartupSplash.LogoAsset, out int[] pixels, out int w, out int h))
            logo = new UIBitmap(pixels, w, h);
        return renderer.Capture;
    }

    internal void Draw()
    {
        canvas.Reset(canvas.Width, canvas.Height);
        fog.Draw(new UIRenderContext(canvas, canvas.Width, canvas.Height), MenuFog.CurrentTime, ConsoleLibrary.GetDefaultBackColor(1));
        if (logo != null)
        {
            float scale = canvas.Height / 896f;
            canvas.Image(logo, canvas.Width / 2f - LogoX * scale, canvas.Height / 2f - LogoY * scale, logo.Width * scale, logo.Height * scale);
        }
        renderer!.Present(canvas);
    }

    public void Dispose() => renderer?.Dispose();
}
