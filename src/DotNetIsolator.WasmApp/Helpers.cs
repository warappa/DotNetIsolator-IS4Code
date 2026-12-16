using MessagePack;
using MessagePack.Resolvers;
using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;

namespace DotNetIsolator.WasmApp;

public static class Helpers
{
    // Closures need their own formatter: the compiler's delegate cache fields can't be serialized.
    private static readonly MessagePackSerializerOptions SerializeOptions =
        ContractlessStandardResolverAllowPrivate.Options.WithResolver(
            CompositeResolver.Create(
                ClosureFormatterResolver.Instance,
                ContractlessStandardResolverAllowPrivate.Instance));

    public static unsafe object? Deserialize<T>(byte* value, int valueLength)
    {
        var memory = new UnmanagedMemoryManager(value, valueLength).Memory;
        return Deserialize<T>(memory);
    }

    internal static unsafe object? Deserialize<T>(Memory<byte> value)
    {
        var result = MessagePackSerializer.Typeless.Deserialize(value, TypelessContractlessStandardResolver.Options);

        if (result != null && result is not T)
        {
            throw new ArgumentException($"Could not deserialize as {typeof(T)}, got {result.GetType()} instead.", nameof(value));
        }

        // Console.WriteLine($"Deserialized value of type {result?.GetType().FullName} with value {result}");
        return result;
    }

    public static byte[] Serialize(object value)
    {
        // TODO: Should we really be pinning the result value here, or is it safe to return
        // a MonoObject* to unmanaged code and then use mono_gchandle_new(..., true) from there?
        return MessagePackSerializer.Serialize(value, SerializeOptions);
    }

    private static readonly ConcurrentDictionary<Type, Dictionary<string, FieldInfo>> ClosureFieldsByType = new();

    /// <summary>
    /// Assigns the host's current values of captured variables to an existing guest closure, so a
    /// closure copied on an earlier call can be reused. <paramref name="state"/> is the closure as
    /// the host's ClosureFormatter writes it: a map of field name to value.
    /// </summary>
    public static void RefreshClosure(object closure, byte[] state)
    {
        var reader = new MessagePackReader(state);
        RefreshClosure(ref reader, closure);
    }

    private static void RefreshClosure(ref MessagePackReader reader, object closure)
    {
        var fields = ClosureFieldsByType.GetOrAdd(closure.GetType(), static type =>
            ClosureFormatterResolver.GetStateFields(type).ToDictionary(field => field.Name));

        var count = reader.ReadMapHeader();
        for (var i = 0; i < count; i++)
        {
            var name = reader.ReadString();
            if (name is null || !fields.TryGetValue(name, out var field))
            {
                reader.Skip();
                continue;
            }

            if (ClosureFormatterResolver.IsCompilerGeneratedClosure(field.FieldType)
                && !reader.IsNil
                && field.GetValue(closure) is { } outer)
            {
                // The outer scope's closure: update in place, like the host does on write-back.
                RefreshClosure(ref reader, outer);
            }
            else
            {
                // Same options as for the initial copy (Deserialize<T>), so values arrive identically.
                field.SetValue(closure, MessagePackSerializer.Deserialize(field.FieldType, ref reader, TypelessContractlessStandardResolver.Options));
            }
        }
    }

    public static void GetMemberHandle(object member, ref MemberTypes memberType, ref IntPtr handle)
    {
        memberType = (member as MemberInfo)?.MemberType ?? 0;
        switch (member)
        {
            case Type type:
                handle = type.TypeHandle.Value;
                break;
            case MethodBase method:
                handle = method.MethodHandle.Value;
                break;
            case FieldInfo field:
                handle = field.FieldHandle.Value;
                break;
            default:
                handle = IntPtr.Zero;
                break;
        }
    }

    sealed unsafe class UnmanagedMemoryManager : MemoryManager<byte>
    {
        readonly byte* _pointer;
        readonly int _length;

        public UnmanagedMemoryManager(byte* pointer, int length)
        {
            if (length < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(length));
            }
            _pointer = pointer;
            _length = length;
        }

        public override Span<byte> GetSpan() => new Span<byte>(_pointer, _length);

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            if (elementIndex < 0 || elementIndex >= _length)
            {
                throw new ArgumentOutOfRangeException(nameof(elementIndex));
            }
            return new MemoryHandle(_pointer + elementIndex);
        }

        public override void Unpin()
        {

        }

        protected override void Dispose(bool disposing)
        {

        }
    }
}
