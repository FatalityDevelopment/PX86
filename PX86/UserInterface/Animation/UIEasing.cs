using System;

namespace PX86
{
    /// <summary>Reusable interpolation formulas. Timelines belong to individual pages.</summary>
    public static class UIEasing
    {
        public static float Clamp01(float value)
        {
            return Math.Clamp(value, 0.0f, 1.0f);
        }

        public static float Lerp(float start, float end, float amount)
        {
            return start + (end - start) * Clamp01(amount);
        }

        public static float SmoothStep(float amount)
        {
            float t = Clamp01(amount);
            return t * t * (3.0f - 2.0f * t);
        }

        public static float EaseOutBack(float amount)
        {
            float t = Clamp01(amount) - 1.0f;
            return 1.0f + 2.70158f * t * t * t + 1.70158f * t * t;
        }

        public static float EaseOutCubic(float amount)
        {
            float t = 1.0f - Clamp01(amount);
            return 1.0f - t * t * t;
        }
    }
}
