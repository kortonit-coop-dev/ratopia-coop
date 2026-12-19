using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using CasselGames.Diplomatic.Data;
using Utility.Data;
using Utility.Savable;

namespace RatopiaCoop.Sync
{
    // Only the two roots below are transmitted. Field types come from the local game,
    // never from CLR names, factories, constructors or serialization callbacks on the wire.
    internal static class SnapshotCodec
    {
        private const int World = 0x31574352, Policy = 0x31504352;
        private const int WorldLimit = 96 * 1024 * 1024;
        private const int PolicyLimit = 1024 * 1024;
        internal const int MaxPolicyPacket = 65535;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        // Stable wire IDs for boxed values in SavableData and ledger keys.
        // Append only. Unknown mod-defined objects must fail closed.
        private static readonly Type[] Boxed =
        {
            typeof(bool), typeof(byte), typeof(sbyte), typeof(short), typeof(ushort),
            typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float),
            typeof(double), typeof(string), typeof(TileType), typeof(SavableData),
            typeof(LedgerSavableData), typeof(DiplomaticLoggerExchangeStatsData),
            typeof(DiplomaticLoggerInternationalSituationData), typeof(DiplomaticLoggerTradeData),
            typeof(DiplomaticLoggerExchangeData), typeof(BuildingName), typeof(S_Vector),
            typeof(S_VectorInt), typeof(StockPackage)
        };
        private static readonly Type[] Tags = Boxed.Concat(Boxed.Select(t => t.MakeArrayType())).ToArray();

        internal static byte[] EncodeWorld(D_Data data) => Encode(data, World);
        internal static D_Data DecodeWorld(byte[] bytes) => Decode<D_Data>(bytes, World);
        internal static byte[] EncodePolicy(Policy_Data data) => Encode(data, Policy);
        internal static Policy_Data DecodePolicy(byte[] bytes) => Decode<Policy_Data>(bytes, Policy);

        private static byte[] Encode<T>(T data, int kind) where T : class
        {
            using var raw = new MemoryStream();
            using var writer = new BinaryWriter(raw, Utf8, true);
            new Codec(kind).Transfer(typeof(T), data, 0, writer, null);
            if (raw.Length > (kind == World ? WorldLimit : PolicyLimit))
                throw new InvalidDataException("Snapshot too large.");
            using var output = new MemoryStream();
            using var header = new BinaryWriter(output, Utf8, true);
            header.Write(kind);
            header.Write((int)raw.Length);
            using (var zip = new DeflateStream(output, CompressionLevel.Fastest, true))
                raw.WriteTo(zip);
            return output.ToArray();
        }

        private static T Decode<T>(byte[] bytes, int kind) where T : class
        {
            using var source = new MemoryStream(bytes, false);
            using var header = new BinaryReader(source, Utf8, true);
            if (header.ReadInt32() != kind) throw new InvalidDataException("Wrong snapshot format.");
            int size = header.ReadInt32();
            if (size <= 0 || size > (kind == World ? WorldLimit : PolicyLimit))
                throw new InvalidDataException("Invalid snapshot length.");
            using var zip = new DeflateStream(source, CompressionMode.Decompress);
            using var buffer = new MemoryStream();
            byte[] block = new byte[16384];
            int count;
            while ((count = zip.Read(block, 0, block.Length)) > 0)
            {
                if (buffer.Length + count > size) throw new InvalidDataException("Snapshot exceeds declared length.");
                buffer.Write(block, 0, count);
            }
            if (buffer.Length != size) throw new InvalidDataException("Incomplete snapshot.");
            buffer.Position = 0;
            using var reader = new BinaryReader(buffer, Utf8);
            object? value = new Codec(kind).Transfer(typeof(T), null, 0, null, reader);
            if (!(value is T result) || buffer.Position != size)
                throw new InvalidDataException("Invalid snapshot root or trailing data.");
            return result;
        }

        private sealed class Codec
        {
            private readonly Dictionary<Type, FieldInfo[]> schemas = new Dictionary<Type, FieldInfo[]>();
            private int budget;
            internal Codec(int kind) { budget = kind == World ? 4000000 : 50000; }

            private FieldInfo[] Fields(Type type, BinaryWriter? w, BinaryReader? r)
            {
                if (schemas.TryGetValue(type, out var fields)) return fields;
                if ((!type.IsSerializable || (type.Assembly != typeof(D_Data).Assembly &&
                    type != typeof(SavableData))) &&
                    !(type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>)))
                    throw new InvalidDataException("Unsupported snapshot field " + type);
                if (type.IsAbstract || typeof(Delegate).IsAssignableFrom(type) ||
                    typeof(UnityEngine.Object).IsAssignableFrom(type) || typeof(ISerializable).IsAssignableFrom(type))
                    throw new InvalidDataException("Invalid data model " + type);
                var list = new List<FieldInfo>();
                for (Type? t = type; t != null && t != typeof(object); t = t.BaseType)
                    list.AddRange(t.GetFields(BindingFlags.Instance | BindingFlags.Public |
                        BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(f => !f.IsNotSerialized));
                fields = list.OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
                // Check local layout once per model. Never resolve a type from this descriptor.
                byte[] layout = Utf8.GetBytes(type.FullName + ":" +
                    string.Join(";", fields.Select(f => f.Name + "=" + f.FieldType.ToString())));
                if (w != null) w.Write(layout);
                else if (!r!.ReadBytes(layout.Length).SequenceEqual(layout))
                    throw new InvalidDataException("Game data layout mismatch: " + type.Name);
                schemas.Add(type, fields);
                return fields;
            }

