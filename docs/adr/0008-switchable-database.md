# ADR 0008: A database that can switch between SQLite / PostgreSQL

## Decision

- A setting switches the gateway's DB: `Gateway:Database:Provider` = `Sqlite` (default) or `Postgres`. Postgres needs `ConnectionStrings:gateway`, and a database only the gateway uses.
- Local development uses SQLite by default (`.data/gateway.db`), without Docker. When `Gateway__Database__Provider=Postgres` is set in the AppHost's `appsettings.Local.json`, it starts a Postgres container instead (named volume), and Aspire passes the connection string in.
- Production is meant to use Postgres: the deployment environment already has Postgres, and backups and monitoring can be shared with the other services.
- Functional tests run on SQLite by default. With `GATEWAY_TEST_DB=postgres`, they do as eShop does and use Aspire to start a Postgres container inside the tests to run the same tests. Unit tests stay on in-memory SQLite.
- No migrations this time: both providers keep using `EnsureCreated` + comparing a schema hash at startup. SQLite keeps it in `PRAGMA user_version`, and Postgres in a `__GatewaySchema` table that is not in the EF model. (Migrations were introduced later, one set for each provider, see ADR 0009.)
- Corrects "EF Core + SQLite" in ADR 0001: the provider goes from hard-coded to switchable.

## Background

- For this project alone, SQLite is enough: a single writer, a few hundred messages a day, and one file that is the whole state.
- The reason to change to Postgres is the environment: the deployment environment already has Postgres, and sharing it needs only one set of backups and monitoring. Searching the history later may also be able to use `pg_trgm` for Chinese substring search, without setting up Elasticsearch.
- Development should not have to carry Docker for that, so both stay, switched by a setting. The code registers the DbContext in just one place, `DataExtensions`, so switching costs little.

## What both providers have to keep to

- **Event sequence numbers = commit order**: ADR 0006 reads "the events after the cursor", which requires sequence numbers to increase in the order of commits. SQLite only has one writer at a time, so this holds by nature. Postgres assigns the number at INSERT, so when two transactions run at the same time, the one with the smaller number may commit later, and a reader would skip it. It holds now because the write lock in `MessageIngestor` leaves a single place that writes in the whole process. Nothing that writes `PublishedEvents` may go around it, and there may not be several gateway instances (it is a single instance anyway, see the root README, "Deployment").
- **Times are always UTC**: Npgsql only accepts a `DateTimeOffset` with offset 0, so `UtcConverter` converts to UTC before writing. SQLite still stores Unix milliseconds.
- **Postgres needs a database of its own**: at startup the gateway refuses when it sees "tables but no migration history" (ADR 0009), and tables of other services count too, so it cannot share a database with another service (the same server is fine).
- **The DataProtection keys are still files** (`Gateway:DataDir/keys`): with Postgres, the login cookies are in the DB and the keys that decrypt them in the volume, so back up and restore both together.

## Later

- Migrations: one set for each provider, see ADR 0009.
