using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;
using MessagePack;
using MessagePack.Resolvers;

namespace DotNetIsolator;

/// <summary>
/// Serializer options for values copied from the host into an isolated runtime.
/// Identical to MessagePack's default typeless options, except that compiler-generated
/// closure classes are serialized without the C# compiler's delegate cache fields.
/// </summary>
internal static class ClosureSerialization
{
    public static readonly MessagePackSerializerOptions Options =
        MessagePackSerializer.Typeless.DefaultOptions.WithResolver(
            CompositeResolver.Create(
                ClosureFormatterResolver.Instance,
                MessagePackSerializer.Typeless.DefaultOptions.Resolver));
}

/// <summary>
/// Writes the guest's values of captured variables back into the host's closure object after a
/// call, so that a lambda run in the isolated runtime updates captured variables like a normal
/// lambda does (<c>j++</c> in the lambda changes the host's <c>j</c>).
/// <para>
/// Values are written into the existing closure object rather than replacing it: the closure's
/// fields <em>are</em> the host's local variables. A closure for an inner scope references the
/// closure of its outer scope, which is shared with the outer scope's code, so that one is
/// updated in place too.
/// </para>
/// <para>
/// Only variables the guest changed are written back (see <see cref="Capture"/>). Such a variable
/// gets the guest's value by assignment. If it refers to an object, it then
/// refers to the guest's copy of that object; other references to the original object are not
/// affected.
/// </para>
/// <para>
/// Not written back (the host keeps its value):
/// <list type="bullet">
/// <item><c>this</c>: it is not a variable and cannot be assigned in C#.</item>
/// <item>
/// Variables whose declared type is <see cref="object"/>, an interface or an abstract class, and
/// variables holding an instance of a type derived from their declared type. The host only
/// instantiates the declared types it sees and accepts no type information from the guest (the
/// same rule as for return values), so these values cannot be restored without losing data.
/// </item>
/// </list>
/// </para>
/// </summary>
internal sealed class ClosureWriteBack
{
    private static readonly ConcurrentDictionary<Type, ClosureWriteBack?> Cache = new();

    // The guest serializes the closure with these (by declared type, no type information), and the
    // host deserializes with them too. Snapshots use them as well so they compare byte for byte.
    private static readonly MessagePackSerializerOptions WireOptions = ContractlessStandardResolverAllowPrivate.Options;

    private readonly Target[] _targets;
    private readonly Dictionary<string, int> _indexByName;

    private ClosureWriteBack(Target[] targets, bool canSkipRefresh)
    {
        _targets = targets;
        CanSkipRefresh = canSkipRefresh;
        _indexByName = new Dictionary<string, int>(targets.Length);
        for (var i = 0; i < targets.Length; i++)
        {
            _indexByName.Add(targets[i].Field.Name, i);
        }
    }

    /// <summary>
    /// The write-back plan for a delegate target type, or <c>null</c> if nothing in it can be
    /// written back (e.g. a lambda that captures nothing, or only <c>this</c>).
    /// </summary>
    public static ClosureWriteBack? For(Type targetType)
        => Cache.GetOrAdd(targetType, Create);

    private static ClosureWriteBack? Create(Type type)
    {
        if (!ClosureFormatterResolver.IsCompilerGeneratedClosure(type))
        {
            // A delegate to an instance method of a user type: its target is "this".
            return null;
        }

        var targets = new List<Target>();
        foreach (var field in ClosureFormatterResolver.GetStateFields(type))
        {
            if (ClosureFormatterResolver.IsCompilerGeneratedClosure(field.FieldType))
            {
                if (For(field.FieldType) is { } outer)
                {
                    targets.Add(new Target(field, outer));
                }
            }
            else if (IsAssignableVariable(field))
            {
                targets.Add(new Target(field, null));
            }
        }
        return targets.Count == 0 ? null : new ClosureWriteBack(targets.ToArray(), HasOnlyImmutableValues(type));
    }

    private static bool IsAssignableVariable(FieldInfo field)
    {
        if (field.Name == "<>4__this")
        {
            return false;
        }
        var type = field.FieldType;
        return type != typeof(object) && !type.IsInterface && !type.IsAbstract;
    }

    /// <summary>
    /// Whether a cached guest copy of this closure may be reused without a refresh when the host's
    /// values equal the guest state read on the last write-back (see <see cref="MatchesGuestState"/>).
    /// <para>
    /// Only if every captured variable, including those of outer scopes, holds an immutable value:
    /// then only an assignment to the closure's fields can change the guest copy, and every
    /// assignment made during a call shows in the state read back afterwards. An object, in
    /// contrast, may be referenced and changed by guest code outside our calls (e.g. through a
    /// static field), which the host can't see.
    /// </para>
    /// <para>
    /// The types must also survive a round trip through their serialized form unchanged, so that
    /// equal bytes mean the guest copy is exactly what a refresh would produce. That excludes
    /// <see cref="DateTime"/> and <see cref="DateTimeOffset"/> (MessagePack converts to UTC and
    /// drops <see cref="DateTime.Kind"/>).
    /// </para>
    /// </summary>
    public bool CanSkipRefresh { get; }

