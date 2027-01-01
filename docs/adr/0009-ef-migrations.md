# ADR 0009: Introduce EF migrations, one set each for SQLite / Postgres

## Decision

- EF Core migrations manage the schema, and at startup the gateway applies those not yet run with `MigrateAsync()`. A new DB is built from all migrations, an old one is upgraded in place, and the login cookies and API keys stay. No more deleting the DB and bootstrapping again.
- One set for each of the two providers (EF migrations are tied to a provider): `SqliteGatewayDbContext` and `PostgresGatewayDbContext` inherit from the same `GatewayDbContext`, and their migrations are in `Data/Migrations/Sqlite` and `Data/Migrations/Postgres`. The rest of the code still uses `IDbContextFactory<GatewayDbContext>`.
- After changing the model, run `tools/db-migration.sh add <name>`, which generates both sets at once, and commit the generated files together. `dotnet-ef` is a local tool of the repository (`.config/dotnet-tools.json`, in the same version as EF Core).
- `MigrationTests` uses `HasPendingModelChanges()` to check that both sets have kept up with the model, and fails if generating was forgotten. The SQLite and Postgres versions of the functional tests also really run the migrations.
- Supersedes "No migrations this time" in ADR 0008: `EnsureCreated` and comparing a schema hash at startup (`PRAGMA user_version` / `__GatewaySchema`) are both removed.

## Background

- There were no migrations on purpose before (commit `aec63a4`), because there was no deployment meant to run long term, and changing the model rebuilt the DB. In practice, the price of a rebuild is that the login cookies disappear with it, and you have to export them from the browser again, create the API keys again, and subscribe again. Both times the schema changed, the cookies and keys were moved to the new DB by hand.
- Production (Postgres) is about to go live, and after that, rebuilding is no longer an option. Introducing migrations is cheapest before production goes live: the DB is sure to be brand new then, and the baseline is at its simplest.
- It could be done for Postgres only, but then changing the schema of the local SQLite would still mean a rebuild, which keeps the most painful part. A tool generates the migrations, so another set only costs running the command once more (wrapped in a script).

## Connecting an old DB

A DB created with `EnsureCreated` before this has tables but no `__EFMigrationsHistory`, and running `Migrate` directly would hit "table already exists". So when the gateway finds "tables, but no migration history" at startup, it stops and explains instead of applying anything blindly. Sharing one Postgres database with another service ends up in the same state; give the gateway one of its own.

If the schema is the same as the baseline `InitialCreate` (for example the local SQLite at the time of the introduction), adding one history record connects it without a rebuild:

```
dotnet tool run dotnet-ef migrations script --project services/TeamsGateway.Gateway --context SqliteGatewayDbContext   # see the baseline's SQL
sqlite3 .data/gateway.db 'CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" ("MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY, "ProductVersion" TEXT NOT NULL);
  INSERT INTO "__EFMigrationsHistory" VALUES ('"'"'<MigrationId of InitialCreate>'"'"', '"'"'10.0.13'"'"');'
```

Compare the schemas before adding it: build an empty SQLite with the baseline SQL and compare `sqlite_master` with the old DB one by one (excluding `__EF*`). The local DB was connected this way on 2026-10-23 (13 tables and indexes, exactly the same).

## Habits for upgrades

- Back up before an upgrade (Postgres: `pg_dump`, as part of the deployment, run before `compose up`).
- Migrations should only add things where possible: new tables, and new columns that are nullable or have a default. If the new version has a problem and you have to go back to the old code, the old code can still use the same DB. To remove a column or change a type, go live in two steps: first stop the code from using it, and remove it in the next version.
- Look at the generated migration: for an ALTER that SQLite does not support (changing a type, removing a column), EF does "create a new table, move the data, swap" instead, which needs care with a lot of data.
