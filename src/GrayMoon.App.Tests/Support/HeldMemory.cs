using System.Reflection;
using System.Runtime.CompilerServices;

namespace GrayMoon.App.Tests;

/// <summary>
/// The memory of the objects that some objects hold, each counted once. It is read from the objects and not from the process, in which
/// other tests have memory too: what an earlier test left is released at any time, also between two readings of the process.
/// Only what the roots reach is counted: not a static cache, nor native memory.
/// </summary>
internal static class HeldMemory
{
    private static readonly MethodInfo HasReferences = typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.IsReferenceOrContainsReferences))!;

    /// <param name="isLeftOut">What belongs to others, and so what only that holds.</param>
    public static long Of(Func<object, bool> isLeftOut, params object[] roots)
    {
        var bytes = 0L;
        var sizes = new Dictionary<Type, long>();
        var fields = new Dictionary<Type, FieldInfo[]>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var waiting = new Stack<object>();
        foreach (var root in roots)
            Visit(root);
        while (waiting.TryPop(out var one))
            Follow(one);
        return bytes;

        void Visit(object? one)
        {
            if (one is null or MemberInfo || isLeftOut(one) || !seen.Add(one))
                return;
            bytes += one switch
            {
                // The length of a string and its end are in its 22 bytes; objects are as long as a multiple of 8.
                string text => (22 + 2L * text.Length + 7) / 8 * 8,
                Array array => Allocated(() => Array.CreateInstanceFromArrayType(array.GetType(), array.Length)),
                _ => SizeOf(one.GetType()),
            };
            waiting.Push(one);
        }

        void Follow(object one)
        {
            if (one is string)
                return;
            if (one is Array array)
            {
                var element = array.GetType().GetElementType()!;
                if (!Refers(element))
                    return;
                foreach (var item in array)
                    FollowValue(element, item);
                return;
            }

            foreach (var field in FieldsOf(one.GetType()))
                FollowValue(field.FieldType, field.GetValue(one));
        }

        // A struct is part of what holds it: only what it refers to is counted.
        void FollowValue(Type type, object? value)
        {
            if (!type.IsValueType)
                Visit(value);
            else if (value is not null)
                Follow(value);
        }

        long SizeOf(Type type) =>
            sizes.TryGetValue(type, out var size) ? size : sizes[type] = Allocated(() =>
            {
                var blank = RuntimeHelpers.GetUninitializedObject(type);
                GC.SuppressFinalize(blank);
                return blank;
            });

        FieldInfo[] FieldsOf(Type type)
        {
            if (fields.TryGetValue(type, out var known))
                return known;
            var all = new List<FieldInfo>();
            for (var at = type; at is not null; at = at.BaseType)
                all.AddRange(at.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(f => Refers(f.FieldType)));
            return fields[type] = [.. all];
        }
    }

    private static bool Refers(Type type) => !type.IsPointer && (!type.IsValueType || (bool)HasReferences.MakeGenericMethod(type).Invoke(null, null)!);

    private static long Allocated(Func<object> create)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        GC.KeepAlive(create());
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}
