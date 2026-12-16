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
    public static readonly ClosureFormatterResolver Instance = new();

    /// <summary>
    /// The options the guest serializes results with, including a closure sent back for write-back.
    /// The host uses the same options to compare its state with the guest's byte for byte.
    /// </summary>
    public static readonly MessagePackSerializerOptions WireOptions =
        ContractlessStandardResolverAllowPrivate.Options.WithResolver(
            CompositeResolver.Create(Instance, ContractlessStandardResolverAllowPrivate.Instance));

    private ClosureFormatterResolver()
    {
    }

    public IMessagePackFormatter<T>? GetFormatter<T>() => FormatterCache<T>.Formatter;

    // Nested scopes chain closures, but never this deep. MessagePack doesn't detect cycles, so a
    // closure that (indirectly) captures itself would otherwise overflow the stack and kill the process.
    internal const int MaxClosureDepth = 64;

    // One counter per thread across all closure types, so cycles through several closure types count too.
    [ThreadStatic]
    internal static int Depth;

    private static class FormatterCache<T>
    {
        public static readonly IMessagePackFormatter<T>? Formatter =
            IsCompilerGeneratedClosure(typeof(T)) ? new ClosureFormatter<T>() : null;
    }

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
                MessagePackSerializer.Serialize(field.FieldType, ref writer, field.GetValue(value), options);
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
