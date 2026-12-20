using System.Reflection;
using Xunit;

namespace Xams.Core.Tests;

/// <summary>
/// Discovery tolerates libraries whose types cannot all be loaded, but not assemblies that can hold Xams hooks,
/// actions or jobs.
/// </summary>
public sealed class AssemblyScanTests
{
    private sealed class PartlyLoadableAssembly(bool referencesXams) : Assembly
    {
        public override AssemblyName GetName() => new("Partly.Loadable");

        public override AssemblyName[] GetReferencedAssemblies() =>
            referencesXams ? [typeof(Cache).Assembly.GetName()] : [];

        public override Type[] GetTypes() => throw new ReflectionTypeLoadException([typeof(string), null],
            [new TypeLoadException("A dependency is missing")]);
    }

    [Fact]
    public void LibraryWithUnloadableTypes_IsScannedWithAWarningNamingItAndTheCause()
    {
        var warnings = new List<string>();

        var types = Cache.LoadableTypes(new PartlyLoadableAssembly(referencesXams: false), warnings.Add);

        Assert.Equal(new[] { typeof(string) }, types);
        var warning = Assert.Single(warnings);
        Assert.Contains("Partly.Loadable", warning);
        Assert.Contains("A dependency is missing", warning);
    }

    [Fact]
    public void AssemblyReferencingXams_WithUnloadableTypes_StopsDiscovery()
    {
        var warnings = new List<string>();

        Assert.Throws<ReflectionTypeLoadException>(() =>
            Cache.LoadableTypes(new PartlyLoadableAssembly(referencesXams: true), warnings.Add));
        Assert.Empty(warnings);
    }

    [Fact]
    public void ExtensionAssemblies_AreThoseReferencingXams()
    {
        Assert.True(Cache.ReferencesXams(typeof(Cache).Assembly));
        Assert.True(Cache.ReferencesXams(typeof(AssemblyScanTests).Assembly));
        Assert.False(Cache.ReferencesXams(typeof(Microsoft.Data.SqlClient.SqlConnection).Assembly));
    }
}