            private static int Length(int value, int limit, BinaryWriter? w, BinaryReader? r)
            {
                if (w != null) w.Write(value);
                else value = r!.ReadInt32();
                if (value < 0 || value > limit || (r != null && value > r.BaseStream.Length - r.BaseStream.Position))
                    throw new InvalidDataException("Invalid snapshot field length.");
                return value;
            }

            internal object? Transfer(Type t, object? value, int depth, BinaryWriter? w, BinaryReader? reader)
            {
                if (depth > 64 || --budget < 0) throw new InvalidDataException("Snapshot complexity limit.");
                var r = reader!;
                if (!t.IsValueType)
                {
                    if (w != null) w.Write(value != null);
                    if (w != null ? value == null : !r.ReadBoolean()) return null;
                }
                if (t == typeof(object))
                {
                    int tag = w != null ? Array.IndexOf(Tags, value!.GetType()) : r.ReadByte();
                    if ((uint)tag >= Tags.Length) throw new InvalidDataException("Unsupported boxed data: " + value?.GetType());
                    w?.Write((byte)tag);
                    t = Tags[tag];
                }
                if (w != null && value!.GetType() != t)
                    throw new InvalidDataException("Unexpected derived type: " + value.GetType());
                if (t == typeof(string))
                {
                    byte[]? bytes = w == null ? null : Utf8.GetBytes((string)value!);
                    int n = Length(bytes?.Length ?? 0, 4 * 1024 * 1024, w, reader);
                    if (w != null) w.Write(bytes!);
                    else return Utf8.GetString(r.ReadBytes(n));
                    return value;
                }
                if (t.IsEnum)
                {
                    Type underlying = Enum.GetUnderlyingType(t);
                    var number = Transfer(underlying, w == null ? null : Convert.ChangeType(value, underlying), depth + 1, w, reader);
                    return w != null ? value : Enum.ToObject(t, number!);
                }
                if (t.IsPrimitive)
                {
                    switch (Type.GetTypeCode(t))
                    {
                        case TypeCode.Boolean: if (w == null) return r.ReadBoolean(); w.Write((bool)value!); break;
                        case TypeCode.Byte: if (w == null) return r.ReadByte(); w.Write((byte)value!); break;
                        case TypeCode.SByte: if (w == null) return r.ReadSByte(); w.Write((sbyte)value!); break;
                        case TypeCode.Int16: if (w == null) return r.ReadInt16(); w.Write((short)value!); break;
                        case TypeCode.UInt16: if (w == null) return r.ReadUInt16(); w.Write((ushort)value!); break;
                        case TypeCode.Int32: if (w == null) return r.ReadInt32(); w.Write((int)value!); break;
                        case TypeCode.UInt32: if (w == null) return r.ReadUInt32(); w.Write((uint)value!); break;
                        case TypeCode.Int64: if (w == null) return r.ReadInt64(); w.Write((long)value!); break;
                        case TypeCode.UInt64: if (w == null) return r.ReadUInt64(); w.Write((ulong)value!); break;
                        case TypeCode.Single: if (w == null) return r.ReadSingle(); w.Write((float)value!); break;
                        case TypeCode.Double: if (w == null) return r.ReadDouble(); w.Write((double)value!); break;
                        default: throw new InvalidDataException("Unsupported primitive " + t);
                    }
                    return value;
                }

                Type? generic = t.IsGenericType ? t.GetGenericTypeDefinition() : null;
                if (t.IsArray || generic == typeof(List<>))
                {
                    var items = (IList?)value;
                    var itemType = t.IsArray ? t.GetElementType()! : t.GetGenericArguments()[0];
                    if (t.IsArray && itemType.IsPrimitive)
                    {
                        int n = Length(items?.Count ?? 0, 4000000, w, reader);
                        var a = (Array?)value ?? Array.CreateInstance(itemType, n);
                        int size = Buffer.ByteLength(a);
                        if (w != null)
                        {
                            var bytes = new byte[size];
                            Buffer.BlockCopy(a, 0, bytes, 0, size);
                            w.Write(bytes);
                        }
                        else
                        {
                            if (size > r.BaseStream.Length - r.BaseStream.Position) throw new EndOfStreamException();
                            Buffer.BlockCopy(r.ReadBytes(size), 0, a, 0, size);
                        }
                        return a;
                    }
                    int count = Length(items?.Count ?? 0, Math.Min(250000, budget), w, reader);
                    items ??= t.IsArray ? Array.CreateInstance(itemType, count) : (IList)Activator.CreateInstance(t)!;
                    for (int i = 0; i < count; ++i)
                    {
                        var item = Transfer(itemType, w != null ? items[i] : null, depth + 1, w, reader);
                        if (w == null)
                        {
                            if (t.IsArray) items[i] = item;
                            else items.Add(item);
                        }
                    }
                    return items;
                }
                if (generic == typeof(Dictionary<,>))
                {
                    var dict = (IDictionary?)value ?? (IDictionary)Activator.CreateInstance(t)!;
                    var args = t.GetGenericArguments();
                    int count = Length(dict.Count, Math.Min(100000, budget / 2), w, reader);
                    if (w != null)
                        foreach (DictionaryEntry pair in dict)
                        {
                            Transfer(args[0], pair.Key, depth + 1, w, null);
                            Transfer(args[1], pair.Value, depth + 1, w, null);
                        }
                    else
                        for (int i = 0; i < count; ++i)
                            dict.Add(Transfer(args[0], null, depth + 1, null, r)!,
                                Transfer(args[1], null, depth + 1, null, r));
                    return dict;
                }
                var fields = Fields(t, w, reader);
                value ??= FormatterServices.GetUninitializedObject(t);
                foreach (var field in fields)
                {
                    var member = Transfer(field.FieldType, w != null ? field.GetValue(value) : null, depth + 1, w, reader);
                    if (w == null) field.SetValue(value, member);
                }
                return value;
            }
        }
    }
}
