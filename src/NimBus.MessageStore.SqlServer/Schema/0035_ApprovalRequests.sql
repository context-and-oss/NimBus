-- Approval requests (Spec 051 §3): one row per request. RequestId is derived from the caller,
-- its client and its idempotency key, so the primary key makes a repeat of the key find the same
-- row. The filtered unique index lets a message hold one pending request. Version is the
-- optimistic-concurrency token.
IF OBJECT_ID('[$schema$].[ApprovalRequests]', 'U') IS NULL
BEGIN
    CREATE TABLE [$schema$].[ApprovalRequests] (
        [RequestId]      NVARCHAR(64)   NOT NULL,
        [EndpointId]     NVARCHAR(200)  NOT NULL,
        [EventId]        NVARCHAR(200)  NOT NULL,
        [SessionId]      NVARCHAR(200)  NULL,
        [EventTypeId]    NVARCHAR(200)  NOT NULL,
        [MessageId]      NVARCHAR(200)  NOT NULL,
        [TenantId]       NVARCHAR(64)   NOT NULL,
        [Caller]         NVARCHAR(256)  NOT NULL,
        [ClientId]       NVARCHAR(256)  NULL,
        [IsWorkload]     BIT            NOT NULL,
        [RequestedBy]    NVARCHAR(256)  NULL,
        [IdempotencyKey] NVARCHAR(64)   NOT NULL,
        [ContentHash]    NVARCHAR(64)   NOT NULL,
        [Summary]        NVARCHAR(1000) NOT NULL,
        [FieldsJson]     NVARCHAR(MAX)  NOT NULL,
        [State]          NVARCHAR(32)   NOT NULL,
        [CreatedAtUtc]   DATETIME2      NOT NULL,
        [UpdatedAtUtc]   DATETIME2      NOT NULL,
        [ExpiresAtUtc]   DATETIME2      NOT NULL,
        [DecidedBy]      NVARCHAR(256)  NULL,
        [DecidedAtUtc]   DATETIME2      NULL,
        [Note]           NVARCHAR(1000) NULL,
        [ValuesJson]     NVARCHAR(MAX)  NULL,
        [OperationId]    NVARCHAR(64)   NULL,
        [LeaseUntilUtc]  DATETIME2      NULL,
        [Detail]         NVARCHAR(1000) NULL,
        [PurgeAtUtc]     DATETIME2      NOT NULL,
        [Version]        NVARCHAR(32)   NOT NULL,
        CONSTRAINT [PK_ApprovalRequests] PRIMARY KEY ([RequestId])
    );

    -- One pending request per message.
    CREATE UNIQUE INDEX [UX_ApprovalRequests_Pending] ON [$schema$].[ApprovalRequests] ([EndpointId], [EventId])
        WHERE [State] = N'Pending';
    -- The inbox and the background task: requests by state, oldest first.
    CREATE INDEX [IX_ApprovalRequests_State_Created] ON [$schema$].[ApprovalRequests] ([State], [CreatedAtUtc]);
    -- Requests of one message.
    CREATE INDEX [IX_ApprovalRequests_Endpoint_Event] ON [$schema$].[ApprovalRequests] ([EndpointId], [EventId]);
    -- Retention purge.
    CREATE INDEX [IX_ApprovalRequests_Purge] ON [$schema$].[ApprovalRequests] ([PurgeAtUtc]);
END
GO

-- The time an approval request on the endpoint waits for a decision, in hours (Spec 051 §3.6).
-- NULL is the default of three days.
IF COL_LENGTH('[$schema$].[EndpointMetadata]', 'ApprovalExpiryHours') IS NULL
    ALTER TABLE [$schema$].[EndpointMetadata] ADD [ApprovalExpiryHours] INT NULL;
GO
