using Microsoft.Data.Sqlite;
using Qavren.Edge.Sqlite;

namespace Qavren.Edge.Ingestion.Internal;

internal sealed class GenerationMigration(int version, IngestionRegistration registration) : IEdgeMigration
{
    public int Version => version;
    public string Name => "IngestionIndex:" + registration.CollectionName;

    public Task UpAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var table = registration.Options.StateTablePrefix + "_generation";
        return connection.ExecuteAsync($"""
            CREATE TABLE IF NOT EXISTS "{table}" (
              logical TEXT NOT NULL, id TEXT NOT NULL, physical TEXT NOT NULL UNIQUE COLLATE NOCASE,
              profile TEXT, identity TEXT, inventory TEXT, ddl TEXT, predecessor TEXT, has_fts INTEGER,
              state TEXT NOT NULL CHECK(state IN ('Building','Validating','Active','Retired')),
              completed INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(logical,id));
            CREATE UNIQUE INDEX IF NOT EXISTS "{table}_active" ON "{table}"(logical) WHERE state='Active';
            CREATE UNIQUE INDEX IF NOT EXISTS "{table}_build" ON "{table}"(logical) WHERE state IN ('Building','Validating');
            INSERT INTO "{table}"(logical,id,physical,state) VALUES($name,'original',$name,'Active');
            """, [new("$name", registration.CollectionName)], cancellationToken);
    }
}
