namespace PX86.NDSEmulator.HLE.NoBios
{
    internal static partial class BIOS
    {
        // Data starts with a word: the type in its low byte, the unpacked size above. The "_8"
        // services read and write memory themselves. The others read through the caller's functions
        // (R3: open, close, get byte, get halfword, get word) and store halfwords or words only,
        // for memory that takes no bytes. A run is always finished, past the size if it says so.
        private const string Decompression = """
            ; R2: source bytes (halfword), source and destination unit widths (bytes), then the
            ; value added to each unit; its top bit adds it to zero units as well.
            bit_unpack:
                stmdb sp!, {r4-r11,lr}
                ldrh r4, [r2]
                ldrb r5, [r2, #2]
                ldrb r6, [r2, #3]
                ldr r7, [r2, #4]
                mov r8, r7, lsr #31
                bic r7, r7, #0x80000000
                mov r9, #0
                mov r10, #0
                rsb lr, r5, #8
                mov r2, #0xFF
                mov lr, r2, lsr lr             ; one source unit
            bit_unpack_byte:
                subs r4, r4, #1
                bmi bit_unpack_end
                ldrb r11, [r0], #1
                mov r12, #8
            bit_unpack_unit:
                ands r3, r11, lr
                cmpeq r8, #0
                addne r3, r3, r7
                orr r9, r9, r3, lsl r10
                mov r11, r11, lsr r5
                add r10, r10, r6
                cmp r10, #32
                strcs r9, [r1], #4
                movcs r9, #0
                movcs r10, #0
                subs r12, r12, r5
                bgt bit_unpack_unit
                b bit_unpack_byte
            bit_unpack_end:
                ldmia sp!, {r4-r11,lr}
                bx lr

            ; Eight items per flag byte, top bit first: a byte, or a copy of 3-18 earlier bytes.
            lz77_8:
                stmdb sp!, {r4-r7,lr}
                ldr r3, [r0], #4
                movs r3, r3, lsr #8
                beq lz77_8_end
            lz77_8_flags:
                ldrb r4, [r0], #1
                mov r5, #8
            lz77_8_item:
                tst r4, #0x80
                bne lz77_8_copy
                ldrb r6, [r0], #1
                strb r6, [r1], #1
                subs r3, r3, #1
                beq lz77_8_end
                b lz77_8_next
            lz77_8_copy:
                ldrb r6, [r0], #1
                ldrb r7, [r0], #1
                orr r7, r7, r6, lsl #8
                bic r7, r7, #0xF000
                add r7, r7, #1
                sub r7, r1, r7
                mov r6, r6, lsr #4
                add r6, r6, #3
                sub r3, r3, r6
            lz77_8_byte:
                ldrb r12, [r7], #1
                strb r12, [r1], #1
                subs r6, r6, #1
                bne lz77_8_byte
                cmp r3, #0
                ble lz77_8_end
            lz77_8_next:
                mov r4, r4, lsl #1
                subs r5, r5, #1
                bne lz77_8_item
                b lz77_8_flags
            lz77_8_end:
                ldmia sp!, {r4-r7,lr}
                bx lr

            ; A run: the flag byte's top bit makes it one repeated byte (3-130) or literals (1-128).
            rle_8:
                stmdb sp!, {r4,lr}
                ldr r3, [r0], #4
                movs r3, r3, lsr #8
                beq rle_8_end
            rle_8_run:
                ldrb r4, [r0], #1
                ands r12, r4, #0x80
                and r4, r4, #0x7F
                addne r4, r4, #3
                addeq r4, r4, #1
                ldrbne r2, [r0], #1
                sub r3, r3, r4
            rle_8_byte:
                cmp r12, #0
                ldrbeq r2, [r0], #1
                strb r2, [r1], #1
                subs r4, r4, #1
                bne rle_8_byte
                cmp r3, #0
                bgt rle_8_run
            rle_8_end:
                ldmia sp!, {r4,lr}
                bx lr

            ; The streams: R4 source, R5 destination, R6 the functions, R7 bytes left, R11 the
            ; size. stream_open leaves negative results in R0 and N set.
            stream_open:
                stmdb sp!, {r3,lr}
                mov r4, r0
                mov r5, r1
                mov r6, r3
                ldr r12, [r6]
                mov lr, pc
                bx r12
                add r4, r4, #4
                mov r7, r0, lsr #8
                mov r11, r7
                cmp r0, #0
                ldmia sp!, {r3,lr}
                bx lr

            stream_byte:
                stmdb sp!, {r3,lr}
                mov r0, r4
                add r4, r4, #1
                ldr r12, [r6, #8]
                mov lr, pc
                bx r12
                ldmia sp!, {r3,lr}
                bx lr

            ; Bytes pair up into halfwords; R10 holds the first of a pair.
            stream_put:
                tst r5, #1
                moveq r10, r0
                orrne r12, r10, r0, lsl #8
                strhne r12, [r5, -#1]
                add r5, r5, #1
                bx lr

            stream_close:
                ldr r12, [r6, #4]
                mov r0, r11
                cmp r12, #0
                beq stream_return
                mov r0, r4
                mov lr, pc
                bx r12
                cmp r0, #0
                movge r0, r11
            stream_return:
                ldmia sp!, {r3-r11,lr}
                bx lr

            lz77_16:
                stmdb sp!, {r3-r11,lr}
                bl stream_open
                bmi stream_return
                cmp r7, #0
                beq stream_close
            lz77_16_flags:
                bl stream_byte
                orr r8, r0, #0x01000000        ; a marker shifted out after eight items
            lz77_16_item:
                tst r8, #0x80
                bl stream_byte_keep
                bne lz77_16_copy
                bl stream_put
                subs r7, r7, #1
                beq stream_close
                b lz77_16_next
            lz77_16_copy:
                mov r9, r0
                bl stream_byte
                orr r3, r0, r9, lsl #8
                bic r3, r3, #0xF000
                add r3, r3, #1                 ; distance
                mov r9, r9, lsr #4
                add r9, r9, #3
                sub r7, r7, r9
            lz77_16_byte:
                sub r12, r5, r3
                tst r12, #1
                bic r12, r12, #1
                ldrh r0, [r12]
                movne r0, r0, lsr #8
                and r0, r0, #0xFF
                bl stream_put
                subs r9, r9, #1
                bne lz77_16_byte
                cmp r7, #0
                ble stream_close
            lz77_16_next:
                mov r8, r8, lsl #1
                bic r8, r8, #0x00000100
                mov r0, r8, lsr #24
                cmp r0, #0
                bne lz77_16_item
                b lz77_16_flags

            ; stream_byte with the flags kept.
            stream_byte_keep:
                stmdb sp!, {r3,lr}
                mrs r3, cpsr
                bl stream_byte
                msr cpsr_8, r3
                ldmia sp!, {r3,lr}
                bx lr

            rle_16:
                stmdb sp!, {r3-r11,lr}
                bl stream_open
                bmi stream_return
                cmp r7, #0
                beq stream_close
            rle_16_run:
                bl stream_byte
                ands r8, r0, #0x80
                and r9, r0, #0x7F
                addeq r9, r9, #1
                addne r9, r9, #3
                blne stream_byte
                mov r3, r0
                sub r7, r7, r9
            rle_16_byte:
                cmp r8, #0
                movne r0, r3
                bleq stream_byte
                bl stream_put
                subs r9, r9, #1
                bne rle_16_byte
                cmp r7, #0
                bgt rle_16_run
                b stream_close

            ; The tree comes first, its size in halfwords less one before it, and is kept at R2. A
            ; node: the distance to its pair of children in bits 0-5; bit 7 (6): the child for a
            ; 0 (1) bit is data. The bits come in words, top bit first.
            huffman:
                stmdb sp!, {r3-r11,lr}
                mov r10, r2
                bl stream_open
                bmi stream_return
                and r8, r0, #15                ; bits in a unit
                cmp r7, #0
                beq stream_close
                bl stream_byte
                strb r0, [r10]
                mov r9, r0, lsl #1
                add r9, r9, #1
                mov r3, r10
            huffman_tree:
                bl stream_byte
                strb r0, [r3, #1]!
                subs r9, r9, #1
                bne huffman_tree
                add r10, r10, #1               ; the root
                mov r9, r10
                mov r3, #0                     ; units so far, and their bits above the stack word
                stmdb sp!, {r11}
                mov r11, #0
            huffman_word:
                stmdb sp!, {r3}
                mov r0, r4
                add r4, r4, #4
                ldr r12, [r6, #16]
                mov lr, pc
                bx r12
                ldmia sp!, {r3}
                mov r2, r0
                mov r1, #32
            huffman_bit:
                ldrb r0, [r9]
                and r12, r0, #0x3F
                bic r9, r9, #1
                add r9, r9, r12, lsl #1
                add r9, r9, #2
                movs r2, r2, lsl #1
                addcs r9, r9, #1
                movcs r0, r0, lsl #1
                tst r0, #0x80
                beq huffman_next
                ldrb r0, [r9]
                orr r3, r3, r0, lsl r11
                mov r9, r10
                add r11, r11, r8
                cmp r11, #32
                bcc huffman_next
                str r3, [r5], #4
                mov r3, #0
                mov r11, #0
                subs r7, r7, #4
                ble huffman_end
            huffman_next:
                subs r1, r1, #1
                bne huffman_bit
                b huffman_word
            huffman_end:
                ldmia sp!, {r11}
                b stream_close
            """;
    }
}
