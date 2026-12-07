-- StaleWriteGuard: the MessageIds of the terminal responses applied to a row (a JSON array of
-- strings, most recent last, the latest StaleWriteGuard.MaxRecordedTerminalResponses). The
-- UnresolvedEvents MERGE refuses a terminal response whose id is already listed, so a late copy
-- of an older attempt's response cannot overwrite a newer outcome. NULL on rows written before
-- this script: they have no recorded ids and their next terminal response applies as before.
IF COL_LENGTH('[$schema$].[UnresolvedEvents]', 'AppliedTerminalMessageIds') IS NULL
    ALTER TABLE [$schema$].[UnresolvedEvents] ADD [AppliedTerminalMessageIds] NVARCHAR(MAX) NULL;
GO
