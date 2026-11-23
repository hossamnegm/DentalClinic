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
}
