using DentalClinic.BuildingBlocks.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Api.Tests;

public sealed class PersistenceWiringTests
{
    [Fact]
    public void Module_DbContext_uses_Npgsql_on_shared_data_source()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DentalClinic"] = "Host=localhost;Database=wiring_test;Username=u;Password=p",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddDentalClinicPostgres(configuration);
        services.AddModuleDbContext<SampleModuleDbContext>(schema: "sample");

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<SampleModuleDbContext>();

        Assert.Equal("Npgsql.EntityFrameworkCore.PostgreSQL", context.Database.ProviderName);
        Assert.Contains("wiring_test", context.Database.GetConnectionString(), StringComparison.Ordinal);
        Assert.Equal("sample", context.Model.GetDefaultSchema());
    }

    [Fact]
    public void Resolving_data_source_without_connection_string_fails_with_clear_error()
    {
        var services = new ServiceCollection();
        services.AddDentalClinicPostgres(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<DatabaseNotConfiguredException>(() => provider.GetRequiredService<NpgsqlDataSource>());
        Assert.Contains("ConnectionStrings:DentalClinic", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Entity-less context standing in for a future module DbContext. No tables.</summary>
    private sealed class SampleModuleDbContext(DbContextOptions<SampleModuleDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.HasDefaultSchema("sample");
    }
}
