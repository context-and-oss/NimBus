-- Every SqlServerMetricsStore aggregate query (GetEndpointMetrics, GetEndpointLatencyMetrics,
-- GetTimeSeriesMetrics, GetEventTypeTimeSeriesMetrics and GetLatencyTimeSeriesMetrics) filters
-- Messages by a bus-wide EnqueuedTimeUtc range [From, To) and MessageType, with no EndpointId
-- predicate. IX_Messages_EnqueuedTimeUtc from 0014 has no included columns, so SQL Server either
-- performed a clustered-index Key Lookup per row or scanned the entire clustered index (including
-- MessageContentJson NVARCHAR(MAX)) four times concurrently on every Metrics page load.
-- Including the lightweight metrics columns makes all five aggregate queries index-only seeks
-- over the time window without touching clustered payload pages.
--
-- The build is ONLINE only on editions that support online index operations (EngineEdition 3 =
-- Enterprise, Developer or Evaluation; 5 = Azure SQL Database; 8 = Azure SQL Managed Instance).
-- On Standard and Express it runs offline and blocks writes to Messages while it runs. No timeout
-- is set here: the script runs under SqlServerMessageStoreOptions.SchemaUpgradeTimeoutSeconds.
IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes i
    INNER JOIN sys.tables t ON i.object_id = t.object_id
    INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
    WHERE s.name = '$schema$'
      AND t.name = 'Messages'
      AND i.name = 'IX_Messages_EnqueuedTimeUtc_Metrics'
)
BEGIN
    DECLARE @Online BIT = CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS INT) IN (3, 5, 8) THEN 1 ELSE 0 END;
    DECLARE @Options NVARCHAR(50) = CASE WHEN @Online = 1 THEN N' WITH (ONLINE = ON)' ELSE N'' END;

    DECLARE @Sql NVARCHAR(MAX) = N'CREATE NONCLUSTERED INDEX [IX_Messages_EnqueuedTimeUtc_Metrics]
        ON [$schema$].[Messages] ([EnqueuedTimeUtc] ASC, [MessageType] ASC)
        INCLUDE ([EndpointId], [EventTypeId], [FromAddress], [QueueTimeMs], [ProcessingTimeMs])' + @Options + N';';

    EXEC sys.sp_executesql @Sql;
END
GO
