using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using MessagePack;
using MessagePack.Formatters;
using MessagePack.Resolvers;

namespace DotNetIsolator;

// Compiled into both the host (DotNetIsolator) and the guest (DotNetIsolator.WasmApp), so that a
// closure has the same wire format in both directions.

/// <summary>
/// Provides formatters for compiler-generated closure classes (<c>&lt;&gt;c__DisplayClass…</c>).
/// Roslyn may cache a lambda's delegate in a field of its closure (named <c>&lt;&gt;9__…</c>) so it
/// can reuse it, e.g. across loop iterations. That field is compiler bookkeeping, not captured
/// state, and delegates cannot be serialized, so it is left out. The receiving side gets a closure
/// with an empty cache, which the compiled code refills on demand.
/// </summary>
internal sealed class ClosureFormatterResolver : IFormatterResolver
{
    /// <summary>For closures sent from the host into the guest: every field by its declared type.</summary>
    public static readonly ClosureFormatterResolver Instance = new(typedPolymorphicFields: false);

    /// <summary>
    /// For closures sent from the guest back to the host: polymorphic fields carry their runtime
    /// type (see <see cref="WriteFieldValue"/>), so the host can check it before instantiating anything.
    /// </summary>
    public static readonly ClosureFormatterResolver WriteBack = new(typedPolymorphicFields: true);

    /// <summary>
    /// The options the guest serializes results with, including a closure sent back for write-back.
    /// The host uses the same options to compare its state with the guest's byte for byte.
    /// </summary>
    public static readonly MessagePackSerializerOptions WireOptions =
        ContractlessStandardResolverAllowPrivate.Options.WithResolver(
            CompositeResolver.Create(WriteBack, ContractlessStandardResolverAllowPrivate.Instance));

    private readonly bool _typedPolymorphicFields;

    private ClosureFormatterResolver(bool typedPolymorphicFields)
    {
        _typedPolymorphicFields = typedPolymorphicFields;
    }

    public IMessagePackFormatter<T>? GetFormatter<T>()
        => _typedPolymorphicFields ? TypedFormatterCache<T>.Formatter : FormatterCache<T>.Formatter;

    // Nested scopes chain closures, but never this deep. MessagePack doesn't detect cycles, so a
    // closure that (indirectly) captures itself would otherwise overflow the stack and kill the process.
    internal const int MaxClosureDepth = 64;

    // One counter per thread across all closure types, so cycles through several closure types count too.
    [ThreadStatic]
    internal static int Depth;

    private static class FormatterCache<T>
    {
        public static readonly IMessagePackFormatter<T>? Formatter =
            IsCompilerGeneratedClosure(typeof(T)) ? new ClosureFormatter<T>(typedPolymorphicFields: false) : null;
    }

    private static class TypedFormatterCache<T>
    {
        public static readonly IMessagePackFormatter<T>? Formatter =
            IsCompilerGeneratedClosure(typeof(T)) ? new ClosureFormatter<T>(typedPolymorphicFields: true) : null;
    }

    /// <summary>
    /// Whether a variable of this declared type can hold instances of other types (object,
    /// interfaces, abstract and other non-sealed classes). Closure classes are sealed.
    /// </summary>
    internal static bool IsPolymorphic(Type declaredType)
        => !declaredType.IsValueType && !declaredType.IsSealed;

    /// <summary>
    /// Writes a field value. A polymorphic field with <paramref name="typed"/> is written as nil or
    /// as <c>[type name, value]</c>, the value serialized as its runtime type, with nil as the type
    /// name if that is the declared type (the common case); others by declared type.
    /// </summary>
    internal static void WriteFieldValue(ref MessagePackWriter writer, Type declaredType, object? value, MessagePackSerializerOptions options, bool typed)
    {
        if (!typed || !IsPolymorphic(declaredType))
        {
            MessagePackSerializer.Serialize(declaredType, ref writer, value, options);
        }
        else if (value is null)
        {
            writer.WriteNil();
        }
        else
        {
            var runtimeType = value.GetType();
            writer.WriteArrayHeader(2);
            if (runtimeType == declaredType)
            {
                writer.WriteNil();
            }
            else
            {
                writer.Write(GetTypeName(runtimeType));
            }
            MessagePackSerializer.Serialize(runtimeType, ref writer, value, options);
        }
    }

