using System.Diagnostics;

namespace PX86
{
    // The FPS limiter's speed while the Turbo key has it on. Every console paces by it.
    public static class Turbo
    {
        public const string SpeedKey = "gameplay_turbo_speed", HotkeyKey = "gameplay_turbo_key", KeyModeKey = "gameplay_turbo_key_mode";
        public static readonly string[] KeyModes = ["Hold", "Toggle"];
        public const int DefaultSpeed = 200, MiddleSpeed = 200, FastestSpeed = 400;
        public const int Unlimited = 0;

        private static readonly object change = new();
        private static int speed = DefaultSpeed;
        private static bool on, pressed, hold;
        private static long secondTicks = Stopwatch.Frequency;

        public static bool On => Volatile.Read(ref on);
        // In percent of the normal speed, or Unlimited.
        public static int Speed => Volatile.Read(ref on) ? Volatile.Read(ref speed) : 100;

        // The host time one second of the console takes; 0 without a limit.
        public static long SecondTicks => Volatile.Read(ref secondTicks);

        // Whether the limiter still waits for its target. Work for the console's thread ends the wait.
        public static bool Holds(long target, long second) => Stopwatch.GetTimestamp() < target && SecondTicks == second &&
            CrossThreadCMD.GameCMD == (int)CrossThreadCMD.CMD.None && !EmulationThread.Waiting;

        public static void LoadOptions()
        {
            lock (change)
            {
                Volatile.Write(ref speed, Parse(Settings.GetString(SpeedKey)));
                hold = Settings.GetString(KeyModeKey) != KeyModes[1];
                if (hold && !pressed) on = false;
                Update();
            }
            GameConsole.SidePanel?.ShowLimiter();
        }

        internal static int Parse(string? value) =>
            !int.TryParse(value, out int percent) || percent == 100 ? DefaultSpeed : Math.Clamp(percent, 0, FastestSpeed);

        public static void Press()
        {
            lock (change)
            {
                pressed = true;
                on = hold || !on;
                Update();
            }
            GameConsole.SidePanel?.ShowLimiter();
        }

        public static void Release()
        {
            lock (change)
            {
                if (hold) on = false;
                pressed = false;
                Update();
            }
            GameConsole.SidePanel?.ShowLimiter();
        }

        public static void Stop()
        {
            lock (change)
            {
                on = pressed = false;
                Update();
            }
            GameConsole.SidePanel?.ShowLimiter();
        }

        private static void Update() => Volatile.Write(ref secondTicks,
            !on ? Stopwatch.Frequency : speed == Unlimited ? 0 : Stopwatch.Frequency * 100 / speed);
    }
}
