using System.Security.Cryptography;
using System.Buffers.Binary;

namespace PX86.XBOXEmulator.HWController
{
    public sealed partial class IDE
    {
        private byte[]? dvdSecurity, dvdChallenges;
        private byte dvdPartition, dvdAuth, dvdChallengeID;
        private uint dvdVerified, dvdChallenge, dvdResponse;

        // XGD1 backup images that preserve the security sector in the data
        // extent place it at PSN 0x605FF (LBA 0x305FF). This is immediately
        // before the game partition. Standard Redump/XISO files may omit it.
        // Only read the mounted ISO; never search for or require another file.
        private static byte[]? LoadSecuritySector(FileStream stream, long gameOffset, out byte[]? challenges)
        {
            challenges = null;
            if (gameOffset != 0x18300000L) return null;
            byte[] data = new byte[2048];
            stream.Position = gameOffset - 2048;
            stream.ReadExactly(data);
            // Require the XGD header, table layout and actual recorded digest.
            // This is integrity validation, not a substitute for the kernel's
            // signature verification. Empty padding is not authentication data.
            if (data[0] >> 4 != 0xD || data[768] != 1 || data[769] != 23 ||
                !SHA1.HashData(data.AsSpan(0, 1227)).AsSpan().SequenceEqual(data.AsSpan(1227, 20)))
                return null;
            challenges = DecodeSecurityChallenges(data);
            return challenges == null ? null : data;
        }
        private static byte[]? DecodeSecurityChallenges(byte[] security)
        {
            if (security.Length < 1632 || security[0] >> 4 != 0xD || security[768] != 1 || security[769] != 23)
                return null;
            byte[] table = security.AsSpan(770, 253).ToArray();
            byte[] digest = SHA1.HashData(security.AsSpan(1183, 44));
            Span<byte> permutation = stackalloc byte[256];
            for (int i = 0; i < 256; i++) permutation[i] = (byte)i;
            int j = 0;
            for (int i = 0; i < 256; i++)
            {
                j = (j + permutation[i] + digest[i % 7]) & 255;
                (permutation[i], permutation[j]) = (permutation[j], permutation[i]);
            }
            int a = 0; j = 0;
            for (int i = 0; i < table.Length; i++)
            {
                a = (a + 1) & 255; j = (j + permutation[a]) & 255;
                (permutation[a], permutation[j]) = (permutation[j], permutation[a]);
                table[i] ^= permutation[(permutation[a] + permutation[j]) & 255];
            }
            int valid = 0;
            for (int i = 0; i < 23; i++) if (table[11 * i] == 1) valid++;
            return valid >= 2 ? table : null;
        }
        private static long VideoPartitionLength(FileStream stream, long gameOffset)
        {
            Span<byte> descriptor = stackalloc byte[2048];
            stream.Position = 16L * 2048;
            stream.ReadExactly(descriptor);
            if (descriptor[0] == 1 && descriptor.Slice(1, 5).SequenceEqual("CD001"u8))
            {
                long length = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.Slice(80, 4)) * 2048L;
                if (length >= 17 * 2048L && length <= gameOffset) return length;
            }
            return 0;
        }
        private void ResetDVDSecurity()
        {
            ram.RestoreLogicalDVD();
            logicalDVDResult = "not requested";
            dvdPartition = dvdIsXbox && dvdVideoLength == 0 ? (byte)1 : (byte)0;
            dvdAuth = dvdChallengeID = 0;
            dvdVerified = dvdChallenge = dvdResponse = 0;
            dvdOffset = dvdVideoLength != 0 ? 0 : dvdGameOffset;
            dvdLength = dvdVideoLength != 0 ? dvdVideoLength : dvdGameLength;
        }
        private void WriteSecurityPage(int offset)
        {
            buffer[offset] = 0x3E; buffer[offset + 1] = 18;
            if (!dvdIsXbox || dvd == null || smc.TrayOpen) return;
            buffer[offset + 2] = dvdPartition;
            buffer[offset + 3] = 1;
            // An image without the physical security record can never complete
            // the challenge exchange. With logical-DVD compatibility active, or
            // under PX86's own BIOS, the kernel has started it as the Xbox game disc; report the
            // drive state to match, since titles whose certificate allows DVD
            // media only (XAPI 4928+) read
            // this page and return to the dashboard when it is unauthenticated.
            buffer[offset + 4] = dvdSecurity == null && (ram.LogicalDVDActive ||
                ram.OwnFirmware && LogicalDVDCompatibility && dvdBootXbe) ? (byte)1 : dvdAuth;
            buffer[offset + 5] = dvdSecurity == null ? (byte)0xD1 : dvdSecurity[0];
            buffer[offset + 7] = dvdChallengeID;
            SetBE(offset + 8, dvdChallenge, 4);
            SetBE(offset + 12, dvdResponse, 4);
        }
        private void PacketSelectPhase(Drive d)
        {
            int size = Math.Min(packetLength - packetOffset, packetLimit);
            d.CylinderLow = (byte)size; d.CylinderHigh = (byte)(size >> 8);
            d.Count = 0;
            DRQPhase(d, packetOffset + size, true, 8, true);
            position = packetOffset;
        }
        private void PacketSelectNext(Drive d)
        {
            packetOffset = position;
            if (packetOffset < packetLength) { PacketSelectPhase(d); return; }
            CompleteModeSelect(d);
        }
        private void CompleteModeSelect(Drive d)
        {
            if (dvdChallenges == null || dvdSecurity == null) { PacketError(d, 5, 0x26); return; }
            int page = 8 + (int)PacketBE(6, 2);
            if (page + 20 > packetLength || (buffer[page] & 0x3F) != 0x3E || buffer[page + 1] != 18 ||
                buffer[page + 2] > 1 || buffer[page + 4] > 1)
            { PacketError(d, 5, 0x26); return; }
            if (buffer[page + 4] == 0)
            {
                if (buffer[page + 2] != 0) { PacketError(d, 5, 0x26); return; }
                ResetDVDSecurity(); Complete(d); return;
            }
            byte id = buffer[page + 7];
            uint challenge = PacketBE(page + 8, 4);
            int matched = -1;
            uint response = 0;
            for (int i = 0; i < 23; i++)
            {
                int offset = i * 11;
                if (dvdChallenges[offset] != 1 || dvdChallenges[offset + 1] != id ||
                    BinaryPrimitives.ReadUInt32BigEndian(dvdChallenges.AsSpan(offset + 2, 4)) != challenge) continue;
                matched = i;
                response = BinaryPrimitives.ReadUInt32BigEndian(dvdChallenges.AsSpan(offset + 7, 4));
                break;
            }
            if (matched < 0) { PacketError(d, 5, 0x26); return; }
            if (buffer[page + 2] == 1)
            {
                // The partition-select command repeats an already-issued challenge.
                if (dvdAuth != 1 || dvdChallengeID != id || dvdChallenge != challenge ||
                    (dvdVerified & (1u << matched)) == 0)
                { PacketError(d, 5, 0x26); return; }
                dvdPartition = 1; dvdOffset = dvdGameOffset; dvdLength = dvdGameLength;
            }
            dvdAuth = 1; dvdChallengeID = id; dvdChallenge = challenge; dvdResponse = response;
            dvdVerified |= 1u << matched;
            Complete(d);
        }
    }
}
