namespace PX86.SEGADreamcastEmulator.HWController
{
    // What the hardware has pending. Every device event is one of a kind: scheduled again, it moves.
    public enum HardwareEvent
    {
        PvrRenderEnd,
        PvrLine,
        MapleDmaEnd,
        GdromDmaEnd,
        GdromPacket,
        Timer0,
        Timer1,
        Timer2,
        RtcTick,
        Watchdog,
        Count
    }

    // The hardware event queue, on the SH4 clock. Devices schedule their next event here; the run
    // loop's hardware pass retires the due ones in (clock, kind) order.
    public sealed class HardwareEventScheduler
    {
        public const ulong Never = ulong.MaxValue;

        private readonly ulong[] due = new ulong[(int)HardwareEvent.Count];
        private readonly Action<ulong>[] handlers = new Action<ulong>[(int)HardwareEvent.Count];
        // Clock of the earliest pending event.
        private ulong next = Never;

        public HardwareEventScheduler() => Clear();

        public void Clear()
        {
            Array.Fill(due, Never);
            next = Never;
        }

        // The device's handler: called with the clock the event was due at.
        public void Register(HardwareEvent kind, Action<ulong> handler) => handlers[(int)kind] = handler;

        public ulong DueAt(HardwareEvent kind) => due[(int)kind];

        // 'clock' is an SH4 clock; Never cancels.
        public void Schedule(HardwareEvent kind, ulong clock)
        {
            ulong former = due[(int)kind];
            due[(int)kind] = clock;
            if (clock <= next) next = clock;
            else if (former == next) FindNext();
        }

        private void FindNext()
        {
            next = Never;
            foreach (ulong clock in due)
                if (clock < next) next = clock;
        }

        public void Advance(ulong now)
        {
            while (next <= now)
            {
                int kind = Array.IndexOf(due, next);
                ulong clock = next;
                due[kind] = Never;
                FindNext();
                handlers[kind](clock);
            }
        }
    }
}
