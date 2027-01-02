using System.Globalization;
using Images.Localization;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Images.Services;

/// <summary>
/// Opens every app-owned SQLite store with the same defensive connection policy. The native
/// runtime is pinned separately in the project file; this boundary makes its effective version
/// and the per-connection trusted-schema setting observable to tests and diagnostics.
/// </summary>
internal static class SqliteConnectionPolicy
{
    internal static readonly Version MinimumRuntimeVersion = new(3, 55, 0);

    public static SqliteConnection Open(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            ConfigureAndVerify(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal static string GetRuntimeVersion(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version();";
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    /// <summary>True when SQL on this connection can't corrupt the file on purpose (SQLITE_DBCONFIG_DEFENSIVE).</summary>
    internal static bool IsDefensive(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return raw.sqlite3_db_config(connection.Handle!, raw.SQLITE_DBCONFIG_DEFENSIVE, -1, out var enabled) == raw.SQLITE_OK
               && enabled == 1;
    }

    internal static bool IsRuntimeVersionSupported(string? version)
        => Version.TryParse(version, out var parsed) && parsed >= MinimumRuntimeVersion;

    private static void ConfigureAndVerify(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA trusted_schema = OFF;
            PRAGMA busy_timeout = 5000;
            """;
        command.ExecuteNonQuery();

        command.CommandText = "PRAGMA trusted_schema;";
        var trustedSchema = Convert.ToInt32(command.ExecuteScalar() ?? 1, CultureInfo.InvariantCulture);
        if (trustedSchema != 0)
            throw new InvalidOperationException(Strings.SqliteTrustedSchemaNotHardened);

        // Defensive mode turns off writable_schema, shadow-table writes and the other ways a
        // statement or a crafted file's schema could corrupt the database (V140-389).
        raw.sqlite3_db_config(connection.Handle!, raw.SQLITE_DBCONFIG_DEFENSIVE, 1, out _);
        if (!IsDefensive(connection))
            throw new InvalidOperationException(Strings.SqliteDefensiveNotHardened);
    }
}
