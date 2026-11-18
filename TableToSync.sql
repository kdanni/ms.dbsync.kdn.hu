IF SCHEMA_ID(N'conf') IS NULL
    EXEC(N'CREATE SCHEMA [conf]');
GO

IF OBJECT_ID(N'[conf].[TableToSync]', N'U') IS NULL
BEGIN
    CREATE TABLE [conf].[TableToSync]
    (
        [SchemaName] sysname NOT NULL CONSTRAINT [DF_TableToSync_SchemaName] DEFAULT N'dbo',
        [TableName] sysname NOT NULL,
        CONSTRAINT [PK_TableToSync] PRIMARY KEY ([SchemaName], [TableName])
    );
END;
GO
