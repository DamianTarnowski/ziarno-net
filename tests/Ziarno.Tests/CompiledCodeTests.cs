using System.Reflection;
using System.Runtime.CompilerServices;

namespace Ziarno.Tests;

/// <summary>
/// Forces JIT compilation of every method in the Ziarno assemblies and the test assembly. Reason: in Release, the C# compiler from
/// SDK 11.0.100 generates invalid IL for a <c>switch</c> statement over a union in which every branch, including
/// <c>case null</c>, ends with <c>return</c> or <c>throw</c> and no code follows the statement. In Debug the method works; in Release
/// the first call ends with <see cref="InvalidProgramException"/>. The test assembly is checked together with the libraries, because
/// it contains unions and the code that the tool generator emits into applications. The test is meaningful in the Release
/// configuration (<c>dotnet test -c Release</c>), in which the packages are built; in Debug it always passes.
/// </summary>
public sealed class CompiledCodeTests
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    [Fact]
    public void Every_method_of_the_Ziarno_assemblies_compiles_to_valid_code()
    {
        var tests = typeof(CompiledCodeTests).Assembly;
        List<Assembly> assemblies = [tests];
        foreach (var reference in tests.GetReferencedAssemblies())
        {
            // The generator (netstandard2.0, Roslyn) runs in the compiler, not in the application.
            if (reference.Name is { } name && name.StartsWith("Ziarno", StringComparison.Ordinal) && name != "Ziarno.Generators")
            {
                assemblies.Add(Assembly.Load(reference));
            }
        }

        List<string> invalid = [];
        var prepared = 0;
        var skipped = 0;
        foreach (var assembly in assemblies)
        {
            foreach (var type in assembly.GetTypes())
            {
                MethodBase[] methods = [.. type.GetMethods(All), .. type.GetConstructors(All)];
                foreach (var method in methods)
                {
                    if (method.IsAbstract || method.GetMethodBody() is null)
                    {
                        continue;
                    }

                    try
                    {
                        if (method.ContainsGenericParameters)
                        {
                            // Canonical form for reference types: every generic parameter = object.
                            var typeArguments = type.IsGenericTypeDefinition ? type.GetGenericArguments().Length : 0;
                            var methodArguments = method.IsGenericMethodDefinition ? method.GetGenericArguments().Length : 0;
                            RuntimeTypeHandle[] instantiation = [.. Enumerable.Repeat(typeof(object).TypeHandle, typeArguments + methodArguments)];
                            RuntimeHelpers.PrepareMethod(method.MethodHandle, instantiation);
                        }
                        else
                        {
                            RuntimeHelpers.PrepareMethod(method.MethodHandle);
                        }

                        prepared++;
                    }
                    catch (InvalidProgramException)
                    {
                        invalid.Add($"{assembly.GetName().Name}: {type.FullName}.{method.Name}");
                    }
                    catch (Exception e) when (e is ArgumentException or TypeLoadException or NotSupportedException or BadImageFormatException
                        or FileNotFoundException or MissingMethodException or InvalidOperationException or System.Security.VerificationException)
                    {
                        // Generic parameter constraints, a `ref struct` as an argument and similar: this form cannot be compiled ahead of time;
                        // the method is compiled at its first real use.
                        skipped++;
                    }
                }
            }
        }

        Assert.True(assemblies.Count >= 6, $"Too few Ziarno assemblies ({assemblies.Count}); the check verifies nothing.");
        Assert.True(prepared > 5000, $"Too few compiled methods ({prepared}); the check verifies nothing.");
        Assert.True(
            invalid.Count == 0,
            $"Invalid IL in {invalid.Count} methods ({prepared} compiled, {skipped} skipped). "
            + "The most common cause: a switch statement over a union with only return branches and case null; change it to a switch expression "
            + "or to branches with break and a return after the statement.\n" + string.Join("\n", invalid));
    }
}
