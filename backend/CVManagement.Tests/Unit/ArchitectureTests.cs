using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Tests.Unit;

/// Controllers may depend only on service and DTO types, never on persistence, and web types stay in
/// Controllers and Extensions.
public sealed class ArchitectureTests
{
    [Fact]
    public void Controllers_HaveNoPersistenceDependencies()
    {
        var assembly = typeof(Program).Assembly;

        var controllers = assembly.GetTypes()
            .Where(t => t.Namespace == "CVManagement.Controllers")
            .ToList();

        Assert.NotEmpty(controllers);

        foreach (var controller in controllers)
        {
            foreach (var parameter in controller.GetConstructors().SelectMany(c => c.GetParameters()))
            {
                Assert.False(
                    parameter.ParameterType.Namespace is "CVManagement.Data" or "CVManagement.Repositories" or "CVManagement.Abstractions"
                        || parameter.ParameterType.Namespace?.StartsWith("CVManagement.Data.") == true
                        || parameter.ParameterType.Namespace?.StartsWith("CVManagement.Repositories.") == true
                        || parameter.ParameterType.Namespace?.StartsWith("CVManagement.Abstractions.") == true,
                    $"{controller.Name} takes {parameter.ParameterType.FullName}, which is a persistence type.");
            }
        }
    }

    /// An equality or ordering predicate over an encrypted column is accepted by EF and answers with
    /// nothing or with ciphertext order, so such a query is a defect rather than a feature. Keeping the
    /// queryable surface inside persistence means every predicate over those columns is reviewable there.
    [Fact]
    public void StoreQuerySurfaces_StayInsidePersistence()
    {
        var assembly = typeof(Program).Assembly;

        var outwardTypes = assembly.GetTypes()
            .Where(t => t.Namespace is not ("CVManagement.Data" or "CVManagement.Repositories"))
            .Where(t => !IsCompilerGenerated(t))
            .ToList();

        Assert.NotEmpty(outwardTypes);

        foreach (var type in outwardTypes)
        {
            foreach (var referenced in PublicSurface(type))
            {
                Assert.False(
                    IsStoreType(referenced),
                    $"{type.FullName} exposes {Describe(referenced)}, which would let callers query the store directly.");
            }
        }
    }

    /// Request, response and MVC types belong to the controllers and the pipeline extensions. A service,
    /// abstraction, repository, validation type or DTO whose public surface takes or returns one (an
    /// HttpRequest, an IActionResult, a CookieOptions) has pulled transport into a layer that should see
    /// only plain values. Program, the composition root, wires the pipeline and is exempt. The Web SDK's
    /// implicit usings import Microsoft.AspNetCore.Http into every file, so a rule over using lines could
    /// not see such a leak; this one reads the compiled types instead.
    [Fact]
    public void WebTypes_StayInControllersAndExtensions()
    {
        var assembly = typeof(Program).Assembly;

        var layeredTypes = assembly.GetTypes()
            .Where(t => t.Namespace?.StartsWith("CVManagement.", StringComparison.Ordinal) == true)
            .Where(t => t.Namespace is not ("CVManagement.Controllers" or "CVManagement.Extensions"))
            .Where(t => !IsCompilerGenerated(t))
            .ToList();

        Assert.NotEmpty(layeredTypes);

        foreach (var type in layeredTypes)
        {
            var surface = PublicSurface(type)
                .Concat(PublicFields(type))
                .Concat(type.GetInterfaces())
                .Append(type.BaseType)
                .OfType<Type>();

            foreach (var referenced in surface.SelectMany(Constituents))
            {
                Assert.False(
                    IsWebType(referenced),
                    $"{type.FullName} exposes {Describe(referenced)}; web types belong in Controllers or Extensions.");
            }
        }
    }

    private static IEnumerable<Type> PublicFields(Type type)
        => type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Select(field => field.FieldType);

    /// A type together with everything it is built from: the element of an array or by-ref parameter and
    /// every generic argument, so Task<IActionResult> is caught as surely as IActionResult.
    private static IEnumerable<Type> Constituents(Type type)
    {
        yield return type;

        if (type.HasElementType)
        {
            foreach (var inner in Constituents(type.GetElementType()!))
            {
                yield return inner;
            }
        }

        if (type.IsGenericType)
        {
            foreach (var inner in type.GetGenericArguments().SelectMany(Constituents))
            {
                yield return inner;
            }
        }
    }

    /// One known exception, older than this rule: AuthService takes Identity's IPasswordHasher<User>.
    /// It hashes passwords and has no request or response in it; wrapping it behind an interface of
    /// the project's own is the way to retire this entry, not adding more to it.
    private static bool IsWebType(Type type)
    {
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;

        return type.Namespace?.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) == true
            && definition.FullName != "Microsoft.AspNetCore.Identity.IPasswordHasher`1";
    }

    private static bool IsCompilerGenerated(Type type)
        => type.IsDefined(typeof(CompilerGeneratedAttribute), false) || type.Name.Contains('<');

    private static IEnumerable<Type> PublicSurface(Type type)
    {
        const BindingFlags Members = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (var constructor in type.GetConstructors(Members))
        {
            foreach (var parameter in constructor.GetParameters())
            {
                yield return parameter.ParameterType;
            }
        }

        foreach (var method in type.GetMethods(Members))
        {
            yield return method.ReturnType;

            foreach (var parameter in method.GetParameters())
            {
                yield return parameter.ParameterType;
            }
        }

        foreach (var property in type.GetProperties(Members))
        {
            yield return property.PropertyType;
        }
    }

    private static string Describe(Type type)
        => type.FullName ?? $"{type.Namespace}.{type.Name} (unbound generic)";

    private static bool IsStoreType(Type type)
    {
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;

        return type.Namespace?.StartsWith("Microsoft.EntityFrameworkCore") == true
            || definition == typeof(IQueryable)
            || definition == typeof(IQueryable<>)
            || definition == typeof(IOrderedQueryable)
            || definition == typeof(IOrderedQueryable<>);
    }
}
