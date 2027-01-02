using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using CVManagement.Abstractions;
using CVManagement.Services;
using Microsoft.EntityFrameworkCore;

namespace CVManagement.Tests.Unit;

/// The project is layered by folder. These tests are what keeps the layers apart, because the
/// compiler sees one assembly.
public sealed class ArchitectureTests
{
    /// The other folders that the files of each folder may use. Validation is open to all of them,
    /// and Program.cs, which wires everything, is not listed.
    private static readonly Dictionary<string, string[]> Layers = new()
    {
        ["Abstractions"] = ["DTOs", "Entities"],
        ["Controllers"] = ["DTOs", "Extensions", "Results", "Services"],
        ["Data"] = ["Abstractions", "Entities"],
        ["DTOs"] = [],
        ["Entities"] = [],
        ["Extensions"] = ["Abstractions", "Results"],
        ["Repositories"] = ["Abstractions", "Data", "DTOs", "Entities"],
        ["Results"] = [],
        ["Services"] = ["Abstractions", "DTOs", "Entities", "Results"],
        ["Validation"] = [],
    };

    [Fact]
    public void EachFolder_UsesOnlyWhatTheTableAllows()
    {
        var folders = string.Join('|', Layers.Keys);
        var use = new Regex($@"CVManagement\.(?<to>{folders})\b|(?<![\w.])(?<to>{folders})\s*[.;]");

        AssertNoUse(SourceLines([.. Layers.Keys])
            .SelectMany(l => use.Matches(l.Text).Select(m => (l.Folder, l.File, To: m.Groups["to"].Value)))
            .Where(u => u.To != u.Folder && u.To != "Validation" && !Layers[u.Folder].Contains(u.To)));
    }

    /// The table reads names, so a type must not be usable without naming its folder: through a
    /// folder the table does not know, a namespace that is not the folder's, or a global using, which
    /// the project file can also hold.
    [Fact]
    public void EveryFile_IsInAFolderOfTheTable_AndInItsNamespace()
    {
        var files = SourceLines("").Where(l => l is not { Folder: "", File: "Program.cs" }).GroupBy(l => (l.Folder, l.File));

        Assert.All(files, file =>
        {
            Assert.Contains(file.Key.Folder, Layers.Keys);
            Assert.Equal([$"namespace CVManagement.{file.Key.Folder};"],
                file.Select(l => l.Text.Trim()).Where(line => line.StartsWith("namespace ", StringComparison.Ordinal)));
        });
        Assert.DoesNotContain(SourceLines(""), l => l.Text.Contains("global using"));
        Assert.DoesNotContain("<Using", File.ReadAllText(Path.Combine(ProjectFolder(), "CVManagement.csproj")));
    }

    /// The table forbids naming an entity in these two layers. A controller could still be handed
    /// one, by a service or inside what it returns, and use it without the name.
    [Fact]
    public void NothingAControllerOrDtoCanReach_IsAnEntity()
    {
        var reached = new HashSet<Type>();
        var open = new Queue<Type>(typeof(Program).Assembly.GetTypes()
            .Where(t => t.Namespace is "CVManagement.Controllers" or "CVManagement.DTOs"));

        while (open.TryDequeue(out var type))
        {
            if (type.Namespace?.StartsWith("CVManagement.", StringComparison.Ordinal) == true && reached.Add(type))
            {
                foreach (var next in WholeSurface(type))
                {
                    open.Enqueue(next);
                }
            }
        }

        Assert.Contains(typeof(IAuthService), reached);
        Assert.DoesNotContain(reached, t => t.Namespace == "CVManagement.Entities");
    }

