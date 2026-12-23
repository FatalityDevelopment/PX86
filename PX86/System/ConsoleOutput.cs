using System;

namespace PX86
{
    public static class DiagnosticSequence
    {
        private static int value;
        public static int Next() => System.Threading.Interlocked.Increment(ref value);
    }

    public static class ConsoleOutput
    {
        private static readonly object sync = new();
        // Each completed line, for observers (the debugger's event stream). Raised outside the
        // output lock; the color is null for lines printed in RGB.
        public static event Action<string, ConsoleColor?>? Line;
        // A progress line is on screen with the cursor still on it.
        private static bool progressOpen;
        private static int progressLength;

        private static string Colored(byte r, byte g, byte b, string text) => $"\u001b[38;2;{r};{g};{b}m{text}\u001b[0m";

        private static void Write(string text, bool line)
        {
            // Anything else printed starts below an unfinished progress line.
            CloseProgress();
            if (line) System.Console.WriteLine(text);
            else System.Console.Write(text);
        }

        private static void Write(ConsoleColor color, string text, bool line)
        {
            lock (sync)
            {
                CloseProgress();
                System.Console.ForegroundColor = color;
                Write(text, line);
                System.Console.ResetColor();
            }
        }

        private static void Write(byte r, byte g, byte b, string text, bool line)
        {
            lock (sync)
            {
                Write(Colored(r, g, b, text), line);
                System.Console.ResetColor();
            }
        }

        public static void Print(ConsoleColor color, string text) => Write(color, text, false);
        public static void Print(byte r, byte g, byte b, string text) => Write(r, g, b, text, false);
        public static void Print(uint rgb, string text) => Write((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, text, false);

        public static void PrintLine(ConsoleColor color, string text)
        {
            Write(color, text, true);
            Line?.Invoke(text, color);
        }
        public static void PrintLine(byte r, byte g, byte b, string text)
        {
            Write(r, g, b, text, true);
            Line?.Invoke(text, null);
        }
        public static void PrintLine(uint rgb, string text) => PrintLine((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, text);

        // Draws a line in place over the previous progress text. EndProgress finishes it; any
        // other output in between starts below it, and the next call draws a new line there.
        // Redirected output has no cursor to move, so it gets the finished line only.
        public static void PrintProgress(ConsoleColor color, string text)
        {
            lock (sync)
            {
                System.Console.ForegroundColor = color;
                DrawProgress(text, text);
                System.Console.ResetColor();
            }
        }
        public static void PrintProgress(byte r, byte g, byte b, string text)
        {
            lock (sync)
            {
                DrawProgress(text, Colored(r, g, b, text));
                System.Console.ResetColor();
            }
        }
        public static void PrintProgress(uint rgb, string text) => PrintProgress((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, text);

        // Completes the progress line: what is printed next gets a line of its own.
        public static void EndProgress()
        {
            lock (sync)
            {
                if (System.Console.IsOutputRedirected && pending != null) System.Console.WriteLine(pending);
                pending = null;
                CloseProgress();
            }
        }

        private static string? pending;

        // 'output' is 'text' with its color codes, which take no room on the line.
        private static void DrawProgress(string text, string output)
        {
            if (System.Console.IsOutputRedirected) { pending = output; return; }
            System.Console.Write("\r" + output + new string(' ', Math.Max(progressLength - text.Length, 0)));
            progressLength = text.Length;
            progressOpen = true;
        }

        private static void CloseProgress()
        {
            if (!progressOpen) return;
            System.Console.WriteLine();
            progressOpen = false;
            progressLength = 0;
        }
    }
}
