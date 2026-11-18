# ms.dbsync.kdn.hu

DbSync prepares configured destination tables for column-by-name SQL Bulk Copy from another SQL Server database. It synchronizes column definitions and leaves row transfer to SSIS or the caller.

## Console

Requires the .NET 8 SDK and SQL Server 2016 or later. Run [TableToSync.sql](TableToSync.sql) in the **destination** database, then register the tables to sync. Each entry uses the same schema and table name on both sides. `SchemaName` defaults to `dbo`.

```sql
INSERT INTO [conf].[TableToSync] ([SchemaName], [TableName])
VALUES (N'dbo', N'Customers'), (N'sales', N'Orders');
```

From the repository directory, supply the connection strings through environment variables injected by your shell or secret manager and run:

```bash
dotnet run --project DbSync.csproj
```

Set `DBSYNC_SOURCE` and `DBSYNC_DESTINATION`. The console also accepts two quoted positional connection strings in source, destination order. Prefer environment variables for credentials to keep them out of command history and process arguments.

The source account needs visibility into the configured tables' metadata. The destination account needs `SELECT` on the configuration table, metadata visibility, and permission to create or alter the configured tables and create missing schemas. A non-Unicode code-page change also requires `SELECT` on the destination table to check whether it is empty. The console returns `0` on success, `1` on a sync or connection failure, and `2` for invalid arguments.

## Synchronization rules

- A missing destination table is created with the source's column names, supported types, sizes, collations, and nullability. A missing column on an existing destination table is added as nullable, so existing rows remain valid.
- Existing mapped columns use the source collation. Text and binary columns of the same type are widened when needed. Destination widths that already fit are preserved, including `max`. A destination column is made nullable if the source allows nulls.
- Destination-only columns are kept if SQL Server can supply their value or they accept `NULL`. A destination-only required column without a default or generated value causes the sync to fail. Map only the source columns in the bulk copy.
- Type changes and insufficient numeric or temporal precision cause the sync to fail. Computed or generated source columns, mapped rowversion columns, encrypted columns, typed XML, and user-defined types are unsupported. A non-Unicode collation change between code pages requires an empty destination table.
- New tables and columns are for receiving data. They do not inherit keys, defaults, indexes, triggers, or identity behavior. Source identity values can be copied as ordinary values. If an existing destination column is an identity and its source values must be preserved, use `SqlBulkCopyOptions.KeepIdentity`.
- All destination changes commit together. If SQL Server blocks an alteration due to an index, constraint, or another dependency, the sync fails with the table and SQL error and rolls back the run. Run schema sync before the bulk load, when other processes are not changing either database's schema.

## SSIS Script Task

Add [SchemaSynchronizer.cs](SchemaSynchronizer.cs) to the Script Task's VSTA project. It uses `System.Data.Common` and works with the .NET Framework `System.Data.SqlClient` provider. Keep the console project and its NuGet package separate from the Script Task.

Add `User::SourceConnectionString` and `User::DestinationConnectionString` to the task's **ReadOnlyVariables** and use the following body for `ScriptMain.Main`. Protect sensitive values with your SSIS deployment's parameter and credential configuration.

```csharp
try
{
    using (var source = new System.Data.SqlClient.SqlConnection(
        (string)Dts.Variables["User::SourceConnectionString"].Value))
    using (var destination = new System.Data.SqlClient.SqlConnection(
        (string)Dts.Variables["User::DestinationConnectionString"].Value))
    {
        source.Open();
        destination.Open();
        DbSync.SchemaSynchronizer.Sync(source, destination);
    }
    Dts.TaskResult = (int)ScriptResults.Success;
}
catch (System.Exception error)
{
    Dts.Events.FireError(0, "DbSync", error.Message, "", 0);
    Dts.TaskResult = (int)ScriptResults.Failure;
}
```

Connect the Script Task to the bulk transfer with a success precedence constraint. For each column returned by the source query, call `bulkCopy.ColumnMappings.Add(columnName, columnName)` with its exact name. Omit destination-only columns from the mapping.
