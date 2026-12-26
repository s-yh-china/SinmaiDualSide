using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MAI2.Util;
using Manager;
using Util;
using NotesManager = Manager.NotesManager;
using Type = System.Type;

namespace SinmaiDualSide;

// Swaps credit-scoped statics and singleton fields between Side A (in-place) and Side B (shadow slots).
internal sealed class SideState
{
    private static readonly HashSet<string> Machine = new()
    {
        "StreamingAssetsPath", "IsGotoSystemTest", "IsGotoReboot", "IsException", "IsGotoSystemError", "IsErrorMode",
        "IsGameProcMode", "IsInitializeEnd", "_gameMasterPreTime", "_gameMasterTime", "_gameMasterFrame",
        "_gameMasterAddFrame", "_gameMasterPreRealTime", "_gameMasterTimeD", "_gameMasterPreTimeD",
    };

    private static readonly Type[] WholeManagers =
    {
        typeof(CourseManager), typeof(GamePlayManager), typeof(GhostManager), typeof(MissionManager), typeof(NetDataManager),
        typeof(NotesListManager), typeof(TicketManager), typeof(UserDataManager), typeof(SpecialEffectManager), typeof(MagicalPassManager),
    };

    // MapMaster also owns the shared map catalogue; swap only the per-credit fields.
    private static readonly string[] MapFields =
    {
        "RefUserMapList", "RefExistMapIDList", "IsCallAwake", "IsNeedAwake", "RefConvertUserMapList",
        "IsConvertMapDistance", "TicketID", "<IsCreateMapData>k__BackingField",
    };

    private abstract class Slot
    {
        internal bool Credit;
        internal abstract void Trade();
        internal abstract void HandOver();
        internal abstract void HandBack();
    }

    private sealed class StaticSlot<T> : Slot
    {
        private readonly AccessTools.FieldRef<T> _at;
        private T _other;
        public StaticSlot(FieldInfo field, object other) { _at = AccessTools.StaticFieldRefAccess<T>(field); _other = (T)other; }
        internal override void Trade() { ref T here = ref _at(); T kept = here; here = _other; _other = kept; }
        internal override void HandOver() => _other = (T)Seats.Over(_at(), _other);
        internal override void HandBack() => Seats.Back(_at(), _other);
    }

    private sealed class MemberSlot<TOwner, T> : Slot where TOwner : class
    {
        private readonly TOwner _owner;
        private readonly AccessTools.FieldRef<TOwner, T> _at;
        private T _other;

        public MemberSlot(object owner, FieldInfo field, object other)
        {
            _owner = (TOwner)owner;
            _at = AccessTools.FieldRefAccess<TOwner, T>(field);
            _other = (T)other;
        }

        internal override void Trade() { ref T here = ref _at(_owner); T kept = here; here = _other; _other = kept; }
        internal override void HandOver() => _other = (T)Seats.Over(_at(_owner), _other);
        internal override void HandBack() => Seats.Back(_at(_owner), _other);
    }

    private static class Seats
    {
        private static bool Plain(Type type) => type.IsValueType || type == typeof(string);

        internal static object Over(object here, object other)
        {
            if (here is Array table)
            {
                var item = table.GetType().GetElementType();
                if (Plain(item)) return table.Clone();
                if (table.Rank != 1 || table.Length < 2) return here;
                var seats = other as Array;
                if (seats == null || seats.Length != table.Length) seats = Array.CreateInstance(item, table.Length);
                for (int i = 0; i < table.Length; i++)
                    if (seats.GetValue(i) == null && table.GetValue(i) != null) seats.SetValue(Blank(item), i);
                Swap(table, seats);
                return seats;
            }
            if (here != null && here.GetType().IsGenericType)
            {
                var kind = here.GetType().GetGenericTypeDefinition();
                if (kind == typeof(List<>) || kind == typeof(Dictionary<,>) || kind == typeof(SortedDictionary<,>))
                    return Activator.CreateInstance(here.GetType(), here);
            }
            return here;
        }

