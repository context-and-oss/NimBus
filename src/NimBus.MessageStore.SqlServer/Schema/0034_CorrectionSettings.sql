-- Operations agent support (Spec 051 §4): the fields of each event type that an approval request
-- may name as wrong, with their evidence sources, as JSON.
IF COL_LENGTH('[$schema$].[EndpointMetadata]', 'CorrectionSettingsJson') IS NULL
    ALTER TABLE [$schema$].[EndpointMetadata] ADD [CorrectionSettingsJson] NVARCHAR(MAX) NULL;
GO
