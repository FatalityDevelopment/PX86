using PX86;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.HWController.Mpeg2;
using PX86.PS2Emulator.Memory;
using System;

namespace PX86.PS2Emulator.HWController
{
    public sealed partial class IPU
    {
        private void ExecuteCommand(uint command)
        {
            uint op = command >> 28;
            switch (op)
            {
                case 0x0: // BCLR
                {
                    uint bclrBp = command & 0x7Fu;
                    inputFifo.Reset();
                    bitReader.Reset();
                    bitReader.SeekToBit((int)bclrBp);
                    registers.SetBitPointer(bclrBp);
                    registers.SetBusy(false);
                    registers.SetError(false);
                    registers.SetStartCodeDetected(false); 
                    commandPending = false;
                    commandStalled = false;
                    decodeGatedOnOutput = false;
                    decoder.ResetEmit();
                    inputDataRequested = true;
                    Dmac.KickIpuTo();
                    break;
                }

                case 0x3: // VDEC - variable-length decode of one header/MB symbol
                    ExecuteVdec(command);
                    break;

                case 0x4: // FDEC - read raw bits straight from the bitstream
                    ExecuteFdec(command);
                    break;

                case 0x1: // IDEC
                case 0x2: // BDEC
                    if (!bdecFinishPending)
                    {
                        if (decoder.FbConsumed == false)
                            registers.SetTop(0);
                        if (op == 0x1) decoder.Idec(command);
                        else decoder.Bdec(command);
                        if (decoder.Stalled)
                        {
                            commandStalled = true;
                            Commit();
                            break;
                        }
                        if (op == 0x1 || (command & (1u << 27)) == 0)
                            registers.SetCodedBlockPattern((uint)decoder.LastCodedBlockPattern);
                        bdecFinishPending = true;
                    }
                    FinishDecodeCommand();
                    Commit();
                    break;

                case 0x7: // CSC - colour-convert raw YCbCr macroblocks to RGB
                    decoder.Csc(command);
                    if (decoder.Stalled) commandStalled = true;
                    Commit();
                    break;

                case 0x5: // SETIQ - load (intra/non-intra) inverse-quant matrix
                    LoadQuantMatrix(command);
                    break;

                case 0x6: // SETVQ - load VQ CLUT
                    // Hand the loaded CLUT to the decoder: PACK with OFM=0 quantizes each
                    // pixel against it. Only on a completed load -- a stalled SETVQ leaves
                    // the previous CLUT in force, same as hardware.
                    if (LoadTable(vq))
                        decoder.SetVqClut(vq);
                    break;

                case 0x9: // SETTH
                    decoder.SetThreshold(command);
                    registers.SetBusy(false);
                    break;

                case 0x8: // PACK - repack RGBA32 macroblocks to RGBA5551
                    decoder.Pack(command);
                    if (decoder.Stalled) commandStalled = true;
                    Commit();
                    break;

                default:
                    registers.SetError(true);
                    break;
            }
        }

        private void FinishDecodeCommand()
        {
            if (!decodeTopPending)
            {
                if (!bitReader.FinishBdecStartCodeScan(out bool scd, out bool ecd))
                {
                    registers.SetBusy(true);
                    commandStalled = true;
                    return;
                }
                registers.SetStartCodeDetected(scd);
                registers.SetError(registers.Error || ecd);
                decodeTopPending = true;
            }
            if (!bitReader.HasBits(32))
            {
                registers.SetBusy(true);
                commandStalled = true;
                return;
            }
            registers.SetTop(bitReader.PeekBits(32));
            registers.SetBitPointer(bitReader.BitPointer);
            registers.SetBusy(false);
            bdecFinishPending = decodeTopPending = false;
        }

