using System.Reflection;
using DentalClinic.BuildingBlocks.Persistence;
using DentalClinic.Modules.Booking;
using DentalClinic.Modules.Clinic;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.IdentityAccess;
using DentalClinic.Modules.Notifications;
using DentalClinic.Modules.Notifications.Contracts;
using DentalClinic.Modules.Patients;
using DentalClinic.Modules.Patients.Contracts;

namespace DentalClinic.Api.Tests;

/// <summary>
/// Guards the modular-monolith boundaries documented in docs/ARCHITECTURE.md and src/backend/README.md:
/// <list type="bullet">
/// <item>a module never references another module's implementation or the host;</item>
/// <item>a module may reference a <c>*.Contracts</c> project (read-only interfaces/records owned by another module);</item>
/// <item>a contracts project references nothing of ours (no BuildingBlocks, no module, no EF Core);</item>
/// <item>BuildingBlocks never references modules.</item>
/// </list>
/// A compiled assembly reference only appears once a type is actually used, so this catches real coupling;
/// the project-file guard below catches forbidden references even before they are used.
/// </summary>
public sealed class ModuleBoundaryTests
{
    private const string ModulePrefix = "DentalClinic.Modules.";
    private const string ContractsSuffix = ".Contracts";

    private static readonly Assembly[] ModuleAssemblies =
    [
        typeof(ClinicModule).Assembly,
        typeof(BookingModule).Assembly,
        typeof(PatientsModule).Assembly,
        typeof(NotificationsModule).Assembly,
        typeof(IdentityAccessModule).Assembly,
    ];

    private static readonly Assembly[] ContractAssemblies =
    [
        typeof(IClinicScheduleReader).Assembly,
        typeof(IPatientVerification).Assembly,
        typeof(IOtpSender).Assembly,
        typeof(DentalClinic.Modules.Booking.Contracts.IFutureAppointmentReader).Assembly,
        typeof(DentalClinic.Modules.IdentityAccess.Contracts.IStaffAccessGuard).Assembly,
    ];

    public static TheoryData<string> ModuleNames() => new(ModuleAssemblies.Select(a => a.GetName().Name!));

    [Theory]
    [MemberData(nameof(ModuleNames))]
    public void Module_references_only_contracts_of_other_modules_and_never_the_host(string moduleAssemblyName)
    {
        var references = ModuleAssemblies.Single(a => a.GetName().Name == moduleAssemblyName)
            .GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.DoesNotContain(references, r => r.StartsWith(ModulePrefix, StringComparison.Ordinal) && !r.EndsWith(ContractsSuffix, StringComparison.Ordinal));
        Assert.DoesNotContain("DentalClinic.Api", references);
    }

    [Fact]
    public void Booking_reads_Clinic_only_through_the_Clinic_contracts()
    {
        var references = typeof(BookingModule).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.Contains("DentalClinic.Modules.Clinic.Contracts", references);
        Assert.DoesNotContain("DentalClinic.Modules.Clinic", references);
        Assert.DoesNotContain(
            typeof(BookingModule).Assembly.GetTypes(),
            t => t.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Any(f => f.FieldType.FullName?.Contains("ClinicDbContext", StringComparison.Ordinal) == true));
    }

    [Fact]
    public void Contracts_reference_nothing_of_ours_and_contain_only_interfaces_records_enums_exceptions_and_stateless_helpers()
    {
        foreach (var contracts in ContractAssemblies)
        {
            var references = contracts.GetReferencedAssemblies().Select(a => a.Name!).ToList();
            Assert.DoesNotContain(references, r => r.StartsWith("DentalClinic.", StringComparison.Ordinal));
            Assert.DoesNotContain(references, r => r.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));
            Assert.DoesNotContain(references, r => r.StartsWith("Npgsql", StringComparison.Ordinal));

            foreach (var type in contracts.GetExportedTypes())
            {
                var isRecord = type.GetMethod("<Clone>$") is not null || (type.IsValueType && type.GetMethod("PrintMembers", BindingFlags.Instance | BindingFlags.NonPublic) is not null);
                var isException = typeof(Exception).IsAssignableFrom(type);
                var isStaticHelper = type is { IsAbstract: true, IsSealed: true } // static class: pure constants/functions only
                                     && type.GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).All(f => f.IsLiteral || f.IsInitOnly);
                Assert.True(type.IsInterface || type.IsEnum || isRecord || isException || isStaticHelper,
                    $"{type.FullName} must be an interface, record, enum, exception or stateless static class.");
            }
        }
    }

    [Fact]
    public void Booking_reaches_Patients_and_Notifications_only_through_their_contracts()
    {
        var references = typeof(BookingModule).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.Contains("DentalClinic.Modules.Patients.Contracts", references);
        Assert.Contains("DentalClinic.Modules.Notifications.Contracts", references);
        Assert.DoesNotContain("DentalClinic.Modules.Patients", references);
        Assert.DoesNotContain("DentalClinic.Modules.Notifications", references);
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
    /// (which the compiled-assembly checks above cannot see). Modules may reference BuildingBlocks and
    /// <c>*.Contracts</c> projects; contracts projects and BuildingBlocks may reference no project at all.
    /// </summary>
    [Fact]
    public void Module_project_files_reference_only_BuildingBlocks_and_contracts()
    {
        var backend = Path.Combine(FindRepositoryRoot(), "src", "backend");
        var allProjects = Directory.GetFiles(Path.Combine(backend, "Modules"), "*.csproj", SearchOption.AllDirectories);
        var contractProjects = allProjects.Where(p => Path.GetFileNameWithoutExtension(p).EndsWith(ContractsSuffix, StringComparison.Ordinal)).ToList();
        var moduleProjects = allProjects.Except(contractProjects).ToList();
        Assert.Equal(ModuleAssemblies.Length, moduleProjects.Count);
        Assert.Equal(ContractAssemblies.Length, contractProjects.Count);

        foreach (var project in moduleProjects)
        {
            var references = ProjectReferenceNames(project);
            Assert.True(
                references.All(r => r == "DentalClinic.BuildingBlocks" || r.EndsWith(ContractsSuffix, StringComparison.Ordinal)),
                $"{Path.GetFileName(project)} may reference only DentalClinic.BuildingBlocks and *.Contracts but references: {string.Join(", ", references)}");
        }

        Assert.All(contractProjects, project => Assert.Empty(ProjectReferenceNames(project)));
        Assert.All(contractProjects, project => Assert.Empty(PackageReferenceNames(project)));

        var buildingBlocks = Directory.GetFiles(Path.Combine(backend, "BuildingBlocks"), "*.csproj", SearchOption.AllDirectories);
        Assert.NotEmpty(buildingBlocks);
        Assert.All(buildingBlocks, project => Assert.Empty(ProjectReferenceNames(project)));
    }

    private static List<string> ProjectReferenceNames(string projectPath) => ReferenceNames(projectPath, "ProjectReference");

    private static List<string> PackageReferenceNames(string projectPath) => ReferenceNames(projectPath, "PackageReference");

    private static List<string> ReferenceNames(string projectPath, string elementName) =>
        System.Xml.Linq.XDocument.Load(projectPath)
            .Descendants()
            .Where(e => e.Name.LocalName == elementName)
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
