using Mono.Cecil;
using Mono.Cecil.Cil;

namespace MeshCore.Web.Tests;

/// <summary>
/// Phase 9, task S-03: the website must reach data only through the REST API (<c>MeshApiClient</c>). Since S-06 it is its
/// own program (<c>MeshCore.Web</c>), whose project references already allow only MeshCore.Contracts and MeshCore.Hosting.
/// This reads the whole compiled website (controllers, filters, view models and the compiled Razor views), method bodies
/// included, and lists every type it uses from the API side, so a reference added by mistake is caught too.
/// </summary>
/// <remarks>
/// Types are judged by the assembly they come from, not their namespace: the message enums keep the
/// <c>MeshCore.Data</c> namespace but live in MeshCore.Contracts, which the website may use. Constants are copied into the
/// code that uses them, so a scan can't see them; the project references catch those.
/// </remarks>
public sealed class WebArchitectureTests
{
    /// <summary>
    /// Assemblies the website may never use: the API program, and the radio, the database and the image processing,
    /// which belong to the API.
    /// </summary>
    private static readonly string[] ForbiddenAssemblies =
    [
        "MeshCore.Api", "MeshCore.Client", "MeshCore.Simulator", "MeshCore.Data", "MeshCore.Data.Sqlite", "MeshCore.Data.MySql", "Microsoft.Data.Sqlite", "MySql.Data", "SkiaSharp",
    ];

    private static readonly string[] ForbiddenAssemblyPrefixes = ["Microsoft.EntityFrameworkCore"];

    [Fact]
    public void Website_code_uses_only_the_api_contracts_and_shared_libraries()
    {
        var website = typeof(WebProgram).Assembly;
        Assert.Equal("MeshCore.Web", website.GetName().Name);
        var violations = Scan(website, _ => true);

        Assert.True(violations.Count == 0,
            "The website must use only MeshApiClient, MeshCore.Contracts, MeshCore.Hosting and MeshCore.Protocol. "
            + "It uses:\n" + string.Join('\n', violations));
    }

    [Fact]
    public void The_scan_does_see_dependencies_inside_method_bodies()
    {
        // Guards against a scan that passes because it looks at nothing: the API side does use the database and radio.
        var api = Scan(typeof(MeshCore.Api.ApiProgram).Assembly, t => TopNamespace(t).StartsWith("MeshCore.Api.Endpoints", StringComparison.Ordinal));

        Assert.Contains(api, v => v.Contains("(MeshCore.Data)", StringComparison.Ordinal));
        Assert.Contains(api, v => v.Contains("MeshCore.Api.Radio.MeshRadio", StringComparison.Ordinal));
    }