        internal static void Back(object here, object other)
        {
            if (here is not Array table || other is not Array seats || table.Rank != 1 || table.Length < 2 || seats.Length != table.Length) return;
            if (Plain(table.GetType().GetElementType())) Array.Copy(seats, 1, table, 1, 1);
            else Swap(table, seats);
        }

        private static void Swap(Array a, Array b) { object kept = a.GetValue(1); a.SetValue(b.GetValue(1), 1); b.SetValue(kept, 1); }

        private static object Blank(Type item)
        {
            if (item.IsArray) return Array.CreateInstance(item.GetElementType(), 0);
            return typeof(UnityEngine.Object).IsAssignableFrom(item) || item.GetConstructor(Type.EmptyTypes) == null ? null : Activator.CreateInstance(item);
        }
    }

    private readonly Slot[] _slots;
    internal int Count => _slots.Length;
    internal Credit CreditB { get; }
    internal AimeReaderManager ReaderB { get; }

    internal SideState()
    {
        var slots = new List<Slot>();
        void Add(Slot slot, bool credit) { slot.Credit = credit; slots.Add(slot); }

        foreach (var field in Statics(typeof(GameManager)))
        {
            string name = field.Name[0] == '<' ? field.Name.Substring(1, field.Name.IndexOf('>') - 1) : field.Name;
            if (!Machine.Contains(name)) Add(OfStatic(field), true);
        }
        foreach (var field in Statics(typeof(NotesManager))) Add(OfStatic(field), false);
        Add(OfStatic(Need(typeof(TimeManager), "<PlayBaseTime>k__BackingField")), true);
        Add(OfStatic(Need(typeof(Manager.Party.Party.Party), "_manager"), null), false);

        foreach (var type in WholeManagers)
        {
            object live = Instance(typeof(Singleton<>), type), spare = Activator.CreateInstance(type);
            for (var level = type; level != null && level != typeof(object); level = level.BaseType)
                foreach (var field in level.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    Add(OfMember(live, field, field.GetValue(spare)), type != typeof(SpecialEffectManager));
        }

        var maps = Singleton<MapMaster>.Instance;
        foreach (string name in MapFields)
        {
            var field = Need(typeof(MapMaster), name);
            Add(OfMember(maps, field, field.FieldType.IsValueType ? Activator.CreateInstance(field.FieldType) : null), true);
        }

        var am = SingletonStateMachine<AmManager, AmManager.EState>.Instance;
        CreditB = new Credit();
        AccessTools.Field(typeof(Credit), "_prevCredit").SetValue(CreditB, CreditB.NowCredit);
        CreditB.ClearPaydCost();
        ReaderB = new AimeReaderManager();
        Add(OfMember(am, Need(typeof(AmManager), "<Credit>k__BackingField"), CreditB), false);
        Add(OfMember(am, Need(typeof(AmManager), "<AimeReader>k__BackingField"), ReaderB), false);

        CollectPerSideAttributes(Add);
        _slots = slots.ToArray();
    }

    // Matches any loaded mod's [PerSide] static field by attribute name so other mods need no compile-time reference.
    private static void CollectPerSideAttributes(Action<Slot, bool> add)
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic) continue;
            var asmName = asm.GetName().Name ?? string.Empty;
            if (asmName.StartsWith("System", StringComparison.Ordinal)
                || asmName.StartsWith("Microsoft", StringComparison.Ordinal)
                || asmName.StartsWith("Unity", StringComparison.Ordinal)
                || asmName.StartsWith("Mono", StringComparison.Ordinal)
                || asmName == "mscorlib"
                || asmName == "netstandard"
                || asmName == "Assembly-CSharp"
                || asmName == "Assembly-CSharp-firstpass"
                || asmName == "AMDaemon.NET")
            {
                continue;
            }

            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
            catch { continue; }

            foreach (var type in types)
            {
                if (type == null) continue;
                FieldInfo[] fields;
                try { fields = type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); }
                catch { continue; }

