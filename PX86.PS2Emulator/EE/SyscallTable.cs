using PX86;
using System;
using System.Collections.Generic;
using System.Text;

namespace PX86.PS2Emulator.EE
{
    public partial class EE
    {
        // ------------------------------------------------------------
        // 0x00–0x0F : System / Reset / Interrupts
        // ------------------------------------------------------------
        public const int SYSCALL_RFU000_FULLRESET = 0x00;
        public const int SYSCALL_RESET_EE = 0x01;
        public const int SYSCALL_SET_GS_CRT = 0x02;
        public const int SYSCALL_RFU003 = 0x03;
        public const int SYSCALL_EXIT = 0x04;
        public const int SYSCALL_RESUME_INTR_DISPATCH = 0x05;
        public const int SYSCALL_LOADEXEC_PS2 = 0x06;
        public const int SYSCALL_EXEC_PS2 = 0x07;
        public const int SYSCALL_RESUME_T3_INTR_DISPATCH = 0x08;
        public const int SYSCALL_RFU009 = 0x09;
        public const int SYSCALL_ADD_SBUS_INTC_HANDLER = 0x0A;
        public const int SYSCALL_REMOVE_SBUS_INTC_HANDLER = 0x0B;
        public const int SYSCALL_INTERRUPT2IOP = 0x0C;
        public const int SYSCALL_SET_VTLB_REFILL_HANDLER = 0x0D;
        public const int SYSCALL_SET_VCOMMON_HANDLER = 0x0E;
        public const int SYSCALL_SET_VINTERRUPT_HANDLER = 0x0F;

        // ------------------------------------------------------------
        // 0x10–0x1F : INTC / DMAC / Alarms
        // ------------------------------------------------------------
        public const int SYSCALL_ADD_INTC_HANDLER = 0x10;
        public const int SYSCALL_REMOVE_INTC_HANDLER = 0x11;
        public const int SYSCALL_ADD_DMAC_HANDLER = 0x12;
        public const int SYSCALL_REMOVE_DMAC_HANDLER = 0x13;
        public const int SYSCALL_ENABLE_INTC = 0x14;
        public const int SYSCALL_DISABLE_INTC = 0x15;
        public const int SYSCALL_ENABLE_DMAC = 0x16;
        public const int SYSCALL_DISABLE_DMAC = 0x17;
        public const int SYSCALL_SET_ALARM = 0x18;
        public const int SYSCALL_RELEASE_ALARM = 0x19;

        // Negative interrupt-safe versions
        public const int SYSCALL_I_ENABLE_INTC = -0x1A;
        public const int SYSCALL_I_DISABLE_INTC = -0x1B;
        public const int SYSCALL_I_ENABLE_DMAC = -0x1C;
        public const int SYSCALL_I_DISABLE_DMAC = -0x1D;
        public const int SYSCALL_I_SET_ALARM = -0x1E;
        public const int SYSCALL_I_RELEASE_ALARM = -0x1F;

        // Extended alarm versions
        public const int SYSCALL_SET_ALARM_EX = 0xFC;
        public const int SYSCALL_RELEASE_ALARM_EX = 0xFE;
        public const int SYSCALL_I_SET_ALARM_EX = -0xFD;
        public const int SYSCALL_I_RELEASE_ALARM_EX = -0xFF;

        // ------------------------------------------------------------
        // 0x20–0x3F : Threads
        // ------------------------------------------------------------
        public const int SYSCALL_CREATE_THREAD = 0x20;
        public const int SYSCALL_DELETE_THREAD = 0x21;
        public const int SYSCALL_START_THREAD = 0x22;
        public const int SYSCALL_EXIT_THREAD = 0x23;
        public const int SYSCALL_EXIT_DELETE_THREAD = 0x24;
        public const int SYSCALL_TERMINATE_THREAD = 0x25;
        public const int SYSCALL_I_TERMINATE_THREAD = -0x26;
        public const int SYSCALL_DISABLE_DISPATCH_THREAD = 0x27;
        public const int SYSCALL_ENABLE_DISPATCH_THREAD = 0x28;
        public const int SYSCALL_CHANGE_THREAD_PRIORITY = 0x29;
        public const int SYSCALL_I_CHANGE_THREAD_PRIORITY = -0x2A;
        public const int SYSCALL_ROTATE_THREAD_READY_QUEUE = 0x2B;
        public const int SYSCALL_I_ROTATE_THREAD_READY_QUEUE = -0x2C;
        public const int SYSCALL_RELEASE_WAIT_THREAD = 0x2D;
        public const int SYSCALL_I_RELEASE_WAIT_THREAD = -0x2E;
        public const int SYSCALL_GET_THREAD_ID = 0x2F;
        public const int SYSCALL_I_GET_THREAD_ID = -0x2F;
        public const int SYSCALL_REFER_THREAD_STATUS = 0x30;
        public const int SYSCALL_I_REFER_THREAD_STATUS = -0x31;
        public const int SYSCALL_SLEEP_THREAD = 0x32;
        public const int SYSCALL_WAKEUP_THREAD = 0x33;
        public const int SYSCALL_I_WAKEUP_THREAD = -0x34;
        public const int SYSCALL_CANCEL_WAKEUP_THREAD = 0x35;
        public const int SYSCALL_I_CANCEL_WAKEUP_THREAD = -0x36;
        public const int SYSCALL_SUSPEND_THREAD = 0x37;
        public const int SYSCALL_I_SUSPEND_THREAD = -0x38;
        public const int SYSCALL_RESUME_THREAD = 0x39;
        public const int SYSCALL_I_RESUME_THREAD = -0x3A;
        public const int SYSCALL_JOIN_THREAD = 0x3B;
        public const int SYSCALL_RFU060 = 0x3C;
        public const int SYSCALL_RFU061 = 0x3D;
        public const int SYSCALL_END_OF_HEAP = 0x3E;
        public const int SYSCALL_RFU063 = 0x3F;

