using System;

namespace PX86
{
    public static partial class ConsoleOutput
    {
        private static void SetColor(ConsoleColor color) => Console.ForegroundColor = color;
        private static void ResetColor() => Console.ResetColor();
        private static bool Redirected => Console.IsOutputRedirected;
    }
}
