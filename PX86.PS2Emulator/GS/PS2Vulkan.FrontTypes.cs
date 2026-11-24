namespace PX86.PS2Emulator.GS
{
    // The types and helpers shared by the per-register GS paths and the native front end
    // (PS2Vulkan.PackedFront*.cs), kept apart from PS2Vulkan.cs so the front-end kernels
    // build on their own (tools/GsFrontDiff).
    internal partial class PS2Vulkan
    {
        // Single GS primitive stream shared by generic GIF writes and the Vulkan PACKED
        // fast path. Head/tail/next progression is owned here; ADC/XYZ3 suppresses the
        // completed primitive but never forks a second carry/history implementation.
        internal struct PrimitivePacket
        {
            public uint Type;
            public GSVertex A, B, C;
            public bool Complete;
            public bool Emit;
            public bool StripOdd;
            public bool First;
        }

        internal struct PrimitiveStream
        {
            internal GSVertex head;
            internal GSVertex tail;
            internal GSVertex next;
            internal uint type;
            internal int count;
            internal uint stripParity;
            internal uint fanPrimitiveCount;
            // Vulkan keeps an indexed carry for strips/fans and sends A/B only on a restart:
            // the renderer holds the strip's two trailing vertices itself. Anything that
            // advances the FIFO without queueing an indexed strip/fan primitive -- a GS
            // ADC/XYZ3 skip, a primitive that was not drawn, or Push, which submits strips as
            // plain triangles -- leaves that window behind, so the next queued primitive must
            // restart it from the authoritative A/B/C vertices.
            internal bool restartHostIndexedCarry;

            public int Count => count;
            public uint Type => type;
            public GSVertex PendingHead => head;
            public GSVertex PendingTail => tail;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public void Reset(uint primitiveType)
            {
                type = primitiveType;
                count = 0;
                stripParity = 0;
                fanPrimitiveCount = 0;
                restartHostIndexedCarry = false;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public void SetType(uint primitiveType)
            {
                if (type != primitiveType)
                    Reset(primitiveType);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public PrimitivePacket Push(in GSVertex vertex, bool kick, bool explicitSkip)
            {
                PrimitivePacket packet = new PrimitivePacket { Type = type };
                switch (type)
                {
                    case 0: // point
                        packet.A = vertex;
                        packet.Complete = true;
                        packet.Emit = kick && !explicitSkip;
                        count = 0;
                        return packet;

                    case 1: // line list
                        if (count == 0)
                        {
                            head = vertex;
                            count = 1;
                            return packet;
                        }
                        packet.A = head;
                        packet.B = vertex;
                        packet.Complete = true;
                        packet.Emit = kick && !explicitSkip;
                        count = 0;
                        return packet;

                    case 2: // line strip
                        if (count == 0)
                        {
                            head = vertex;
                            count = 1;
                            return packet;
                        }
                        packet.A = head;
                        packet.B = vertex;
                        packet.Complete = true;
                        packet.Emit = kick && !explicitSkip;
                        head = vertex;
                        count = 1;
                        return packet;

                    case 3: // triangle list
                        if (count == 0)
                        {
                            head = vertex;
                            count = 1;
                            return packet;
                        }
                        if (count == 1)
                        {
                            tail = vertex;
                            count = 2;
                            return packet;
                        }
                        packet.A = head;
                        packet.B = tail;
                        packet.C = vertex;
                        packet.Complete = true;
                        packet.Emit = kick && !explicitSkip;
                        count = 0;
                        return packet;

                    case 4: // triangle strip
                        if (count == 0)
                        {
                            head = vertex;
                            count = 1;
                            return packet;
                        }
                        if (count == 1)
                        {
                            tail = vertex;
                            count = 2;
                            return packet;
                        }
                        next = vertex;
                        packet.A = head;
                        packet.B = tail;
                        packet.C = next;
                        packet.Complete = true;
                        packet.Emit = kick && !explicitSkip;
                        packet.StripOdd = (stripParity & 1u) != 0u;
                        packet.First = stripParity == 0u || restartHostIndexedCarry;
                        stripParity++;
                        head = tail;
                        tail = next;
                        count = 2;
                        restartHostIndexedCarry = true;
                        return packet;

                    case 5: // triangle fan
                        if (count == 0)
                        {
                            head = vertex; // permanent center
                            count = 1;
                            return packet;
                        }
                        if (count == 1)
                        {
                            tail = vertex;
                            count = 2;
                            return packet;
                        }
                        next = vertex;
                        packet.A = head;
                        packet.B = tail;
                        packet.C = next;
                        packet.Complete = true;
                        packet.Emit = kick && !explicitSkip;
                        packet.First = fanPrimitiveCount == 0u || restartHostIndexedCarry;
                        fanPrimitiveCount++;
                        tail = next;
                        count = 2;
                        restartHostIndexedCarry = true;
                        return packet;

                    case 6: // sprite
                        if (count == 0)
                        {
                            head = vertex;
                            count = 1;
                            return packet;
                        }
                        packet.A = head;
                        packet.B = vertex;
                        packet.Complete = true;
                        packet.Emit = kick && !explicitSkip;
                        count = 0;
                        return packet;

                    default:
                        count = 0;
                        return packet;
                }
            }
        }

        // Vulkan draw-state cache flags (see the draw-state cache in PS2Vulkan.cs). They live
        // in native memory: the native GS front end decides from them whether a primitive
        // needs the target bound or the state applied at all.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        internal struct DrawCacheFlags
        {
            public bool DrawTargetDirty;
            public bool TexturedConfigDirty;
            public bool UntexturedConfigDirty;
            public bool HasAppliedConfig;
            public bool LastConfigWasUntextured;
            public byte Reserved0, Reserved1, Reserved2;
            public ulong SeenRenderTargetEpoch;
        }

        // One queued primitive of a VkPrimitiveBatch (see PS2Vulkan.cs).
        // A strip or fan continuation writes only C, Kind, Odd and First: they lead, one
        // contiguous 52 bytes, the three flags (and the pad after them) a single dword the
        // lean strip loop stores at once. A/B (a first triangle, the other kinds) follow.
        internal struct VkPendingPrim
        {
            public GSVertex C;
            public byte Kind; // 0=point,1=line,2=triangle,3=sprite,4=indexedStrip,5=indexedFan
            public bool Odd, First;
            public GSVertex A, B;
        }

        // The TEX0 fields a CLUT load request is decided on (PSM, CBP, CPSM, CSM, CSA, CLD):
        // two requests equal under it are the same request to the worker's QueueClutLoad.
        internal const ulong ClutRequestMask = 0xFFFFFFE003F00000UL;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static bool VkTex0RequestsClutLoad(ulong tex0)
        {
            uint psm = (uint)((tex0 >> 20) & 0x3FUL);
            bool indexed =
                psm == 0x13u || psm == 0x14u ||
                psm == 0x1Bu || psm == 0x24u ||
                psm == 0x2Cu;
            if (!indexed)
                return false;

            uint cld = (uint)((tex0 >> 61) & 0x7UL);
            return cld != 0u && cld != 6u && cld != 7u;
        }

        private static uint SanitizePackedQ(uint q)
        {
            if (q == 0)
                return 0x00800000u; 

            float f = BitConverter.UInt32BitsToSingle(q);
            return float.IsNaN(f) ? 0x7F7FFFFFu : q;
        }
    }
}
