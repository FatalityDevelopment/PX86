namespace PX86.NDSEmulator.HLE.NoBios
{
    // The replacement BIOS code. A service is entered in system mode with the caller's R0-R3 and
    // interrupt mask; it returns results in R0, R1 and R3 and keeps R4-R11. R2, R12 and LR are the
    // dispatcher's to restore.
    internal static partial class BIOS
    {
        private const string Vectors = """
            b exception        ; reset: nothing to restart here
            b exception        ; undefined instruction
            b swi_entry
            b exception        ; prefetch abort
            b exception        ; data abort
            b exception
            b irq_entry
            b exception        ; FIQ
            """;

        // The handler finds the interrupted R0-R3, R12 and LR on the IRQ stack; the systems'
        // thread switchers take them from there.
        private const string ARM9Interrupt = """
            irq_entry:
                stmdb sp!, {r0-r3,r12,lr}
                mrc p15, 0, r0, c9, c1, 0      ; DTCM base: the handler's address is in its last word
                mov r0, r0, lsr #12
                mov r0, r0, lsl #12
                add r0, r0, #0x4000
                mov lr, pc
                ldr pc, [r0, -#4]
                ldmia sp!, {r0-r3,r12,lr}
                subs pc, lr, #4
            exception:
                ldr r12, =0x027FFD9C           ; the debugger's handler, if there is one
                ldr r12, [r12]
                cmp r12, #0
                bxne r12
            stopped:
                b stopped
            .pool
            """;

        private const string ARM7Interrupt = """
            irq_entry:
                stmdb sp!, {r0-r3,r12,lr}
                mov r0, #0x04000000
                mov lr, pc
                ldr pc, [r0, -#4]
                ldmia sp!, {r0-r3,r12,lr}
                subs pc, lr, #4
            exception:
                ldr r12, =0x0380FFDC
                ldr r12, [r12]
                cmp r12, #0
                bxne r12
            stopped:
                b stopped
            .pool
            """;

        // Four words of supervisor stack: a thread's is small. The service runs on the caller's
        // stack with the caller's interrupt mask, so it can be interrupted and switched away from.
        private const string Dispatcher = """
            swi_entry:
                stmdb sp!, {r11,r12,lr}
                mrs r11, spsr
                stmdb sp!, {r11}
                ldrb r12, [lr, -#2]            ; the service number, in ARM and Thumb code alike
                and r11, r11, #0x80
                orr r11, r11, #0x1F
                msr cpsr_1, r11
                stmdb sp!, {r2,lr}
                cmp r12, #0x20
                movcs r12, #1
                ldr r11, =services
                ldr r12, [r11, r12, lsl #2]
                mov lr, pc
                bx r12
                ldmia sp!, {r2,lr}
                mov r12, #0x93
                msr cpsr_1, r12
                ldmia sp!, {r11}
                msr spsr_f, r11
                ldmia sp!, {r11,r12,lr}
                movs pc, lr
            .pool
            """;

        private const string ARM9Services = """
            soft_reset:
                mov r0, #0x04000000
                mov r1, #0
                str r1, [r0, #0x208]
                ldr r0, =0x00012078            ; caches and protection off, both TCMs on
                mcr p15, 0, r0, c1, c0, 0
                mrc p15, 0, r0, c9, c1, 0
                mov r0, r0, lsr #12
                mov r0, r0, lsl #12
                mov r2, #0x93
                msr cpsr_1, r2
                add sp, r0, #0x3FC0
                mov r2, #0x92
                msr cpsr_1, r2
                add sp, r0, #0x3F00
                add sp, sp, #0xA0
                mov r2, #0x1F
                msr cpsr_1, r2
                add sp, r0, #0x3E00
                add sp, sp, #0xC0
                add r0, r0, #0x3E00
                mov r2, #0x200
            clear_system:
                subs r2, r2, #4
                str r1, [r0, r2]
                bne clear_system
                ldr lr, =0x027FFE24
                ldr lr, [lr]
                mov r0, #0
                mov r3, #0
                mov r12, #0
                bx lr

            halt:
                mov r0, #0
                mcr p15, 0, r0, c7, c0, 4
                bx lr

            ; Interrupts are masked between looking at the flags and halting: a pending one still
            ; ends the halt, and is taken when the caller's mask returns.
            vblank_intr_wait:
                mov r0, #1
                mov r1, #1
            intr_wait:
                stmdb sp!, {r4,r5,lr}
                mrc p15, 0, r4, c9, c1, 0
                mov r4, r4, lsr #12
                mov r4, r4, lsl #12
                add r4, r4, #0x4000            ; the handler's flags: [r4, -#8]
                mrs r5, cpsr
                orr r3, r5, #0x80
                mov r12, #0x04000000
                mov r2, #1
                msr cpsr_1, r3
                str r2, [r12, #0x208]
                cmp r0, #0
                ldrne r2, [r4, -#8]
                bicne r2, r2, r1
                strne r2, [r4, -#8]
                mov r0, #0
            intr_wait_halt:                    ; this CPU always waits once, even for old flags
                mcr p15, 0, r0, c7, c0, 4
                msr cpsr_1, r5
                mov r0, r0
                msr cpsr_1, r3
                ldr r2, [r4, -#8]
                tst r2, r1
                beq intr_wait_halt
                bic r2, r2, r1
                str r2, [r4, -#8]
                msr cpsr_1, r5
                ldmia sp!, {r4,r5,lr}
                bx lr

            custom_post:
                mov r12, #0x04000000
                strb r0, [r12, #0x300]
                bx lr

            diff_8:
                ldr r12, [r0], #4
                mov r3, #0
                movs r12, r12, lsr #8
                bxeq lr
            diff_8_next:
                ldrb r2, [r0], #1
                add r3, r3, r2
                strb r3, [r1], #1
                subs r12, r12, #1
                bgt diff_8_next
                bx lr

            diff_16:
                ldr r12, [r0], #4
                mov r3, #0
                movs r12, r12, lsr #8
                bxeq lr
            diff_16_next:
                ldrh r2, [r0], #2
                add r3, r3, r2
                strh r3, [r1], #2
                subs r12, r12, #2
                bgt diff_16_next
                bx lr
            .pool
            """;

        private const string ARM7Services = """
            soft_reset:
                mov r0, #0x04000000
                mov r1, #0
                str r1, [r0, #0x208]
                ldr r0, =0x0380FE00
                mov r2, #0x93
                msr cpsr_1, r2
                add sp, r0, #0x1DC
                mov r2, #0x92
                msr cpsr_1, r2
                add sp, r0, #0x1B0
                mov r2, #0x1F
                msr cpsr_1, r2
                add sp, r0, #0x100
                mov r2, #0x200
            clear_system:
                subs r2, r2, #4
                str r1, [r0, r2]
                bne clear_system
                ldr lr, =0x027FFE34
                ldr lr, [lr]
                mov r0, #0
                mov r3, #0
                mov r12, #0
                bx lr

            sleep:
                mov r2, #0xC0
                b custom_halt
            halt:
                mov r2, #0x80
            custom_halt:
                mov r12, #0x04000000
                strb r2, [r12, #0x301]
                bx lr

            ; Interrupts are masked between looking at the flags and halting: a pending one still
            ; ends the halt, and is taken when the caller's mask returns.
            vblank_intr_wait:
                mov r0, #1
                mov r1, #1
            intr_wait:
                stmdb sp!, {r4,r5,r6,lr}
                mov r4, #0x04000000            ; the handler's flags: [r4, -#8]
                mov r6, #0x80
                mrs r5, cpsr
                orr r3, r5, #0x80
                mov r2, #1
                msr cpsr_1, r3
                str r2, [r4, #0x208]
                cmp r0, #0
                beq intr_wait_check
                ldr r2, [r4, -#8]
                bic r2, r2, r1
                str r2, [r4, -#8]
            intr_wait_halt:
                strb r6, [r4, #0x301]
                msr cpsr_1, r5
                mov r0, r0
                msr cpsr_1, r3
            intr_wait_check:
                ldr r2, [r4, -#8]
                tst r2, r1
                beq intr_wait_halt
                bic r2, r2, r1
                str r2, [r4, -#8]
                msr cpsr_1, r5
                ldmia sp!, {r4,r5,r6,lr}
                bx lr

            ; The bias walks to its level one step at a time, R1 loops apart.
            sound_bias:
                mov r12, #0x04000000
                add r12, r12, #0x500
                cmp r0, #0
                movne r0, #0x200
                ldrh r3, [r12, #4]
            sound_bias_step:
                cmp r3, r0
                bxeq lr
                addlt r3, r3, #1
                subgt r3, r3, #1
                strh r3, [r12, #4]
                mov r2, r1
            sound_bias_wait:
                subs r2, r2, #1
                bgt sound_bias_wait
                b sound_bias_step

            sine_table:
                ldr r1, =sine_data
                b halfword_table
            pitch_table:
                ldr r1, =pitch_data
            halfword_table:
                add r1, r1, r0, lsl #1
                ldrh r0, [r1]
                bx lr
            volume_table:
                ldr r1, =volume_data
                ldrb r0, [r1, r0]
                bx lr

            boot_procs:                        ; no cartridge boot procedures here
                mov r0, #0
                bx lr
            .pool
            """;

        private const string ARM9Copy = """
            cpu_set:
                mov r12, r2, lsl #11
                movs r12, r12, lsr #11
                bxeq lr
            """ + "\n" + CopyBody;

        // The ARM7 BIOS is not readable through its own copy services.
        private const string ARM7Copy = """
            cpu_set:
                mov r12, r2, lsl #11
                movs r12, r12, lsr #11
                bxeq lr
                cmp r0, #0x4000
                bxcc lr
            """ + "\n" + CopyBody;

        private const string CopyBody = """
                tst r2, #0x04000000
                beq cpu_set_half
            cpu_set_word:
                bic r0, r0, #3
                bic r1, r1, #3
                tst r2, #0x01000000
                bne cpu_set_word_fill
            cpu_set_word_copy:
                ldr r3, [r0], #4
                str r3, [r1], #4
                subs r12, r12, #1
                bne cpu_set_word_copy
                bx lr
            cpu_set_word_fill:
                ldr r3, [r0], #4
            cpu_set_word_store:
                str r3, [r1], #4
                subs r12, r12, #1
                bne cpu_set_word_store
                bx lr
            cpu_set_half:
                bic r0, r0, #1
                bic r1, r1, #1
                tst r2, #0x01000000
                bne cpu_set_half_fill
            cpu_set_half_copy:
                ldrh r3, [r0], #2
                strh r3, [r1], #2
                subs r12, r12, #1
                bne cpu_set_half_copy
                bx lr
            cpu_set_half_fill:
                ldrh r3, [r0], #2
            cpu_set_half_store:
                strh r3, [r1], #2
                subs r12, r12, #1
                bne cpu_set_half_store
                bx lr
            """;

        private const string CommonServices = """
            wait_by_loop:
                subs r0, r0, #1
                bgt wait_by_loop
                bx lr

            ; Eight words at a time while they last, then single words.
            cpu_fast_set:
                stmdb sp!, {r4-r10,lr}
                mov r12, r2, lsl #11
                movs r12, r12, lsr #11
                beq cpu_fast_end
                bic r0, r0, #3
                bic r1, r1, #3
                tst r2, #0x01000000
                bne cpu_fast_fill
            cpu_fast_copy:
                subs r12, r12, #8
                ldmcsia r0!, {r3-r10}
                stmcsia r1!, {r3-r10}
                bhi cpu_fast_copy
                beq cpu_fast_end
                add r12, r12, #8
            cpu_fast_copy_word:
                ldr r3, [r0], #4
                str r3, [r1], #4
                subs r12, r12, #1
                bne cpu_fast_copy_word
                b cpu_fast_end
            cpu_fast_fill:
                ldr r3, [r0]
                mov r4, r3
                mov r5, r3
                mov r6, r3
                mov r7, r3
                mov r8, r3
                mov r9, r3
                mov r10, r3
            cpu_fast_store:
                subs r12, r12, #8
                stmcsia r1!, {r3-r10}
                bhi cpu_fast_store
                beq cpu_fast_end
                add r12, r12, #8
            cpu_fast_store_word:
                str r3, [r1], #4
                subs r12, r12, #1
                bne cpu_fast_store_word
            cpu_fast_end:
                ldmia sp!, {r4-r10,lr}
                bx lr

            ; Long division on the magnitudes; the remainder takes the dividend's sign.
            div:
                stmdb sp!, {r4,lr}
                eor r12, r0, r1
                movs r4, r0
                rsbmi r0, r0, #0
                cmp r1, #0
                rsblt r1, r1, #0
                mov r2, #0
                mov r3, #0
                mov lr, #32
            div_bit:
                movs r0, r0, lsl #1
                adc r2, r2, r2
                cmp r2, r1
                subcs r2, r2, r1
                adc r3, r3, r3
                subs lr, lr, #1
                bne div_bit
                cmp r4, #0
                rsblt r2, r2, #0
                mov r1, r2
                cmp r12, #0
                mov r0, r3
                rsblt r0, r0, #0
                ldmia sp!, {r4,lr}
                bx lr

            sqrt:
                mov r3, #0
                mov r12, #0x40000000
            sqrt_bit:
                add r2, r3, r12
                cmp r0, r2
                mov r3, r3, lsr #1
                subcs r0, r0, r2
                addcs r3, r3, r12
                movs r12, r12, lsr #2
                bne sqrt_bit
                mov r0, r3
                bx lr

            ; R3 returns the last halfword read.
            crc16:
                stmdb sp!, {r4,r5,lr}
                ldr r12, =crc_table
                mov r3, #0
                movs r2, r2, lsr #1
                beq crc16_end
            crc16_half:
                ldrh r3, [r1], #2
                eor r0, r0, r3
                mov r5, #4
            crc16_nibble:
                and r4, r0, #15
                add r4, r12, r4, lsl #1
                ldrh r4, [r4]
                eor r0, r4, r0, lsr #4
                subs r5, r5, #1
                bne crc16_nibble
                subs r2, r2, #1
                bne crc16_half
            crc16_end:
                ldmia sp!, {r4,r5,lr}
                bx lr

            is_debugger:
                mov r0, #0
                bx lr
            .pool
            """;
    }
}
