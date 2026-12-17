-- Optimistic concurrency token for conditional EndpointMetadata writes.
IF COL_LENGTH('[$schema$].[EndpointMetadata]', 'RowVersion') IS NULL
    ALTER TABLE [$schema$].[EndpointMetadata] ADD [RowVersion] ROWVERSION NOT NULL;
GO
