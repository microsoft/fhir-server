# ShardsManager

Executes a SQL script on every database in a sharded SQL store. Configure the `Database` connection string in `App.config` for the central database, then run:

```powershell
dotnet run --project tools\ShardsManager\ShardsManager.csproj -- path\to\script.sql
```

For inline SQL, quote the statement:

```powershell
dotnet run --project tools\ShardsManager\ShardsManager.csproj -- --sql "SELECT DB_NAME()"
```

To run shards concurrently, add `--parallel` before the script path or `--sql`:

```powershell
dotnet run --project tools\ShardsManager\ShardsManager.csproj -- --parallel --sql "SELECT DB_NAME()"
```

The executable reads the deployed `Microsoft.Health.Internal.Fhir.ShardsManager.dll.config` file. For Microsoft Entra MFA, include `Authentication=Active Directory Interactive` in the connection string.

The central database must contain a `NumberOfShards` value in `dbo.Parameters` between 1 and 255. Shard 0 is the central database; the remaining databases are named with `_001`, `_002`, and so on. The connection string must include an initial catalog and use credentials authorized for every shard. Avoid putting secrets in source files or command-line arguments.

By default, the script runs on shards sequentially in shard order; `--parallel` runs them concurrently. A shard failure does not stop execution on the other shards. Batches separated by `GO` (optionally followed by a repeat count) run sequentially on each shard using one connection. SQLCMD directives and variable substitution are not supported. Result sets and SQL informational messages are printed with the database name. The exit code is nonzero if any shard fails. No distributed transaction or rollback is provided: a failure can leave some shards partially or fully updated. Review scripts before running them; database context changes in a script affect where subsequent statements execute.
