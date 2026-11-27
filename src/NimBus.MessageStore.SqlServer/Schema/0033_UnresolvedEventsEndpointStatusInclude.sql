-- The endpoint counts (SqlServerMessageTrackingStore.DownloadEndpointStateCount) group the open
-- UnresolvedEvents of one endpoint by Status and read MIN(UpdatedAtUtc) per status:
--   WHERE EndpointId = @EndpointId AND Deleted = 0 AND Status IN (...) GROUP BY Status
-- IX_UnresolvedEvents_EndpointId_Status from 0003 seeks that predicate but has no UpdatedAtUtc, so
-- the plan did a clustered-index Key Lookup for every open row to compute the MIN, or scanned the
-- clustered index once the backlog was large. Including UpdatedAtUtc makes the query covered by an
-- Index Seek on this index. The keys and the Deleted = 0 filter stay as 0003 created them.
-- Plan evidence (before/after operators and logical reads on a ~10,000-row Failed backlog): PENDING,
-- to be measured against a live SQL Server before this merges (AF-219, review follow-up P4).
--
-- DROP_EXISTING rebuilds the index in one statement, so the table is never without it. The build is
-- ONLINE only on editions that support online index operations (EngineEdition 3 = Enterprise,
-- Developer or Evaluation; 5 = Azure SQL Database; 8 = Azure SQL Managed Instance). On Standard and
-- Express it runs offline and blocks writes to UnresolvedEvents while it runs. No timeout is set
-- here: the script runs under SqlServerMessageStoreOptions.SchemaUpgradeTimeoutSeconds.
IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes i
    INNER JOIN sys.tables t ON i.object_id = t.object_id
    INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
    INNER JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
    INNER JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
    WHERE s.name = '$schema$'
      AND t.name = 'UnresolvedEvents'
      AND i.name = 'IX_UnresolvedEvents_EndpointId_Status'
      AND c.name = 'UpdatedAtUtc'
      AND ic.is_included_column = 1
)
BEGIN
    DECLARE @IndexExists BIT = CASE WHEN EXISTS (
        SELECT 1
        FROM sys.indexes i
        INNER JOIN sys.tables t ON i.object_id = t.object_id
        INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
        WHERE s.name = '$schema$'
          AND t.name = 'UnresolvedEvents'
          AND i.name = 'IX_UnresolvedEvents_EndpointId_Status'
    ) THEN 1 ELSE 0 END;
    DECLARE @Online BIT = CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS INT) IN (3, 5, 8) THEN 1 ELSE 0 END;

    -- DROP_EXISTING needs the index to exist; a schema that lost it gets it created with the new shape.
    -- The options are added as text, so an edition without online builds never compiles ONLINE = ON.
    DECLARE @Options NVARCHAR(100) =
        CASE
            WHEN @IndexExists = 1 AND @Online = 1 THEN N' WITH (DROP_EXISTING = ON, ONLINE = ON)'
            WHEN @IndexExists = 1 THEN N' WITH (DROP_EXISTING = ON)'
            WHEN @Online = 1 THEN N' WITH (ONLINE = ON)'
            ELSE N''
        END;

    DECLARE @Sql NVARCHAR(MAX) = N'CREATE NONCLUSTERED INDEX [IX_UnresolvedEvents_EndpointId_Status]
        ON [$schema$].[UnresolvedEvents] ([EndpointId] ASC, [Status] ASC)
        INCLUDE ([UpdatedAtUtc])
        WHERE [Deleted] = 0' + @Options + N';';

    EXEC sys.sp_executesql @Sql;
END
GO
