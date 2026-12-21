namespace PX86.XBOXEmulator.CPU
{
    // One guest execution hook (linear PC). While armed, no compiled block
    // contains the instruction at that PC: a block ends before it, and a
    // block starting there is a single exit (CPU.PCHook) that leaves the
    // chain before the instruction executes. Nothing is written to guest
    // memory. Disarmed (the normal state) the scanner tests one field.
    internal static unsafe partial class JITx86_x86ia32
    {
        private static uint hookPC, hookPhysical, hookBypass;
        private static bool hookArmed, hookHead;

        private static bool Hooked(uint pc) => hookArmed && pc == hookPC && pc != hookBypass;

        internal static bool HookArmed => hookArmed;

        // Arm at a linear PC whose physical RAM offset is known. Code compiled
        // earlier that contains the byte is invalidated, so the next execution
        // reaches the hook.
        internal static void ArmHook(uint linear, uint physical)
        {
            DisarmHook();
            hookPC = linear; hookPhysical = physical; hookArmed = true; hookBypass = 0;
            InvalidateRange(physical, 1, false);
        }

        internal static void DisarmHook()
        {
            if (!hookArmed) return;
            hookArmed = false; hookBypass = 0;
            InvalidateRange(hookPhysical, 1, false);
        }

        // Let the hooked instruction run normally once: the exit block is
        // replaced by ordinary code until RearmHook (the end of the slice).
        internal static void BypassHook()
        {
            if (!hookArmed) return;
            hookBypass = hookPC;
            InvalidateRange(hookPhysical, 1, false);
        }

        // Machine reset / state load: the code cache is rebuilt from scratch.
        internal static void ClearHookState()
        {
            hookArmed = false; hookHead = false; hookPC = hookPhysical = hookBypass = 0;
        }

        internal static void RearmHook()
        {
            if (!hookArmed || hookBypass == 0) return;
            hookBypass = 0;
            InvalidateRange(hookPhysical, 1, false);
        }
    }
}
