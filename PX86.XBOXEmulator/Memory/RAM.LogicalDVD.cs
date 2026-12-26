using System.Security.Cryptography;

namespace PX86.XBOXEmulator.Memory
{
    public sealed unsafe partial class RAM
    {
        // Logical media compatibility is separate from DVD authentication.
        // No flash/BIOS file, XBE certificate, signatures, region policy, or
        // kernel authentication flag is changed. Only the optical classifier
        // of the exact supported retail kernel is adapted in guest RAM.
        private const int DVDClassifier = 0x2FEE0;
        private const int DVDClassifierLength = 0xBE;
        private const int DVDClassifierBranch = 0x2FF1E;
        private static readonly byte[] Retail3944Bank = Convert.FromHexString(
            "AF9B28F498C3B71E3869788C0A460D5454E922172BEAB50FD20FD7E1A03D36F6");
        private static readonly byte[] Retail3944Classifier = Convert.FromHexString(
            "1C79F38FFDD02556A62727DB7059518996DFDDB0B4B0A6D060F9071F41A33A52");
        private bool retail3944, logicalDVDActive;
        internal bool LogicalDVDActive => logicalDVDActive;
        // PX86's own BIOS starts a logical disc as it is; nothing in it is adapted.
        internal bool OwnFirmware { get; private set; }

        private void IdentifyLogicalDVDFirmware(ReadOnlySpan<byte> flash)
        {
            retail3944 = false;
            OwnFirmware = HWController.EEPROM.IsOwnFirmware(flash);
            const int bankSize = 0x40000;
            if (flash.Length < bankSize || flash.Length % bankSize != 0) return;
            ReadOnlySpan<byte> bank = flash[..bankSize];
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(bank, digest);
            if (!digest.SequenceEqual(Retail3944Bank)) return;
            for (int offset = bankSize; offset < flash.Length; offset += bankSize)
                if (!flash.Slice(offset, bankSize).SequenceEqual(bank)) return;
            retail3944 = true;
        }

        // Invoked only on a real ATAPI security-sector request, after the
        // firmware has unpacked its kernel. No per-instruction PC checks.
        internal string EnableLogicalDVD()
        {
            if (logicalDVDActive) return "active (3944 RAM classifier)";
            if (!retail3944) return "unsupported firmware (strict)";
            if (backing == 0) return "RAM unavailable (strict)";
            Span<byte> code = MainRAM.Slice(DVDClassifier, DVDClassifierLength);
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(code, digest);
            if (!digest.SequenceEqual(Retail3944Classifier) || MainRAM[DVDClassifierBranch] != 0x75)
                return "kernel classifier mismatch (strict)";

            // Original code first checks FileFsDeviceInformation. HDDs
            // return type 1 without reaching this branch. For optical media,
            // EAX is 2 and JNE selects the Xbox DVD classification if the
            // physical-authentication flag is set. Select that classification
            // for the already validated logical game disc instead. The real
            // kernel loader still checks the XBE certificate and sections.
            MainRAM[DVDClassifierBranch] = 0xEB;
            NotifyDMAWrite(DVDClassifierBranch, 1);
            logicalDVDActive = true;
            return "active (3944 RAM classifier)";
        }

        internal void RestoreLogicalDVD()
        {
            if (!logicalDVDActive) return;
            logicalDVDActive = false;
            if (backing == 0 || MainRAM[DVDClassifierBranch] != 0xEB) return;
            Span<byte> original = stackalloc byte[DVDClassifierLength];
            MainRAM.Slice(DVDClassifier, DVDClassifierLength).CopyTo(original);
            original[DVDClassifierBranch - DVDClassifier] = 0x75;
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(original, digest);
            if (!digest.SequenceEqual(Retail3944Classifier)) return;
            MainRAM[DVDClassifierBranch] = 0x75;
            NotifyDMAWrite(DVDClassifierBranch, 1);
        }
    }
}
