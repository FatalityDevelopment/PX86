using PX86;
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PX86.PS2Emulator
{
    /// <summary>
    /// Reads and edits Sony's BWNETCNF network configuration save without booting a PS2 utility.
    /// Accepts an extracted memory-card directory or an 8 MiB raw PS2 memory-card image.
    /// </summary>
    public sealed partial class NetCNF
    {
        // The BWNETCNF index and combination files are plain text.
        // Interface/device .dat files are encoded using the console's supplied i.Link ID.
        private const string Header = "# <Sony Computer Entertainment Inc.>";

        // Memory-card location and selected profile. These stay unset until LoadFromMC succeeds.
        private string? cardPath;
        private readonly byte[] ilink;
        private bool directoryCard;
        private RawCard? imageCard;
        private string? profileFile;

        // Preserve unknown Sony NETCNF directives when editing an existing profile.
        private readonly List<string> profileLines = new();
        private readonly HashSet<string> changed = new(StringComparer.Ordinal);
        private string indexText = string.Empty;

        // Editable network settings. No card or profile is loaded by the ID-only constructor.
        public string Ps2IP = string.Empty;
        public string SubnetMask = string.Empty;
        public string DefaultGateway = string.Empty;
        public string Dns = string.Empty;
        public string Dns2 = string.Empty;
        public string ProfileName = string.Empty;
        public bool Dhcp;
        public bool DnsAutomatic;
        public int Mtu;

        // =====================================================================
        // Construction and existing-profile loading
        // =====================================================================

        // Construct without touching a memory card. Loading is explicitly requested later.
        public NetCNF(string iLinkID) : this(ParseILinkID(iLinkID))
        {
        }

        public NetCNF(byte[] iLinkID)
        {
            if (iLinkID == null || iLinkID.Length != 8)
            {
                throw new ArgumentException("The i.Link ID must contain exactly 8 bytes.", nameof(iLinkID));
            }

            ilink = (byte[])iLinkID.Clone();
        }

        // Compatibility with existing callers that load directly in the constructor.
        public NetCNF(string path, string iLinkID) : this(iLinkID)
        {
            if (!LoadFromMC(path))
            {
                throw new FileNotFoundException("No usable BWNETCNF profile exists on the selected memory card.", path);
            }
        }

        public NetCNF(string path, byte[] iLinkID) : this(iLinkID)
        {
            if (!LoadFromMC(path))
            {
                throw new FileNotFoundException("No usable BWNETCNF profile exists on the selected memory card.", path);
            }
        }

        // Returns false if the card or BWNETCNF profile is absent. This NEVER creates files.
        // Invalid or undecodable existing profiles throw, so Save cannot overwrite them blindly.
        // Without a file name the first profile is loaded.
        public bool LoadFromMC(string path, string? wanted = null)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Memory-card path is required.", nameof(path));
            }

            string nextPath = Path.GetFullPath(path.Trim('"'));
            bool nextDirectory = Directory.Exists(nextPath);
            RawCard? nextImage = null;

            if (!nextDirectory)
            {
                if (!File.Exists(nextPath))
                {
                    return false;
                }

                nextImage = new RawCard(nextPath);
            }

            // Read into local variables before changing the currently selected card.
            byte[]? ReadCandidate(string relative)
            {
                if (nextDirectory)
                {
                    string file = Path.Combine(nextPath, relative.Replace('/', Path.DirectorySeparatorChar));
                    return File.Exists(file) ? File.ReadAllBytes(file) : null;
                }

                return nextImage!.Read(relative);
            }

            byte[]? indexBytes = ReadCandidate("BWNETCNF/BWNETCNF");

            if (indexBytes == null || indexBytes.Length == 0)
            {
                return false;
            }

            string nextIndex = Encoding.Latin1.GetString(indexBytes).TrimEnd('\0');
            string? nextFile = null;
            string? nextName = null;
            byte[]? nextEncoded = null;
            bool hasValidIndexLine = false;

            // The index is plaintext. Type 1 identifies network-interface profiles.
            foreach (string original in nextIndex.Split('\n'))
            {
                string line = original.TrimEnd('\r').Trim();

                if (line.Length == 0)
                {
                    continue;
                }

                string[] fields = line.Split(',');

                if (fields.Length < 3 || (fields[0].Trim() != "0" && fields[0].Trim() != "1" && fields[0].Trim() != "2"))
                {
                    continue;
                }

                hasValidIndexLine = true;

                if (fields.Length < 4 || fields[0].Trim() != "1" || fields[1].Trim() != "1" || !ValidProfileFilename(fields[2].Trim()))
                {
                    continue;
                }

                if (wanted != null && !wanted.Equals(fields[2].Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                byte[]? candidate = ReadCandidate("BWNETCNF/" + fields[2].Trim());

                if (candidate == null)
                {
                    continue;
                }

                nextFile = fields[2].Trim();
                nextName = fields[3].Trim();
                nextEncoded = candidate;
                break;
            }

            if (!hasValidIndexLine)
            {
                throw new InvalidDataException("BWNETCNF index is present but contains no recognized records.");
            }

            if (nextFile == null || nextEncoded == null)
            {
                return false;
            }

            // Encoded interface profiles use the supplied console's i.Link ID.
            byte[] decoded = nextFile.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) ? Transform(nextEncoded, false) : nextEncoded;
            string nextContent = Encoding.Latin1.GetString(decoded).TrimEnd('\0');

            if (!nextContent.StartsWith(Header, StringComparison.Ordinal))
            {
                int prefixLength = Math.Min(16, decoded.Length);
                int mismatch = 0;
                byte[] expectedHeader = Encoding.ASCII.GetBytes(Header);

                while (mismatch < decoded.Length && mismatch < expectedHeader.Length && decoded[mismatch] == expectedHeader[mismatch])
                {
                    mismatch++;
                }

                string firstBytes = BitConverter.ToString(decoded, 0, prefixLength);
                throw new InvalidDataException($"NETCNF decode failed for {nextFile} at header byte {mismatch}. Supplied i.Link ID: {BitConverter.ToString(ilink)}. Decoded first bytes: {firstBytes}. The existing card was not modified.");
            }

            // Commit only after both the index and the decoded profile have been validated.
            cardPath = nextPath;
            directoryCard = nextDirectory;
            imageCard = nextImage;
            profileFile = nextFile;
            indexText = nextIndex;
            creating = false;

            profileLines.Clear();
            profileLines.AddRange(nextContent.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'));
            changed.Clear();

            // Defaults apply only to a loaded profile whose directives omit a setting.
            Ps2IP = "0.0.0.0";
            SubnetMask = "255.255.255.0";
            DefaultGateway = "0.0.0.0";
            Dns = "0.0.0.0";
            Dns2 = "0.0.0.0";
            ProfileName = nextName ?? string.Empty;
            Dhcp = true;
            DnsAutomatic = true;
            Mtu = 1500;

            ReadSettings();
            return true;
        }

        public void DisplaySettings()
        {
            uint displayColor = 0x80FF80;
            string displayPath = cardPath == null ? "(not loaded)" : Path.GetRelativePath(Directory.GetCurrentDirectory(), cardPath);

            ConsoleOutput.PrintLine(displayColor, $"[NETCONFIG] Saved network configuration:\n");
            ConsoleOutput.PrintLine(displayColor, $"      Memory Card = {displayPath}");
            ConsoleOutput.PrintLine(displayColor, $"        i.Link ID = {BitConverter.ToString(ilink)}\n");
            ConsoleOutput.PrintLine(displayColor, $"    Profile Name = {ProfileName}");
            ConsoleOutput.PrintLine(displayColor, $"              IP = {(Dhcp ? "Automatic" : Ps2IP)}");
            ConsoleOutput.PrintLine(displayColor, $"     Subnet Mask = {(Dhcp ? "Automatic" : SubnetMask)}");
            ConsoleOutput.PrintLine(displayColor, $" Default Gateway = {(Dhcp ? "Automatic" : DefaultGateway)}");
            ConsoleOutput.PrintLine(displayColor, $"     Primary DNS = {(DnsAutomatic ? "Automatic" : Dns)}");
            ConsoleOutput.PrintLine(displayColor, $"   Secondary DNS = {(DnsAutomatic ? "Automatic" : Dns2)}");
            ConsoleOutput.PrintLine(displayColor, $"             MTU = {Mtu}\n");
        }

        // =====================================================================
        // Public network settings
        // =====================================================================

        // IP, subnet mask, and gateway use ONE automatic setting in Sony NETCNF: DHCP.
        // The overloads below accept the same automatic/manual style for convenience.
        // Setting any of these three to automatic enables DHCP for the entire group.
        public void SetIP(bool automatic, string? value = null)
        {
            if (automatic)
            {
                SetDHCP(true);
                return;
            }

            Ps2IP = CheckIP(value ?? "0.0.0.0");
            SetDHCP(false);
            changed.Add("address");
        }

        public void SetIP(string value)
        {
            SetIP(false, value);
        }

        public void SetSubnetMask(bool automatic, string? value = null)
        {
            if (automatic)
            {
                SetDHCP(true);
                return;
            }

            SubnetMask = CheckIP(value ?? "0.0.0.0");
            SetDHCP(false);
            changed.Add("netmask");
        }

        public void SetSubnetMask(string value)
        {
            SetSubnetMask(false, value);
        }

        public void SetGateway(bool automatic, string? value = null)
        {
            if (automatic)
            {
                SetDHCP(true);
                return;
            }

            DefaultGateway = CheckIP(value ?? "0.0.0.0");
            SetDHCP(false);
            changed.Add("gateway");
        }

        public void SetGateway(string value)
        {
            SetGateway(false, value);
        }

        // DNS automatic/manual is independent of the address DHCP switch.
        // Automatic removes explicit nameserver entries, allowing the network stack
        // to obtain DNS information from DHCP (when DHCP is enabled).
        public void SetDNS(bool automatic, string? value = null)
        {
            if (automatic)
            {
                SetDNSAutomatic();
                return;
            }

            Dns = CheckIP(value ?? "0.0.0.0");
            DnsAutomatic = false;
            changed.Add("dns1");
        }

        public void SetDNS(string value)
        {
            SetDNS(false, value);
        }

        public void SetDns(bool automatic, string? value = null)
        {
            SetDNS(automatic, value);
        }

        public void SetDns(string value)
        {
            SetDNS(false, value);
        }

        public void SetDNS2(bool automatic, string? value = null)
        {
            if (automatic)
            {
                SetDNSAutomatic();
                return;
            }

            Dns2 = CheckIP(value ?? "0.0.0.0");
            DnsAutomatic = false;
            changed.Add("dns2");
        }

        public void SetDNS2(string value)
        {
            SetDNS2(false, value);
        }

        public void SetDNSAutomatic()
        {
            DnsAutomatic = true;
            Dns = "0.0.0.0";
            Dns2 = "0.0.0.0";
            changed.Add("dns1");
            changed.Add("dns2");
        }

        public void SetDHCP(bool enabled)
        {
            Dhcp = enabled;
            changed.Add("dhcp");

            if (enabled)
            {
                // With DHCP on, static address, mask, and gateway cannot be active.
                Ps2IP = "0.0.0.0";
                SubnetMask = "0.0.0.0";
                DefaultGateway = "0.0.0.0";
                changed.Add("address");
                changed.Add("netmask");
                changed.Add("gateway");
            }
        }

        public void SetMTU(int value)
        {
            if (value < 576 || value > 1500)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            Mtu = value;
            changed.Add("mtu");
        }

        public void SetProfileName(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Contains(',') || value.Contains('\n'))
            {
                throw new ArgumentException("Invalid profile name.");
            }

            ProfileName = value.Trim();
        }

        // =====================================================================
        // Save, export, and import
        // =====================================================================

        public void Save()
        {
            if (cardPath == null || profileFile == null)
            {
                throw new InvalidOperationException("Call LoadFromMC() successfully before saving a network profile.");
            }

            if (creating)
            {
                AddCombination();
            }

            // Update only the fields that were changed. Preserve other directives.
            if (changed.Contains("dhcp"))
            {
                SetFlag("dhcp", Dhcp);
            }

            if (changed.Contains("address"))
            {
                if (Dhcp)
                {
                    RemoveLine("address");
                }
                else
                {
                    SetLine("address", "\"" + Ps2IP + "\"");
                }
            }

            if (changed.Contains("netmask"))
            {
                if (Dhcp)
                {
                    RemoveLine("netmask");
                }
                else
                {
                    SetLine("netmask", "\"" + SubnetMask + "\"");
                }
            }

            if (changed.Contains("gateway"))
            {
                SetDefaultRoute(Dhcp ? "0.0.0.0" : DefaultGateway);
            }

            if (changed.Contains("dns1") || changed.Contains("dns2"))
            {
                // For Ethernet, static DNS servers are expressed as nameserver commands.
                // The want.dnsN fields are PPP options and are left unchanged.
                SetNameservers();
            }

            if (changed.Contains("mtu"))
            {
                SetLine("mtu", Mtu.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            // Build the complete profile and encode .dat files for this console.
            string profile = string.Join("\n", profileLines).TrimEnd('\n') + "\n";

            if (!profile.StartsWith(Header, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Invalid NETCNF header.");
            }

            byte[] plain = Encoding.Latin1.GetBytes(profile);
            byte[] payload = profileFile.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) ? Transform(plain, true) : plain;
            string updatedIndex = UpdateSelectedIndexName(indexText, profileFile, ProfileName);

            // Write the interface and index last, then persist raw-image changes.
            WriteFile("BWNETCNF/" + profileFile, payload);
            WriteFile("BWNETCNF/BWNETCNF", Encoding.Latin1.GetBytes(updatedIndex));

            if (imageCard != null)
            {
                imageCard.Save(cardPath);
            }

            indexText = updatedIndex;
            changed.Clear();
        }

        public void Export(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Export path is required.", nameof(path));
            }

            // A human-readable snapshot; this file is not the encoded card save.
            string? folder = Path.GetDirectoryName(Path.GetFullPath(path));

            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
            }

            string[] values =
            {
                "ProfileName = " + ProfileName,
                "Dhcp = " + (Dhcp ? "true" : "false"),
                "DnsAutomatic = " + (DnsAutomatic ? "true" : "false"),
                "Ps2IP = " + Ps2IP,
                "SubnetMask = " + SubnetMask,
                "DefaultGateway = " + DefaultGateway,
                "Dns = " + Dns,
                "Dns2 = " + Dns2,
                "Mtu = " + Mtu
            };

            File.WriteAllLines(path, values, new UTF8Encoding(false));
        }

        public void Import(string path)
        {
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("Network configuration import not found.", path);
            }

            // Apply the import to the in-memory profile. Save() writes the card.
            // DHCP is applied last so importing a static IP does not override it.
            bool? requestedDhcp = null;
            bool? requestedDnsAutomatic = null;

            foreach (string original in File.ReadAllLines(path))
            {
                string line = original.Trim();

                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                {
                    continue;
                }

                int equals = line.IndexOf('=');

                if (equals < 0)
                {
                    throw new FormatException("Expected 'Key = Value': " + original);
                }

                string key = line.Substring(0, equals).Trim();
                string value = line.Substring(equals + 1).Trim();

                switch (key.ToLowerInvariant())
                {
                    case "profilename":
                        SetProfileName(value);
                        break;

                    case "dhcp":
                    case "ipautomatic":
                        requestedDhcp = bool.Parse(value);
                        break;

                    case "dnsautomatic":
                        requestedDnsAutomatic = bool.Parse(value);
                        break;

                    case "ps2ip":
                    case "ip":
                        SetIP(value);
                        break;

                    case "subnetmask":
                        SetSubnetMask(value);
                        break;

                    case "defaultgateway":
                    case "gateway":
                        SetGateway(value);
                        break;

                    case "dns":
                    case "dns1":
                        SetDNS(value);
                        break;

                    case "dns2":
                        SetDNS2(value);
                        break;

                    case "mtu":
                        SetMTU(int.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
                        break;

                    default:
                        throw new FormatException("Unknown network configuration key: " + key);
                }
            }

            if (requestedDhcp.HasValue)
            {
                SetDHCP(requestedDhcp.Value);
            }

            if (requestedDnsAutomatic.HasValue && requestedDnsAutomatic.Value)
            {
                SetDNSAutomatic();
            }
        }

        // =====================================================================
        // NETCNF text parsing and editing
        // =====================================================================

        private void ReadSettings()
        {
            int nameserverIndex = 0;

            foreach (string original in profileLines)
            {
                string line = original.Trim();

                if (line == "dhcp")
                {
                    Dhcp = true;
                    continue;
                }

                if (line == "-dhcp")
                {
                    Dhcp = false;
                    continue;
                }

                int split = line.IndexOfAny(new[] { ' ', '\t' });

                if (split < 0)
                {
                    continue;
                }

                string key = line.Substring(0, split);
                string value = line.Substring(split + 1).Trim().Trim('"');

                switch (key)
                {
                    case "dhcp":
                        Dhcp = value != "0" && !value.Equals("no", StringComparison.OrdinalIgnoreCase);
                        break;

                    case "address":
                        if (IsIP(value))
                        {
                            Ps2IP = value;
                        }
                        break;

                    case "netmask":
                        if (IsIP(value))
                        {
                            SubnetMask = value;
                        }
                        break;

                    case "want.dns1":
                        if (IsIP(value))
                        {
                            Dns = value;
                        }
                        break;

                    case "want.dns2":
                        if (IsIP(value))
                        {
                            Dns2 = value;
                        }
                        break;

                    case "mtu":
                        if (int.TryParse(value, out int mtu))
                        {
                            Mtu = mtu;
                        }
                        break;

                    case "nameserver":
                        // Legacy profiles may carry DNS directives in addition
                        // to the preferred want.dns1 / want.dns2 fields.
                        string[] ns = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                        if (ns.Length >= 3 && ns[1] == "add" && IsIP(ns[2]))
                        {
                            DnsAutomatic = false;

                            if (nameserverIndex == 0 && Dns == "0.0.0.0")
                            {
                                Dns = ns[2];
                            }

                            if (nameserverIndex == 1 && Dns2 == "0.0.0.0")
                            {
                                Dns2 = ns[2];
                            }

                            nameserverIndex++;
                        }
                        break;

                    case "route":
                        // Look for the default-route gateway, not an arbitrary route.
                        string[] tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                        if (tokens.Length >= 5 && tokens[1] == "add" && (tokens[3] == "0.0.0.0" || tokens[3] == "default"))
                        {
                            for (int i = 4; i + 1 < tokens.Length; i++)
                            {
                                if (tokens[i] == "gw" && IsIP(tokens[i + 1]))
                                {
                                    DefaultGateway = tokens[i + 1];
                                }
                            }
                        }
                        break;
                }
            }
        }

        private void SetLine(string key, string value)
        {
            string replacement = key + " " + value;

            // Replace an existing directive rather than duplicating it.
            for (int i = 0; i < profileLines.Count; i++)
            {
                string line = profileLines[i].TrimStart();

                if (!line.StartsWith(key + " ", StringComparison.Ordinal) && !line.StartsWith(key + "\t", StringComparison.Ordinal))
                {
                    continue;
                }

                profileLines[i] = replacement;
                return;
            }

            profileLines.Add(replacement);
        }

        private void RemoveLine(string key)
        {
            for (int i = profileLines.Count - 1; i >= 0; i--)
            {
                string line = profileLines[i].TrimStart();

                if (line.StartsWith(key + " ", StringComparison.Ordinal) || line.StartsWith(key + "\t", StringComparison.Ordinal))
                {
                    profileLines.RemoveAt(i);
                }
            }
        }

        private void SetFlag(string key, bool enabled)
        {
            // Flag directives are written as 'dhcp' or '-dhcp'.
            int place = profileLines.Count;
            for (int i = profileLines.Count - 1; i >= 0; i--)
            {
                string line = profileLines[i].Trim();

                if (line == key || line == "-" + key || line.StartsWith(key + " ", StringComparison.Ordinal))
                {
                    profileLines.RemoveAt(i);
                    place = i;
                }
            }

            profileLines.Insert(Math.Min(place, profileLines.Count), enabled ? key : "-" + key);
        }

        private void SetNameservers()
        {
            // Remove only nameserver directives; leave unrelated lines intact.
            for (int i = profileLines.Count - 1; i >= 0; i--)
            {
                if (profileLines[i].TrimStart().StartsWith("nameserver ", StringComparison.Ordinal))
                {
                    profileLines.RemoveAt(i);
                }
            }

            if (DnsAutomatic)
            {
                return;
            }

            if (Dns != "0.0.0.0")
            {
                profileLines.Add("nameserver add " + Dns);
            }

            if (Dns2 != "0.0.0.0" && Dns2 != Dns)
            {
                profileLines.Add("nameserver add " + Dns2);
            }
        }

        private void SetDefaultRoute(string gateway)
        {
            // Only replace the default route, preserving other routing rules.
            for (int i = profileLines.Count - 1; i >= 0; i--)
            {
                string[] parts = profileLines[i].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length > 3 && parts[0] == "route" && parts[1] == "add" && (parts[3] == "0.0.0.0" || parts[3] == "default"))
                {
                    profileLines.RemoveAt(i);
                }
            }

            if (gateway != "0.0.0.0")
            {
                profileLines.Add("route add -net 0.0.0.0 gw " + gateway + " netmask 0.0.0.0");
            }
        }

        // =====================================================================
        // Common file access for directory cards and raw memory-card images
        // =====================================================================

        private byte[]? ReadFile(string relative)
        {
            if (cardPath == null)
            {
                throw new InvalidOperationException("No memory card has been loaded.");
            }

            if (directoryCard)
            {
                string path = Path.Combine(cardPath, relative.Replace('/', Path.DirectorySeparatorChar));
                return File.Exists(path) ? File.ReadAllBytes(path) : null;
            }

            return imageCard!.Read(relative);
        }

        private void WriteFile(string relative, byte[] contents)
        {
            if (cardPath == null)
            {
                throw new InvalidOperationException("No memory card has been loaded.");
            }

            if (directoryCard)
            {
                string path = Path.Combine(cardPath, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);

                // Atomic replacement avoids leaving a half-written profile.
                string temp = path + ".px86-tmp";
                File.WriteAllBytes(temp, contents);
                File.Move(temp, path, true);
            }
            else
            {
                imageCard!.Write(relative, contents);
            }
        }

        // =====================================================================
        // Input validation and BWNETCNF index helpers
        // =====================================================================

        private static string CheckIP(string value)
        {
            if (!IPAddress.TryParse(value, out IPAddress? ip) || ip.AddressFamily != AddressFamily.InterNetwork || !IsDottedIPv4(value))
            {
                throw new FormatException("Invalid IPv4 address: " + value);
            }

            return ip.ToString();
        }

        private static bool IsIP(string value)
        {
            return IPAddress.TryParse(value, out IPAddress? address) && address.AddressFamily == AddressFamily.InterNetwork;
        }

        private static bool IsDottedIPv4(string value)
        {
            return value.Split('.').Length == 4 && !value.Contains(' ');
        }

        private static bool ValidProfileFilename(string name)
        {
            return name.Length == 10 && name.StartsWith("ifc", StringComparison.OrdinalIgnoreCase) && (name.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".cnf", StringComparison.OrdinalIgnoreCase)) && char.IsDigit(name[3]) && char.IsDigit(name[4]) && char.IsDigit(name[5]);
        }

        private static string EscapeName(string value)
        {
            return value.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private string NextFilename(string prefix, string ext)
        {
            for (int i = 0; i <= 999; i++)
            {
                string filename = prefix + i.ToString("000") + ext;

                if (ReadFile("BWNETCNF/" + filename) == null)
                {
                    return filename;
                }
            }

            throw new IOException("No free NETCNF profile filename.");
        }

        private static string AppendIndex(string index, string line)
        {
            string previous = index.TrimEnd('\r', '\n');
            return previous.Length == 0 ? line + "\n" : previous + "\n" + line + "\n";
        }

        private static bool HasCombination(string index)
        {
            foreach (string line in index.Split('\n'))
            {
                if (line.StartsWith("0,1,", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static string UpdateSelectedIndexName(string index, string filename, string name)
        {
            string[] lines = index.Split('\n');

            for (int i = 0; i < lines.Length; i++)
            {
                string[] fields = lines[i].TrimEnd('\r').Split(',');

                if (fields.Length >= 4 && fields[0] == "1" && fields[2] == filename)
                {
                    lines[i] = "1," + fields[1] + "," + filename + "," + name;
                }
            }

            return string.Join("\n", lines).TrimEnd('\r', '\n') + "\n";
        }

        // =====================================================================
        // i.Link ID parsing and console-dependent NETCNF encoding
        // =====================================================================

        public static byte[] ParseILinkID(string id)
        {
            if (id == null)
            {
                throw new ArgumentNullException(nameof(id));
            }

            string hex = id.Replace("-", "").Replace(":", "").Replace(" ", "");

            if (hex.Length != 16)
            {
                throw new FormatException("i.Link ID must contain 16 hexadecimal digits (8 bytes).");
            }

            return Convert.FromHexString(hex);
        }

        private byte[] Transform(byte[] input, bool encode)
        {
            // Each of the eight i.Link bytes supplies three rotation counts.
            // The complete 24-count schedule repeats for the entire profile.
            byte[] shifts = new byte[24];

            for (int i = 0; i < 8; i++)
            {
                shifts[i * 3] = (byte)((ilink[i] >> 5) + 1);
                shifts[i * 3 + 1] = (byte)(((ilink[i] >> 2) & 7) + 1);
                shifts[i * 3 + 2] = (byte)((ilink[i] & 3) + 1);
            }

            byte[] result = new byte[input.Length];
            int step = 0;
            int off = 0;

            // Process full 16-bit words, rotating and inverting each word.
            while (off + 1 < input.Length)
            {
                int count = shifts[step];
                ushort word = (ushort)(input[off] | (input[off + 1] << 8));
                word = encode ? (ushort)(RotateLeft16(word, count) ^ 0xFFFF) : RotateRight16((ushort)(word ^ 0xFFFF), count);

                result[off] = (byte)word;
                result[off + 1] = (byte)(word >> 8);
                off += 2;
                step = (step + 1) % 24;
            }

            // An odd-length file has one final 8-bit value.
            if (off < input.Length)
            {
                int count = shifts[step] & 7;
                byte value = input[off];
                result[off] = encode ? (byte)(RotateLeft8(value, count) ^ 0xFF) : RotateRight8((byte)(value ^ 0xFF), count);
            }

            return result;
        }

        private static ushort RotateLeft16(ushort value, int shift)
        {
            return (ushort)((value << shift) | (value >> (16 - shift)));
        }

        private static ushort RotateRight16(ushort value, int shift)
        {
            return (ushort)((value >> shift) | (value << (16 - shift)));
        }

        private static byte RotateLeft8(byte value, int shift)
        {
            return (byte)((value << shift) | (value >> (8 - shift)));
        }

        private static byte RotateRight8(byte value, int shift)
        {
            return (byte)((value >> shift) | (value << (8 - shift)));
        }

        // =====================================================================
        // Raw PS2 memory-card filesystem
        // =====================================================================

        // This backend updates the existing FAT and directory entries in place.
        // It does not recreate the memory-card filesystem or modify other saves.
        private sealed partial class RawCard
        {
            private readonly byte[] image;
            private readonly int stride;
            private readonly int allocationOffset;
            private readonly int allocationCount;
            private readonly int root;
            private readonly HashSet<int> touchedPages = new();

            private sealed class Entry
            {
                public string Name = string.Empty;
                public int Offset;
                public int Cluster;
                public int Length;
                public bool Directory;
            }

            // -----------------------------------------------------------------
            // Card geometry and file operations
            // -----------------------------------------------------------------

            public RawCard(string path)
            {
                if (!File.Exists(path))
                {
                    throw new FileNotFoundException("Memory-card image not found.", path);
                }

                image = File.ReadAllBytes(path);
                stride = image.Length == 0x840000 ? 528 : image.Length == 0x800000 ? 512 : throw new InvalidDataException("Expected a standard 8 MiB .ps2 image (0x840000 with ECC or 0x800000 without ECC).");

                // Reject unformatted cards or unexpected memory-card geometry.
                if (Encoding.ASCII.GetString(image, 0, 27) != "Sony PS2 Memory Card Format")
                {
                    throw new InvalidDataException("Not a formatted PS2 memory card.");
                }

                if (U16(0x28) != 512 || U16(0x2A) != 2 || U16(0x2C) != 16)
                {
                    throw new InvalidDataException("Unsupported PS2 memory-card geometry.");
                }

                allocationOffset = (int)U32(0x34);
                allocationCount = (int)U32(0x38);
                root = (int)U32(0x3C);

                if (allocationOffset <= 0 || allocationCount <= 0 || allocationOffset + allocationCount > 8192 || root < 0 || root >= allocationCount)
                {
                    throw new InvalidDataException("Invalid PS2 memory-card FAT geometry.");
                }
            }

            public byte[]? Read(string path)
            {
                Entry? e = Find(path);

                if (e == null)
                {
                    return null;
                }

                if (e.Directory)
                {
                    throw new IOException("Expected a memory-card file: " + path);
                }

                if (e.Length < 0 || e.Length > allocationCount * 1024)
                {
                    throw new InvalidDataException("Invalid file length in memory-card directory.");
                }

                // Follow the card FAT and reconstruct logical file bytes.
                byte[] output = new byte[e.Length];
                int rel = e.Cluster;
                var visited = new HashSet<int>();

                for (int pos = 0; pos < output.Length; pos += 1024)
                {
                    if (rel < 0 || rel >= allocationCount || !visited.Add(rel))
                    {
                        throw new InvalidDataException("Bad FAT chain for " + path);
                    }

                    int count = Math.Min(1024, output.Length - pos);

                    for (int i = 0; i < count; i++)
                    {
                        output[pos + i] = image[Offset(allocationOffset + rel, i)];
                    }

                    if (pos + count < output.Length)
                    {
                        rel = (int)(Fat(rel) & 0x7FFFFFFF);
                    }
                }

                return output;
            }

            public void Write(string path, byte[] bytes)
            {
                string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length == 0)
                {
                    throw new ArgumentException("Invalid card path.");
                }

                // Find or create the BWNETCNF directory tree.
                int dir = root;
                int length = (int)U32(Offset(allocationOffset + root, 4));

                for (int i = 0; i < parts.Length - 1; i++)
                {
                    Entry? e = FindChild(dir, length, parts[i]);

                    if (e == null)
                    {
                        e = CreateChild(dir, length, parts[i], true);
                    }

                    if (!e.Directory)
                    {
                        throw new IOException("Card path is not a directory: " + parts[i]);
                    }

                    dir = e.Cluster;
                    length = e.Length;
                }

                // Find or create the destination file entry.
                Entry? target = FindChild(dir, length, parts[^1]);

                if (target == null)
                {
                    target = CreateChild(dir, length, parts[^1], false);
                }

                if (target.Directory)
                {
                    throw new IOException("Card path is a directory: " + path);
                }

                // Extend the file's FAT chain only when extra clusters are needed.
                int needed = Math.Max(1, (bytes.Length + 1023) / 1024);
                var chain = Chain(target.Cluster);

                while (chain.Count < needed)
                {
                    int next = Allocate();
                    SetFat(chain[^1], (uint)next | 0x80000000u);
                    chain.Add(next);
                }

                // Copy the new file bytes directly to the allocated card clusters.
                for (int block = 0; block < needed; block++)
                {
                    int actual = allocationOffset + chain[block];

                    for (int n = 0; n < 1024; n++)
                    {
                        image[Offset(actual, n)] = block * 1024 + n < bytes.Length ? bytes[block * 1024 + n] : (byte)0;
                    }

                    TouchCluster(actual);
                }

                W32(target.Offset + 4, (uint)bytes.Length);
                TouchOffset(target.Offset);
            }

            public void Save(string path)
            {
                // 528-byte page images require ECC updates for modified pages.
                if (stride == 528)
                {
                    foreach (int page in touchedPages)
                    {
                        UpdateEcc(page);
                    }
                }

                string temp = path + ".netcnf-tmp";
                File.WriteAllBytes(temp, image);
                File.Move(temp, path, true);
                touchedPages.Clear();
            }

            // -----------------------------------------------------------------
            // Directory traversal and new entries
            // -----------------------------------------------------------------

            private Entry? Find(string path)
            {
                string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                int dir = root;
                int length = (int)U32(Offset(allocationOffset + root, 4));
                Entry? current = null;

                foreach (string part in parts)
                {
                    current = FindChild(dir, length, part);

                    if (current == null)
                    {
                        return null;
                    }

                    dir = current.Cluster;
                    length = current.Length;
                }

                return current;
            }

            private Entry? FindChild(int directory, int count, string name)
            {
                foreach (Entry e in Entries(directory, count))
                {
                    if (e.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        return e;
                    }
                }

                return null;
            }

            private List<Entry> Entries(int directory, int count)
            {
                if (count < 2 || count > allocationCount * 2)
                {
                    throw new InvalidDataException("Invalid memory-card directory entry count.");
                }

                var result = new List<Entry>();
                var visited = new HashSet<int>();
                int cluster = directory;

                for (int i = 0; i < count; i++)
                {
                    if (i % 2 == 0)
                    {
                        if (!visited.Add(cluster) || cluster < 0 || cluster >= allocationCount)
                        {
                            throw new InvalidDataException("Invalid card directory chain.");
                        }
                    }

                    int off = Offset(allocationOffset + cluster, (i % 2) * 512);
                    ushort mode = U16(off);

                    if ((mode & 0x8000) != 0 && (mode & 0x30) != 0)
                    {
                        string filename = Encoding.Latin1.GetString(image, off + 0x40, 32).TrimEnd('\0');
                        result.Add(new Entry { Name = filename, Offset = off, Cluster = (int)U32(off + 0x10), Length = (int)U32(off + 4), Directory = (mode & 0x20) != 0 });
                    }

                    if (i % 2 == 1 && i + 1 < count)
                    {
                        cluster = Next(cluster);
                    }
                }

                return result;
            }

            private Entry CreateChild(int parent, int count, string name, bool isDir)
            {
                if (string.IsNullOrEmpty(name) || name.Length > 32 || name == "." || name == ".." || name.Contains('/') || name.Contains('\\'))
                {
                    throw new ArgumentException("Invalid memory-card entry name: " + name);
                }

                if (count < 2)
                {
                    throw new InvalidDataException("Invalid parent directory.");
                }

                // Grow the parent directory's FAT chain when its slots are full.
                var chain = Chain(parent);
                int slot = FreeSlot(chain, count);

                if (slot >= chain.Count * 2)
                {
                    int extra = Allocate();
                    SetFat(chain[^1], 0x80000000u | (uint)extra);
                    chain.Add(extra);
                }

                int fileCluster = Allocate();
                int entryOffset = Offset(allocationOffset + chain[slot / 2], (slot % 2) * 512);
                WriteEntry(entryOffset, name, isDir ? 2 : 0, fileCluster, isDir);

                // New subdirectories get '.' and '..' entries.
                if (isDir)
                {
                    int newDirectoryDot = Offset(allocationOffset + fileCluster, 0);
                    WriteEntry(newDirectoryDot, ".", 0, parent, true);
                    W32(newDirectoryDot + 0x14, (uint)slot);
                    TouchOffset(newDirectoryDot);
                    WriteEntry(Offset(allocationOffset + fileCluster, 512), "..", 0, 0, true);
                }

                // Update the directory's entry count and its parent metadata.
                if (slot == count)
                {
                    if (parent == root)
                    {
                        int parentDot = Offset(allocationOffset + parent, 0);
                        W32(parentDot + 4, (uint)(count + 1));
                        TouchOffset(parentDot);
                    }
                    else
                    {
                        UpdateDirectoryLength(root, parent, count + 1);
                    }
                }

                return new Entry { Name = name, Offset = entryOffset, Cluster = fileCluster, Length = isDir ? 2 : 0, Directory = isDir };
            }

            private void UpdateDirectoryLength(int dir, int targetCluster, int length)
            {
                // NETCNF is one level below root. No other directory is modified.
                int count = (int)U32(Offset(allocationOffset + dir, 4));

                foreach (Entry item in Entries(dir, count))
                {
                    if (item.Cluster != targetCluster || !item.Directory)
                    {
                        continue;
                    }

                    W32(item.Offset + 4, (uint)length);
                    TouchOffset(item.Offset);
                    return;
                }

                throw new InvalidDataException("Parent directory entry missing.");
            }

            private void WriteEntry(int offset, string name, int length, int cluster, bool isDir)
            {
                Array.Clear(image, offset, 512);
                W16(offset, isDir ? 0x8427 : 0x8497);
                W32(offset + 4, (uint)length);
                W32(offset + 0x10, (uint)cluster);

                byte[] bytes = Encoding.Latin1.GetBytes(name);
                bytes.CopyTo(image, offset + 0x40);

                DateTime now = DateTime.UtcNow;
                WriteCardTime(offset + 8, now);
                WriteCardTime(offset + 24, now);
                TouchOffset(offset);
            }

            private void WriteCardTime(int offset, DateTime time)
            {
                image[offset] = 0;
                image[offset + 1] = (byte)time.Second;
                image[offset + 2] = (byte)time.Minute;
                image[offset + 3] = (byte)time.Hour;
                image[offset + 4] = (byte)time.Day;
                image[offset + 5] = (byte)time.Month;
                W16(offset + 6, time.Year);
            }

            // -----------------------------------------------------------------
            // FAT allocation and address translation
            // -----------------------------------------------------------------

            private List<int> Chain(int first)
            {
                var chain = new List<int>();
                var seen = new HashSet<int>();
                int cluster = first;

                while (true)
                {
                    if (cluster < 0 || cluster >= allocationCount || !seen.Add(cluster))
                    {
                        throw new InvalidDataException("Invalid memory-card FAT chain.");
                    }

                    chain.Add(cluster);
                    uint next = Fat(cluster);

                    if (next == 0xFFFFFFFF)
                    {
                        return chain;
                    }

                    if ((next & 0x80000000u) == 0)
                    {
                        throw new InvalidDataException("Unallocated cluster within FAT chain.");
                    }

                    cluster = (int)(next & 0x7FFFFFFF);
                }
            }

            private int Next(int cluster)
            {
                uint next = Fat(cluster);

                if ((next & 0x80000000u) == 0 || next == 0xFFFFFFFF)
                {
                    throw new InvalidDataException("Truncated memory-card directory chain.");
                }

                return (int)(next & 0x7FFFFFFF);
            }

            private int Allocate()
            {
                // Find a free relative cluster, mark it as end-of-chain, and clear it.
                for (int cluster = 1; cluster < allocationCount; cluster++)
                {
                    if ((Fat(cluster) & 0x80000000u) != 0)
                    {
                        continue;
                    }

                    SetFat(cluster, 0xFFFFFFFF);
                    int absolute = allocationOffset + cluster;

                    for (int i = 0; i < 1024; i++)
                    {
                        image[Offset(absolute, i)] = 0;
                    }

                    TouchCluster(absolute);
                    return cluster;
                }

                throw new IOException("Memory card is full.");
            }

            private int FatOffset(int rel)
            {
                if (rel < 0 || rel >= allocationCount)
                {
                    throw new InvalidDataException("FAT index out of range.");
                }

                int index = rel / 256;
                int indirectCluster = (int)U32(0x50 + (index / 256) * 4);

                if (indirectCluster < 0 || indirectCluster >= 8192)
                {
                    throw new InvalidDataException("Invalid indirect FAT cluster pointer.");
                }

                uint fatCluster = U32(Offset(indirectCluster, (index % 256) * 4));

                if (fatCluster >= 8192)
                {
                    throw new InvalidDataException("Invalid FAT cluster pointer.");
                }

                return Offset((int)fatCluster, (rel % 256) * 4);
            }

            private uint Fat(int rel)
            {
                return U32(FatOffset(rel));
            }

            private void SetFat(int rel, uint value)
            {
                int off = FatOffset(rel);
                W32(off, value);
                TouchOffset(off);
            }

            private int Offset(int cluster, int offset)
            {
                return ((cluster * 2) + offset / 512) * stride + offset % 512;
            }

            // -----------------------------------------------------------------
            // Little-endian memory-card metadata and modified-page tracking
            // -----------------------------------------------------------------

            private ushort U16(int off)
            {
                return (ushort)(image[off] | image[off + 1] << 8);
            }

            private uint U32(int off)
            {
                return (uint)(image[off] | image[off + 1] << 8 | image[off + 2] << 16 | image[off + 3] << 24);
            }

            private void W16(int off, int value)
            {
                image[off] = (byte)value;
                image[off + 1] = (byte)(value >> 8);
            }

            private void W32(int off, uint value)
            {
                image[off] = (byte)value;
                image[off + 1] = (byte)(value >> 8);
                image[off + 2] = (byte)(value >> 16);
                image[off + 3] = (byte)(value >> 24);
            }

            private void TouchOffset(int off)
            {
                touchedPages.Add(off / stride);
            }

            private void TouchCluster(int cluster)
            {
                touchedPages.Add(cluster * 2);
                touchedPages.Add(cluster * 2 + 1);
            }

            // -----------------------------------------------------------------
            // Hardware-format ECC reconstruction for modified pages
            // -----------------------------------------------------------------

            private void UpdateEcc(int page)
            {
                int off = page * stride;

                // Each 512-byte page has four 128-byte ECC segments.
                for (int part = 0; part < 4; part++)
                {
                    int c = 0x77;
                    int l0 = 0x7F;
                    int l1 = 0x7F;

                    for (int i = 0; i < 128; i++)
                    {
                        byte value = image[off + part * 128 + i];
                        c ^= ColumnMask[value];

                        if ((System.Numerics.BitOperations.PopCount((uint)value) & 1) != 0)
                        {
                            l0 ^= (~i & 0x7F);
                            l1 ^= i;
                        }
                    }

                    int target = off + 512 + part * 3;
                    image[target] = (byte)c;
                    image[target + 1] = (byte)l0;
                    image[target + 2] = (byte)l1;
                }

                for (int i = 12; i < 16; i++)
                {
                    image[off + 512 + i] = 0;
                }
            }

            // Same ECC column parity lookup as PX86's existing memory-card handler.
            // Keep values in table order; the index is the original 8-bit data byte.
            private static readonly byte[] ColumnMask =
            {
                0, 7, 22, 17, 37, 34, 51, 52, 52, 51, 34, 37, 17, 22, 7, 0,
                67, 68, 85, 82, 102, 97, 112, 119, 119, 112, 97, 102, 82, 85, 68, 67,
                82, 85, 68, 67, 119, 112, 97, 102, 102, 97, 112, 119, 67, 68, 85, 82,
                17, 22, 7, 0, 52, 51, 34, 37, 37, 34, 51, 52, 0, 7, 22, 17,
                97, 102, 119, 112, 68, 67, 82, 85, 85, 82, 67, 68, 112, 119, 102, 97,
                34, 37, 52, 51, 7, 0, 17, 22, 22, 17, 0, 7, 51, 52, 37, 34,
                51, 52, 37, 34, 22, 17, 0, 7, 7, 0, 17, 22, 34, 37, 52, 51,
                112, 119, 102, 97, 85, 82, 67, 68, 68, 67, 82, 85, 97, 102, 119, 112,
                112, 119, 102, 97, 85, 82, 67, 68, 68, 67, 82, 85, 97, 102, 119, 112,
                51, 52, 37, 34, 22, 17, 0, 7, 7, 0, 17, 22, 34, 37, 52, 51,
                34, 37, 52, 51, 7, 0, 17, 22, 22, 17, 0, 7, 51, 52, 37, 34,
                97, 102, 119, 112, 68, 67, 82, 85, 85, 82, 67, 68, 112, 119, 102, 97,
                17, 22, 7, 0, 52, 51, 34, 37, 37, 34, 51, 52, 0, 7, 22, 17,
                82, 85, 68, 67, 119, 112, 97, 102, 102, 97, 112, 119, 67, 68, 85, 82,
                67, 68, 85, 82, 102, 97, 112, 119, 119, 112, 97, 102, 82, 85, 68, 67,
                0, 7, 22, 17, 37, 34, 51, 52, 52, 51, 34, 37, 17, 22, 7, 0
            };
        }
    }
}
