using System.Text;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.BuildingBlocks.Persistence;

/// <summary>
/// PostgreSQL <c>snake_case</c> naming for tables, columns, keys, foreign keys and indexes (DEC-011),
/// implemented without an extra NuGet dependency.
/// </summary>
/// <remarks>
/// Call <see cref="UseSnakeCaseNames"/> at the <b>end</b> of <c>OnModelCreating</c>, after all entity configuration.
/// Check and exclusion constraints are named explicitly (already snake_case) where they are declared.
/// The EF migrations history table (<c>__ef_migrations_history</c>) keeps EF's own column names.
/// </remarks>
public static class SnakeCaseNaming
{
    public static ModelBuilder UseSnakeCaseNames(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        var entityTypes = modelBuilder.Model.GetEntityTypes().ToList();

        // Pass 1: tables and columns. Default key/index/FK names are derived from these, so rename them first.
        foreach (var entity in entityTypes)
        {
            if (entity.GetTableName() is { } table)
            {
                entity.SetTableName(ToSnakeCase(table));
            }

            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(ToSnakeCase(property.GetColumnName()));
            }
        }

        // Pass 2: constraint and index names (EF defaults such as "PK_doctors" become "pk_doctors").
        foreach (var entity in entityTypes)
        {
            foreach (var key in entity.GetKeys())
            {
                key.SetName(ToSnakeCase(key.GetName()!));
            }

            foreach (var foreignKey in entity.GetForeignKeys())
            {
                foreignKey.SetConstraintName(ToSnakeCase(foreignKey.GetConstraintName()!));
            }

            foreach (var index in entity.GetIndexes())
            {
                index.SetDatabaseName(ToSnakeCase(index.GetDatabaseName()!));
            }
        }

        return modelBuilder;
    }

    /// <summary>"DoctorWorkingHours" → "doctor_working_hours", "PK_doctors" → "pk_doctors", "HTTPStatus" → "http_status".</summary>
    public static string ToSnakeCase(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var builder = new StringBuilder(name.Length + 8);

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                var previous = i > 0 ? name[i - 1] : '\0';
                var next = i + 1 < name.Length ? name[i + 1] : '\0';
                var startsWord = i > 0 && previous != '_' &&
                    (char.IsLower(previous) || char.IsDigit(previous) || (char.IsUpper(previous) && char.IsLower(next)));
                if (startsWord)
                {
                    builder.Append('_');
                }

                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }
}