    private static List<string> Scan(System.Reflection.Assembly assembly, Func<TypeDefinition, bool> include)
    {
        var path = assembly.Location;
        using var module = ModuleDefinition.ReadModule(path, new ReaderParameters { ReadSymbols = false });
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in module.Types.Where(include))
        {
            foreach (var nested in WithNested(type))
            {
                foreach (var (where, used) in Uses(nested))
                {
                    Check(where, used, found);
                }
            }
        }
        return [.. found];
    }

    private static void Check(string where, TypeReference? used, SortedSet<string> found)
    {
        foreach (var t in Flatten(used))
        {
            var assembly = AssemblyOf(t);
            var bad = ForbiddenAssemblies.Contains(assembly) || ForbiddenAssemblyPrefixes.Any(p => assembly.StartsWith(p, StringComparison.Ordinal));
            if (bad)
            {
                found.Add($"{where} uses {t.FullName} ({assembly})");
            }
        }
    }

    private static IEnumerable<(string Where, TypeReference? Used)> Uses(TypeDefinition type)
    {
        var name = Readable(type);
        yield return (name, type.BaseType);
        foreach (var i in type.Interfaces)
        {
            yield return (name, i.InterfaceType);
        }
        foreach (var a in Attributes(type))
        {
            yield return (name, a);
        }
        foreach (var f in type.Fields)
        {
            yield return ($"{name}.{f.Name}", f.FieldType);
        }
        foreach (var p in type.Properties)
        {
            yield return ($"{name}.{p.Name}", p.PropertyType);
            foreach (var a in Attributes(p))
            {
                yield return ($"{name}.{p.Name}", a);
            }
        }
        foreach (var m in type.Methods)
        {
            var where = $"{name}.{m.Name}";
            yield return (where, m.ReturnType);
            foreach (var a in Attributes(m))
            {
                yield return (where, a);
            }
            foreach (var p in m.Parameters)
            {
                yield return (where, p.ParameterType);
                foreach (var a in Attributes(p))
                {
                    yield return (where, a);
                }
            }
            if (!m.HasBody)
            {
                continue;
            }
            foreach (var v in m.Body.Variables)
            {
                yield return (where, v.VariableType);
            }
            foreach (var h in m.Body.ExceptionHandlers)
            {
                yield return (where, h.CatchType);
            }
            foreach (var i in m.Body.Instructions)
            {
                switch (i.Operand)
                {
                    case TypeReference t:
                        yield return (where, t);
                        break;
                    case MethodReference mr:
                        yield return (where, mr.DeclaringType);
                        yield return (where, mr.ReturnType);
                        foreach (var p in mr.Parameters)
                        {
                            yield return (where, p.ParameterType);
                        }
                        if (mr is GenericInstanceMethod g)
                        {
                            foreach (var arg in g.GenericArguments)
                            {
                                yield return (where, arg);
                            }
                        }
                        break;
                    case FieldReference fr:
                        yield return (where, fr.DeclaringType);
                        yield return (where, fr.FieldType);
                        break;
                }
            }
        }
    }

    /// <summary>Attribute types, and types passed to them (<c>typeof(X)</c>).</summary>
    private static IEnumerable<TypeReference> Attributes(ICustomAttributeProvider provider)
    {
        foreach (var a in provider.CustomAttributes)
        {
            yield return a.AttributeType;
            foreach (var arg in a.ConstructorArguments.Concat(a.Properties.Select(p => p.Argument)).Concat(a.Fields.Select(f => f.Argument)))
            {
                if (arg.Value is TypeReference t)
                {
                    yield return t;
                }
            }
        }
    }

    private static IEnumerable<TypeDefinition> WithNested(TypeDefinition type)
    {
        yield return type;
        foreach (var n in type.NestedTypes.SelectMany(WithNested))
        {
            yield return n;
        }
    }

    /// <summary>A type and everything inside it: generic arguments, array and by-ref element types, modifiers.</summary>
    private static IEnumerable<TypeReference> Flatten(TypeReference? type)
    {
        switch (type)
        {
            case null or GenericParameter:
                yield break;
            case GenericInstanceType g:
                foreach (var t in Flatten(g.ElementType).Concat(g.GenericArguments.SelectMany(Flatten)))
                {
                    yield return t;
                }
                break;
            case TypeSpecification spec: // array, by-ref, pointer, pinned, modifiers
                foreach (var t in Flatten(spec.ElementType))
                {
                    yield return t;
                }
                break;
            default:
                yield return type;
                break;
        }
    }

    private static string AssemblyOf(TypeReference type) => type.Scope switch
    {
        AssemblyNameReference a => a.Name,
        ModuleDefinition m => m.Assembly.Name.Name,
        ModuleReference m => m.Name,
        _ => "?",
    };

    private static string TopNamespace(TypeReference type)
    {
        while (type.DeclaringType is { } outer)
        {
            type = outer;
        }
        return type.Namespace;
    }

    private static string Readable(TypeDefinition type) => TopNamespace(type) == "AspNetCoreGeneratedDocument"
        ? "View " + type.FullName.Replace("AspNetCoreGeneratedDocument.", "", StringComparison.Ordinal)
        : type.FullName;
}
