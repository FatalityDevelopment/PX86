using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace PX86.Input
{
    public static partial class HostKeyboard
    {
        // Keys count only while one of this process's windows has the focus.
        public static bool HasFocus()
        {
            if (!OperatingSystem.IsWindows()) return false;
            IntPtr window = GetForegroundWindow();
            return window != IntPtr.Zero && GetWindowThreadProcessId(window, out uint process) != 0 && process == (uint)Environment.ProcessId;
        }

        public static bool IsDown(int virtualKey) => OperatingSystem.IsWindows() && (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);
    }

    public static partial class HostGamepads
    {
        // Enumeration

        // Lists the connected pads. This probes every XInput slot and WinMM joystick id,
        // so it is for settings screens, not for per-frame input.
        public static List<HostGamepad> Enumerate()
        {
            List<HostGamepad> devices = new();
            if (!OperatingSystem.IsWindows()) return devices;
            HashSet<uint> xinputIds = new();
            for (int slot = 0; slot < 4; slot++)
            {
                if (!XInput.Connected(slot)) continue;
                devices.Add(new HostGamepad(XInputPrefix + slot, $"Xbox Controller {slot + 1} (XInput)"));
                if (XInput.TryGetVendorProduct(slot, out ushort vendor, out ushort product))
                    xinputIds.Add((uint)vendor << 16 | product);
            }
            Dictionary<uint, int> instances = new();
            for (int id = 0; id < WinMM.MaxJoysticks; id++)
            {
                if (!WinMM.TryGetDevice(id, out ushort vendor, out ushort product, out string name)) continue;
                uint vidPid = (uint)vendor << 16 | product;
                int instance = instances.GetValueOrDefault(vidPid);
                instances[vidPid] = instance + 1;
                // XInput pads also appear as WinMM joysticks (with merged triggers). Skip that view.
                if (xinputIds.Contains(vidPid) || (xinputIds.Count > 0 && !XInput.HasVendorQuery && name.Contains("XBOX", StringComparison.OrdinalIgnoreCase)))
                    continue;
                // Windows calls every Sony pad "Wireless Controller".
                name = JoystickKind(vendor, product) switch
                {
                    HostDeviceKind.DualShock4 => "PS4 Controller",
                    HostDeviceKind.DualSense => "PS5 Controller",
                    _ => name
                };
                if (instance > 0) name += $" {instance + 1}";
                devices.Add(new HostGamepad($"{WinMMPrefix}{vendor:X4}:{product:X4}:{instance}", name));
            }
            return devices;
        }

        // Polling

        // A resolved device handle, kept by the caller so a poll does not re-enumerate.
        public sealed class Handle
        {
            public readonly string Id;
            public readonly HostDeviceKind Kind;
            private readonly int slot;
            private readonly ushort vendor, product;
            private readonly int instance;
            private int joystick = -1;
            private long retryAt;

            public Handle(string id)
            {
                Id = id;
                Kind = KindOf(id);
                if (Kind == HostDeviceKind.XInput)
                    slot = int.TryParse(id.AsSpan(XInputPrefix.Length), out int parsed) ? Math.Clamp(parsed, 0, 3) : 0;
                else if (Kind != HostDeviceKind.None)
                    (vendor, product, instance) = JoystickId(id);
            }

            public void Poll(HostPadState state)
            {
                if (!OperatingSystem.IsWindows()) { state.Clear(); return; }
                if (Kind == HostDeviceKind.XInput)
                {
                    XInput.Poll(slot, state);
                    return;
                }
                if (Kind == HostDeviceKind.None) { state.Clear(); return; }
                if (joystick >= 0 && PollJoystick(state)) return;
                // The joystick id of a device changes when pads are plugged in or removed.
                // Look it up again, at most twice a second while it is missing.
                state.Clear();
                long now = Environment.TickCount64;
                if (now < retryAt) return;
                retryAt = now + 500;
                joystick = WinMM.Find(vendor, product, instance);
                if (joystick >= 0) PollJoystick(state);
            }

            private bool PollJoystick(HostPadState state)
            {
                if (!WinMM.Poll(joystick, state)) return false;
                if (IsSony(Kind)) triggersSwapped = SonyTriggers(state, triggersSwapped);
                return true;
            }

            // R2 before L2, until a pull shows otherwise.
            private bool triggersSwapped = true;
        }

        // XInput
        private static unsafe class XInput
        {
            [StructLayout(LayoutKind.Sequential)]
            private struct State
            {
                public uint Packet;
                public ushort Buttons;
                public byte LeftTrigger, RightTrigger;
                public short LX, LY, RX, RY;
                // XInputGetStateEx writes one more DWORD than XInputGetState.
                public uint Reserved;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct CapabilitiesEx
            {
                public byte Type, SubType;
                public ushort Flags;
                public fixed byte Gamepad[12];
                public fixed byte Vibration[4];
                public ushort VendorId, ProductId, Revision;
                public uint Unknown;
            }

            // XInputGetStateEx (ordinal 100) is XInputGetState plus the Guide button (0x0400).
            private static readonly delegate* unmanaged[Stdcall]<uint, State*, uint> getState;
            private static readonly delegate* unmanaged[Stdcall]<uint, uint, uint, CapabilitiesEx*, uint> getCapabilitiesEx;

            static XInput()
            {
                if (!OperatingSystem.IsWindows()) return;
                foreach (string name in new[] { "xinput1_4.dll", "xinput1_3.dll", "xinput9_1_0.dll" })
                {
                    if (!NativeLibrary.TryLoad(name, out IntPtr library)) continue;
                    IntPtr stateEx = name == "xinput9_1_0.dll" ? IntPtr.Zero : GetProcAddress(library, (IntPtr)100);
                    if (stateEx != IntPtr.Zero)
                        getState = (delegate* unmanaged[Stdcall]<uint, State*, uint>)stateEx;
                    else if (NativeLibrary.TryGetExport(library, "XInputGetState", out IntPtr state))
                        getState = (delegate* unmanaged[Stdcall]<uint, State*, uint>)state;
                    // Ordinal 108 of xinput1_4 is XInputGetCapabilitiesEx, which reports USB ids.
                    if (name == "xinput1_4.dll")
                    {
                        IntPtr ex = GetProcAddress(library, (IntPtr)108);
                        if (ex != IntPtr.Zero) getCapabilitiesEx = (delegate* unmanaged[Stdcall]<uint, uint, uint, CapabilitiesEx*, uint>)ex;
                    }
                    if (getState != null) break;
                }
            }

            public static bool HasVendorQuery => getCapabilitiesEx != null;

            public static bool Connected(int slot)
            {
                if (getState == null) return false;
                State state;
                return getState((uint)slot, &state) == 0;
            }

            public static bool TryGetVendorProduct(int slot, out ushort vendor, out ushort product)
            {
                vendor = product = 0;
                if (getCapabilitiesEx == null) return false;
                CapabilitiesEx caps;
                if (getCapabilitiesEx(1, (uint)slot, 0, &caps) != 0) return false;
                vendor = caps.VendorId;
                product = caps.ProductId;
                return true;
            }

            public static void Poll(int slot, HostPadState pad)
            {
                State state;
                if (getState == null || getState((uint)slot, &state) != 0) { pad.Clear(); return; }
                ushort b = state.Buttons;
                pad.Connected = true;
                pad.Hat = (b & 0x0001) | (b & 0x0002) | (b & 0x0004) | (b & 0x0008);
                uint buttons = 0;
                if ((b & 0x1000) != 0) buttons |= 1u << 0;   // A
                if ((b & 0x2000) != 0) buttons |= 1u << 1;   // B
                if ((b & 0x4000) != 0) buttons |= 1u << 2;   // X
                if ((b & 0x8000) != 0) buttons |= 1u << 3;   // Y
                if ((b & 0x0100) != 0) buttons |= 1u << 4;   // LB
                if ((b & 0x0200) != 0) buttons |= 1u << 5;   // RB
                if ((b & 0x0020) != 0) buttons |= 1u << 6;   // Back
                if ((b & 0x0010) != 0) buttons |= 1u << 7;   // Start
                if ((b & 0x0040) != 0) buttons |= 1u << 8;   // LS click
                if ((b & 0x0080) != 0) buttons |= 1u << 9;   // RS click
                if ((b & 0x0400) != 0) buttons |= 1u << 10;  // Guide
                pad.Buttons = buttons;
                pad.Axes[0] = state.LX / 32767f;
                pad.Axes[1] = state.LY / 32767f;
                pad.Axes[2] = state.RX / 32767f;
                pad.Axes[3] = state.RY / 32767f;
                pad.Axes[4] = state.LeftTrigger / 255f;
                pad.Axes[5] = state.RightTrigger / 255f;
            }

            [DllImport("kernel32.dll")]
            private static extern IntPtr GetProcAddress(IntPtr module, IntPtr ordinal);
        }

        // WinMM joysticks
        private static unsafe class WinMM
        {
            public const int MaxJoysticks = 16;

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct JoyCaps
            {
                public ushort Mid, Pid;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
                public uint XMin, XMax, YMin, YMax, ZMin, ZMax;
                public uint NumButtons, PeriodMin, PeriodMax;
                public uint RMin, RMax, UMin, UMax, VMin, VMax;
                public uint Caps, MaxAxes, NumAxes, MaxButtons;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string RegKey;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string OemVxD;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct JoyInfoEx
            {
                public uint Size, Flags, X, Y, Z, R, U, V, Buttons, ButtonNumber, Pov, Reserved1, Reserved2;
            }

            // Axis ranges per joystick id, read with the device caps.
            private static readonly uint[][] ranges = new uint[MaxJoysticks][];
            private static readonly bool[] triggerAxes = new bool[MaxJoysticks];
            private const uint HasUAndV = 0x4 | 0x8;

            public static bool TryGetDevice(int id, out ushort vendor, out ushort product, out string name)
            {
                vendor = product = 0;
                name = string.Empty;
                JoyInfoEx info = new() { Size = (uint)sizeof(JoyInfoEx), Flags = 0xFF };
                if (joyGetPosEx((uint)id, ref info) != 0) return false;
                JoyCaps caps = default;
                if (joyGetDevCapsW((UIntPtr)id, ref caps, (uint)Marshal.SizeOf<JoyCaps>()) != 0) return false;
                vendor = caps.Mid;
                product = caps.Pid;
                ranges[id] = [caps.XMin, caps.XMax, caps.YMin, caps.YMax, caps.ZMin, caps.ZMax,
                    caps.RMin, caps.RMax, caps.UMin, caps.UMax, caps.VMin, caps.VMax];
                triggerAxes[id] = (caps.Caps & HasUAndV) == HasUAndV;
                name = OemName(vendor, product) ?? (string.IsNullOrWhiteSpace(caps.Name) ? "Game Controller" : caps.Name.Trim());
                return true;
            }

            public static int Find(ushort vendor, ushort product, int instance)
            {
                for (int id = 0; id < MaxJoysticks; id++)
                {
                    if (!TryGetDevice(id, out ushort v, out ushort p, out _) || v != vendor || p != product) continue;
                    if (instance-- == 0) return id;
                }
                return -1;
            }

            public static bool Poll(int id, HostPadState pad)
            {
                JoyInfoEx info = new() { Size = (uint)sizeof(JoyInfoEx), Flags = 0xFF };
                if (joyGetPosEx((uint)id, ref info) != 0) return false;
                if (ranges[id] == null && !TryGetDevice(id, out _, out _, out _)) return false;
                uint[] range = ranges[id];
                pad.Connected = true;
                pad.HasTriggerAxes = triggerAxes[id];
                pad.Buttons = info.Buttons;
                pad.Axes[0] = Normalize(info.X, range[0], range[1]);
                pad.Axes[1] = Normalize(info.Y, range[2], range[3]);
                pad.Axes[2] = Normalize(info.Z, range[4], range[5]);
                pad.Axes[3] = Normalize(info.R, range[6], range[7]);
                pad.Axes[4] = Normalize(info.U, range[8], range[9]);
                pad.Axes[5] = Normalize(info.V, range[10], range[11]);
                int hat = 0;
                if (info.Pov <= 36000)
                {
                    uint angle = info.Pov;
                    if (angle >= 31500 || angle <= 4500) hat |= 1;
                    if (angle >= 13500 && angle <= 22500) hat |= 2;
                    if (angle >= 22500 && angle <= 31500) hat |= 4;
                    if (angle >= 4500 && angle <= 13500) hat |= 8;
                }
                pad.Hat = hat;
                return true;
            }

            private static float Normalize(uint value, uint min, uint max)
            {
                if (max <= min) return 0f;
                return Math.Clamp((value - (float)min) * 2f / (max - min) - 1f, -1f, 1f);
            }

            // The product name Windows records for the pad's USB ids.
            private static string? OemName(ushort vendor, ushort product)
            {
                if (!OperatingSystem.IsWindows()) return null;
                string path = $@"System\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM\VID_{vendor:X4}&PID_{product:X4}";
                try
                {
                    foreach (Microsoft.Win32.RegistryKey root in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
                    {
                        using Microsoft.Win32.RegistryKey? key = root.OpenSubKey(path);
                        if (key?.GetValue("OEMName") is string name && name.Trim().Length > 0) return name.Trim();
                    }
                }
                catch (System.Security.SecurityException) { }
                catch (UnauthorizedAccessException) { }
                return null;
            }

            [DllImport("winmm.dll")]
            private static extern uint joyGetPosEx(uint id, ref JoyInfoEx info);

            [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
            private static extern uint joyGetDevCapsW(UIntPtr id, ref JoyCaps caps, uint size);
        }
    }
}
