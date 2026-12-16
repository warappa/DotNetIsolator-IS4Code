using System.Reflection;

namespace DotNetIsolator;

/// <summary>Resolves type names received from the guest, without loading anything.</summary>
internal static class GuestTypes
{
    /// <summary>
    /// The type for a name from ClosureFormatterResolver.GetTypeName, if its assembly (and those of
    /// its generic arguments) is already loaded in the host; otherwise null. Never loads assemblies
    /// or runs code of the type.
    /// </summary>
    public static Type? Resolve(string typeName)
        => Type.GetType(typeName, FindLoadedAssembly, typeResolver: null, throwOnError: false);

    private static Assembly? FindLoadedAssembly(AssemblyName name)
        => name.Name == "System.Private.CoreLib"
            ? typeof(object).Assembly
            : AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly => assembly.GetName().Name == name.Name);

    // ECMA, Microsoft, System.Private.CoreLib and the .NET Core framework keys.
    private static readonly HashSet<string> FrameworkPublicKeyTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "b77a5c561934e089", "b03f5f7f11d50a3a", "7cec85d7bea7798e", "cc7b13ffcd2ddd51",
    };

    /// <summary>Whether the type comes from an assembly signed with one of .NET's own keys.</summary>
    public static bool IsFrameworkType(Type type)
    {
        var token = type.Assembly.GetName().GetPublicKeyToken();
        return token is { Length: > 0 }
            && FrameworkPublicKeyTokens.Contains(BitConverter.ToString(token).Replace("-", ""));
    }
}
