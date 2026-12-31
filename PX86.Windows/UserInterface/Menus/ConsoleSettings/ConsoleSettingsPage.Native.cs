using System.Runtime.InteropServices;
using System.Text;

namespace PX86.Menus.ConsoleSettings
{
    public abstract partial class SettingsPage
    {
        private static string NativeKeyName(int virtualKey)
        {
            uint scanCode = MapVirtualKey((uint)virtualKey, 0);
            if (scanCode != 0)
            {
                StringBuilder name = new(64);
                if (GetKeyNameText((int)(scanCode << 16), name, name.Capacity) > 0)
                    return name.ToString();
            }
            return "Key 0x" + virtualKey.ToString("X2");
        }

        [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
        private static extern uint MapVirtualKey(uint code, uint mapType);

        [DllImport("user32.dll", EntryPoint = "GetKeyNameTextW", CharSet = CharSet.Unicode)]
        private static extern int GetKeyNameText(int keyData, StringBuilder name, int capacity);
    }
}
