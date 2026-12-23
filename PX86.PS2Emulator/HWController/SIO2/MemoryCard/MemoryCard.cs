using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController.SIO2
{
    internal partial class MemoryCard
    {
        // Applies on the next directory-card mount. False keeps only filesystem
        // metadata resident and stages file data lazily; neither mode watches folders.
        public static bool UseFullDirectoryImage = false;
        private bool directoryUsesFullImage;

        public bool Inserted { get; set; } = true;

        // Standard PS2 memory card raw size with spare/ECC bytes:
        // 1024 blocks * 16 pages * 528 bytes = 0x840000.
        public const int RawCardSize = 0x840000;
        public const int PageSizeWithEcc = 528;
        public const int PageDataSize = 512;
        public const int PagesPerBlock = 16;
        public const int BlockSize = PageSizeWithEcc * PagesPerBlock;
        public const int SectorCount = RawCardSize / PageSizeWithEcc;

        // Directory-backed card selection belongs to this MemoryCard instance.
        // SIO2 owns memoryCards[port, slot], so the selected instance already
        // identifies the PS2 port/multitap slot.
        public string McDirPath { get; private set; } = string.Empty;
        public bool McUseDir { get; private set; }

        private readonly int cardIndex;
        private bool defaultInserted;
        private static readonly byte[] blankFormattedCard = CreateFormattedStorage(42 * 2 * PageSizeWithEcc);
        // The raw card, from the first time this slot is given a backing: the ports and multitap
        // slots without a card hold none.
        private byte[] card = [];
        private string backingPath = string.Empty;
        private string backingDirectoryPath = string.Empty;
        private bool backingIsDirectory;
        private bool dirty;
        private bool importErrorLogged;
        private byte terminator = 0x55;
        private uint currentSector;
        private int sectorOffset;
        private readonly Dictionary<int, DirectoryClusterBacking> directoryClusters = new Dictionary<int, DirectoryClusterBacking>();
        private Dictionary<string, bool> directorySnapshot = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        // A genuine PS2 memory card does NOT speak the PS1 (0x52/0x57/0x58)
        // protocol -- those commands belong to physically different PS1 cards.
        // mcman's McDetectCard probes a card with PS1 read/write/pocketstation
        // FIRST; if the card answers with a valid PS1 response it is classified as
        // a PS1 card and mcman NEVER performs PS2 MagicGate auth, so a PS2 game
        // sees "no PS2 card" and cannot find its save. Our PS2-formatted card must
        // therefore refuse PS1 commands (0xFF / no ack) so mcman moves on to PS2
        // auth. Verified: with this on, mcman runs F3/F7/F0 auth, reads the
        // superblock/FAT/root dir, and the game finds its save directory.
        // (Set false only for a future, genuinely PS1-formatted card.)
        private bool ps2CardIgnoresPs1 = true;

        private int ps1CurrentByte;
        private byte ps1SectorAddrMSB;
        private byte ps1SectorAddrLSB;
        private byte ps1Checksum;
        private byte ps1ExpectedChecksum;
        private readonly byte[] ps1Buffer = new byte[128];

        public MemoryCard() : this(0) { }

        public MemoryCard(int slot) : this(slot, false) { }

        public MemoryCard(int slot, bool inserted)
        {
            this.cardIndex = slot;
            defaultInserted = inserted;
            Inserted = inserted;
            Reset();
        }

        private sealed class DirectoryFileBacking
        {
            public string HostPath = string.Empty;
            public byte[]? Data;
            public long HostLength;
            public long HostWriteTicks;
        }

        private sealed class DirectoryClusterBacking
        {
            public DirectoryFileBacking File = null!;
            public int FileOffset;
        }

        private byte[] EnsureDirectoryFileLoaded(DirectoryFileBacking file)
        {
            if (file.Data != null) return file.Data;
            file.Data = File.ReadAllBytes(file.HostPath);
            return file.Data;
        }

        public void Reset()
        {
            Inserted = defaultInserted;
            terminator = 0x55;
            currentSector = 0;
            sectorOffset = 0;
            ResetPS1State();
            swapped = false;
        }

        // A card put in the place of another: the slot answers as empty for a second first. The
        // console asks a card what it is only after it found none there.
        private bool swapped;
        private ulong swappedAt;
        internal bool HasCard => defaultInserted;

        internal void Swap()
        {
            if (!defaultInserted) return;
            swapped = true;
            swappedAt = PX86.PS2Emulator.GS.PS2Vulkan.instance.VBlankStartCount;
            Inserted = false;
        }

        // Directory-backed cards remain memory-backed during SIO2 traffic.
        // Persistence is deferred through SIO2's existing hardware-event scheduler.
        public void PumpDirectoryExport(uint byteBudget) { }

        public void FlushDirectoryChanges()
        {
            if (backingIsDirectory && dirty) SaveIfDirty();
        }

        public void SetInserted(bool inserted)
        {
            defaultInserted = inserted;
            Inserted = inserted;
        }

        public string GetMCPath()
        {
            return McUseDir ? McDirPath : backingPath;
        }

        // Image mode: a real directory (or extension-less path) routes to
        // Directory mode via SetMCDir; a file path backs the card with that
        // raw image file (e.g. MemoryCard_Images\mc0.raw).
    }
}
