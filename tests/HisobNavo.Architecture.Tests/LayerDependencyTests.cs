using System.Reflection;

namespace HisobNavo.Architecture.Tests;

/// <summary>
/// Clean Architecture guard rails: dependencies point inward only
/// (Api → Infrastructure → Application → Domain/Contracts).
/// </summary>
public class LayerDependencyTests
{
    private static readonly Assembly Domain = typeof(HisobNavo.Domain.Common.DomainException).Assembly;
    private static readonly Assembly Contracts = typeof(HisobNavo.Contracts.Headers).Assembly;
    private static readonly Assembly Application = typeof(HisobNavo.Application.DependencyInjection).Assembly;
    private static readonly Assembly Infrastructure = typeof(HisobNavo.Infrastructure.DependencyInjection).Assembly;

    private static string[] References(Assembly assembly) =>
        assembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToArray();

    [Fact]
    public void Domain_has_no_project_or_framework_dependencies()
    {
        var forbidden = References(Domain)
            .Where(n => n.StartsWith("HisobNavo.", StringComparison.Ordinal)
                        || n.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal)
                        || n.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)
                        || n.StartsWith("Npgsql", StringComparison.Ordinal))
            .ToList();

        Assert.Empty(forbidden);
    }

    [Fact]
    public void Contracts_are_standalone()
    {
        var forbidden = References(Contracts)
            .Where(n => n.StartsWith("HisobNavo.", StringComparison.Ordinal) || n.StartsWith("Microsoft.", StringComparison.Ordinal))
            .ToList();

        Assert.Empty(forbidden);
    }

    [Fact]
    public void Application_does_not_depend_on_outer_layers_or_providers()
    {
        var forbidden = References(Application)
            .Where(n => n is "HisobNavo.Infrastructure" or "HisobNavo.Api" or "HisobNavo.Web"
                        || n.StartsWith("Npgsql", StringComparison.Ordinal)
                        || n.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)
                        || n.StartsWith("Microsoft.EntityFrameworkCore.Relational", StringComparison.Ordinal))
            .ToList();

        Assert.Empty(forbidden);
    }

    [Fact]
    public void Infrastructure_does_not_depend_on_api()
    {
        Assert.DoesNotContain("HisobNavo.Api", References(Infrastructure));
        Assert.DoesNotContain("HisobNavo.Web", References(Infrastructure));
    }

    [Fact]
    public void Contracts_do_not_expose_domain_types()
    {
        var leaking = Contracts.GetExportedTypes()
            .SelectMany(t => t.GetProperties().Select(p => (Type: t, Property: p)))
            .Where(x => Unwrap(x.Property.PropertyType).Assembly == Domain)
            .Select(x => $"{x.Type.Name}.{x.Property.Name}")
            .ToList();

        Assert.Empty(leaking);
    }

    [Fact]
    public void Money_properties_in_contracts_use_decimal()
    {
        string[] moneyWords = ["Amount", "Balance", "Price", "Total", "Gross", "Net", "Deduction", "Limit"];
        var wrong = Contracts.GetExportedTypes()
            .SelectMany(t => t.GetProperties().Select(p => (Type: t, Property: p)))
            .Where(x => moneyWords.Any(w => x.Property.Name.EndsWith(w, StringComparison.Ordinal)))
            .Where(x => Unwrap(x.Property.PropertyType) is var pt && (pt == typeof(double) || pt == typeof(float)))
            .Select(x => $"{x.Type.Name}.{x.Property.Name}")
            .ToList();

        Assert.Empty(wrong);
    }

    [Fact]
    public void Domain_entities_do_not_expose_public_setters()
    {
        var mutable = Domain.GetExportedTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && !typeof(Exception).IsAssignableFrom(t)
                        && t.GetCustomAttribute<System.Runtime.CompilerServices.CompilerGeneratedAttribute>() is null)
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(p => p.SetMethod is { IsPublic: true } && !IsInitOnly(p))
                .Select(p => $"{t.Name}.{p.Name}"))
            .ToList();

        Assert.Empty(mutable);
    }

    private static bool IsInitOnly(PropertyInfo p) =>
        p.SetMethod!.ReturnParameter.GetRequiredCustomModifiers()
            .Contains(typeof(System.Runtime.CompilerServices.IsExternalInit));


    private static Type Unwrap(Type t)
    {
        if (t.IsArray) return Unwrap(t.GetElementType()!);
        if (Nullable.GetUnderlyingType(t) is { } inner) return inner;
        if (t.IsGenericType) return t.GetGenericArguments().Select(Unwrap).FirstOrDefault(a => a.Assembly.GetName().Name?.StartsWith("HisobNavo", StringComparison.Ordinal) == true) ?? t;
        return t;
    }
}
