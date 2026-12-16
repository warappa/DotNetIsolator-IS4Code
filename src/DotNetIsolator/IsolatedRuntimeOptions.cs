namespace DotNetIsolator;

/// <summary>Settings for an <see cref="IsolatedRuntime"/>.</summary>
public sealed class IsolatedRuntimeOptions
{
    /// <summary>
    /// Decides which additional types the host may instantiate from data the guest sends.
    /// <para>
    /// Instantiating a type the guest chooses is a deserialization risk, so by default the host
    /// only creates types it already knows are expected. When a lambda assigns a captured variable
    /// declared as <see cref="object"/>, an interface or a non-sealed class, the guest's value is
    /// accepted if its type is the variable's declared type or the type the variable held on the
    /// host before the call. Any other type is passed to this predicate; without one, or if it
    /// returns <c>false</c>, the variable keeps its host value and the call throws an
    /// <see cref="IsolatedException"/> after the lambda has run.
    /// </para>
    /// <para>
    /// Only types of assemblies already loaded in the host are considered.
    /// </para>
    /// </summary>
    public Func<Type, bool>? AllowGuestType { get; set; }
}
