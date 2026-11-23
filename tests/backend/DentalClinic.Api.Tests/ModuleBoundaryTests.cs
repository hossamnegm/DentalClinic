using System.Reflection;
using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Booking;
using DentalClinic.Modules.Clinic;
using DentalClinic.Modules.IdentityAccess;
using DentalClinic.Modules.Notifications;
using DentalClinic.Modules.Patients;

namespace DentalClinic.Api.Tests;

/// <summary>
/// Guards the modular-monolith boundaries documented in docs/ARCHITECTURE.md and src/backend/README.md:
/// modules never reference each other or the host, and BuildingBlocks never references modules.
/// A compiled assembly reference only appears once a type is actually used, so this catches real coupling.
/// </summary>
public sealed class ModuleBoundaryTests
{
    private const string ModulePrefix = "DentalClinic.Modules.";

    private static readonly Assembly[] ModuleAssemblies =
    [
        typeof(ClinicModule).Assembly,
        typeof(BookingModule).Assembly,
        typeof(PatientsModule).Assembly,
        typeof(NotificationsModule).Assembly,
        typeof(IdentityAccessModule).Assembly,
    ];

    public static TheoryData<string> ModuleNames() => new(ModuleAssemblies.Select(a => a.GetName().Name!));

    [Theory]
    [MemberData(nameof(ModuleNames))]
    public void Module_does_not_reference_other_modules_or_host(string moduleAssemblyName)
    {
        var references = ModuleAssemblies.Single(a => a.GetName().Name == moduleAssemblyName)
            .GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.DoesNotContain(references, r => r.StartsWith(ModulePrefix, StringComparison.Ordinal));
        Assert.DoesNotContain("DentalClinic.Api", references);
    }

    [Fact]
    public void BuildingBlocks_does_not_reference_modules_or_host()
    {
        var references = typeof(PostgresServiceCollectionExtensions).Assembly
            .GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.DoesNotContain(references, r => r.StartsWith(ModulePrefix, StringComparison.Ordinal));
        Assert.DoesNotContain("DentalClinic.Api", references);
    }

    [Fact]
    public void Five_distinct_module_assemblies_exist()
    {
        Assert.Equal(5, ModuleAssemblies.Select(a => a.GetName().Name).Distinct().Count());
    }

    /// <summary>
    /// Project-file guard: catches a forbidden ProjectReference even before any type from it is used
    /// (which the compiled-assembly checks above cannot see). Modules may reference BuildingBlocks only;
    /// BuildingBlocks may reference no project at all.
    /// </summary>
    [Fact]
    public void Module_project_files_reference_only_BuildingBlocks()
    {
        var backend = Path.Combine(FindRepositoryRoot(), "src", "backend");
        var moduleProjects = Directory.GetFiles(Path.Combine(backend, "Modules"), "*.csproj", SearchOption.AllDirectories);
        Assert.Equal(ModuleAssemblies.Length, moduleProjects.Length);

        foreach (var project in moduleProjects)
        {
            var references = ProjectReferenceNames(project);
            Assert.True(
                references.All(r => r == "DentalClinic.BuildingBlocks"),
                $"{Path.GetFileName(project)} may reference only DentalClinic.BuildingBlocks but references: {string.Join(", ", references)}");
        }

        var buildingBlocks = Directory.GetFiles(Path.Combine(backend, "BuildingBlocks"), "*.csproj", SearchOption.AllDirectories);
        Assert.NotEmpty(buildingBlocks);
        Assert.All(buildingBlocks, project => Assert.Empty(ProjectReferenceNames(project)));
    }

    private static List<string> ProjectReferenceNames(string projectPath) =>
        System.Xml.Linq.XDocument.Load(projectPath)
            .Descendants()
            .Where(e => e.Name.LocalName == "ProjectReference")
            .Select(e => Path.GetFileNameWithoutExtension(((string?)e.Attribute("Include") ?? string.Empty).Replace('\\', '/')))
            .ToList();

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "global.json")) && Directory.Exists(Path.Combine(dir.FullName, "src", "backend")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root (folder containing global.json and src/backend) not found.");
    }
}