        // VDEC (op 3): decode a single variable-length symbol from the bitstream. The
        // table is selected by the TBL field (bits 26-27) and, for macroblock_type, by
        // the picture coding type in CTRL. The decoded value is returned to the EE in
        // the low word of IPU_CMD.
        private void ExecuteVdec(uint command)
        {
            if (vdecTopPending)
            {
                FinishVdecTop();
                return;
            }
            int tbl = (int)((command >> 26) & 0x3u);
            int fb = (int)(command & 0x3Fu);

            // Like FDEC, VDEC stalls (BUSY) on FIFO underflow. Checkpoint the bitstream
            // cursor, advance past the FB bits the EE already consumed, decode one VLC
            // symbol, and if we ran off the end roll back and wait for the EE to feed more
            // data instead of returning a garbage zero-decoded symbol.
            if (!fbConsumed)
            {
                bitReader.SkipBitsUnchecked(fb);
                fbConsumed = true;
            }
            bitReader.Checkpoint();

            int result;

            switch (tbl)
            {
                case 0: // macroblock_address_increment — ONE symbol, sentinels for esc/stuff
                    if (!Mpeg2Tables.Decode(bitReader, Mpeg2Tables.MbAddrIncLut, out short mbaV, out int mbaLen))
                        result = 0;    // no VLC match (e.g. start code) -> DATA=0 -> ECD
                    else if (mbaV == Mpeg2Tables.MBA_ESCAPE)
                        result = 0xb0023;
                    else if (mbaV == Mpeg2Tables.MBA_STUFFING)
                        result = registers.Mpeg1 ? 0xb0022 : 0;
                    else
                        result = mbaV | (mbaLen << 16);
                    break;

                case 1: 
                    {
                        int pct = registers.PictureType;
                        if (pct == 4)
                        {
                            // D_TYPE (ISO 11172-2 6.3.17, MPEG1-only "intra, no residual"
                            // picture): not a VLC table lookup at all, just one flag bit.
                            // 0 is illegal at this position (no macroblock present) -> the
                            // same DATA==0/ECD error every other table reports; 1 means
                            // "intra", with a fixed 1-bit code length in the upper word.
                            result = bitReader.ReadBit() != 0 ? (Mpeg2Tables.MB_INTRA | (1 << 16)) : 0;
                            break;
                        }

                        Mpeg2Tables.VlcLut table = pct switch
                        {
                            2 => Mpeg2Tables.MbTypePLut,
                            3 => Mpeg2Tables.MbTypeBLut,
                            _ => Mpeg2Tables.MbTypeILut,
                        };

                        if (!Mpeg2Tables.Decode(bitReader, table, out short mtV, out int mtLen))
                            result = 0; // error -> ECD via DATA==0
                        else
                        {
                            const int McFrame = 0x80;
                            result = pct switch
                            {
                                2 => (mtV & Mpeg2Tables.MB_MOTION_FORWARD) != 0 ? (mtV | McFrame) : mtV,
                                3 => mtV | McFrame | (mtLen << 16),
                                _ => mtV,
                            };
                        }
                        break;
                    }

                case 2: // motion_code — signed delta low, len high (negatives sign-extend over the OR)
                    if (!Mpeg2Tables.Decode(bitReader, Mpeg2Tables.MotionCodeLut, out short mcV, out int mcLen))
                        result = 0;
                    else
                    {
                        int reportedLen = mcV != 0 ? mcLen - 1 : mcLen;
                        result = mcV | (reportedLen << 16);
                    }
                    break;

                default: // 3: dmvector
                    if (!Mpeg2Tables.Decode(bitReader, Mpeg2Tables.DmVectorLut, out short dvV, out int dvLen))
                        result = 0;
                    else
                        result = dvV | (dvLen << 16);
                    break;
            }

            if (bitReader.Underflowed)
            {
                bitReader.RollbackForRetry();
                // An underflow is a stall, not a decode error. DecodeVlc may have flagged
                // Error (which clears Busy), so restore the pending-BUSY state explicitly.
                registers.SetError(false);
                registers.SetBusy(true);
                commandStalled = true; // pending until a FIFO feed resumes it
                return;
            }
            bitReader.AcceptCheckpoint();

            registers.SetError(result == 0);
            vdecPendingResult = (uint)result;
            registers.SetCommandResult(vdecPendingResult);
            registers.SetBitPointer(bitReader.BitPointer);
            vdecTopPending = true;
            FinishVdecTop();
        }

