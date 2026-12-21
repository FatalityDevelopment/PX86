using PX86;
using System;
using System.Reflection;
using System.Text;
using System.IO;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.HWController
{
    public unsafe partial class HWController
    {
        private const int StateMemoryCount = 9;
        private static Span<byte> StateMemory(int index) => index switch
        {
            0 => System.Runtime.InteropServices.MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan()),
            1 => System.Runtime.InteropServices.MemoryMarshal.AsBytes(RAM.IOP_HW_REGS.AsSpan()),
            2 => System.Runtime.InteropServices.MemoryMarshal.AsBytes(RAM.GS_REGS.AsSpan()),
            3 => System.Runtime.InteropServices.MemoryMarshal.AsBytes(RAM.CONFIG_REGS.AsSpan()),
            4 => RAM.Bytes(RAM.KSEG3, RAM.SIZE_KSEG3),
            5 => RAM.Bytes(RAM._0BC1, RAM.SIZE_0BC1),
            6 => RAM.Bytes(RAM.PS1_EXPANSION, RAM.SIZE_PS1_EXPANSION),
            7 => System.Runtime.InteropServices.MemoryMarshal.AsBytes(RAM.IOP_SIF.AsSpan()),
            _ => RAM.Bytes(RAM.DEV9, RAM.SIZE_DEV9)
        };

        public byte[] DumpState()
        {
            HardwareEventScheduler scheduler = events;
            if (scheduler == null)
                scheduler = new HardwareEventScheduler();

            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(iopRemainderCycles);
            CycleClock.WriteState(writer);
            for (int i = 0; i < StateMemoryCount; i++)
                writer.Write(StateMemory(i));
            writer.Write(sio != null);
            sio?.WriteState(writer);
            writer.Write(dram != null);
            dram?.WriteState(writer);
            byte[] schedulerState = scheduler.DumpState(this);
            writer.Write(schedulerState.Length);
            writer.Write(schedulerState);
            return stream.ToArray();
        }

        public void LoadState(byte[] stateData)
        {
            if (events == null)
                events = new HardwareEventScheduler();

            using var stream = new MemoryStream(stateData, false);
            using var reader = new BinaryReader(stream);
            iopRemainderCycles = reader.ReadUInt32();
            CycleClock.ReadState(reader);
            for (int i = 0; i < StateMemoryCount; i++)
                stream.ReadExactly(StateMemory(i));
            if (reader.ReadBoolean()) sio.ReadState(reader);
            if (reader.ReadBoolean()) dram.ReadState(reader);
            events.LoadState(this, reader.ReadBytes(reader.ReadInt32()));
        }    }

    internal sealed partial class HardwareEventScheduler
    {
        private enum StateTarget : byte
        {
            Static = 0,
            HWController,
            Scheduler,
            Dmac,
            Sif,
            Spr,
            Sio,
            Sio2,
            Dev9,
            Intc,
            IopIntc,
            EeTimers,
            IopTimers,
            DmacIop,
            Cdvd,
            Spu2,
            Dram,
            Vif,
            Vif0,
            Vif1,
            Gif,
            Ipu,
            FileIo,
            Ee,
            Iop
        }

        private enum ObjectStateKind : byte
        {
            Null = 0,
            Boolean,
            Byte,
            Int32,
            UInt32,
            Int64,
            UInt64,
            String
        }

        internal byte[] DumpState(HWController owner)
        {
            int count = PendingCount;
            int size = 20;
            for (int i = 0; i < count; i++)
            {
                Event pending = GetPending(i);
                size += GetSerializedEventSize(owner, in pending);
            }

            byte[] data = new byte[size];
            int offset = 0;

            WriteUInt64(data, ref offset, Tick);
            WriteUInt64(data, ref offset, nextSequence);
            WriteInt32(data, ref offset, count);

            for (int i = 0; i < count; i++)
            {
                Event pending = GetPending(i);
                WriteEvent(owner, data, ref offset, in pending);
            }

            return data;
        }

        internal void LoadState(HWController owner, byte[] stateData)
        {
            int offset = 0;
            ulong savedTick = ReadUInt64(stateData, ref offset);
            ulong savedNextSequence = ReadUInt64(stateData, ref offset);
            int savedCount = ReadInt32(stateData, ref offset);

            if (savedCount < 0)
                throw new InvalidOperationException("Invalid hardware event count in save state.");

            Clear();
            Tick = savedTick;
            nextSequence = savedNextSequence;

            for (int i = 0; i < savedCount; i++)
            {
                Event loaded = ReadEvent(owner, stateData, ref offset);
                Insert(in loaded);
            }
        }

        private int GetSerializedEventSize(HWController owner, in Event item)
        {
            Delegate callback = GetEventDelegate(in item);
            StateTarget target = GetTarget(owner, callback);

            int size = 8 + 8 + 1 + 1;
            size += GetStringSize(callback.Method.Name);

            if (target == StateTarget.Static)
                size += GetStringSize(callback.Method.DeclaringType?.FullName ?? string.Empty);

            switch (item.Kind)
            {
                case CallbackKind.Action:
                    break;
                case CallbackKind.Int32:
                    size += 4;
                    break;
                case CallbackKind.UInt64:
                    size += 8;
                    break;
                case CallbackKind.Object:
                    size += GetObjectStateSize(item.State);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported hardware event callback kind: {item.Kind}.");
            }

            return size;
        }

        private void WriteEvent(HWController owner, byte[] data, ref int offset, in Event item)
        {
            Delegate callback = GetEventDelegate(in item);
            StateTarget target = GetTarget(owner, callback);

            WriteUInt64(data, ref offset, item.DueTick);
            WriteUInt64(data, ref offset, item.Sequence);
            data[offset++] = (byte)item.Kind;
            data[offset++] = (byte)target;
            WriteString(data, ref offset, callback.Method.Name);

            if (target == StateTarget.Static)
                WriteString(data, ref offset, callback.Method.DeclaringType?.FullName ?? string.Empty);

            switch (item.Kind)
            {
                case CallbackKind.Action:
                    break;
                case CallbackKind.Int32:
                    WriteInt32(data, ref offset, item.Int32State);
                    break;
                case CallbackKind.UInt64:
                    WriteUInt64(data, ref offset, item.UInt64State);
                    break;
                case CallbackKind.Object:
                    WriteObjectState(data, ref offset, item.State);
                    break;
            }
        }

        private Event ReadEvent(HWController owner, byte[] data, ref int offset)
        {
            Event item = default;
            item.DueTick = ReadUInt64(data, ref offset);
            item.Sequence = ReadUInt64(data, ref offset);
            item.Kind = (CallbackKind)data[offset++];
            StateTarget targetId = (StateTarget)data[offset++];
            string methodName = ReadString(data, ref offset);
            string staticTypeName = targetId == StateTarget.Static ? ReadString(data, ref offset) : null;

            object target = ResolveTarget(owner, targetId);
            Delegate callback = ResolveCallback(target, targetId, staticTypeName, methodName, item.Kind);

            switch (item.Kind)
            {
                case CallbackKind.Action:
                    item.Callback = (Action)callback;
                    break;
                case CallbackKind.Object:
                    item.ObjectCallback = (Action<object>)callback;
                    item.State = ReadObjectState(data, ref offset);
                    break;
                case CallbackKind.Int32:
                    item.Int32Callback = (Action<int>)callback;
                    item.Int32State = ReadInt32(data, ref offset);
                    break;
                case CallbackKind.UInt64:
                    item.UInt64Callback = (Action<ulong>)callback;
                    item.UInt64State = ReadUInt64(data, ref offset);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported hardware event callback kind in save state: {item.Kind}.");
            }

            return item;
        }

        private static Delegate GetEventDelegate(in Event item)
        {
            Delegate callback = item.Kind switch
            {
                CallbackKind.Action => item.Callback,
                CallbackKind.Object => item.ObjectCallback,
                CallbackKind.Int32 => item.Int32Callback,
                CallbackKind.UInt64 => item.UInt64Callback,
                _ => null
            };

            if (callback == null)
                throw new InvalidOperationException("Hardware event has no callback to serialize.");

            return callback;
        }

        private StateTarget GetTarget(HWController owner, Delegate callback)
        {
            object target = callback.Target;
            if (target == null)
                return StateTarget.Static;

            if (ReferenceEquals(target, owner)) return StateTarget.HWController;
            if (ReferenceEquals(target, this)) return StateTarget.Scheduler;
            if (ReferenceEquals(target, owner.dmac)) return StateTarget.Dmac;
            if (ReferenceEquals(target, owner.sif)) return StateTarget.Sif;
            if (ReferenceEquals(target, owner.spr)) return StateTarget.Spr;
            if (ReferenceEquals(target, owner.sio)) return StateTarget.Sio;
            if (ReferenceEquals(target, owner.sio2)) return StateTarget.Sio2;
            if (ReferenceEquals(target, owner.dev9)) return StateTarget.Dev9;
            if (ReferenceEquals(target, owner.intc)) return StateTarget.Intc;
            if (ReferenceEquals(target, owner.iopintc)) return StateTarget.IopIntc;
            if (ReferenceEquals(target, owner.eeTimers)) return StateTarget.EeTimers;
            if (ReferenceEquals(target, owner.iopTimers)) return StateTarget.IopTimers;
            if (ReferenceEquals(target, owner.dmac_iop)) return StateTarget.DmacIop;
            if (ReferenceEquals(target, owner.cdvd)) return StateTarget.Cdvd;
            if (ReferenceEquals(target, owner.spu2)) return StateTarget.Spu2;
            if (ReferenceEquals(target, owner.dram)) return StateTarget.Dram;
            if (ReferenceEquals(target, owner.vif)) return StateTarget.Vif;
            if (ReferenceEquals(target, owner.gif)) return StateTarget.Gif;
            if (ReferenceEquals(target, owner.ipu)) return StateTarget.Ipu;
            if (ReferenceEquals(target, owner.FILEIO)) return StateTarget.FileIo;
            if (ReferenceEquals(target, owner.ee)) return StateTarget.Ee;
            if (ReferenceEquals(target, owner.iop)) return StateTarget.Iop;

            if (owner.vif != null)
            {
                object vif0 = GetPrivateField(owner.vif, "vif0");
                if (ReferenceEquals(target, vif0)) return StateTarget.Vif0;

                object vif1 = GetPrivateField(owner.vif, "vif1");
                if (ReferenceEquals(target, vif1)) return StateTarget.Vif1;
            }

            throw new InvalidOperationException(
                $"Hardware event callback target is not a restorable hardware owner: {target.GetType().FullName}.{callback.Method.Name}.");
        }

        private object ResolveTarget(HWController owner, StateTarget target)
        {
            return target switch
            {
                StateTarget.Static => null,
                StateTarget.HWController => owner,
                StateTarget.Scheduler => this,
                StateTarget.Dmac => owner.dmac,
                StateTarget.Sif => owner.sif,
                StateTarget.Spr => owner.spr,
                StateTarget.Sio => owner.sio,
                StateTarget.Sio2 => owner.sio2,
                StateTarget.Dev9 => owner.dev9,
                StateTarget.Intc => owner.intc,
                StateTarget.IopIntc => owner.iopintc,
                StateTarget.EeTimers => owner.eeTimers,
                StateTarget.IopTimers => owner.iopTimers,
                StateTarget.DmacIop => owner.dmac_iop,
                StateTarget.Cdvd => owner.cdvd,
                StateTarget.Spu2 => owner.spu2,
                StateTarget.Dram => owner.dram,
                StateTarget.Vif => owner.vif,
                StateTarget.Vif0 => GetPrivateField(owner.vif, "vif0"),
                StateTarget.Vif1 => GetPrivateField(owner.vif, "vif1"),
                StateTarget.Gif => owner.gif,
                StateTarget.Ipu => owner.ipu,
                StateTarget.FileIo => owner.FILEIO,
                StateTarget.Ee => owner.ee,
                StateTarget.Iop => owner.iop,
                _ => throw new InvalidOperationException($"Unknown hardware event target id: {target}.")
            };
        }

        private static Delegate ResolveCallback(object target, StateTarget targetId, string staticTypeName, string methodName, CallbackKind kind)
        {
            Type type;
            BindingFlags flags;

            if (targetId == StateTarget.Static)
            {
                type = typeof(HWController).Assembly.GetType(staticTypeName, false) ?? Type.GetType(staticTypeName, false);
                if (type == null)
                    throw new InvalidOperationException($"Unable to resolve static hardware event type '{staticTypeName}'.");
                flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            }
            else
            {
                if (target == null)
                    throw new InvalidOperationException($"Hardware event target '{targetId}' is unavailable during load.");
                type = target.GetType();
                flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            }

            Type parameterType = kind switch
            {
                CallbackKind.Action => null,
                CallbackKind.Object => typeof(object),
                CallbackKind.Int32 => typeof(int),
                CallbackKind.UInt64 => typeof(ulong),
                _ => throw new InvalidOperationException($"Unsupported hardware event callback kind: {kind}.")
            };

            MethodInfo match = null;
            MethodInfo[] methods = type.GetMethods(flags);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo method = methods[i];
                if (method.Name != methodName || method.ReturnType != typeof(void))
                    continue;

                ParameterInfo[] parameters = method.GetParameters();
                if (parameterType == null)
                {
                    if (parameters.Length != 0)
                        continue;
                }
                else if (parameters.Length != 1 || parameters[0].ParameterType != parameterType)
                {
                    continue;
                }

                match = method;
                break;
            }

            if (match == null)
                throw new InvalidOperationException($"Unable to resolve hardware event callback {type.FullName}.{methodName}.");

            Type delegateType = kind switch
            {
                CallbackKind.Action => typeof(Action),
                CallbackKind.Object => typeof(Action<object>),
                CallbackKind.Int32 => typeof(Action<int>),
                CallbackKind.UInt64 => typeof(Action<ulong>),
                _ => throw new InvalidOperationException()
            };

            return targetId == StateTarget.Static
                ? match.CreateDelegate(delegateType)
                : match.CreateDelegate(delegateType, target);
        }

        private static object GetPrivateField(object owner, string fieldName)
        {
            if (owner == null)
                return null;

            FieldInfo field = owner.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field == null)
                throw new InvalidOperationException($"Unable to resolve hardware event owner field {owner.GetType().FullName}.{fieldName}.");

            return field.GetValue(owner);
        }

        private static int GetStringSize(string value)
        {
            return 4 + Encoding.UTF8.GetByteCount(value ?? string.Empty);
        }

        private static int GetObjectStateSize(object value)
        {
            if (value == null)
                return 1;
            if (value is bool || value is byte)
                return 2;
            if (value is int || value is uint)
                return 5;
            if (value is long || value is ulong)
                return 9;
            if (value is string text)
                return 1 + GetStringSize(text);

            throw new InvalidOperationException($"Unsupported hardware event object state type: {value.GetType().FullName}.");
        }

        private static void WriteObjectState(byte[] data, ref int offset, object value)
        {
            switch (value)
            {
                case null:
                    data[offset++] = (byte)ObjectStateKind.Null;
                    break;
                case bool boolean:
                    data[offset++] = (byte)ObjectStateKind.Boolean;
                    data[offset++] = (byte)(boolean ? 1 : 0);
                    break;
                case byte b:
                    data[offset++] = (byte)ObjectStateKind.Byte;
                    data[offset++] = b;
                    break;
                case int i:
                    data[offset++] = (byte)ObjectStateKind.Int32;
                    WriteInt32(data, ref offset, i);
                    break;
                case uint u:
                    data[offset++] = (byte)ObjectStateKind.UInt32;
                    WriteUInt32(data, ref offset, u);
                    break;
                case long l:
                    data[offset++] = (byte)ObjectStateKind.Int64;
                    WriteUInt64(data, ref offset, unchecked((ulong)l));
                    break;
                case ulong ul:
                    data[offset++] = (byte)ObjectStateKind.UInt64;
                    WriteUInt64(data, ref offset, ul);
                    break;
                case string text:
                    data[offset++] = (byte)ObjectStateKind.String;
                    WriteString(data, ref offset, text);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported hardware event object state type: {value.GetType().FullName}.");
            }
        }

        private static object ReadObjectState(byte[] data, ref int offset)
        {
            ObjectStateKind kind = (ObjectStateKind)data[offset++];
            return kind switch
            {
                ObjectStateKind.Null => null,
                ObjectStateKind.Boolean => data[offset++] != 0,
                ObjectStateKind.Byte => data[offset++],
                ObjectStateKind.Int32 => ReadInt32(data, ref offset),
                ObjectStateKind.UInt32 => ReadUInt32(data, ref offset),
                ObjectStateKind.Int64 => unchecked((long)ReadUInt64(data, ref offset)),
                ObjectStateKind.UInt64 => ReadUInt64(data, ref offset),
                ObjectStateKind.String => ReadString(data, ref offset),
                _ => throw new InvalidOperationException($"Unsupported hardware event object state kind: {kind}.")
            };
        }

        private static void WriteString(byte[] data, ref int offset, string value)
        {
            value ??= string.Empty;
            int byteCount = Encoding.UTF8.GetByteCount(value);
            WriteInt32(data, ref offset, byteCount);
            if (byteCount == 0)
                return;

            Encoding.UTF8.GetBytes(value, 0, value.Length, data, offset);
            offset += byteCount;
        }

        private static string ReadString(byte[] data, ref int offset)
        {
            int byteCount = ReadInt32(data, ref offset);
            if (byteCount < 0 || offset + byteCount > data.Length)
                throw new InvalidOperationException("Invalid string length in hardware event save state.");

            string value = byteCount == 0 ? string.Empty : Encoding.UTF8.GetString(data, offset, byteCount);
            offset += byteCount;
            return value;
        }

        private static void WriteInt32(byte[] data, ref int offset, int value) =>
            WriteUInt32(data, ref offset, unchecked((uint)value));

        private static int ReadInt32(byte[] data, ref int offset) =>
            unchecked((int)ReadUInt32(data, ref offset));

        private static void WriteUInt32(byte[] data, ref int offset, uint value)
        {
            data[offset++] = (byte)value;
            data[offset++] = (byte)(value >> 8);
            data[offset++] = (byte)(value >> 16);
            data[offset++] = (byte)(value >> 24);
        }

        private static uint ReadUInt32(byte[] data, ref int offset)
        {
            uint value = (uint)(data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24));
            offset += 4;
            return value;
        }

        private static void WriteUInt64(byte[] data, ref int offset, ulong value)
        {
            WriteUInt32(data, ref offset, (uint)value);
            WriteUInt32(data, ref offset, (uint)(value >> 32));
        }

        private static ulong ReadUInt64(byte[] data, ref int offset)
        {
            ulong lo = ReadUInt32(data, ref offset);
            ulong hi = ReadUInt32(data, ref offset);
            return lo | (hi << 32);
        }
    }
}
