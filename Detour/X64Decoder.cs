namespace Eco.LagDiagnostics.Detour
{
    using System;
    using System.Collections.Generic;
    using System.Runtime.InteropServices;

    /// <summary>Info about a RIP-relative displacement that needs relocation when copying to a trampoline.</summary>
    record struct Relocation(int InstrOffset, int InstrLength, int DispOffset);

    /// <summary>Result of scanning a patch region: total bytes consumed and any relocations needed.</summary>
    record struct PatchResult(int TotalBytes, Relocation[] Relocations);

    /// <summary>Minimal x64 instruction length decoder with RIP-relative relocation support.
    /// Handles instructions commonly found in .NET JIT method prologues so we can copy them
    /// to a trampoline and adjust RIP-relative displacements for the new address.</summary>
    static class X64Decoder
    {
        /// <summary>Scans instructions from <paramref name="code"/> until at least <paramref name="minBytes"/>
        /// have been consumed on a clean instruction boundary. RIP-relative instructions (ModR/M [RIP+disp32],
        /// CALL/JMP rel32, Jcc rel32) are tracked for relocation. Returns null if the region contains
        /// unrecognized opcodes or short relative branches that would need instruction widening.</summary>
        public static PatchResult? FindPatchBoundary(IntPtr code, int minBytes)
        {
            var relocations = new List<Relocation>();
            int offset = 0;
            while (offset < minBytes)
            {
                int len = DecodeInstruction(code, offset, out bool ripRelative, out int dispOffset);
                if (len <= 0) return null;
                if (ripRelative)
                {
                    if (dispOffset < 0) return null; // short branch needing widening — not supported
                    relocations.Add(new Relocation(offset, len, dispOffset));
                }
                offset += len;
            }
            return new PatchResult(offset, relocations.ToArray());
        }

        /// <summary>Reads <paramref name="count"/> bytes from <paramref name="code"/> as a hex string.</summary>
        public static string DumpHex(IntPtr code, int count)
        {
            var bytes = new byte[count];
            Marshal.Copy(code, bytes, 0, count);
            return BitConverter.ToString(bytes).Replace("-", " ");
        }

        /// <summary>Returns the length of the instruction at code+offset, or -1 if unknown.
        /// <paramref name="ripRelative"/>: true if the instruction uses RIP-relative addressing.
        /// <paramref name="dispOffset"/>: byte offset from instruction start to the 4-byte displacement
        /// that needs relocation, or -1 if the instruction is a short branch needing widening.</summary>
        static unsafe int DecodeInstruction(IntPtr code, int offset, out bool ripRelative, out int dispOffset)
        {
            ripRelative = false;
            dispOffset = -1;
            byte* ip = (byte*)code + offset;
            byte* start = ip;

            // --- Prefixes ---
            bool rexW = false, has66 = false, has67 = false;
            while (true)
            {
                var b = *ip;
                if (b >= 0x40 && b <= 0x4F)      { rexW = (b & 0x08) != 0; ip++; }
                else if (b == 0x66)               { has66 = true; ip++; }
                else if (b == 0x67)               { has67 = true; ip++; }
                else if (b == 0xF0 || b == 0xF2 || b == 0xF3) { ip++; }
                else if (b == 0x26 || b == 0x2E || b == 0x36 || b == 0x3E || b == 0x64 || b == 0x65) { ip++; }
                else break;
            }

            byte opcode = *ip++;
            bool twoByteOpcode = false;

            // --- 2-byte opcode escape ---
            if (opcode == 0x0F)
            {
                twoByteOpcode = true;
                opcode = *ip++;
            }

            // --- Decode opcode ---
            bool hasModRM = false;
            int immSize = 0;

            if (twoByteOpcode)
            {
                // Jcc rel32 — relocatable RIP-relative branch
                if (opcode >= 0x80 && opcode <= 0x8F)
                {
                    ripRelative = true;
                    dispOffset = (int)(ip - start);
                    return dispOffset + 4;
                }
                // SETcc, CMOVcc, MOVZX, MOVSX, BSF, BSR, IMUL, etc. — all have ModR/M
                hasModRM = true;
                if (opcode == 0xBA) immSize = 1;             // BT/BTS/BTR/BTC imm8
                else if (opcode == 0xA4 || opcode == 0xAC) immSize = 1; // SHLD/SHRD imm8
            }
            else
            {
                switch (opcode)
                {
                    // CALL rel32 — relocatable
                    case 0xE8:
                        ripRelative = true;
                        dispOffset = (int)(ip - start);
                        return dispOffset + 4;

                    // JMP rel32 — relocatable
                    case 0xE9:
                        ripRelative = true;
                        dispOffset = (int)(ip - start);
                        return dispOffset + 4;

                    // JMP rel8 / Jcc rel8 — need instruction widening, not supported
                    case 0xEB:
                    case >= 0x70 and <= 0x7F:
                        ripRelative = true;
                        return -1;

                    // Simple 1-byte instructions
                    case 0x90:                                                 // NOP
                    case 0xC3:                                                 // RET
                    case 0xCC:                                                 // INT3
                    case 0xC9:                                                 // LEAVE
                    case 0xCB:                                                 // RETF
                    case 0xF4:                                                 // HLT
                        return (int)(ip - start);

                    // PUSH/POP register (50-5F)
                    case >= 0x50 and <= 0x5F:
                        return (int)(ip - start);

                    // XCHG EAX, reg (91-97)
                    case >= 0x91 and <= 0x97:
                        return (int)(ip - start);

                    // MOV reg, imm8 (B0-B7)
                    case >= 0xB0 and <= 0xB7:
                        return (int)(ip - start) + 1;

                    // MOV reg, imm32/64 (B8-BF) — 4 bytes normally, 8 bytes with REX.W
                    case >= 0xB8 and <= 0xBF:
                        return (int)(ip - start) + (rexW ? 8 : 4);

                    // RET imm16
                    case 0xC2: return (int)(ip - start) + 2;

                    // ADD/OR/ADC/SBB/AND/SUB/XOR/CMP AL, imm8
                    case 0x04: case 0x0C: case 0x14: case 0x1C:
                    case 0x24: case 0x2C: case 0x34: case 0x3C:
                        return (int)(ip - start) + 1;

                    // ADD/OR/ADC/SBB/AND/SUB/XOR/CMP EAX, imm32
                    case 0x05: case 0x0D: case 0x15: case 0x1D:
                    case 0x25: case 0x2D: case 0x35: case 0x3D:
                        return (int)(ip - start) + (has66 ? 2 : 4);

                    // PUSH imm8 / PUSH imm32
                    case 0x6A: return (int)(ip - start) + 1;
                    case 0x68: return (int)(ip - start) + (has66 ? 2 : 4);

                    // TEST AL, imm8 / TEST EAX, imm32
                    case 0xA8: return (int)(ip - start) + 1;
                    case 0xA9: return (int)(ip - start) + (has66 ? 2 : 4);

                    // MOV moffs (A0-A3)
                    case 0xA0: case 0xA1: case 0xA2: case 0xA3:
                        return (int)(ip - start) + (has67 ? 4 : 8);

                    // Instructions with ModR/M byte
                    case >= 0x00 and <= 0x03: hasModRM = true; break;          // ADD
                    case >= 0x08 and <= 0x0B: hasModRM = true; break;          // OR
                    case >= 0x10 and <= 0x13: hasModRM = true; break;          // ADC
                    case >= 0x18 and <= 0x1B: hasModRM = true; break;          // SBB
                    case >= 0x20 and <= 0x23: hasModRM = true; break;          // AND
                    case >= 0x28 and <= 0x2B: hasModRM = true; break;          // SUB
                    case >= 0x30 and <= 0x33: hasModRM = true; break;          // XOR
                    case >= 0x38 and <= 0x3B: hasModRM = true; break;          // CMP
                    case 0x63: hasModRM = true; break;                         // MOVSXD
                    case 0x69: hasModRM = true; immSize = has66 ? 2 : 4; break; // IMUL r, r/m, imm32
                    case 0x6B: hasModRM = true; immSize = 1; break;            // IMUL r, r/m, imm8
                    case 0x80: hasModRM = true; immSize = 1; break;            // Grp1 r/m8, imm8
                    case 0x81: hasModRM = true; immSize = has66 ? 2 : 4; break;// Grp1 r/m, imm32
                    case 0x83: hasModRM = true; immSize = 1; break;            // Grp1 r/m, imm8
                    case 0x84: case 0x85: hasModRM = true; break;              // TEST
                    case 0x86: case 0x87: hasModRM = true; break;              // XCHG
                    case >= 0x88 and <= 0x8B: hasModRM = true; break;          // MOV
                    case 0x8D: hasModRM = true; break;                         // LEA
                    case 0x8F: hasModRM = true; break;                         // POP r/m
                    case 0xC0: case 0xC1: hasModRM = true; immSize = 1; break; // Shift Grp2 imm8
                    case 0xC6: hasModRM = true; immSize = 1; break;            // MOV r/m8, imm8
                    case 0xC7: hasModRM = true; immSize = has66 ? 2 : 4; break;// MOV r/m, imm32
                    case 0xD0: case 0xD1: case 0xD2: case 0xD3:               // Shift Grp2
                        hasModRM = true; break;
                    case 0xF6: hasModRM = true; break;                         // Grp3 (TEST/NOT/NEG/MUL/DIV)
                    case 0xF7: hasModRM = true; break;                         // Grp3
                    case 0xFE: hasModRM = true; break;                         // INC/DEC r/m8
                    case 0xFF: hasModRM = true; break;                         // Grp5 (INC/DEC/CALL/JMP/PUSH)

                    default: return -1; // Unknown opcode — bail out
                }
            }

            // --- Decode ModR/M ---
            if (hasModRM)
            {
                byte modrm = *ip++;
                int mod = (modrm >> 6) & 3;
                int rm  = modrm & 7;

                if (mod == 0 && rm == 5)
                {
                    // RIP-relative addressing: [RIP + disp32]. The 4-byte displacement
                    // starts right after the ModR/M byte and needs relocation.
                    ripRelative = true;
                    dispOffset = (int)(ip - start);
                    ip += 4; // skip disp32
                }
                else
                {
                    // SIB byte present when rm=100 and mod != 11
                    if (rm == 4 && mod != 3)
                    {
                        byte sib = *ip++;
                        int baseReg = sib & 7;
                        // SIB with mod=00 and base=101 means disp32 (no base register)
                        if (mod == 0 && baseReg == 5) ip += 4;
                    }

                    // Displacement
                    if (mod == 1) ip += 1;       // disp8
                    else if (mod == 2) ip += 4;  // disp32
                }
            }

            // --- Immediate ---
            ip += immSize;

            return (int)(ip - start);
        }
    }
}