    /// <summary>
    /// An assembly-qualified type name without versions, so host and guest produce the same name
    /// even when they run on different .NET versions, e.g.
    /// <c>System.Collections.Generic.List`1[[System.Int32, System.Private.CoreLib]], System.Private.CoreLib</c>.
    /// Type.GetType understands it.
    /// </summary>
    internal static string GetTypeName(Type type)
        => TypeNames.GetOrAdd(type, static t => $"{GetNameWithoutAssembly(t)}, {GetAssemblyName(t)}");

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, string> TypeNames = new();

    private static string GetNameWithoutAssembly(Type type)
    {
        if (type.IsArray)
        {
            var elementType = type.GetElementType()!;
            var rank = type.GetArrayRank();
            var isVector = type == elementType.MakeArrayType();
            return GetNameWithoutAssembly(elementType) + (isVector ? "[]" : "[" + new string(',', rank - 1) + "]");
        }
        if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            var arguments = type.GetGenericArguments().Select(argument => "[" + GetTypeName(argument) + "]");
            return GetNameWithoutAssembly(type.GetGenericTypeDefinition()) + "[" + string.Join(",", arguments) + "]";
        }
        return type.FullName ?? type.Name;
    }

    private static string GetAssemblyName(Type type)
        // The core library is "mscorlib" on .NET Framework; both sides must agree on one name.
        => type.Assembly == typeof(object).Assembly ? "System.Private.CoreLib" : type.Assembly.GetName().Name!;

    internal static bool IsCompilerGeneratedClosure(Type type)
        => type.IsClass
            && type.Name.StartsWith("<>c__DisplayClass", StringComparison.Ordinal)
            && type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);

    internal static bool IsDelegateCacheField(FieldInfo field)
        => field.Name.StartsWith("<>9__", StringComparison.Ordinal)
            && typeof(Delegate).IsAssignableFrom(field.FieldType);

    /// <summary>The fields of a closure that carry captured state, in declaration order.</summary>
    internal static FieldInfo[] GetStateFields(Type closureType)
        => closureType
            .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(field => !IsDelegateCacheField(field))
            .ToArray();
}

/// <summary>
/// Writes a closure in the same shape as MessagePack's contractless resolver (a map of field
/// name to value), so the receiving side reads it unchanged. Each value is written with the
/// formatter for the field's declared type, exactly as the contractless resolver does.
/// </summary>
internal sealed class ClosureFormatter<T> : IMessagePackFormatter<T>
{
    private readonly bool _typedPolymorphicFields;

    public ClosureFormatter(bool typedPolymorphicFields)
    {
        _typedPolymorphicFields = typedPolymorphicFields;
    }

    private readonly FieldInfo[] _fields = ClosureFormatterResolver.GetStateFields(typeof(T));

    public void Serialize(ref MessagePackWriter writer, T value, MessagePackSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNil();
            return;
        }

        if (ClosureFormatterResolver.Depth >= ClosureFormatterResolver.MaxClosureDepth)
        {
            throw new MessagePackSerializationException(
                $"Closures are nested more than {ClosureFormatterResolver.MaxClosureDepth} levels deep while serializing '{typeof(T)}'. " +
                "A captured variable probably references the closure itself (a cycle), which can't be copied.");
        }

        ClosureFormatterResolver.Depth++;
        try
        {
            writer.WriteMapHeader(_fields.Length);
            foreach (var field in _fields)
            {
                writer.Write(field.Name);
                ClosureFormatterResolver.WriteFieldValue(ref writer, field.FieldType, field.GetValue(value), options, _typedPolymorphicFields);
            }
        }
        finally
        {
            ClosureFormatterResolver.Depth--;
        }
    }

    public T Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        => throw new NotSupportedException(
            $"Closures are deserialized by the contractless resolver (into the guest) or written back in place (into the host); " +
            $"creating a new '{typeof(T)}' is not supported.");
}
