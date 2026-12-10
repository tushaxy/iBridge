using Microsoft.Data.Sqlite;

namespace iBridge.Data;

public interface IDatabaseMigration
{
    int Version { get; }
    string Name { get; }
    void Apply(SqliteConnection connection, SqliteTransaction transaction);
}

public sealed class IBridgeDatabase
{
    public string DatabasePath { get; }
    private readonly string _connectionString;

    public IBridgeDatabase(string? databasePath = null)
    {
        DatabasePath = databasePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "iBridge",
            "ibridge.db");

        var dir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            ForeignKeys = true,
            DefaultTimeout = 30
        }.ToString();
    }

    public SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    public void Migrate()
    {
        using var conn = OpenConnection();
        using (var init = conn.CreateCommand())
        {
            init.CommandText = """
                CREATE TABLE IF NOT EXISTS SchemaMigrations (
                    Version INTEGER PRIMARY KEY,
                    Name TEXT NOT NULL,
                    AppliedUtc TEXT NOT NULL
                );
                """;
            init.ExecuteNonQuery();
        }

        var applied = new HashSet<int>();
        using (var read = conn.CreateCommand())
        {
            read.CommandText = "SELECT Version FROM SchemaMigrations;";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                applied.Add(reader.GetInt32(0));
            }
        }

        IDatabaseMigration[] migrations =
        [
            new Migrations.Migration001InitialSchema()
        ];

        foreach (var migration in migrations.OrderBy(m => m.Version))
        {
            if (applied.Contains(migration.Version))
            {
                continue;
            }

            using var tx = conn.BeginTransaction();
            migration.Apply(conn, tx);

            using var record = conn.CreateCommand();
            record.Transaction = tx;
            record.CommandText = "INSERT INTO SchemaMigrations (Version, Name, AppliedUtc) VALUES ($v, $n, $t);";
            record.Parameters.AddWithValue("$v", migration.Version);
            record.Parameters.AddWithValue("$n", migration.Name);
            record.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
            record.ExecuteNonQuery();

            tx.Commit();
        }
    }
}
