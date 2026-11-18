using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace DbSync
{
    public static class SchemaSynchronizer
    {
        private const string ColumnQuery = @"
SELECT c.name, t.name, c.max_length, c.precision, c.scale, c.collation_name,
       c.is_nullable, c.default_object_id, c.is_identity, c.is_computed,
       c.is_hidden, c.generated_always_type, c.encryption_type, c.is_filestream,
       c.is_column_set, c.xml_collection_id, t.is_user_defined,
       COLLATIONPROPERTY(c.collation_name, 'CodePage')
FROM sys.tables AS tab
JOIN sys.schemas AS s ON s.schema_id = tab.schema_id
JOIN sys.columns AS c ON c.object_id = tab.object_id
JOIN sys.types AS t ON t.user_type_id = c.user_type_id
WHERE s.name = @schema AND tab.name = @table
ORDER BY c.column_id;";

        // Neither connection is owned by the synchronizer.
        public static int Sync(DbConnection source, DbConnection destination)
        {
            using (DbTransaction transaction = destination.BeginTransaction())
            {
                using (DbCommand command = Command(destination, transaction, @"
DECLARE @result int;
EXEC @result = sys.sp_getapplock
    @Resource = N'DbSync.SchemaSynchronizer', @LockMode = 'Exclusive',
    @LockOwner = 'Transaction', @LockTimeout = 15000, @DbPrincipal = 'public';
SELECT @result;"))
                {
                    if ((int)command.ExecuteScalar() < 0)
                        throw new InvalidOperationException("Could not acquire the destination schema sync lock.");
                }

                int changes = 0;
                foreach (TableName table in ReadConfiguration(destination, transaction))
                {
                    try
                    {
                        changes += SyncTable(source, destination, transaction, table);
                    }
                    catch (Exception error) when (error is InvalidOperationException || error is DbException)
                    {
                        throw new InvalidOperationException(table.Sql + ": " + error.Message, error);
                    }
                }
                transaction.Commit();
                return changes;
            }
        }

        private static List<TableName> ReadConfiguration(DbConnection connection, DbTransaction transaction)
        {
            var tables = new List<TableName>();
            using (DbCommand command = Command(connection, transaction, @"
SELECT [SchemaName], [TableName]
FROM [conf].[TableToSync]
ORDER BY [SchemaName], [TableName];"))
            using (DbDataReader reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    var table = new TableName(reader.GetString(0), reader.GetString(1));
                    if (string.Equals(table.Schema, "conf", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(table.Name, "TableToSync", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("The configuration table cannot sync itself.");
                    }
                    tables.Add(table);
                }
            }
            return tables;
        }

        private static int SyncTable(DbConnection source, DbConnection destination,
            DbTransaction transaction, TableName table)
        {
            List<Column> sourceColumns = ReadColumns(source, null, table);
            if (sourceColumns.Count == 0)
                throw new InvalidOperationException("Source table is missing or its metadata is inaccessible.");

            foreach (Column column in sourceColumns)
                column.RequireSupported();

            List<Column> destinationColumns = ReadColumns(destination, transaction, table);
            if (destinationColumns.Count == 0)
            {
                int changes = CreateSchemaIfMissing(destination, transaction, table.Schema);
                string definitions = string.Join(", ", sourceColumns.Select(column =>
                    column.Definition(column.Length, column.Nullable)));
                Execute(destination, transaction, "CREATE TABLE " + table.Sql + " (" + definitions + ");");
                return changes + 1;
            }

            var sourceByName = sourceColumns.ToDictionary(column => column.Name, StringComparer.Ordinal);
            var destinationByName = destinationColumns.ToDictionary(column => column.Name, StringComparer.Ordinal);
            foreach (Column target in destinationColumns)
            {
                if (!sourceByName.ContainsKey(target.Name) && !target.CanOmit)
                {
                    throw new InvalidOperationException("Destination-only column " + Quote(target.Name) +
                        " requires a value and has no default.");
                }
            }

            int applied = 0;
            foreach (Column column in sourceColumns)
            {
                Column target;
                if (!destinationByName.TryGetValue(column.Name, out target))
                {
                    // Existing rows have no source value for this column.
                    Execute(destination, transaction, "ALTER TABLE " + table.Sql + " ADD " +
                        column.Definition(column.Length, true) + ";");
                    applied++;
                    continue;
                }

                target.RequireSupported();
                if (!target.CanStore(column))
                {
                    throw new InvalidOperationException("Incompatible types or precision for column " +
                        Quote(column.Name) + ".");
                }

                int length = column.Length == -1 || target.Length == -1
                    ? -1 : Math.Max(column.Length, target.Length);
                bool nullable = target.Nullable || column.Nullable;
                string collation = column.Collation;
                bool collationChanges = !string.Equals(collation, target.Collation, StringComparison.OrdinalIgnoreCase);
                if ((!column.HasLength || length == target.Length) && nullable == target.Nullable && !collationChanges)
                    continue;

                if (target.Identity && nullable)
                    throw new InvalidOperationException("Cannot make identity column " + Quote(column.Name) + " nullable.");

                if (collationChanges && column.IsNonUnicode && column.CodePage != target.CodePage)
                    RequireEmptyTable(destination, transaction, table, column);

                // Keep the destination precision and scale when they already accommodate the source.
                Execute(destination, transaction, "ALTER TABLE " + table.Sql + " ALTER COLUMN " +
                    target.Definition(length, nullable, collation) + ";");
                applied++;
            }

            return applied;
        }

        private static void RequireEmptyTable(DbConnection connection, DbTransaction transaction,
            TableName table, Column column)
        {
            using (DbCommand command = Command(connection, transaction,
                "SELECT TOP (1) 1 FROM " + table.Sql + " WITH (TABLOCKX, HOLDLOCK);"))
            {
                if (command.ExecuteScalar() != null)
                {
                    throw new InvalidOperationException("Changing the code page of " + Quote(column.Name) +
                        " could lose existing data. Migrate the data explicitly before running sync.");
                }
            }
        }

        private static int CreateSchemaIfMissing(DbConnection connection, DbTransaction transaction, string schema)
        {
            using (DbCommand command = Command(connection, transaction, "SELECT SCHEMA_ID(@schema);"))
            {
                AddParameter(command, "@schema", schema);
                if (command.ExecuteScalar() != DBNull.Value)
                    return 0;
            }

            Execute(connection, transaction, "CREATE SCHEMA " + Quote(schema) + ";");
            return 1;
        }

        private static List<Column> ReadColumns(DbConnection connection, DbTransaction transaction, TableName table)
        {
            var columns = new List<Column>();
            using (DbCommand command = Command(connection, transaction, ColumnQuery))
            {
                AddParameter(command, "@schema", table.Schema);
                AddParameter(command, "@table", table.Name);
                using (DbDataReader reader = command.ExecuteReader())
                {
                    while (reader.Read())
                        columns.Add(new Column(reader));
                }
            }
            return columns;
        }

        private static DbCommand Command(DbConnection connection, DbTransaction transaction, string sql)
        {
            DbCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            return command;
        }

        private static void AddParameter(DbCommand command, string name, string value)
        {
            DbParameter parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.DbType = DbType.String;
            parameter.Size = 128;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        private static void Execute(DbConnection connection, DbTransaction transaction, string sql)
        {
            using (DbCommand command = Command(connection, transaction, sql))
                command.ExecuteNonQuery();
        }

        private static string Quote(string name)
        {
            return "[" + name.Replace("]", "]]") + "]";
        }

        private sealed class TableName
        {
            public readonly string Schema;
            public readonly string Name;

            public TableName(string schema, string name)
            {
                if (string.IsNullOrWhiteSpace(schema) || string.IsNullOrWhiteSpace(name))
                    throw new InvalidOperationException("Configured schema and table names must be nonempty.");
                Schema = schema;
                Name = name;
            }

            public string Sql { get { return Quote(Schema) + "." + Quote(Name); } }
        }

        private sealed class Column
        {
            private static readonly HashSet<string> ScalarTypes = new HashSet<string>(StringComparer.Ordinal)
            {
                "bigint", "bit", "date", "datetime", "int", "money", "real", "smalldatetime",
                "smallint", "smallmoney", "sql_variant", "tinyint", "uniqueidentifier", "xml"
            };

            public readonly string Name;
            public readonly string Type;
            public readonly int Length;
            public readonly int Precision;
            public readonly int Scale;
            public readonly string Collation;
            public readonly int? CodePage;
            public readonly bool Nullable;
            public readonly bool Identity;
            private readonly bool hasDefault;
            private readonly bool computed;
            private readonly bool generated;
            private readonly bool unsupported;

            public Column(DbDataReader reader)
            {
                Name = reader.GetString(0);
                Type = reader.GetString(1);
                Length = reader.GetInt16(2);
                Precision = reader.GetByte(3);
                Scale = reader.GetByte(4);
                Collation = reader.IsDBNull(5) ? null : reader.GetString(5);
                Nullable = reader.GetBoolean(6);
                hasDefault = reader.GetInt32(7) != 0;
                Identity = reader.GetBoolean(8);
                computed = reader.GetBoolean(9);
                generated = reader.GetByte(11) != 0;
                unsupported = computed || generated || reader.GetBoolean(10) || !reader.IsDBNull(12) ||
                    reader.GetBoolean(13) || reader.GetBoolean(14) || reader.GetInt32(15) != 0 ||
                    reader.GetBoolean(16);
                CodePage = reader.IsDBNull(17) ? (int?)null :
                    Convert.ToInt32(reader.GetValue(17), CultureInfo.InvariantCulture);
            }

            public bool CanOmit
            {
                get { return Nullable || hasDefault || Identity || computed || generated || Type == "timestamp"; }
            }

            public bool IsNonUnicode { get { return Type == "char" || Type == "varchar"; } }

            public bool HasLength
            {
                get
                {
                    return IsNonUnicode || Type == "nchar" || Type == "nvarchar" ||
                        Type == "binary" || Type == "varbinary";
                }
            }

            private bool HasScale { get { return Type == "time" || Type == "datetime2" || Type == "datetimeoffset"; } }
            private bool IsDecimal { get { return Type == "decimal" || Type == "numeric"; } }

            public bool CanStore(Column source)
            {
                if (Type != source.Type)
                    return false;
                if (IsDecimal)
                    return Scale >= source.Scale && Precision - Scale >= source.Precision - source.Scale;
                if (HasScale)
                    return Scale >= source.Scale;
                if (Type == "float")
                    return Precision >= source.Precision;
                return true;
            }

            public void RequireSupported()
            {
                if (unsupported || !(HasLength || HasScale || IsDecimal || Type == "float" || ScalarTypes.Contains(Type)))
                    throw new InvalidOperationException("Unsupported column " + Quote(Name) + " of type " + Type + ".");
            }

            public string Definition(int length, bool nullable, string collation)
            {
                string type = Type;
                if (HasLength)
                {
                    if (length != -1 && (Type == "nchar" || Type == "nvarchar"))
                        length /= 2; // SQL Server reports bytes for Unicode columns.
                    type += "(" + (length == -1 ? "max" : Format(length)) + ")";
                }
                else if (IsDecimal)
                    type += "(" + Format(Precision) + "," + Format(Scale) + ")";
                else if (Type == "float")
                    type += "(" + Format(Precision) + ")";
                else if (HasScale)
                    type += "(" + Format(Scale) + ")";

                if (collation != null)
                {
                    if (!Regex.IsMatch(collation, @"\A[A-Za-z0-9_]+\z"))
                        throw new InvalidOperationException("Unexpected SQL Server collation name.");
                    type += " COLLATE " + collation;
                }

                return Quote(Name) + " " + type + (nullable ? " NULL" : " NOT NULL");
            }

            public string Definition(int length, bool nullable)
            {
                return Definition(length, nullable, Collation);
            }

            private static string Format(int value)
            {
                return value.ToString(CultureInfo.InvariantCulture);
            }
        }
    }
}
