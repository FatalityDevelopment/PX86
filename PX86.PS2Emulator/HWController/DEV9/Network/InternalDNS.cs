using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace PX86.PS2Emulator.HWController
{
    internal sealed class InternalDNS
    {
        public bool DEBUG_DNS = true;

        private static readonly string RoutingFile = Path.Combine(AppContext.BaseDirectory, "Devices", "Network", "DNSRouting.cfg");

        // Read the file on every DNS request. No retained routing table.
        public bool TryInternalResolve(string host, out byte[] address)
        {
            address = null;
            if (!File.Exists(RoutingFile))
                return false;

            string[] lines;
            try
            {
                lines = File.ReadAllLines(RoutingFile);
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }

            // Use the shared Settings configurator for assignments. Normalize
            // legacy key=value lines in memory without rewriting DNSRouting.cfg.
            List<string> entries = new();
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";") || line.StartsWith("//"))
                    continue;

                int equals = line.IndexOf('=');
                if (equals <= 0)
                    continue;

                string value = StripComment(line[(equals + 1)..]);
                if (value.Length == 0)
                    continue;

                string key = line[..equals].Trim();
                if (seen.Add(key))
                    entries.Add($"{key} = {value}");
            }

            Dictionary<string, string> values = new(
                Settings.GetAllValuesFromString(string.Join('\n', entries)), StringComparer.OrdinalIgnoreCase);

            // The switch of System Settings' Internal DNS page, which also reads 1 as on.
            if (!values.TryGetValue("enabled", out string? enabled) ||
                (enabled != "1" && !enabled.Equals("true", StringComparison.OrdinalIgnoreCase)))
                return false;

            string wanted = host.Trim().TrimEnd('.');
            foreach (KeyValuePair<string, string> route in values)
            {
                string key = route.Key;
                if (key.Length < 3 || key[0] != '"' || key[^1] != '"' ||
                    !key[1..^1].Trim().TrimEnd('.').Equals(wanted, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (IPAddress.TryParse(route.Value, out IPAddress? ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    address = ip.GetAddressBytes();
                    return true;
                }

                foreach (KeyValuePair<string, string> server in values)
                {
                    string serverKey = server.Key;
                    if (!serverKey.StartsWith("server", StringComparison.OrdinalIgnoreCase) ||
                        (serverKey.Length > 6 && !char.IsWhiteSpace(serverKey[6])))
                        continue;

                    string name = serverKey[6..].Trim();
                    if (name.Length < 3 || name[0] != '"' || name[^1] != '"' ||
                        !name[1..^1].Trim().Equals(route.Value, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (IPAddress.TryParse(server.Value, out IPAddress? resolved) && resolved.AddressFamily == AddressFamily.InterNetwork)
                    {
                        address = resolved.GetAddressBytes();
                        return true;
                    }
                    return false;
                }

                return false;
            }

            return false;
        }

        private static string StripComment(string value)
        {
            int comment = value.IndexOf('#');
            int semicolon = value.IndexOf(';');
            int slash = value.IndexOf("//", StringComparison.Ordinal);
            if (semicolon >= 0 && (comment < 0 || semicolon < comment)) comment = semicolon;
            if (slash >= 0 && (comment < 0 || slash < comment)) comment = slash;
            return (comment >= 0 ? value.Substring(0, comment) : value).Trim();
        }

        public void TraceRequest(string host)
        {
            if (DEBUG_DNS)
                ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[DNS] Resolve Request \"{host}\"");
        }

        public void TraceInternal(byte[] ip)
        {
            if (DEBUG_DNS)
                ConsoleOutput.PrintLine(ConsoleColor.Cyan,
                    $"[DNS] Internally re-routing to: {ip[0]}.{ip[1]}.{ip[2]}.{ip[3]}");
        }

        public void TraceForward(byte[] dnsServer)
        {
            if (DEBUG_DNS)
                ConsoleOutput.PrintLine(ConsoleColor.Cyan,
                    $"[DNS] Request forwarded outbound to DNS server {dnsServer[0]}.{dnsServer[1]}.{dnsServer[2]}.{dnsServer[3]}:{NetworkSettings.DnsPort}");
        }

        public void TraceResponse(byte[] frame, int length)
        {
            if (!DEBUG_DNS || !IPv4.TryParse(frame, length, out IPv4.PacketInfo ip) ||
                ip.Protocol != IPv4.ProtocolUdp || ip.PayloadLength < 20)
                return;

            int udp = ip.PayloadOffset;
            if (IPv4.ReadBE16(frame, udp) != 53)
                return;

            int udpLength = IPv4.ReadBE16(frame, udp + 4);
            if (udpLength < 20 || udpLength > ip.PayloadLength)
                return;

            int dns = udp + 8;
            int end = udp + udpLength;
            if ((IPv4.ReadBE16(frame, dns + 2) & 0x8000) == 0)
                return;

            int pos = dns + 12;
            int questions = IPv4.ReadBE16(frame, dns + 4);
            int answers = IPv4.ReadBE16(frame, dns + 6);

            for (int i = 0; i < questions; i++)
            {
                pos = SkipName(frame, pos, end);
                if (pos < 0 || pos + 4 > end)
                    return;
                pos += 4;
            }

            for (int i = 0; i < answers; i++)
            {
                pos = SkipName(frame, pos, end);
                if (pos < 0 || pos + 10 > end)
                    return;

                int type = IPv4.ReadBE16(frame, pos);
                int recordClass = IPv4.ReadBE16(frame, pos + 2);
                int dataLength = IPv4.ReadBE16(frame, pos + 8);
                pos += 10;
                if (pos + dataLength > end)
                    return;

                if (type == 1 && recordClass == 1 && dataLength == 4)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Cyan,
                        $"[DNS] Request resolved to: {frame[pos]}.{frame[pos + 1]}.{frame[pos + 2]}.{frame[pos + 3]}");
                    return;
                }
                pos += dataLength;
            }

            int responseCode = IPv4.ReadBE16(frame, dns + 2) & 0xF;
            ConsoleOutput.PrintLine(ConsoleColor.Cyan,
                $"[DNS] Request returned no IPv4 address (rcode={responseCode})");
        }

        private static int SkipName(byte[] frame, int pos, int end)
        {
            while (pos < end)
            {
                int len = frame[pos++];
                if (len == 0)
                    return pos;
                if ((len & 0xC0) == 0xC0)
                    return pos < end ? pos + 1 : -1;
                if ((len & 0xC0) != 0 || pos + len > end)
                    return -1;
                pos += len;
            }
            return -1;
        }
    }
}
