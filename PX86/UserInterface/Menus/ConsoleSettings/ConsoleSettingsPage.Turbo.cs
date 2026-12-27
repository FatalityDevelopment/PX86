namespace PX86.Menus.ConsoleSettings
{
    public abstract partial class SettingsPage
    {
        // 200% is the middle; the last stop has no limit, and 400% is the one before it.
        private const float TurboTrackX = 166, TurboTrackWidth = 150;
        private const float TurboMiddle = 0.5f, TurboFastest = 0.93f;
        private const int TurboStep = 5;

        protected void TurboSpeed(string speedKey, string hotkey, int virtualKey)
        {
            Register(speedKey, Turbo.DefaultSpeed.ToString());
            Register(hotkey, Input.HostKeyboard.NameOf(virtualKey));
            AddRow(new Row { Type = Kind.Turbo, Key = speedKey, AuxKey = hotkey, Label = "Turbo Mode", StoreVirtualKeys = true,
                DefaultNumber = Turbo.DefaultSpeed, Maximum = Turbo.FastestSpeed });
        }

        private static UIRect TurboKeyBounds(float y) => new(389, y + 4, 74, 25);
        private static UIRect TurboSliderBounds(float y) => new(InputX, y + 4, TurboTrackWidth + 14, 25);

        // Both ways without 100%, the normal speed.
        private static float TurboPosition(int speed)
        {
            if (speed == Turbo.Unlimited) return 1;
            if (speed > Turbo.MiddleSpeed)
                return TurboMiddle + (TurboFastest - TurboMiddle) * (speed - Turbo.MiddleSpeed) / (Turbo.FastestSpeed - Turbo.MiddleSpeed);
            return TurboMiddle * (speed > 100 ? speed - 2 : speed - 1) / (Turbo.MiddleSpeed - 2);
        }

        private static int TurboAt(float position)
        {
            if (position > (1 + TurboFastest) / 2) return Turbo.Unlimited;
            if (position > TurboMiddle)
                return Math.Min(Turbo.FastestSpeed, Turbo.MiddleSpeed + (int)Math.Round((position - TurboMiddle) /
                    (TurboFastest - TurboMiddle) * (Turbo.FastestSpeed - Turbo.MiddleSpeed)));
            int speed = 1 + (int)Math.Round(Math.Max(0, position) / TurboMiddle * (Turbo.MiddleSpeed - 2));
            return speed < 100 ? speed : speed + 1;
        }

        private static int NextTurbo(int speed, bool faster)
        {
            if (speed == Turbo.Unlimited) return faster ? speed : Turbo.FastestSpeed;
            int next = faster ? (speed / TurboStep + 1) * TurboStep : (speed - 1) / TurboStep * TurboStep;
            if (next == 100) next += faster ? TurboStep : -TurboStep;
            return next > Turbo.FastestSpeed ? Turbo.Unlimited : Math.Max(1, next);
        }

        private void SetTurbo(Row row, float x, bool save) =>
            Set(row.Key, TurboAt((x - TurboTrackX) / TurboTrackWidth).ToString(), save);

        private void DrawTurbo(UIRenderContext canvas, Row row, float y, bool enabled)
        {
            int speed = Turbo.Parse(Value(row.Key));
            uint ink = enabled ? Accent : MutedText;
            float knob = TurboTrackWidth * TurboPosition(speed);
            canvas.DrawTextRight(speed is > 0 and < 100 ? "Turtle Mode:" : "Turbo Mode:", LabelBounds(y), 11, false, enabled ? SecondaryText : MutedText);
            canvas.Fill(new UIRect(TurboTrackX, y + 15, TurboTrackWidth, 4), Track(canvas), 2);
            canvas.Fill(new UIRect(TurboTrackX, y + 15, knob, 4), ink, 2);
            canvas.Fill(new UIRect(TurboTrackX - 5 + knob, y + 10, 12, 14), ink, 5);
            canvas.DrawTextRight(speed == Turbo.Unlimited ? "Unlimited" : $"{speed}%", new UIRect(326, y + 5, 57, 23), 11, false,
                enabled ? MainText : MutedText);
            string key = CaptureCaption(row, row.AuxKey);
            DrawField(canvas, TurboKeyBounds(y), key, capturing == row, enabled, key.Length > 10 ? 8 : 10, centerText: true);
        }
    }
}
