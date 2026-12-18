using Npgsql;

namespace ASync.Api.Options;

/// <summary>
/// Connection settings the server adds to its connection string, for a PostgreSQL that shares a busy disk with the folders'
/// data. Opening a connection is what suffers there (the database starts a process and reads its catalogs), so it gets more
/// time and opened connections are kept. What the connection string sets itself stays.
/// </summary>
public static class DatabaseConnection
{
    public const int TimeoutSeconds = 60, CommandTimeoutSeconds = 60, KeptConnections = 5;

    public static string WithDefaults(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (!builder.ShouldSerialize("Timeout")) builder.Timeout = TimeoutSeconds;
        if (!builder.ShouldSerialize("Command Timeout")) builder.CommandTimeout = CommandTimeoutSeconds;
        if (!builder.ShouldSerialize("Minimum Pool Size")) builder.MinPoolSize = Math.Min(KeptConnections, builder.MaxPoolSize);
        return builder.ConnectionString;
    }
}
