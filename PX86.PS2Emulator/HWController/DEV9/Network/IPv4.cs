using PX86;
using System;
using System.Net;

namespace PX86.PS2Emulator.HWController
{
    internal static class IPv4
    {
        public const ushort EtherTypeIPv4 = 0x0800;
        public const ushort EtherTypeArp = 0x0806;
        public const byte ProtocolIcmp = 1;
        public const byte ProtocolTcp = 6;
        public const byte ProtocolUdp = 17;

        internal readonly struct PacketInfo
        {
            public readonly int IpOffset;
            public readonly int HeaderLength;
            public readonly int TotalLength;
            public readonly byte Protocol;

            public PacketInfo(int ipOffset, int headerLength, int totalLength, byte protocol)
            {
                IpOffset = ipOffset;
                HeaderLength = headerLength;
                TotalLength = totalLength;
                Protocol = protocol;
            }

            public int PayloadOffset => IpOffset + HeaderLength;
            public int PayloadLength => TotalLength - HeaderLength;
        }

        public static bool TryParse(byte[] frame, int length, out PacketInfo info)
        {
            info = default;
            if (frame == null || length < 34 || length > frame.Length || ReadBE16(frame, 12) != EtherTypeIPv4)
                return false;

            const int ip = 14;
            if ((frame[ip] >> 4) != 4)
                return false;

            int ihl = (frame[ip] & 0x0F) * 4;
            if (ihl < 20 || length < ip + ihl)
                return false;

            int totalLength = ReadBE16(frame, ip + 2);
            if (totalLength < ihl || ip + totalLength > length)
                return false;

            info = new PacketInfo(ip, ihl, totalLength, frame[ip + 9]);
            return true;
        }

        public static IPAddress ReadAddress(byte[] data, int offset)
        {
            return new IPAddress(new[] { data[offset], data[offset + 1], data[offset + 2], data[offset + 3] });
        }

        public static void CopyAddress(byte[] source, int sourceOffset, byte[] destination)
        {
            Buffer.BlockCopy(source, sourceOffset, destination, 0, 4);
        }

        public static bool IsZeroAddress(byte[] data, int offset)
        {
            return data[offset] == 0 && data[offset + 1] == 0 && data[offset + 2] == 0 && data[offset + 3] == 0;
        }

        public static bool AddressEquals(byte[] a, int aOffset, byte[] b, int bOffset)
        {
            return a[aOffset] == b[bOffset] && a[aOffset + 1] == b[bOffset + 1] &&
                   a[aOffset + 2] == b[bOffset + 2] && a[aOffset + 3] == b[bOffset + 3];
        }

        public static bool MacEquals(byte[] data, int offset, byte[] mac)
        {
            if (data == null || mac == null || offset < 0 || offset + 6 > data.Length || mac.Length < 6)
                return false;

            for (int i = 0; i < 6; i++)
            {
                if (data[offset + i] != mac[i])
                    return false;
            }
            return true;
        }

        public static bool IsBroadcastMac(byte[] data, int offset)
        {
            for (int i = 0; i < 6; i++)
            {
                if (data[offset + i] != 0xFF)
                    return false;
            }
            return true;
        }

        public static bool IsMulticastMac(byte[] data, int offset)
        {
            return (data[offset] & 1) != 0;
        }

        public static byte[] BuildFrame(byte[] destinationMac, byte[] sourceMac, byte[] sourceIp, byte[] destinationIp,
            byte protocol, byte[] transport, int transportLength, byte ttl = 64)
        {
            int totalLength = 20 + transportLength;
            byte[] frame = new byte[14 + totalLength];
            Buffer.BlockCopy(destinationMac, 0, frame, 0, 6);
            Buffer.BlockCopy(sourceMac, 0, frame, 6, 6);
            WriteBE16(frame, 12, EtherTypeIPv4);

            const int ip = 14;
            frame[ip] = 0x45;
            frame[ip + 1] = 0;
            WriteBE16(frame, ip + 2, (ushort)totalLength);
            WriteBE16(frame, ip + 4, 0);
            WriteBE16(frame, ip + 6, 0x4000);
            frame[ip + 8] = ttl;
            frame[ip + 9] = protocol;
            Buffer.BlockCopy(sourceIp, 0, frame, ip + 12, 4);
            Buffer.BlockCopy(destinationIp, 0, frame, ip + 16, 4);
            WriteBE16(frame, ip + 10, 0);
            WriteBE16(frame, ip + 10, Checksum(frame, ip, 20));
            Buffer.BlockCopy(transport, 0, frame, ip + 20, transportLength);
            return frame;
        }

        public static ushort Checksum(byte[] data, int offset, int length)
        {
            uint sum = 0;
            int end = offset + length;
            for (int i = offset; i < end; i += 2)
                sum += (uint)((data[i] << 8) | (i + 1 < end ? data[i + 1] : 0));

            return FinishChecksum(sum);
        }

        public static ushort TransportChecksum(byte[] sourceIp, byte[] destinationIp, byte protocol,
            byte[] segment, int offset, int length)
        {
            return TransportChecksum(sourceIp, 0, destinationIp, 0, protocol, segment, offset, length);
        }

        public static ushort TransportChecksum(byte[] sourceIp, int sourceOffset, byte[] destinationIp, int destinationOffset, byte protocol,
            byte[] segment, int offset, int length)
        {
            uint sum = 0;
            sum += (uint)((sourceIp[sourceOffset] << 8) | sourceIp[sourceOffset + 1]);
            sum += (uint)((sourceIp[sourceOffset + 2] << 8) | sourceIp[sourceOffset + 3]);
            sum += (uint)((destinationIp[destinationOffset] << 8) | destinationIp[destinationOffset + 1]);
            sum += (uint)((destinationIp[destinationOffset + 2] << 8) | destinationIp[destinationOffset + 3]);
            sum += protocol;
            sum += (uint)length;

            int end = offset + length;
            for (int i = offset; i < end; i += 2)
                sum += (uint)((segment[i] << 8) | (i + 1 < end ? segment[i + 1] : 0));

            return FinishChecksum(sum);
        }

        private static ushort FinishChecksum(uint sum)
        {
            while ((sum >> 16) != 0)
                sum = (sum & 0xFFFFu) + (sum >> 16);
            return (ushort)~sum;
        }

        public static ushort ReadBE16(byte[] data, int offset)
        {
            return (ushort)((data[offset] << 8) | data[offset + 1]);
        }

        public static uint ReadBE32(byte[] data, int offset)
        {
            return ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) |
                   ((uint)data[offset + 2] << 8) | data[offset + 3];
        }

        public static void WriteBE16(byte[] data, int offset, ushort value)
        {
            data[offset] = (byte)(value >> 8);
            data[offset + 1] = (byte)value;
        }

        public static void WriteBE32(byte[] data, int offset, uint value)
        {
            data[offset] = (byte)(value >> 24);
            data[offset + 1] = (byte)(value >> 16);
            data[offset + 2] = (byte)(value >> 8);
            data[offset + 3] = (byte)value;
        }

        public static string FormatAddress(byte[] data, int offset)
        {
            return $"{data[offset]}.{data[offset + 1]}.{data[offset + 2]}.{data[offset + 3]}";
        }

        public static string FormatMac(byte[] mac)
        {
            return $"{mac[0]:X2}:{mac[1]:X2}:{mac[2]:X2}:{mac[3]:X2}:{mac[4]:X2}:{mac[5]:X2}";
        }
    }
}