        private void FinishVdecTop()
        {
            if (!bitReader.HasBits(32))
            {
                registers.SetBusy(true);
                commandStalled = true;
                return;
            }
            registers.SetTop(bitReader.PeekBits(32));
            registers.SetBusy(false);
            vdecTopPending = false;
        }

        private void ExecuteFdec(uint command)
        {
            int fb = (int)(command & 0x3Fu);
            if (!fbConsumed)
            {
                bitReader.SkipBitsUnchecked(fb);
                fbConsumed = true;
            }
            bitReader.Checkpoint();
            uint data = bitReader.PeekBits(32);   // 32-bit window, not consumed
            if (bitReader.Underflowed)
            {
                bitReader.RollbackForRetry();
                commandStalled = true; // pending until a FIFO feed resumes it (BUSY stays set)
                return;
            }
            bitReader.AcceptCheckpoint();
            registers.SetCommandResult(data);
            registers.SetBitPointer(bitReader.BitPointer);
            registers.SetTop(data);
            registers.SetBusy(false);
        }

        // SETIQ: load a 64-byte inverse-quant matrix (zig-zag order) from the bitstream
        // into the intra or non-intra weight matrix (selected by IQM, command bit 27).
        private void LoadQuantMatrix(uint command)
        {
            // SETIQ carries an FB skip in its low 6 bits exactly like the decode commands do,
            // and hardware honours it before reading the matrix. Missing that skipped the
            // 64-byte matrix in bit-misaligned, poisoning the dequant weights for every block
            // decoded afterwards -- a corruption that survives long after the SETIQ itself.
            //
            // The read is also all-or-nothing: 64 bytes is more than the 8-qword input FIFO
            // holds, so it can genuinely run dry mid-matrix. Checkpoint/rollback and stall the
            // same way every other command here does, instead of silently baking in whatever
            // zeros an underflowed read returned.
            int fb = (int)(command & 0x3Fu);
            if (!fbConsumed)
            {
                bitReader.SkipBitsUnchecked(fb);
                fbConsumed = true;
            }
            bitReader.Checkpoint();

            for (int i = 0; i < 64; i++)
                quantMatrix[i] = (byte)bitReader.ReadBits(8);

            if (bitReader.Underflowed)
            {
                bitReader.RollbackForRetry();
                registers.SetError(false);
                registers.SetBusy(true);
                commandStalled = true;
                return;
            }
            bitReader.AcceptCheckpoint();

            bool nonIntra = (command & (1u << 27)) != 0;
            if (nonIntra)
                decoder.SetNonIntraMatrixScan(quantMatrix);
            else
                decoder.SetIntraMatrixScan(quantMatrix);

            registers.SetBitPointer(bitReader.BitPointer);
            registers.SetTop(bitReader.PeekBits(32));
            registers.SetBusy(false);
        }

        private bool LoadTable(Span<uint> table)
        {
            // SETVQ's CLUT is 16 entries of PACKED RGB16 (5:5:5:1) -- 16 bits each, 32 bytes
            // total, which is all the bitstream hardware consumes for this command. Reading
            // 32 bits per entry pulled twice that, swallowing 32 bytes of whatever followed
            // the CLUT and leaving the bit pointer half a command too far along. It went
            // unnoticed while the over-read silently returned underflow zeros; once SETVQ
            // started stalling on a short read instead, the extra 32 bytes it demanded never
            // arrived and the command parked BUSY forever on the BIOS init path.
            //
            // No FB skip here (unlike SETIQ) -- hardware advances the bit pointer only for the
            // decode commands and SETIQ.
            bitReader.Checkpoint();
            for (int i = 0; i < table.Length; i++)
                table[i] = bitReader.ReadBits(16);

            if (bitReader.Underflowed)
            {
                bitReader.RollbackForRetry();
                registers.SetError(false);
                registers.SetBusy(true);
                commandStalled = true;
                return false;
            }
            bitReader.AcceptCheckpoint();

            registers.SetBitPointer(bitReader.BitPointer);
            registers.SetTop(bitReader.PeekBits(32));
            registers.SetBusy(false);
            return true;
        }

    }
}
