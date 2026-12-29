using Microsoft.Data.Sqlite;

namespace QuimeraReader.Tests.Common;

/// <summary>
/// Suelta los archivos de una base de prueba para poder borrarla. Nunca ClearAllPools: cierra también las conexiones de
/// los tests que corren en paralelo, que fallan con ObjectDisposedException (un 500 en la API).
/// </summary>
public static class SqlitePools
{
    public static void Release(string dbPath)
    {
        // El pool va por cadena de conexión: la de Program.cs y la de los tests
        foreach (var connectionString in new[] { $"Data Source={dbPath};Default Timeout=30;", $"Data Source={dbPath}", $"Data Source={dbPath};Mode=ReadOnly" })
        {
            using var connection = new SqliteConnection(connectionString);
            SqliteConnection.ClearPool(connection);
        }
    }
}
