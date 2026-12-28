using System;
using System.Collections.Generic;
using System.IO;
using PX86.Menus.ConsoleSettings;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.HWController.SIO2;

namespace PX86.PS2Emulator
{
    // The network configurations on the memory cards of the settings, while no game uses them.
    internal sealed class NetworkCards(Func<string, string> setting) : INetworkConfigurator
    {
        private const string None = "0.0.0.0";

        // Empty when there is no card. A folder card is there once chosen; the console makes the folder.
        private string CardOf(int slot)
        {
            string path = Program.AbsolutePath(setting($"mc{slot}_path"));
            if (path.Length == 0) return path;
            bool there = setting($"mc{slot}_mode") == "Folder Mode"
                ? !File.Exists(path) && Directory.Exists(Path.GetPathRoot(path))
                : File.Exists(path) && new FileInfo(path).Length == MemoryCard.RawCardSize;
            return there ? path : string.Empty;
        }

        private byte[] ConsoleID()
        {
            if (setting("ilink_id_override_enabled") == "1")
            {
                string text = setting("ilink_id_override").Replace("-", "").Replace(" ", "");
                if (text.Length == 16 && ulong.TryParse(text, System.Globalization.NumberStyles.AllowHexSpecifier, null, out _)) return Convert.FromHexString(text);
            }
            string bios = Program.AbsolutePath(setting("bios_file"));
            if (!File.Exists(bios)) throw new FileNotFoundException("Choose a BIOS file in the console settings first.");
            return Cdvd.ReadILinkID(bios);
        }

        public List<NetworkConfiguration>? Read(int slot, out string problem)
        {
            problem = string.Empty;
            try
            {
                string card = CardOf(slot);
                if (card.Length == 0) return null;
                byte[] id = ConsoleID();
                List<NetworkConfiguration> found = new();
                foreach ((string file, string name) in NetCNF.List(card))
                {
                    NetworkConfiguration configuration = new() { File = file, Name = name };
                    found.Add(configuration);
                    NetCNF profile = new(id);
                    try { configuration.Readable = profile.LoadFromMC(card, file); }
                    catch (InvalidDataException) { configuration.Readable = false; }
                    if (!configuration.Readable) continue;
                    configuration.Automatic = profile.Dhcp;
                    configuration.DnsAutomatic = profile.DnsAutomatic;
                    if (!profile.Dhcp)
                    {
                        configuration.Address = Shown(profile.Ps2IP);
                        configuration.SubnetMask = Shown(profile.SubnetMask);
                        configuration.Gateway = Shown(profile.DefaultGateway);
                    }
                    if (profile.DnsAutomatic) continue;
                    configuration.Dns1 = Shown(profile.Dns);
                    configuration.Dns2 = Shown(profile.Dns2);
                }
                return found;
            }
            catch (InvalidDataException) { problem = $"The memory card in slot {slot + 1} is not formatted or is damaged."; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { problem = ex.Message; }
            return null;
        }

        private static string Shown(string address) => address == None ? string.Empty : address;
        private static string Stored(string address) => address.Length == 0 ? None : address;

        public string Save(int slot, NetworkConfiguration configuration) => Change(slot, card =>
        {
            NetCNF profile = new(ConsoleID());
            if (configuration.File.Length == 0) profile.Create(card);
            else if (!profile.LoadFromMC(card, configuration.File)) throw new IOException("The configuration is no longer on the memory card.");

            if (configuration.Name != profile.ProfileName) profile.SetProfileName(configuration.Name);
            if (configuration.Automatic)
            {
                if (!profile.Dhcp) profile.SetDHCP(true);
            }
            else
            {
                bool all = profile.Dhcp;
                if (all || configuration.Address != Shown(profile.Ps2IP)) profile.SetIP(Stored(configuration.Address));
                if (all || configuration.SubnetMask != Shown(profile.SubnetMask)) profile.SetSubnetMask(Stored(configuration.SubnetMask));
                if (all || configuration.Gateway != Shown(profile.DefaultGateway)) profile.SetGateway(Stored(configuration.Gateway));
            }
            if (configuration.DnsAutomatic)
            {
                if (!profile.DnsAutomatic) profile.SetDNSAutomatic();
            }
            else if (profile.DnsAutomatic || configuration.Dns1 != Shown(profile.Dns) || configuration.Dns2 != Shown(profile.Dns2))
            {
                profile.SetDNS(Stored(configuration.Dns1));
                profile.SetDNS2(Stored(configuration.Dns2));
            }
            profile.Save();
        });

        public string Delete(int slot, NetworkConfiguration configuration) => Change(slot, card => NetCNF.Delete(card, configuration.File));

        private string Change(int slot, Action<string> change)
        {
            if (Program.InUse) return "Close the game before changing its memory cards.";
            try
            {
                string card = CardOf(slot);
                if (card.Length == 0) return $"There is no memory card in slot {slot + 1} anymore.";
                change(card);
                return string.Empty;
            }
            catch (InvalidDataException) { return "The network configurations on this memory card are damaged. Nothing was changed."; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException) { return ex.Message; }
            finally { Program.CardEdited(slot); }
        }
    }
}
