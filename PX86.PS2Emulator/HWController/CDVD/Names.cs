using PX86;
using PX86.PS2Emulator.HWController.X86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Cdvd
    {
        public static string NCommandName(byte cmd) => GetNCommandName(cmd);
        public static string CdvdFsNFunctionName(uint fn) => GetCdvdFsNFunctionName(fn);
        public static string SCommandName(byte cmd) => GetSCommandName(cmd);

        private static string GetNCommandName(byte cmd)
        {
            return cmd switch
            {
                0x00 => "nop",
                0x01 => "reset/CdSync",
                0x02 => "standby",
                0x03 => "stop",
                0x04 => "pause",
                0x05 => "seek",
                0x06 => "read_cd",
                0x07 => "read_cdda",
                0x08 => "read_dvd",
                0x09 => "get_toc",
                0x0A => "N_CMD_A/unsupported",
                0x0B => "N_CMD_B/unsupported",
                0x0C => "read_key",
                0x0D => "reserved/unsupported",
                0x0E => "read_xcdda",
                0x0F => "chg_spdl_ctrl",
                _ => "unknown"
            };
        }


        // CDVDFSV RPC N-function IDs are not the same namespace as raw hardware NCMD IDs.
        // Keep this separate so RPC logs do not label RPC fn=0x0E as hardware N_CD_READ_XCDDA.
        private static string GetCdvdFsNFunctionName(uint fn)
        {
            return fn switch
            {
                0x00 => "nop/return",
                0x01 => "read",
                0x02 => "read_chain",
                0x03 => "seek",
                0x04 => "standby",
                0x05 => "stop",
                0x06 => "pause",
                0x07 => "break",
                0x08 => "read_cd",
                0x09 => "get_toc",
                0x0A => "init/status",
                0x0B => "read_key",
                0x0C => "get_error/status",
                0x0D => "get_type/status",
                0x0E => "status/disk_ready",
                0x0F => "chg_spdl_ctrl",
                _ => "unknown"
            };
        }

        private static string GetSCommandName(byte cmd)
        {
            return cmd switch
            {
                0x02 => "read_subq/CdReadSubQ",
                0x03 => "subcommand/mechacon",
                0x05 => "update_sticky/tray_state",
                0x06 => "tray_ctrl",
                0x08 => "read_clock/sceCdReadClock",
                0x09 => "write_clock/sceCdWriteClock",
                0x0A => "read_nvm/sceCdReadNVM",
                0x0B => "write_nvm/sceCdWriteNVM",
                0x0E => "disc_type/status",
                0x0F => "poweroff/sceCdPowerOff",
                0x12 => "read_ilink_id",
                0x13 => "write_ilink_id",
                0x14 => "ctrl_audio_digital_out",
                0x15 => "forbid_dvd",
                0x16 => "auto_adjust_ctrl",
                0x17 => "read_model_number",
                0x18 => "write_model_number",
                0x1A => "boot_certify",
                0x1B => "cancel_poweroff_ready",
                0x1C => "blue_led_ctrl",
                0x1E => "remote2_read",
                0x1F => "remote2_7",
                0x20 => "remote2_6",
                0x22 => "read_wakeup_time",
                0x24 => "rc_bypass_ctrl",
                0x26 => "remote2_7_get",
                0x27 => "get_ps1_boot_param",
                0x29 => "notice_game_start",
                0x31 => "set_medium_removal",
                0x32 => "get_medium_removal",
                0x36 => "read_region_params",
                0x37 => "read_mac",
                0x38 => "write_mac",
                0x3E => "write_region_params",
                0x40 => "open_config",
                0x41 => "read_config",
                0x42 => "write_config",
                0x43 => "close_config",
                0x80 => "mg_open_session",
                0x81 => "mg_open_session2",
                0x82 => "mg_auth_step",
                0x83 => "mg_auth_step",
                0x84 => "mg_challenge1",
                0x85 => "mg_challenge2",
                0x86 => "mg_auth_step",
                0x87 => "mg_auth_step",
                0x88 => "mg_finalize_auth",
                0x8D => "mg_write_data",
                0x8E => "mg_read_data",
                0x8F => "mg_finalize_auth",
                0x90 => "mg_write_header_start",
                0x91 => "mg_read_bit_length",
                0x92 => "mg_write_datain_length",
                0x93 => "mg_write_dataout_length",
                0x94 => "mg_read_kbit_lo",
                0x95 => "mg_read_kbit_hi",
                0x96 => "mg_read_kcon_lo",
                0x97 => "mg_read_kcon_hi",
                _ => "unknown"
            };
        }

        private static string GetRegisterName(uint offset)
        {
            switch (offset)
            {
                case 0x04: return "NCOMMAND";
                case 0x05: return "NREADY/NDATAIN";
                case 0x06: return "ERROR/HOWTO";
                case 0x07: return "BREAK";
                case 0x08: return "INTR_STAT";
                case 0x0A: return "STATUS";
                case 0x0B: return "STATUS_STICKY";
                case 0x0C: return "WHERE0/CRT_MIN";
                case 0x0D: return "WHERE1/CRT_SEC";
                case 0x0E: return "WHERE2/CRT_FRAME";
                case 0x0F: return "DISC_TYPE";
                case 0x16: return "SCOMMAND";
                case 0x17: return "SREADY/SDATAIN";
                case 0x18: return "SDATAOUT";
                default: return "REG";
            }
        }

    }
}
