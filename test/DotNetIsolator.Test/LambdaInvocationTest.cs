using DotNetIsolator.Test;
using System.Runtime.InteropServices;
using MessagePack;
using Xunit;

namespace DotNetIsolator;

public class LambdaInvocationTest : IDisposable
{
    private readonly IsolatedRuntime _runtime;

    public LambdaInvocationTest()
    {
        _runtime = new IsolatedRuntime(SharedHost.Instance);
    }

    [Fact]
    public void CanInvokeLambda_Static_Void()
    {
        _runtime.Invoke(static () => { });
    }

    [Fact]
    public void CanInvokeLambda_Static_IntReturning()
    {
        Assert.Equal(123, _runtime.Invoke(static () => 123));
    }

    [Fact]
    public void CanInvokeLambda_Capturing()
    {
        var capturedValue = 123;
        Assert.Equal(123, _runtime.Invoke(() => capturedValue));
    }

    [Fact]
    public void CanInvokeLambda_Capturing_Complex()
    {
        var intVal = 123;
        var boolVal = true;
        var complexVal = new Person { Name = "SomeName", Hobbies = new List<string> { "H1", "H2" } };
        var expectedResult = $"[intVal={intVal}][boolVal={boolVal}][complexVal={complexVal}][arch=Wasm]";

        Assert.Equal(expectedResult,
            _runtime.Invoke(() => $"[intVal={intVal}][boolVal={boolVal}][complexVal={complexVal}][arch={RuntimeInformation.OSArchitecture}]"));
    }

    [Fact]
    public void CanInvokeFuncWithParameter()
    {
        Assert.Equal(42, _runtime.Invoke(static (int x) => x * 2, 21));
    }

    [Fact]
    public void CanInvokeFuncWithFiveParameters()
    {
        Assert.Equal("1|True|c|4.5|e", _runtime.Invoke(
            static (int a, bool b, char c, double d, string e) => $"{a}|{b}|{c}|{d.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{e}",
            1, true, 'c', 4.5, "e"));
    }

    [Fact]
    public void CanInvokeActionWithParametersAndCapturedVariable()
    {
        var sum = 0;
        _runtime.Invoke((int a, int b) => { sum = a + b; }, 2, 3);
        Assert.Equal(5, sum);
    }

    [Fact]
    public void CanInvokeFuncWithParameterAndCapturedVariable()
    {
        var factor = 3;
        Assert.Equal(12, _runtime.Invoke((int x) => x * factor, 4));
    }

    [Fact]
    public void ParametersArePassedByValue()
    {
        // Like any argument, the list is copied into the guest; the guest's changes stay there.
        var list = new List<int>();
        _runtime.Invoke(static (List<int> l) => l.Add(1), list);
        Assert.Empty(list);
    }

