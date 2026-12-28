using System.Reflection;
using System.Runtime.Serialization;
using System.Text;

namespace SinmaiDualSide.Sidecar;

// Reference-preserving binary serializer for pure managed POCO graphs (UserData, NetUserData, managers).
// Automatically skips UnityEngine.Object, delegates, pointers, threads, and non-data runtime handles.
internal static class ObjectGraphCodec
{
    private const byte TagNull = 0;
    private const byte TagRef = 1;
    private const byte TagBool = 2;
    private const byte TagByte = 3;
    private const byte TagSByte = 4;
    private const byte TagShort = 5;
    private const byte TagUShort = 6;
    private const byte TagInt = 7;
    private const byte TagUInt = 8;
    private const byte TagLong = 9;
    private const byte TagULong = 10;
    private const byte TagFloat = 11;
    private const byte TagDouble = 12;
    private const byte TagChar = 13;
    private const byte TagDecimal = 14;
    private const byte TagString = 15;
    private const byte TagDateTime = 16;
    private const byte TagTimeSpan = 17;
    private const byte TagGuid = 18;
    private const byte TagEnum = 19;
    private const byte TagArray = 20;
    private const byte TagObject = 21;

    private static readonly Dictionary<Type, FieldInfo[]> FieldCache = new();
    private static readonly Dictionary<Type, Dictionary<string, FieldInfo>> FieldMapCache = new();
    private static readonly Dictionary<string, Type> TypeCache = new(StringComparer.Ordinal);

    private sealed class ReferenceComparer : IEqualityComparer<object>
    {
        internal static readonly ReferenceComparer Instance = new();
        bool IEqualityComparer<object>.Equals(object x, object y) => ReferenceEquals(x, y);
        public int GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    internal static byte[] Serialize(object root)
    {
        using var ms = new MemoryStream(64 * 1024);
        using var w = new BinaryWriter(ms, Encoding.UTF8, true);
        var refs = new Dictionary<object, int>(ReferenceComparer.Instance);
        var types = new Dictionary<Type, int>();
        WriteValue(w, root, refs, types);
        w.Flush();
        return ms.ToArray();
    }

    internal static object Deserialize(byte[] data)
    {
        using var ms = new MemoryStream(data, false);
        using var r = new BinaryReader(ms, Encoding.UTF8, true);
        var refs = new List<object>(256);
        var types = new List<Type>(64);
        return ReadValue(r, refs, types);
    }

    internal static bool IsSkippedType(Type t)
    {
        if (t == null) return true;
        if (typeof(UnityEngine.Object).IsAssignableFrom(t)) return true;
        if (typeof(Delegate).IsAssignableFrom(t)) return true;
        if (t.IsPointer || t == typeof(IntPtr) || t == typeof(UIntPtr)) return true;
        var ns = t.Namespace ?? string.Empty;
        return ns.StartsWith("System.Threading", StringComparison.Ordinal)
               || ns.StartsWith("System.Diagnostics", StringComparison.Ordinal)
               || ns.StartsWith("System.Net", StringComparison.Ordinal)
               || ns.StartsWith("System.IO", StringComparison.Ordinal)
               || ns.StartsWith("AMDaemon", StringComparison.Ordinal);
    }

    private static FieldInfo[] GetSerializableFields(Type type)
    {
        if (FieldCache.TryGetValue(type, out var cached)) return cached;
        var list = new List<FieldInfo>();
        for (var cur = type; cur != null && cur != typeof(object) && cur != typeof(ValueType); cur = cur.BaseType)
        {
            foreach (var f in cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (f.IsStatic || f.IsNotSerialized || IsSkippedType(f.FieldType)) continue;
                list.Add(f);
            }
        }
        return FieldCache[type] = [.. list];
    }

    private static void WriteType(BinaryWriter w, Type t, Dictionary<Type, int> types)
    {
        if (types.TryGetValue(t, out var id))
        {
            w.Write(id);
            return;
        }
        id = types.Count;
        types[t] = id;
        w.Write(-1);
        w.Write(t.AssemblyQualifiedName ?? t.FullName ?? string.Empty);
    }