        // ------------------------------------------------------------
        // 0x40–0x4F : Semaphores + OSD Config
        // ------------------------------------------------------------
        public const int SYSCALL_CREATE_SEMA = 0x40;
        public const int SYSCALL_DELETE_SEMA = 0x41;
        public const int SYSCALL_SIGNAL_SEMA = 0x42;
        public const int SYSCALL_I_SIGNAL_SEMA = -0x43;
        public const int SYSCALL_WAIT_SEMA = 0x44;
        public const int SYSCALL_POLL_SEMA = 0x45;
        public const int SYSCALL_I_POLL_SEMA = -0x46;
        public const int SYSCALL_REFER_SEMA_STATUS = 0x47;
        public const int SYSCALL_I_REFER_SEMA_STATUS = -0x48;
        public const int SYSCALL_I_DELETE_SEMA = 0x49;
        public const int SYSCALL_SET_OSD_CONFIG_PARAM = 0x4A;
        public const int SYSCALL_GET_OSD_CONFIG_PARAM = 0x4B;
        public const int SYSCALL_GET_GS_H_PARAM = 0x4C;
        public const int SYSCALL_GET_GS_V_PARAM = 0x4D;
        public const int SYSCALL_SET_GS_H_PARAM = 0x4E;
        public const int SYSCALL_SET_GS_V_PARAM = 0x4F;

        // ------------------------------------------------------------
        // 0x50–0x5F : Event Flags + TLB
        // ------------------------------------------------------------
        public const int SYSCALL_CREATE_EVENT_FLAG = 0x50;
        public const int SYSCALL_DELETE_EVENT_FLAG = 0x51;
        public const int SYSCALL_SET_EVENT_FLAG = 0x52;
        public const int SYSCALL_I_SET_EVENT_FLAG = 0x53;
        public const int SYSCALL_CLEAR_EVENT_FLAG = 0x54;
        public const int SYSCALL_I_CLEAR_EVENT_FLAG = 0x55;
        public const int SYSCALL_WAIT_EVENT_FLAG = 0x56;
        public const int SYSCALL_POLL_EVENT_FLAG = 0x57;
        public const int SYSCALL_I_POLL_EVENT_FLAG = 0x58;
        public const int SYSCALL_REFER_EVENT_FLAG_STATUS = 0x59;
        public const int SYSCALL_I_REFER_EVENT_FLAG_STATUS = 0x5A;
        public const int SYSCALL_RFU091 = 0x5B;
        public const int SYSCALL_ENABLE_INTC_HANDLER = 0x5C;
        public const int SYSCALL_DISABLE_INTC_HANDLER = 0x5D;
        public const int SYSCALL_ENABLE_DMAC_HANDLER = 0x5E;
        public const int SYSCALL_DISABLE_DMAC_HANDLER = 0x5F;

        // ------------------------------------------------------------
        // 0x60–0x7F : Cache / COP0 / SIF / GS / Timers
        // ------------------------------------------------------------
        public const int SYSCALL_KSEG0 = 0x60;
        public const int SYSCALL_ENABLE_CACHE = 0x61;
        public const int SYSCALL_DISABLE_CACHE = 0x62;
        public const int SYSCALL_GET_COP0 = 0x63;
        public const int SYSCALL_FLUSH_CACHE = 0x64;
        public const int SYSCALL_CPU_CONFIG = 0x66;
        public const int SYSCALL_I_GET_COP0 = 0x67;
        public const int SYSCALL_I_FLUSH_CACHE = 0x68;
        public const int SYSCALL_I_CPU_CONFIG = 0x6A;
        public const int SYSCALL_SIF_STOP_DMA = 0x6B;
        public const int SYSCALL_SET_CPU_TIMER_HANDLER = 0x6C;
        public const int SYSCALL_SET_CPU_TIMER = 0x6D;
        public const int SYSCALL_FORCE_READ = 0x6E;
        public const int SYSCALL_FORCE_WRITE = 0x6F;
        public const int SYSCALL_GS_GET_IMR = 0x70;
        public const int SYSCALL_GS_PUT_IMR = 0x71;
        public const int SYSCALL_SET_PGIF_HANDLER = 0x72;
        public const int SYSCALL_SET_VSYNC_FLAG = 0x73;
        public const int SYSCALL_RFU116 = 0x74;
        public const int SYSCALL_PRINT = 0x75;
        public const int SYSCALL_SIF_DMA_STAT = 0x76;
        public const int SYSCALL_SIF_SET_DMA = 0x77;
        public const int SYSCALL_SIF_SET_DCHAIN = 0x78;
        public const int SYSCALL_SIF_SET_REG = 0x79;
        public const int SYSCALL_SIF_GET_REG = 0x7A;
        public const int SYSCALL_EXEC_OSD = 0x7B;
        public const int SYSCALL_DECI2_CALL = 0x7C;
        public const int SYSCALL_PS_MODE = 0x7D;
        public const int SYSCALL_MACHINE_TYPE = 0x7E;
        public const int SYSCALL_GET_MEMORY_SIZE = 0x7F;
    }
}
