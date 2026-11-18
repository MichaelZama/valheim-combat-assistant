// Minimal runtime shims so the domain sources compile for netstandard2.1 (Valheim's Unity Mono runtime)
// without shipping extra assemblies next to the plugin. Only the members used by the linked domain sources exist.
global using System;
global using System.Collections.Generic;
global using System.Linq;
using System.Collections;

namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }
}

namespace CombatAssistant.Core
{
    internal static class EnumShim
    {
        extension(Enum)
        {
            public static bool IsDefined<T>(T value) where T : struct, Enum => Enum.IsDefined(typeof(T), value);
        }
    }
}

namespace System.Collections.Immutable
{
    // Value semantics match the BCL type where the domain relies on them: default is "IsDefault",
    // equality is reference equality of the backing array.
    public readonly struct ImmutableArray<T> : IReadOnlyList<T>, IEquatable<ImmutableArray<T>>
    {
        private readonly T[]? items;
        internal ImmutableArray(T[] items) => this.items = items;
        public static readonly ImmutableArray<T> Empty = new(Array.Empty<T>());
        public bool IsDefault => items is null;
        public int Length => items!.Length;
        public int Count => items!.Length;
        public T this[int index] => items![index];
        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)items!).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public bool Equals(ImmutableArray<T> other) => ReferenceEquals(items, other.items);
        public override bool Equals(object? obj) => obj is ImmutableArray<T> other && Equals(other);
        public override int GetHashCode() => items is null ? 0 : items.GetHashCode();
        public static bool operator ==(ImmutableArray<T> a, ImmutableArray<T> b) => a.Equals(b);
        public static bool operator !=(ImmutableArray<T> a, ImmutableArray<T> b) => !a.Equals(b);
    }

    public static class ImmutableArray
    {
        public static ImmutableArray<T> Create<T>(params T[] items) => new((T[])items.Clone());
        public static ImmutableArray<T> ToImmutableArray<T>(this IEnumerable<T> items) => new(items.ToArray());
    }

    public sealed class ImmutableHashSet<T> : IReadOnlyCollection<T>
    {
        private readonly HashSet<T> set;
        private ImmutableHashSet(HashSet<T> set) => this.set = set;
        public static readonly ImmutableHashSet<T> Empty = new(new HashSet<T>());
        internal static ImmutableHashSet<T> From(IEnumerable<T> items) => new(new HashSet<T>(items));
        public int Count => set.Count;
        public bool Contains(T item) => set.Contains(item);
        public IEnumerator<T> GetEnumerator() => set.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public static class ImmutableHashSet
    {
        public static ImmutableHashSet<T> ToImmutableHashSet<T>(this IEnumerable<T> items) => ImmutableHashSet<T>.From(items);
    }
}
