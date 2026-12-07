# Database cutover rehearsal lab

Rehearse moving a synthetic order reader from SQL Server to PostgreSQL. Two offsetting one-cent errors leave the counts and totals equal. The CLI finds both bad orders, keeps the reader on SQL Server, repairs the copy, then demonstrates cutover and fallback.

## Run from a clean checkout

You need the .NET 10 SDK, Docker Compose v2 and a Linux x86-64 Docker engine for SQL Server 2022 Developer. The lab binds SQL Server and PostgreSQL to loopback ports `11433` and `15432` respectively. The checked-in database passwords are for these disposable local containers.

```sh
docker compose up -d --wait
dotnet restore Cutover.slnx --locked-mode
dotnet test Cutover.slnx --no-restore --configuration Release
dotnet run --project src/Cutover.Cli --no-build --configuration Release -- rehearse
docker compose down --volumes
```

Run the commands in the repository root. If Docker Engine runs inside WSL and .NET runs on Windows, start both databases from the first PowerShell window and keep that window open until cleanup. Following the logs keeps the WSL instance and its loopback forwarding active.

```powershell
wsl.exe sh -c 'docker compose up -d --wait && docker compose logs --follow'
```

Wait until Compose reports both `sqlserver` and `postgres` as healthy. Then run the following in a second PowerShell window at the same path.

```powershell
dotnet restore Cutover.slnx --locked-mode
dotnet test Cutover.slnx --no-restore --configuration Release
dotnet run --project src/Cutover.Cli --no-build --configuration Release -- rehearse
wsl.exe docker compose down --volumes
```

Each invocation creates a disposable SQL Server database and PostgreSQL schema and removes them on normal exit. The final Compose command removes the lab containers and their data.

## Walkthrough

1. The reader starts on SQL Server. The CLI captures all three orders and their starting version in one SQL Server snapshot and imports them into PostgreSQL.
2. A source transaction updates order 101, deletes 102 and inserts 104. Catch-up uses SQL Server Change Tracking to read the changed keys, then upserts the current rows and deletes the row missing from the source. The PostgreSQL transaction commits the changes and the checkpoint together.
3. The CLI ships order 103, pauses the demo writer and applies the final batch. A fixture then offsets the two target amounts. The gate reports `NO-GO` and lists orders 101 and 103 even though both databases total 74.00. The reader stays on SQL Server.
4. The CLI repairs the two rows from the paused source, reconciles again and switches the reader to PostgreSQL through a role with SELECT access to orders. It then switches the reader back to SQL Server and releases the write pause.

[Captured reconciliation output](docs/reconciliation.txt) · [One-page cutover runbook](docs/cutover-runbook.md)

## What the tests prove

The xUnit suite uses both databases and covers baseline snapshot consistency under a concurrent write, interrupted baseline and catch-up with rollback and retry, insert/update/delete propagation, stale and future checkpoints, row-level reconciliation, write pause enforcement, the target reader's lack of update permission, and the full cutover and fallback sequence. GitHub Actions runs the same suite and CLI.

The lab loads one small table into memory and applies one transaction per snapshot. Its write pause uses a SQL Server application lock taken by the lab writer. Operators running independent SQL do not participate in that pause. SQL Server remains the writer, while PostgreSQL application access is read-only and a separate migration connection applies replication and repair.

[Microsoft Change Tracking guidance](https://learn.microsoft.com/en-us/sql/relational-databases/track-changes/work-with-change-tracking-sql-server)
