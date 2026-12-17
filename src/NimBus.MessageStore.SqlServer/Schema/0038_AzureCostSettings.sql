-- Platform-wide Azure Cost resource exclusion filter shared across all Site Owners.
-- A single row holding the excluded ARM resource IDs as a JSON array. No seed:
-- a missing row means every resource in the resource group is included.
IF OBJECT_ID('[$schema$].[AzureCostSettings]', 'U') IS NULL
BEGIN
    CREATE TABLE [$schema$].[AzureCostSettings] (
        [Id]                  NVARCHAR(50)  NOT NULL PRIMARY KEY,
        [ExcludedResourceIds] NVARCHAR(MAX) NOT NULL CONSTRAINT [DF_AzureCostSettings_ExcludedResourceIds] DEFAULT (N'[]'),
        [UpdatedAtUtc]        DATETIME2     NOT NULL CONSTRAINT [DF_AzureCostSettings_UpdatedAtUtc] DEFAULT (SYSUTCDATETIME())
    );
END
GO
