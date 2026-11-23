namespace DentalClinic.BuildingBlocks.Persistence;

/// <summary>Thrown when the database connection string has not been supplied via configuration.</summary>
public sealed class DatabaseNotConfiguredException(string message) : InvalidOperationException(message);
