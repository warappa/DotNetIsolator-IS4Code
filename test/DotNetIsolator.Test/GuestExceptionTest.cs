using DotNetIsolator.Test;
using Xunit;

namespace DotNetIsolator;

public class GuestExceptionTest : IDisposable
{
    private readonly IsolatedRuntime _runtime;

    public GuestExceptionTest()
    {
        _runtime = new IsolatedRuntime(SharedHost.Instance);
    }

    [Fact]
    public void FrameworkExceptionIsRecreatedAsInnerException()
    {
        var ex = Assert.Throws<IsolatedException>(() =>
            _runtime.Invoke(static () => throw new InvalidOperationException("boom")));

        var inner = Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Equal("boom", inner.Message);
        Assert.StartsWith("System.InvalidOperationException, System.Private.CoreLib", ex.GuestExceptionTypeName);
        Assert.False(string.IsNullOrEmpty(ex.GuestStackTrace));
        Assert.Equal(ex.GuestStackTrace, inner.Data[IsolatedException.GuestStackTraceDataKey]);
        Assert.NotNull(ex.InnerExceptionObject);
    }

    [Fact]
    public void InnerExceptionsAreRecreated()
    {
        var ex = Assert.Throws<IsolatedException>(() =>
            _runtime.Invoke(static () => throw new InvalidOperationException("outer", new FormatException("inner"))));

        var outer = Assert.IsType<InvalidOperationException>(ex.InnerException);
        var inner = Assert.IsType<FormatException>(outer.InnerException);
        Assert.Equal("inner", inner.Message);
    }

    [Fact]
    public void AggregateExceptionKeepsAllInnerExceptions()
    {
        var ex = Assert.Throws<IsolatedException>(() =>
            _runtime.Invoke(static () => throw new AggregateException("many", new FormatException("a"), new TimeoutException("b"))));

        var aggregate = Assert.IsType<AggregateException>(ex.InnerException);
        Assert.Collection(aggregate.InnerExceptions,
            e => Assert.IsType<FormatException>(e),
            e => Assert.IsType<TimeoutException>(e));
    }

    [Fact]
    public void OwnExceptionTypeIsNotRecreatedByDefault()
    {
        var ex = Assert.Throws<IsolatedException>(() =>
            _runtime.Invoke(static () => throw new OwnException("custom")));

        // Same message, but not an instance of a type the host wasn't allowed to create.
        Assert.Equal(typeof(Exception), ex.InnerException!.GetType());
        Assert.Equal("custom", ex.InnerException.Message);
        Assert.Contains("+OwnException", ex.GuestExceptionTypeName);
        Assert.Equal(ex.GuestExceptionTypeName, ex.InnerException.Data[IsolatedException.GuestExceptionTypeDataKey]);
    }

    [Fact]
    public void OwnExceptionTypeIsRecreatedIfAllowed()
    {
        using var runtime = new IsolatedRuntime(SharedHost.Instance, new IsolatedRuntimeOptions
        {
            AllowGuestType = type => type == typeof(OwnException),
        });
        var ex = Assert.Throws<IsolatedException>(() =>
            runtime.Invoke(static () => throw new OwnException("custom")));

        var own = Assert.IsType<OwnException>(ex.InnerException);
        Assert.Equal("custom", own.Message);
    }

    public void Dispose()
    {
        ((IDisposable)_runtime).Dispose();
    }

    private class OwnException : Exception
    {
        public OwnException(string message) : base(message)
        {
        }
    }
}
