namespace DotNetIsolator;

// Compiled into both the host (DotNetIsolator) and the guest (DotNetIsolator.WasmApp).

/// <summary>
/// Describes an exception thrown in the guest as plain data, so the host can show and recreate it
/// without accepting arbitrary type information from the guest.
/// </summary>
internal sealed class GuestExceptionInfo
{
    /// <summary>Version-neutral assembly-qualified type name (see ClosureFormatterResolver.GetTypeName).</summary>
    public string TypeName { get; set; } = "";

    public string? Message { get; set; }

    public string? StackTrace { get; set; }

    /// <summary>The inner exception, or all inner exceptions of an <see cref="System.AggregateException"/>.</summary>
    public GuestExceptionInfo[]? InnerExceptions { get; set; }

    // Exceptions don't form cycles in practice, but guest data must not exhaust the stack.
    internal const int MaxDepth = 32;

    public static GuestExceptionInfo Describe(System.Exception exception, int depth = 0)
    {
        var inner = exception is System.AggregateException aggregate
            ? aggregate.InnerExceptions.ToArray()
            : exception.InnerException is { } single ? new[] { single } : null;

        return new GuestExceptionInfo
        {
            TypeName = ClosureFormatterResolver.GetTypeName(exception.GetType()),
            Message = exception.Message,
            StackTrace = exception.StackTrace,
            InnerExceptions = inner is null || depth >= MaxDepth
                ? null
                : inner.Select(e => Describe(e, depth + 1)).ToArray(),
        };
    }
}
