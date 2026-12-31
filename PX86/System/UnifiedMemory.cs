using System;
using System.Runtime.InteropServices;

namespace PX86
{
    // One block of native memory, owned by PX86 and reused by every console for its RAM
    // backings and interpreter instruction caches. Each console states its size when it
    // registers; the block is allocated once, sized to the largest. Its address never
    // changes, so a console's backing pointers are set once and stay valid.
    public static unsafe partial class UnifiedMemory
    {
        private static byte* address;

        public static nuint Size { get; private set; }

        public static byte* Base => address != null ? address
            : throw new InvalidOperationException("Unified memory is not allocated; consoles must register first.");

        public static void Require(nuint bytes)
        {
            if (address != null && bytes > Size)
                throw new InvalidOperationException("A console registered after unified memory was allocated.");
            if (bytes > Size) Size = bytes;
        }

        // Held by whatever reads console memory from a thread of its own at any time (the remote debugger
        // server): while Clear trades pages they are briefly absent.
        public static readonly object PageLock = new();

        // Pages in the block that a game never touches take no RAM, until something else reads
        // them: an antivirus scan of the process brings in every committed page. So only what a
        // running console needs stays committed, and nothing once it closed.
        private static bool committed;

        private static nuint imported;

        // A renderer imported the first bytes of the block into the GPU: the device keeps using
        // the physical pages it was given, so these stay and are written with zeros instead.
        public static void KeepImported(nuint bytes) => imported = Math.Max(imported, bytes);

        // A console's fresh launch, before any of its reset or cache initialization runs. Zeroes
        // its section by trading the pages for new ones: those read as zero and take no RAM until
        // the console touches them, so a section costs what a game uses of it, not its size.
        public static void Clear(nuint bytes)
        {
            lock (PageLock)
            {
                Decommit();
                NativeMemory.Clear(Base, Math.Min(imported, bytes));
                Commit(bytes);
            }
        }

        // Makes the whole block usable, keeping what is in it. For whatever may touch a console's
        // memory while no game runs: initializing or shutting one down, mounting, debugging.
        public static void Commit()
        {
            if (address == null) return;
            lock (PageLock)
                if (!committed) Commit(Size);
        }

        private static nuint KeptBytes => Math.Min((imported + 4095) & ~(nuint)4095, Size);

        // Part of the block, the same way (a code cache emptied while its console runs).
        public static void Clear(void* start, nuint bytes)
        {
            lock (PageLock) PageRelease.Clear(start, bytes);
        }

        // The console closed: nothing in the block is needed until the next launch clears it.
        public static void Release()
        {
            if (address == null) return;
            lock (PageLock) Decommit();
        }
    }
}
