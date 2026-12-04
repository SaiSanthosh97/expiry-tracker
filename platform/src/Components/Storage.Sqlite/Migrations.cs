using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace HomeTracker.Platform.Storage.Sqlite;

/// <summary>
/// One part of the app's database: its tables, created and upgraded by numbered steps. The core (groups, keys, sync)
/// is one module; each section (lists, Use It Before, travel) brings its own, so a section adds tables without
/// touching anyone else's. Never edit a released step: add a new one at the end.
/// </summary>
/// <param name="Name">Unique and stable: it is how the database remembers which steps already ran.</param>
/// <param name="Steps">SQL scripts, applied in order, each in its own transaction.</param>
/// <param name="GroupTables">Tables holding a group's own data (with a <c>family_id</c> column), emptied for that group when this phone leaves it.</param>
public sealed record SchemaModule(string Name, IReadOnlyList<string> Steps, IReadOnlyList<string> GroupTables);

/// <summary>
/// Brings every module's tables up to date. Each module's version is kept in the <c>schema_modules</c> table.
/// Records are stored as one JSON document each (the same JSON that sync sends) plus the columns needed for lookups;
/// the whole file is encrypted, so the JSON is never in plain text on disk.
/// </summary>
internal static partial class Migrations
{
    /// <summary>Groups, their keys, files, settings and sync bookkeeping: what every section relies on.</summary>
    public static readonly SchemaModule Core = new(
        "core",
        [
            """
            CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);

            CREATE TABLE families (
                id TEXT PRIMARY KEY, version TEXT NOT NULL, is_deleted INTEGER NOT NULL, json TEXT NOT NULL);

            CREATE TABLE family_keys (
                family_id TEXT NOT NULL, epoch INTEGER NOT NULL, wrapped_key BLOB NOT NULL,
                PRIMARY KEY (family_id, epoch));

            CREATE TABLE file_keys (
                file_version_id TEXT PRIMARY KEY, family_id TEXT NOT NULL, wrapped_key BLOB NOT NULL, stored_at TEXT NOT NULL);

            CREATE TABLE change_log (
                record_type TEXT NOT NULL, record_id TEXT NOT NULL, family_id TEXT NOT NULL, version TEXT NOT NULL, json TEXT NOT NULL,
                PRIMARY KEY (record_type, record_id));
            CREATE INDEX ix_change_log_family ON change_log (family_id);

            CREATE TABLE outbox (
                id INTEGER PRIMARY KEY AUTOINCREMENT, family_id TEXT NOT NULL, kind TEXT NOT NULL, payload TEXT NOT NULL, created_at TEXT NOT NULL);
            CREATE INDEX ix_outbox_family ON outbox (family_id, id);
            """,
        ],
        ["file_keys", "family_keys"]);

    /// <summary>The core module first, then the given ones; names must be unique and table names plain identifiers.</summary>
    public static IReadOnlyList<SchemaModule> WithCore(IEnumerable<SchemaModule>? modules)
    {
        var all = new List<SchemaModule> { Core };
        all.AddRange(modules ?? []);
        var duplicate = all.GroupBy(m => m.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new ArgumentException($"Two schema modules are called \"{duplicate.Key}\".", nameof(modules));
        }

        if (all.SelectMany(m => m.GroupTables).FirstOrDefault(t => !Identifier().IsMatch(t)) is { } bad)
        {
            throw new ArgumentException($"\"{bad}\" is not a plain table name.", nameof(modules));
        }

        return all;
    }

    public static void Apply(SqliteConnection connection, IReadOnlyList<SchemaModule> modules)
    {
        Run(connection, null, "CREATE TABLE IF NOT EXISTS schema_modules (name TEXT PRIMARY KEY, version INTEGER NOT NULL);");
        foreach (var module in modules)
        {
            var done = Version(connection, module.Name);
            for (var i = done; i < module.Steps.Count; i++)
            {
                using var transaction = connection.BeginTransaction();
                Run(connection, transaction, module.Steps[i]);
                using (var mark = connection.CreateCommand())
                {
                    mark.Transaction = transaction;
                    mark.CommandText = "INSERT INTO schema_modules (name, version) VALUES ($n, $v) ON CONFLICT (name) DO UPDATE SET version = $v;";
                    mark.Parameters.AddWithValue("$n", module.Name);
                    mark.Parameters.AddWithValue("$v", i + 1);
                    mark.ExecuteNonQuery();
                }

                transaction.Commit();
            }
        }
    }

    /// <summary>How many of a module's steps have run on this database (0 for a module it has never seen).</summary>
    public static int Version(SqliteConnection connection, string module)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT version FROM schema_modules WHERE name = $n;";
        command.Parameters.AddWithValue("$n", module);
        return Convert.ToInt32(command.ExecuteScalar() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void Run(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]*$")]
    private static partial Regex Identifier();
}