    /// Each package stays behind the files that wrap it, and settings are read only where startup
    /// checks them.
    [Theory]
    [InlineData(@"Microsoft\.EntityFrameworkCore|Microsoft\.Data|System\.Data", "Data", "Repositories")]
    [InlineData("MailKit|MimeKit", "Program.cs", "SmtpEmailService.cs")]
    [InlineData(@"I?Configuration\w*", "Program.cs")]
    public void APackage_IsNamedOnlyInItsPlaces(string names, params string[] places)
        => Assert.Equal(places, SourceLines("")
            .Where(l => Regex.IsMatch(l.Text, $@"\b({names})\b"))
            .Select(l => places.Contains(l.Folder) ? l.Folder : places.Contains(l.File) ? l.File : $"{l.Folder}/{l.File}")
            .Distinct().Order());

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
            foreach (var referenced in WholeSurface(type))
            {
                Assert.False(
                    IsWebType(referenced),
                    $"{type.FullName} exposes {Describe(referenced)}; web types belong in Controllers or Extensions.");
            }
        }
    }

    /// The tenant reaches these layers as ICurrentTenant and in no other way. The test above reads
    /// public surfaces; a private field or a line inside a method would get past it, so this reads
    /// the source. Four web namespaces are imported everywhere, so their types are looked for by name.
    [Fact]
    public void InnerLayers_KnowNothingOfTheRequest()
    {
        var web = typeof(Program).Assembly.GetReferencedAssemblies()
            .Where(a => a.Name!.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal))
            .SelectMany(a => Assembly.Load(a).GetExportedTypes())
            .Where(t => t.Namespace is "Microsoft.AspNetCore.Builder" or "Microsoft.AspNetCore.Hosting"
                or "Microsoft.AspNetCore.Http" or "Microsoft.AspNetCore.Routing")
            .Select(t => t.Name.Split('`')[0])
            .Where(name => name != "Results") // In this project the bare word is the folder.
            .ToHashSet();

        Assert.Superset(new HashSet<string> { "HttpContext", "StatusCodes", "IFormFile", "CookieOptions", "WebApplication" }, web);
        AssertNoUse(SourceLines([.. Layers.Keys.Except(["Controllers", "Extensions"])])
            .SelectMany(l => Regex.Matches(l.Text, @"Microsoft\.AspNetCore(?!\.Identity\b)|\w+").Select(m => (l.Folder, l.File, To: m.Value)))
            .Where(u => web.Contains(u.To) || u.To is "Microsoft.AspNetCore" or "AsyncLocal" or "ThreadLocal" or "ThreadStatic"));
    }

    [Fact]
    public void TheCurrentTenant_HasOneImplementation_InExtensions_WithNothingStatic()
    {
        var implementation = Assert.Single(typeof(Program).Assembly.GetTypes(), t => t.IsClass && t.IsAssignableTo(typeof(ICurrentTenant)));

        Assert.Equal("CVManagement.Extensions", implementation.Namespace);
        Assert.Empty(implementation.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic));
    }

    /// Everything that could go around the tenant filter. The two files with SQL of their own handle an
    /// account's lock, sessions and links, and no candidate or degree.
    [Fact]
    public void NothingGoesAroundTheTenantFilter()
    {
        var project = SourceLines("").ToList();
        var sql = project.Where(l => Regex.IsMatch(l.Text, @"\b(ExecuteSql|FromSql|SqlQuery)\w*|\b(GetDbConnection|SqlCommand|CreateCommand)\b"))
            .Select(l => l.File).Distinct().Order().ToArray();

        // A command made from a query has the filter in it, as long as nobody changes its text.
        Assert.Equal(["CvReader.cs"], project.Where(l => l.Text.Contains("CreateDbCommand")).Select(l => l.File).Distinct());
        Assert.DoesNotContain(project, l => Regex.IsMatch(l.Text, @"\bCommandText\s*\+?="));

        Assert.DoesNotContain(project, l => l.Text.Contains("IgnoreQueryFilters"));
        Assert.Equal(["AccountRows.cs", "AccountTransaction.cs"], sql);
        Assert.DoesNotContain(project, l => sql.Contains(l.File) && Regex.IsMatch(l.Text, "Candidate|Degree"));
    }

    /// A tenant that no token names: only the command that has no request may set one.
    [Fact]
    public void OnlyKeyRotation_ActsForATenantWithoutAToken()
        => Assert.Equal(["CurrentTenant.cs", "RotateKeysCommand.cs"],
            SourceLines("").Where(l => l.Text.Contains("ActFor(")).Select(l => l.File).Distinct().Order());

    [Fact]
    public void CandidateAndDegreeRepositories_TakeTheTenantInEveryMethod()
    {
        // Add takes the whole entity, which names its tenant.
        var methods = new[] { typeof(ICandidateRepository), typeof(IDegreeRepository) }.SelectMany(r => r.GetMethods()).Where(m => m.Name != "Add").ToList();

        Assert.NotEmpty(methods);
        Assert.All(methods, m => Assert.Contains(m.GetParameters(), p => p.Name == "tenantId" && p.ParameterType == typeof(int)));
    }

    /// Names every offence, because xUnit's own message stops after a few.
    private static void AssertNoUse(IEnumerable<(string Folder, string File, string To)> uses)
    {
        var found = uses.Distinct().Select(u => $"{u.Folder}/{u.File} uses {u.To}").ToList();

        Assert.True(found.Count == 0, string.Join(Environment.NewLine, found));
    }

    /// The API's source without its comments.
    private static IEnumerable<(string Folder, string File, string Text)> SourceLines(params string[] folders)
    {
        var project = ProjectFolder();
        var files = folders.SelectMany(f => Directory.EnumerateFiles(Path.Combine(project, f), "*.cs", SearchOption.AllDirectories))
            .Where(f => !Regex.IsMatch(Path.GetRelativePath(project, f), @"^(bin|obj)[\\/]")).ToList();
        Assert.NotEmpty(files);

        return files.SelectMany(f => File.ReadLines(f)
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal))
            .Select(line => (FolderOf(Path.GetRelativePath(project, f)), Path.GetFileName(f), line)));

        static string FolderOf(string path)
            => path.Split('/', '\\') is [var folder, _, ..] ? folder : "";
    }

    private static string ProjectFolder()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "CVManagement.sln")))
        {
            root = root.Parent;
        }

        return Path.Combine(Assert.IsType<DirectoryInfo>(root).FullName, "CVManagement");
    }

    private static IEnumerable<Type> WholeSurface(Type type)
        => PublicSurface(type).Concat(PublicFields(type)).Concat(type.GetInterfaces()).Append(type.BaseType)
            .OfType<Type>().SelectMany(Constituents);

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

    /// One exception: AuthService takes Identity's IPasswordHasher<User>. It hashes passwords and has no
    /// request or response in it. A second one belongs behind an interface of the project's own, not in
    /// this list.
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
