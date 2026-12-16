using System.Reflection;

namespace DotNetIsolator;

/// <summary>
/// An error in an isolated runtime, most often an exception thrown by code running in the guest.
/// <para>
/// For a guest exception, <see cref="Exception.Message"/> is the guest exception's full text, and
/// <see cref="Exception.InnerException"/> is a host-side copy of it: of the same type if the host
/// may create that type (see <see cref="IsolatedRuntimeOptions.AllowGuestType"/>; exception types
/// of .NET itself are always allowed), otherwise a plain <see cref="Exception"/> with the same
/// message. Only the type, message and inner exceptions are copied, not other properties.
/// </para>
/// </summary>
public class IsolatedException : Exception
{
    /// <summary>Key in <see cref="Exception.Data"/> of each host-side copy: its guest stack trace.</summary>
    public const string GuestStackTraceDataKey = "DotNetIsolator.GuestStackTrace";

    /// <summary>Key in <see cref="Exception.Data"/> of each host-side copy: its guest type name.</summary>
    public const string GuestExceptionTypeDataKey = "DotNetIsolator.GuestExceptionType";

    /// <summary>The guest exception itself, still in the guest.</summary>
    public IsolatedObject? InnerExceptionObject { get; }

    /// <summary>The guest exception's type name (assembly-qualified, without versions), if known.</summary>
    public string? GuestExceptionTypeName { get; }

    /// <summary>The guest exception's stack trace, if known.</summary>
    public string? GuestStackTrace { get; }

    internal IsolatedException()
    {
    }

    public IsolatedException(string? message) : base(message)
    {
    }

    private IsolatedException(string? message, Exception? innerException, IsolatedObject innerExceptionObject, GuestExceptionInfo? info)
        : base(message, innerException)
    {
        InnerExceptionObject = innerExceptionObject;
        GuestExceptionTypeName = info?.TypeName;
        GuestStackTrace = info?.StackTrace;
    }

    /// <summary>Creates the exception for a guest exception and its description (null if it couldn't be described).</summary>
    internal static IsolatedException FromGuest(string? message, IsolatedObject exceptionObject, GuestExceptionInfo? info, Func<Type, bool>? allowGuestType)
        => new(message, info is null ? null : Recreate(info, allowGuestType, depth: 0), exceptionObject, info);

    private static Exception Recreate(GuestExceptionInfo info, Func<Type, bool>? allowGuestType, int depth)
    {
        var inner = info.InnerExceptions is { } infos && depth < GuestExceptionInfo.MaxDepth
            ? infos.Select(i => Recreate(i, allowGuestType, depth + 1)).ToArray()
            : Array.Empty<Exception>();

        var exception = TryCreate(info, inner, allowGuestType) ?? new Exception(info.Message, inner.FirstOrDefault());
        exception.Data[GuestStackTraceDataKey] = info.StackTrace;
        exception.Data[GuestExceptionTypeDataKey] = info.TypeName;
        return exception;
    }

    /// <summary>An instance of the guest exception's type, if the host may create it; otherwise null.</summary>
    private static Exception? TryCreate(GuestExceptionInfo info, Exception[] inner, Func<Type, bool>? allowGuestType)
    {
        var type = GuestTypes.Resolve(info.TypeName);
        if (type is null
            || !typeof(Exception).IsAssignableFrom(type)
            || type.IsAbstract
            || !(GuestTypes.IsFrameworkType(type) || allowGuestType?.Invoke(type) == true))
        {
            return null;
        }

        try
        {
            if (type == typeof(AggregateException))
            {
                return new AggregateException(info.Message, inner);
            }
            if (inner.Length > 0 && type.GetConstructor(new[] { typeof(string), typeof(Exception) }) is { } withInner)
            {
                return (Exception)withInner.Invoke(new object?[] { info.Message, inner[0] });
            }
            // Keeping the type matters more for catch clauses than keeping the inner exception.
            if (type.GetConstructor(new[] { typeof(string) }) is { } withMessage)
            {
                return (Exception)withMessage.Invoke(new object?[] { info.Message });
            }
        }
        catch (TargetInvocationException)
        {
            // The constructor rejected the message; fall back to a plain Exception.
        }
        return null;
    }
}
