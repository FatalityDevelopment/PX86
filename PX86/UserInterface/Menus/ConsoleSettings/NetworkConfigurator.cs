using System.Collections.Generic;

namespace PX86.Menus.ConsoleSettings
{
    // Addresses are empty where they are automatic or not set.
    public sealed record NetworkConfiguration
    {
        public string File = string.Empty; // Empty until it is on the card.
        public string Name = string.Empty;
        public bool Readable = true;
        public bool Automatic = true, DnsAutomatic = true;
        public string Address = string.Empty, SubnetMask = string.Empty, Gateway = string.Empty, Dns1 = string.Empty, Dns2 = string.Empty;
    }

    public interface INetworkConfigurator
    {
        // Null when there is no card in the slot, or with a problem when it cannot be used.
        List<NetworkConfiguration>? Read(int slot, out string problem);
        // Both return the problem, or nothing when it is done.
        string Save(int slot, NetworkConfiguration configuration);
        string Delete(int slot, NetworkConfiguration configuration);
    }
}