    private static Type ReadType(BinaryReader r, List<Type> types)
    {
        var id = r.ReadInt32();
        if (id >= 0) return types[id];
        var name = r.ReadString();
        var t = ResolveType(name);
        types.Add(t);
        return t;
    }

    private static Type ResolveType(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (TypeCache.TryGetValue(name, out var cached)) return cached;
        var t = Type.GetType(name, throwOnError: false);
        if (t == null)
        {
            var shortName = name.Split(',')[0].Trim();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                t = asm.GetType(shortName, throwOnError: false);
                if (t != null) break;
            }
        }
        TypeCache[name] = t;
        return t;
    }

    private static void WriteValue(BinaryWriter w, object obj, Dictionary<object, int> refs, Dictionary<Type, int> types)
    {
        if (obj == null) { w.Write(TagNull); return; }
        var t = obj.GetType();
        if (IsSkippedType(t)) { w.Write(TagNull); return; }

        if (t.IsEnum)
        {
            w.Write(TagEnum);
            WriteType(w, t, types);
            w.Write(Convert.ToInt64(obj));
            return;
        }

        switch (obj)
        {
            case bool v: w.Write(TagBool); w.Write(v); return;
            case byte v: w.Write(TagByte); w.Write(v); return;
            case sbyte v: w.Write(TagSByte); w.Write(v); return;
            case short v: w.Write(TagShort); w.Write(v); return;
            case ushort v: w.Write(TagUShort); w.Write(v); return;
            case int v: w.Write(TagInt); w.Write(v); return;
            case uint v: w.Write(TagUInt); w.Write(v); return;
            case long v: w.Write(TagLong); w.Write(v); return;
            case ulong v: w.Write(TagULong); w.Write(v); return;
            case float v: w.Write(TagFloat); w.Write(v); return;
            case double v: w.Write(TagDouble); w.Write(v); return;
            case char v: w.Write(TagChar); w.Write(v); return;
            case decimal v: w.Write(TagDecimal); w.Write(v); return;
            case string v: w.Write(TagString); w.Write(v); return;
            case DateTime v: w.Write(TagDateTime); w.Write(v.ToBinary()); return;
            case TimeSpan v: w.Write(TagTimeSpan); w.Write(v.Ticks); return;
            case Guid v: w.Write(TagGuid); w.Write(v.ToByteArray()); return;
        }

        if (!t.IsValueType)
        {
            if (refs.TryGetValue(obj, out var refId))
            {
                w.Write(TagRef);
                w.Write(refId);
                return;
            }
            refs[obj] = refs.Count;
        }

        if (obj is Array arr)
        {
            w.Write(TagArray);
            WriteType(w, t.GetElementType(), types);
            var rank = arr.Rank;
            w.Write(rank);
            var lengths = new int[rank];
            for (var d = 0; d < rank; d++) { lengths[d] = arr.GetLength(d); w.Write(lengths[d]); }

            if (rank == 1 && t.GetElementType() == typeof(byte))
            {
                w.Write((byte[])arr);
                return;
            }
            if (rank == 1)
            {
                for (var i = 0; i < lengths[0]; i++) WriteValue(w, arr.GetValue(i), refs, types);
            }
            else
            {
                var idx = new int[rank];
                WriteMultiDim(w, arr, lengths, idx, 0, refs, types);
            }
            return;
        }

        w.Write(TagObject);
        WriteType(w, t, types);
        var fields = GetSerializableFields(t);
        w.Write(fields.Length);
        foreach (var f in fields)
        {
            w.Write(f.Name);
            WriteValue(w, f.GetValue(obj), refs, types);
        }
    }

    private static void WriteMultiDim(BinaryWriter w, Array arr, int[] lengths, int[] idx, int dim, Dictionary<object, int> refs, Dictionary<Type, int> types)
    {
        for (var i = 0; i < lengths[dim]; i++)
        {
            idx[dim] = i;
            if (dim == lengths.Length - 1) WriteValue(w, arr.GetValue(idx), refs, types);
            else WriteMultiDim(w, arr, lengths, idx, dim + 1, refs, types);
        }
    }