    [Fact]
    public void CanInvokeLambda_CapturingOuterLocal_InLoop()
    {
        // The closure is created once, outside the loop, so the compiler caches the lambda's
        // delegate in a field of the closure (<>9__N). That field must not be serialized.
        var capturedValue = 123;
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(124, _runtime.Invoke(() => capturedValue + 1));
        }
    }

    [Fact]
    public void CanInvokeLambda_CapturingFromNestedScopes_InLoop()
    {
        // Two closure classes: the inner one references the outer one (CS$<>8__locals),
        // and the delegate cache field sits on the inner one.
        var outerValue = 100;
        for (var i = 0; i < 3; i++)
        {
            var innerValue = i;
            for (var j = 0; j < 2; j++)
            {
                Assert.Equal(100 + i, _runtime.Invoke(() => outerValue + innerValue));
            }
        }
    }

    [Fact]
    public void CapturedVariableIsWrittenBack()
    {
        var j = 0;
        for (var i = 0; i < 3; i++)
        {
            _runtime.Invoke(() => { j++; });
        }
        Assert.Equal(3, j);
    }

    [Fact]
    public void SameDelegateSeesCurrentHostValues()
    {
        var limit = 10;
        Func<int> read = () => limit;
        Assert.Equal(10, _runtime.Invoke(read));
        limit = 20;
        Assert.Equal(20, _runtime.Invoke(read));
    }

    [Fact]
    public void SameDelegateSeesCurrentHostValuesOfOuterScope()
    {
        // The guest copy of the closure is reused across calls; its outer scope's closure must be
        // refreshed too.
        var outer = 1;
        Func<int>? read = null;
        {
            var inner = 10;
            read = () => outer + inner;
        }
        Assert.Equal(11, _runtime.Invoke(read));
        outer = 2;
        Assert.Equal(12, _runtime.Invoke(read));
    }

    [Fact]
    public void GuestCopyIsRefreshedAfterGuestChanges()
    {
        var j = 0;
        Action increment = () => { j++; };
        _runtime.Invoke(increment);
        j = 100;
        _runtime.Invoke(increment);
        Assert.Equal(101, j);
    }

    [Fact]
    public void CapturedVariablesOfNestedScopesAreWrittenBack()
    {
        var outer = 0;
        for (var i = 0; i < 3; i++)
        {
            var inner = 0;
            _runtime.Invoke(() => { outer++; inner += 10; });
            Assert.Equal(10, inner);
        }
        Assert.Equal(3, outer);
    }

    [Fact]
    public void WriteBackHappensBeforeExceptionPropagates()
    {
        // No Assert.Throws(() => ...): that lambda would capture "this" (for _runtime) into the
        // same closure as j, and the test class can't be copied into the guest.
        var runtime = _runtime;
        var j = 0;
        IsolatedException? caught = null;
        try
        {
            runtime.Invoke(() =>
            {
                j = 5;
                throw new InvalidOperationException("after assignment");
            });
        }
        catch (IsolatedException ex)
        {
            caught = ex;
        }
        Assert.NotNull(caught);
        Assert.Equal(5, j);
    }

    [Fact]
    public void CapturedObjectVariableReceivesGuestCopy()
    {
        var list = new List<int> { 1 };
        var alias = list;
        _runtime.Invoke(() => list.Add(2));

        Assert.Equal(new[] { 1, 2 }, list);
        // The variable was assigned the guest's copy; other references keep the original object.
        Assert.Equal(new[] { 1 }, alias);
    }

    [Fact]
    public void InterfaceTypedVariableIsWrittenBack()
    {
        IList<int> list = new List<int>();
        _runtime.Invoke(() => list.Add(1));

        Assert.IsType<List<int>>(list);
        Assert.Equal(new[] { 1 }, list);
    }

    [Fact]
    public void ObjectTypedVariableKeepsItsRuntimeType()
    {
        object number = 5;
        _runtime.Invoke(() => { number = (int)number + 1; });

        // Without type information this would come back as a byte.
        Assert.IsType<int>(number);
        Assert.Equal(6, number);
    }

    [Fact]
    public void VariableHoldingDerivedTypeIsWrittenBack()
    {
        Animal animal = new Dog { Name = "Rex" };
        _runtime.Invoke(() => { animal.Name = "Max"; });

        var dog = Assert.IsType<Dog>(animal);
        Assert.Equal("Max", dog.Name);
    }

    [Fact]
    public void VariableOfDeclaredTypeIsWrittenBackEvenIfNullOnHost()
    {
        List<int>? list = null;
        _runtime.Invoke(() => { list = new List<int> { 1 }; });

        Assert.Equal(new[] { 1 }, list);
    }

    [Fact]
    public void VariableSetToNullIsWrittenBack()
    {
        Animal? animal = new Dog();
        _runtime.Invoke(() => { animal = null; });

        Assert.Null(animal);
    }

    [Fact]
    public void NewTypeAssignedInGuestIsRejectedByDefault()
    {
        // No Assert.Throws(() => ...): that lambda would share the closure and capture the runtime.
        var runtime = _runtime;
        Animal animal = new Dog { Name = "Rex" };
        var otherVariable = 0;
        IsolatedException? caught = null;
        try
        {
            runtime.Invoke(() =>
            {
                animal = new Cat { Name = "Tom" };
                otherVariable = 1;
            });
        }
        catch (IsolatedException ex)
        {
            caught = ex;
        }

        Assert.NotNull(caught);
        Assert.Contains("'animal'", caught!.Message);
        Assert.Contains("+Cat", caught.Message);
        // The rejected variable keeps its host value; the others are written back.
        Assert.IsType<Dog>(animal);
        Assert.Equal(1, otherVariable);
    }

    [Fact]
    public void NewTypeAssignedInGuestIsAcceptedIfAllowed()
    {
        using var runtime = new IsolatedRuntime(SharedHost.Instance, new IsolatedRuntimeOptions
        {
            AllowGuestType = type => type == typeof(Cat),
        });
        Animal animal = new Dog { Name = "Rex" };
        runtime.Invoke(() => { animal = new Cat { Name = "Tom" }; });

        var cat = Assert.IsType<Cat>(animal);
        Assert.Equal("Tom", cat.Name);
    }

    [Fact]
    public void ClosureCapturingItselfFailsClearly()
    {
        // A cycle through the closure: must be an exception, not a stack overflow that kills the process.
        object? self = null;
        Action action = () => { _ = self; };
        self = action.Target;
        Assert.ThrowsAny<MessagePackSerializationException>(() => _runtime.Invoke(action));
    }

    [Fact]
    public void CapturedDelegateIsStillRejected()
    {
        // A delegate the user deliberately captures is real state that can't be copied into
        // the sandbox, so it must still fail clearly rather than being silently dropped.
        Func<int> capturedDelegate = () => 1;
        Assert.ThrowsAny<MessagePackSerializationException>(() => _runtime.Invoke(() => capturedDelegate()));
    }

    [Fact]
    public void ClosureWithReferenceTypeIsRefreshedEvenIfHostStateIsUnchanged()
    {
        // The guest keeps a reference to its copy of the list and changes it between our calls.
        // The host's state equals the last write-back, but the guest copy is not what the host
        // has, so the refresh must not be skipped for reference types.
        var list = new List<int>();
        Action add = () =>
        {
            GuestStash.SavedList ??= list;
            list.Add(1);
        };
        _runtime.Invoke(add);
        _runtime.Invoke(static () => GuestStash.SavedList!.Add(99));
        _runtime.Invoke(add);

        Assert.Equal(new[] { 1, 1 }, list);
    }

    [Fact]
    public void CallbackChangeDuringCallReachesGuestOnNextCall()
    {
        // During call 1 the callback sets k on the host; the guest doesn't change k, so the host
        // keeps 50 and no longer matches the guest state read back after call 1. Call 2 must
        // refresh the cached guest copy instead of skipping the refresh.
        var j = 0;
        var k = 0;
        _runtime.RegisterCallback("set", () => k = 50);
        Func<int> readK = () =>
        {
            j++;
            DotNetIsolatorHost.Invoke("set");
            return k;
        };

        Assert.Equal(0, _runtime.Invoke(readK));
        Assert.Equal(50, k);
        Assert.Equal(50, _runtime.Invoke(readK));
        Assert.Equal(2, j);
    }

    [Fact]
    public void CanInvokeLambdasOfSameNamedNestedTypesInOneRuntime()
    {
        // The compiler puts non-capturing lambdas into a nested class "<>c" of each class, so the
        // class lookup must tell these apart by their declaring types.
        Assert.Equal(1, _runtime.Invoke(FirstLambdaHolder.Get()));
        Assert.Equal(2, _runtime.Invoke(SecondLambdaHolder.Get()));
        Assert.Equal(3, _runtime.Invoke(SecondLambdaHolder.Nested.Get()));
    }

    private abstract class Animal
    {
        public string? Name { get; set; }
    }

    private class Dog : Animal
    {
    }

    private class Cat : Animal
    {
    }

    /// <summary>State that lives in the guest across calls (each runtime has its own statics).</summary>
    private static class GuestStash
    {
        public static List<int>? SavedList;
    }

    private static class FirstLambdaHolder
    {
        public static Func<int> Get() => static () => 1;
    }

    private static class SecondLambdaHolder
    {
        public static Func<int> Get() => static () => 2;

        public static class Nested
        {
            public static Func<int> Get() => static () => 3;
        }
    }

    public void Dispose()
    {
        ((IDisposable)_runtime).Dispose();
    }

    private class Person
    {
        public string? Name { get; set; }
        public List<string>? Hobbies { get; set; }

        public override string ToString()
        {
            return $"{Name} with hobbies {string.Join(",", Hobbies ?? Enumerable.Empty<string>())}";
        }
    }
}
