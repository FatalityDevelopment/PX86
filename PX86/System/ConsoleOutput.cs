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
        public static void Print(ConsoleColor color, string text)
        {
            System.Console.ForegroundColor = color;
            System.Console.Write(text);
            System.Console.ResetColor();
        }
        public static void Print(byte r, byte g, byte b, string text)
        {
            System.Console.Write($"\u001b[38;2;{r};{g};{b}m{text}\u001b[0m");
            System.Console.ResetColor();
        }
        public static void Print(uint rgb, string text)
        {
            byte r = (byte)(rgb >> 16);
            byte g = (byte)(rgb >> 8);
            byte b = (byte)rgb;

            System.Console.Write($"\u001b[38;2;{r};{g};{b}m{text}\u001b[0m");
            System.Console.ResetColor();
        }

        public static void PrintLine(ConsoleColor color, string text)
        {
            System.Console.ForegroundColor = color;
            System.Console.WriteLine(text);
            System.Console.ResetColor();
        }
        public static void PrintLine(byte r, byte g, byte b, string text)
        {
            System.Console.WriteLine($"\u001b[38;2;{r};{g};{b}m{text}\u001b[0m");
            System.Console.ResetColor();
        }
        public static void PrintLine(uint rgb, string text)
        {
            byte r = (byte)(rgb >> 16);
            byte g = (byte)(rgb >> 8);
            byte b = (byte)rgb;

            System.Console.WriteLine($"\u001b[38;2;{r};{g};{b}m{text}\u001b[0m");
            System.Console.ResetColor();
        }
        public static void PrintProgress(ConsoleColor color, string text)
        {
            System.Console.ForegroundColor = color;
            System.Console.Write($"\r{text.PadRight(System.Console.WindowWidth - 1)}");
            System.Console.ResetColor();
        }
        public static void PrintProgress(byte r, byte g, byte b, string text)
        {
            System.Console.Write($"\r{($"\u001b[38;2;{r};{g};{b}m{text}\u001b[0m").PadRight(System.Console.WindowWidth - 1)}");
            System.Console.ResetColor();
        }
        public static void PrintProgress(uint rgb, string text)
        {
            byte r = (byte)(rgb >> 16);
            byte g = (byte)(rgb >> 8);
            byte b = (byte)rgb;

            System.Console.Write($"\r{($"\u001b[38;2;{r};{g};{b}m{text}\u001b[0m").PadRight(System.Console.WindowWidth - 1)}");
            System.Console.ResetColor();
        }
    }



}