                foreach (var field in fields)
                {
                    object[] attrs;
                    try { attrs = field.GetCustomAttributes(false); }
                    catch { continue; }

                    foreach (var attr in attrs)
                    {
                        if (attr == null || attr.GetType().Name != nameof(PerSideAttribute)) continue;
                        if (field.IsInitOnly || field.IsLiteral)
                            throw new NotSupportedException($"[PerSide] {type.FullName}.{field.Name} is readonly");
                        bool credit = ReadCreditFlag(attr);
                        add(OfStatic(field), credit);
                        break;
                    }
                }
            }
        }
    }

    private static bool ReadCreditFlag(object attr)
    {
        if (attr is PerSideAttribute own) return own.Credit;
        var t = attr.GetType();
        var field = t.GetField("Credit", BindingFlags.Instance | BindingFlags.Public);
        if (field?.FieldType == typeof(bool)) return (bool)field.GetValue(attr);
        var prop = t.GetProperty("Credit", BindingFlags.Instance | BindingFlags.Public);
        if (prop?.PropertyType == typeof(bool)) return (bool)prop.GetValue(attr, null);
        return false;
    }

    internal void Trade()
    {
        var slots = _slots;
        for (int i = 0; i < slots.Length; i++) slots[i].Trade();
    }

    internal void HandOver() { foreach (var slot in _slots) if (slot.Credit) slot.HandOver(); }

    internal void HandBack()
    {
        var logs = AccessTools.Field(typeof(GamePlayManager), "_scoreLists");
        var ours = (System.Collections.IList)logs.GetValue(Singleton<GamePlayManager>.Instance);
        Trade();
        var theirs = (System.Collections.IList)logs.GetValue(Singleton<GamePlayManager>.Instance);
        long time = GameManager.GetFreedomModeMSec();
        Trade();
        foreach (var slot in _slots) if (slot.Credit) slot.HandBack();
        for (int track = 0; track < ours.Count && track < theirs.Count; track++)
        {
            if (ReferenceEquals(ours[track], theirs[track])) continue;
            var scores = AccessTools.Field(ours[track].GetType(), "_score");
            ((GameScoreList[])scores.GetValue(ours[track]))[1] = ((GameScoreList[])scores.GetValue(theirs[track]))[1];
        }
        if (GameManager.IsFreedomMode && time > GameManager.GetFreedomModeMSec())
            AccessTools.StaticFieldRefAccess<long>(AccessTools.Field(typeof(GameManager), "_freedomTime"))() = time;
    }

    private static IEnumerable<FieldInfo> Statics(Type type) =>
        type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(f => !f.IsLiteral && !f.IsInitOnly);

    private static FieldInfo Need(Type type, string name) =>
        AccessTools.DeclaredField(type, name) ?? throw new MissingFieldException(type.FullName, name);

    private static object Instance(Type holder, Type type) =>
        AccessTools.PropertyGetter(holder.MakeGenericType(type), "Instance").Invoke(null, null);

    private static Slot OfStatic(FieldInfo field) => OfStatic(field, Fresh(field.GetValue(null)));
    private static Slot OfStatic(FieldInfo field, object other) =>
        (Slot)Activator.CreateInstance(typeof(StaticSlot<>).MakeGenericType(field.FieldType), field, other);
    private static Slot OfMember(object owner, FieldInfo field, object other) =>
        (Slot)Activator.CreateInstance(typeof(MemberSlot<,>).MakeGenericType(field.DeclaringType, field.FieldType), owner, field, other);

    private static object Fresh(object now)
    {
        if (now == null || now is string || now.GetType().IsValueType) return now;
        if (now is Array a)
        {
            var item = a.GetType().GetElementType();
            var lengths = Enumerable.Range(0, a.Rank).Select(a.GetLength).ToArray();
            var copy = Array.CreateInstance(item, lengths);
            if (item.IsValueType || item == typeof(string)) Array.Copy(a, copy, a.Length);
            return copy;
        }
        return now.GetType().GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(now.GetType()) : null;
    }
}