    private static object ReadValue(BinaryReader r, List<object> refs, List<Type> types)
    {
        var tag = r.ReadByte();
        switch (tag)
        {
            case TagNull: return null;
            case TagRef: return refs[r.ReadInt32()];
            case TagBool: return r.ReadBoolean();
            case TagByte: return r.ReadByte();
            case TagSByte: return r.ReadSByte();
            case TagShort: return r.ReadInt16();
            case TagUShort: return r.ReadUInt16();
            case TagInt: return r.ReadInt32();
            case TagUInt: return r.ReadUInt32();
            case TagLong: return r.ReadInt64();
            case TagULong: return r.ReadUInt64();
            case TagFloat: return r.ReadSingle();
            case TagDouble: return r.ReadDouble();
            case TagChar: return r.ReadChar();
            case TagDecimal: return r.ReadDecimal();
            case TagString: return r.ReadString();
            case TagDateTime: return DateTime.FromBinary(r.ReadInt64());
            case TagTimeSpan: return new TimeSpan(r.ReadInt64());
            case TagGuid: return new Guid(r.ReadBytes(16));
            case TagEnum:
            {
                var et = ReadType(r, types);
                var raw = r.ReadInt64();
                return et != null ? Enum.ToObject(et, raw) : raw;
            }
            case TagArray:
            {
                var elemType = ReadType(r, types) ?? typeof(object);
                var rank = r.ReadInt32();
                var lengths = new int[rank];
                for (var d = 0; d < rank; d++) lengths[d] = r.ReadInt32();
                var arr = Array.CreateInstance(elemType, lengths);
                refs.Add(arr);
                if (rank == 1 && elemType == typeof(byte))
                {
                    var bytes = r.ReadBytes(lengths[0]);
                    Buffer.BlockCopy(bytes, 0, arr, 0, bytes.Length);
                    return arr;
                }
                if (rank == 1)
                {
                    for (var i = 0; i < lengths[0]; i++) arr.SetValue(ReadValue(r, refs, types), i);
                }
                else
                {
                    var idx = new int[rank];
                    ReadMultiDim(r, arr, lengths, idx, 0, refs, types);
                }
                return arr;
            }
            case TagObject:
            {
                var t = ReadType(r, types);
                var count = r.ReadInt32();
                var inst = t != null ? FormatterServices.GetUninitializedObject(t) : null;
                if (t is { IsValueType: false }) refs.Add(inst);
                var fieldMap = t != null ? BuildFieldMap(t) : null;
                for (var i = 0; i < count; i++)
                {
                    var name = r.ReadString();
                    var val = ReadValue(r, refs, types);
                    if (inst != null && fieldMap != null && fieldMap.TryGetValue(name, out var fi))
                    {
                        if (val == null || fi.FieldType.IsInstanceOfType(val))
                            fi.SetValue(inst, val);
                    }
                }
                return inst;
            }
            default:
                throw new InvalidDataException($"Unknown ObjectGraphCodec tag: {tag}");
        }
    }

    private static void ReadMultiDim(BinaryReader r, Array arr, int[] lengths, int[] idx, int dim, List<object> refs, List<Type> types)
    {
        for (var i = 0; i < lengths[dim]; i++)
        {
            idx[dim] = i;
            if (dim == lengths.Length - 1) arr.SetValue(ReadValue(r, refs, types), idx);
            else ReadMultiDim(r, arr, lengths, idx, dim + 1, refs, types);
        }
    }

    private static Dictionary<string, FieldInfo> BuildFieldMap(Type t)
    {
        if (FieldMapCache.TryGetValue(t, out var cached)) return cached;
        var fields = GetSerializableFields(t);
        var map = new Dictionary<string, FieldInfo>(fields.Length, StringComparer.Ordinal);
        foreach (var f in fields)
            if (!map.ContainsKey(f.Name)) map[f.Name] = f;
        return FieldMapCache[t] = map;
    }
}