    /// <summary>
    /// Whether the host closure's current state is exactly the guest state read on the last
    /// write-back, so the cached guest copy is up to date.
    /// </summary>
    public bool MatchesGuestState(object closure, byte[] guestState)
        => CanSkipRefresh
            && MessagePackSerializer.Serialize(closure.GetType(), closure, ClosureFormatterResolver.WireOptions)
                .AsSpan().SequenceEqual(guestState);

    private static bool HasOnlyImmutableValues(Type closureType)
        => ClosureFormatterResolver.GetStateFields(closureType).All(field =>
            ClosureFormatterResolver.IsCompilerGeneratedClosure(field.FieldType)
                ? HasOnlyImmutableValues(field.FieldType)
                : IsImmutableValue(field.FieldType));

    private static bool IsImmutableValue(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return (type.IsPrimitive && type != typeof(IntPtr) && type != typeof(UIntPtr))
            || type.IsEnum
            || type == typeof(string)
            || type == typeof(decimal)
            || type == typeof(Guid)
            || type == typeof(TimeSpan);
    }

    /// <summary>
    /// Records the values the guest receives, taken right before the call. After the call, only
    /// variables whose guest value differs from this are written back: all lambdas of a scope
    /// share one closure, so the host may change other captured variables during the call (e.g. in
    /// a callback the guest invokes), and those changes must not be overwritten with stale values.
    /// </summary>
    public Snapshot Capture(object closure)
    {
        var values = new object?[_targets.Length];
        for (var i = 0; i < _targets.Length; i++)
        {
            var target = _targets[i];
            var value = target.Field.GetValue(closure);
            values[i] = target.Outer is { } outer
                ? value is null ? null : outer.Capture(value)
                : MessagePackSerializer.Serialize(target.Field.FieldType, value, WireOptions);
        }
        return new Snapshot(values);
    }

    /// <summary>
    /// Reads the guest's serialized closure and writes the variables the guest changed into
    /// <paramref name="closure"/>.
    /// </summary>
    public void Apply(ReadOnlyMemory<byte> guestClosure, object closure, Snapshot before)
    {
        var reader = new MessagePackReader(guestClosure);
        Apply(ref reader, closure, before);
    }

    private void Apply(ref MessagePackReader reader, object closure, Snapshot before)
    {
        if (reader.TryReadNil())
        {
            return;
        }

        var count = reader.ReadMapHeader();
        for (var i = 0; i < count; i++)
        {
            var name = reader.ReadString();
            if (name is null || !_indexByName.TryGetValue(name, out var index))
            {
                reader.Skip();
                continue;
            }

            var target = _targets[index];
            var field = target.Field;
            var current = field.GetValue(closure);
            if (target.Outer is { } outer)
            {
                // The reference to the outer scope's closure never changes; update that closure in place.
                if (current is null || before.Values[index] is not Snapshot outerBefore)
                {
                    reader.Skip();
                }
                else
                {
                    outer.Apply(ref reader, current, outerBefore);
                }
                continue;
            }

            var guestValue = reader.ReadRaw();
            if (SequenceEqual(guestValue, (byte[])before.Values[index]!))
            {
                // Unchanged by the guest.
                continue;
            }
            if (current is not null && current.GetType() != field.FieldType && !field.FieldType.IsValueType)
            {
                // Holds a derived type; deserializing as the declared type would lose data.
                continue;
            }

            var valueReader = new MessagePackReader(guestValue);
            field.SetValue(closure, MessagePackSerializer.Deserialize(field.FieldType, ref valueReader, WireOptions));
        }
    }

    private static bool SequenceEqual(ReadOnlySequence<byte> sequence, byte[] bytes)
        => sequence.IsSingleSegment
            ? sequence.First.Span.SequenceEqual(bytes)
            : sequence.ToArray().AsSpan().SequenceEqual(bytes);

    /// <summary>Per target: the serialized value (<c>byte[]</c>) or the outer closure's <see cref="Snapshot"/>.</summary>
    internal sealed class Snapshot
    {
        public Snapshot(object?[] values)
        {
            Values = values;
        }

        public object?[] Values { get; }
    }

    private sealed class Target
    {
        public Target(FieldInfo field, ClosureWriteBack? outer)
        {
            Field = field;
            Outer = outer;
        }

        public FieldInfo Field { get; }

        /// <summary>Set if the field references the closure of an outer scope.</summary>
        public ClosureWriteBack? Outer { get; }
    }
}
