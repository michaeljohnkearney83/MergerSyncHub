/*
    08_billing.sql
    Billing feed: Firm A's finance system drops a nightly XML export of bills (invoices) on an SFTP server,
    and the worker loads it into the hub (see SyncHub.Worker/Pipeline/BillingFeedService.cs).

      stg.Bill        one batch per file (or replay), kept briefly for audit, like stg.Matter
      core.Bill       bills in the combined register, linked to core.Matter
      ops.FileIngest  one row per file processed: the audit trail of what was loaded, rejected and why,
                      and the ledger that stops the same file being loaded twice

    Re-runnable WITHOUT losing data: tables are created only if missing and procedures are CREATE OR ALTER,
    so this can be applied to a database that already holds synced data (setup.ps1 and db-init run it).
    03_synchub_schema.sql drops these tables first when the whole schema is rebuilt, because core.Bill
    references core.Matter.
*/
USE SyncHub;
GO
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

/* Orphan bills wait for a matter, the way orphan matters wait for a client. */
IF COL_LENGTH('ops.DeadLetter', 'RelatedMatterKey') IS NULL
    ALTER TABLE ops.DeadLetter ADD RelatedMatterKey varchar(50) NULL;
GO

IF OBJECT_ID(N'stg.Bill') IS NULL
BEGIN
    CREATE TABLE stg.Bill
    (
        StagedBillId        bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_stgBill PRIMARY KEY,
        SyncRunId           bigint         NOT NULL,
        Source              varchar(20)    NOT NULL,
        SourceBillKey       varchar(50)    NOT NULL,
        MatterSource        varchar(20)    NOT NULL,   -- the source whose matter this bill belongs to
        SourceMatterKey     varchar(50)    NOT NULL,
        BillNumber          nvarchar(30)   NOT NULL,
        BillDate            date           NOT NULL,
        Currency            char(3)        NOT NULL,
        FeesAmount          decimal(19,2)  NOT NULL,
        DisbursementsAmount decimal(19,2)  NOT NULL,
        TaxAmount           decimal(19,2)  NOT NULL,
        TotalAmount         decimal(19,2)  NOT NULL,
        AmountPaid          decimal(19,2)  NOT NULL,
        Status              varchar(20)    NOT NULL,
        SourceModifiedUtc   datetime2(3)   NOT NULL,
        SourceFile          nvarchar(260)  NULL,       -- null for replays
        RawPayload          nvarchar(max)  NOT NULL,
        StagedAtUtc         datetime2(3)   NOT NULL CONSTRAINT DF_stgBill_Staged DEFAULT (SYSUTCDATETIME())
    );
    CREATE INDEX IX_stgBill_Run ON stg.Bill (SyncRunId, Source, SourceBillKey);
END;
GO

IF OBJECT_ID(N'core.Bill') IS NULL
BEGIN
    CREATE TABLE core.Bill
    (
        BillId              int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Bill PRIMARY KEY,
        Source              varchar(20)    NOT NULL,
        SourceBillKey       varchar(50)    NOT NULL,
        MatterId            int            NOT NULL CONSTRAINT FK_Bill_Matter REFERENCES core.Matter (MatterId),
        BillNumber          nvarchar(30)   NOT NULL,
        BillDate            date           NOT NULL,
        Currency            char(3)        NOT NULL,
        FeesAmount          decimal(19,2)  NOT NULL,   -- decimal, never float: money must add up to the penny
        DisbursementsAmount decimal(19,2)  NOT NULL,
        TaxAmount           decimal(19,2)  NOT NULL,
        TotalAmount         decimal(19,2)  NOT NULL,
        AmountPaid          decimal(19,2)  NOT NULL,
        Status              varchar(20)    NOT NULL
                            CONSTRAINT CK_Bill_Status CHECK (Status IN ('Issued', 'PartPaid', 'Paid', 'WrittenOff')),
        SourceModifiedUtc   datetime2(3)   NOT NULL,
        SourceFile          nvarchar(260)  NULL,       -- lineage: which export last changed this bill
        RowHash             binary(32)     NOT NULL,
        CreatedAtUtc        datetime2(3)   NOT NULL CONSTRAINT DF_Bill_Created DEFAULT (SYSUTCDATETIME()),
        UpdatedAtUtc        datetime2(3)   NOT NULL CONSTRAINT DF_Bill_Updated DEFAULT (SYSUTCDATETIME()),
        LastSyncRunId       bigint         NOT NULL,
        CONSTRAINT UX_Bill_SourceKey UNIQUE (Source, SourceBillKey)
    );
    -- "Billed and outstanding for this matter" is the question finance reports ask most
    CREATE INDEX IX_Bill_Matter ON core.Bill (MatterId) INCLUDE (BillDate, TotalAmount, AmountPaid, Status);
END;
GO

IF OBJECT_ID(N'ops.FileIngest') IS NULL
BEGIN
    CREATE TABLE ops.FileIngest
    (
        FileIngestId    bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_FileIngest PRIMARY KEY,
        Source          varchar(20)    NOT NULL,
        FileName        nvarchar(260)  NOT NULL,
        FileHash        binary(32)     NULL,       -- SHA-256 of the content: a renamed copy is still a duplicate.
                                                   -- NULL when the file was refused before download (too big).
        SizeBytes       bigint         NOT NULL,
        SyncRunId       bigint         NULL,
        Status          varchar(20)    NOT NULL CONSTRAINT CK_FileIngest_Status CHECK (Status IN ('Loaded', 'Rejected')),
        ExportId        nvarchar(50)   NULL,       -- the finance system's own id for the export
        DeclaredCount   int            NULL,       -- the control total in the file header
        BillsRead       int            NOT NULL CONSTRAINT DF_FileIngest_Read DEFAULT (0),
        BillsLoaded     int            NOT NULL CONSTRAINT DF_FileIngest_Loaded DEFAULT (0),
        BillsRejected   int            NOT NULL CONSTRAINT DF_FileIngest_Rejected DEFAULT (0),
        Error           nvarchar(2000) NULL,
        ProcessedAtUtc  datetime2(3)   NOT NULL CONSTRAINT DF_FileIngest_Processed DEFAULT (SYSUTCDATETIME())
    );
    -- A file's content can be loaded once. A rejected file can be dropped again once it's fixed.
    -- About one row a day, so it's kept as the audit trail of what finance sent rather than purged.
    CREATE UNIQUE INDEX UX_FileIngest_Loaded ON ops.FileIngest (Source, FileHash) WHERE Status = 'Loaded';
    CREATE INDEX IX_FileIngest_Processed ON ops.FileIngest (ProcessedAtUtc DESC);
END;
GO

/* ===========================================================================
   Merge: bills
   Same shape as usp_MergeMatters: set-based, idempotent (row hash), orphans dead-lettered.
   One difference: newer-wins applies to every load, not just replays. The finance export stamps
   UTC, so its timestamps are reliable (Firm A's local time isn't, which is why its scheduled
   reads skip the check), and a file that arrives late or is dropped again must not overwrite
   newer figures with older ones.
=========================================================================== */
CREATE OR ALTER PROCEDURE core.usp_MergeBills
    @SyncRunId bigint
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    CREATE TABLE #src
    (
        Source varchar(20) NOT NULL, SourceBillKey varchar(50) NOT NULL, MatterSource varchar(20) NOT NULL,
        SourceMatterKey varchar(50) NOT NULL, MatterId int NULL, BillNumber nvarchar(30) NOT NULL, BillDate date NOT NULL,
        Currency char(3) NOT NULL, FeesAmount decimal(19,2) NOT NULL, DisbursementsAmount decimal(19,2) NOT NULL,
        TaxAmount decimal(19,2) NOT NULL, TotalAmount decimal(19,2) NOT NULL, AmountPaid decimal(19,2) NOT NULL,
        Status varchar(20) NOT NULL, SourceModifiedUtc datetime2(3) NOT NULL, SourceFile nvarchar(260) NULL,
        RawPayload nvarchar(max) NOT NULL, RowHash binary(32) NOT NULL,
        PRIMARY KEY (Source, SourceBillKey)
    );

    INSERT #src
    SELECT d.Source, d.SourceBillKey, d.MatterSource, d.SourceMatterKey, m.MatterId, d.BillNumber, d.BillDate,
           d.Currency, d.FeesAmount, d.DisbursementsAmount, d.TaxAmount, d.TotalAmount, d.AmountPaid, d.Status,
           d.SourceModifiedUtc, d.SourceFile, d.RawPayload,
           -- SourceFile is left out of the hash: the same bill in a later file isn't a change
           HASHBYTES('SHA2_256', CONCAT(d.MatterSource, N'|', d.SourceMatterKey, N'|', d.BillNumber, N'|',
                                        CONVERT(char(10), d.BillDate, 23), N'|', d.Currency, N'|',
                                        d.FeesAmount, N'|', d.DisbursementsAmount, N'|', d.TaxAmount, N'|',
                                        d.TotalAmount, N'|', d.AmountPaid, N'|', d.Status))
    FROM (
        -- The latest version of each bill in this run (a file shouldn't repeat one, but a replay batch can)
        SELECT s.Source, s.SourceBillKey, s.MatterSource, s.SourceMatterKey, s.BillNumber, s.BillDate, s.Currency,
               s.FeesAmount, s.DisbursementsAmount, s.TaxAmount, s.TotalAmount, s.AmountPaid, s.Status,
               s.SourceModifiedUtc, s.SourceFile, s.RawPayload,
               ROW_NUMBER() OVER (PARTITION BY s.Source, s.SourceBillKey
                                  ORDER BY s.SourceModifiedUtc DESC, s.StagedBillId DESC) AS rn
        FROM stg.Bill s
        WHERE s.SyncRunId = @SyncRunId
    ) d
    LEFT JOIN core.Matter m ON m.Source = d.MatterSource AND m.SourceMatterKey = d.SourceMatterKey
    WHERE d.rn = 1;

    DECLARE @Changes TABLE (Action nvarchar(10));
    DECLARE @Orphans int = (SELECT COUNT(*) FROM #src WHERE MatterId IS NULL);
    DECLARE @Message nvarchar(200) = N' is not in the hub. Bills are re-queued automatically when the matter arrives.';

    BEGIN TRAN;

    /* Orphans: the matter isn't in the hub (yet). Dead-letter them rather than fail the file. */
    UPDATE dl
       SET LastSyncRunId = @SyncRunId, LastSeenAtUtc = SYSUTCDATETIME(),
           OccurrenceCount = dl.OccurrenceCount + 1,
           ReplayAttempts = dl.ReplayAttempts + CASE WHEN dl.Status = 'ReplayRequested' THEN 1 ELSE 0 END,
           Status = 'New', ErrorType = 'OrphanBill',
           ErrorMessage = CONCAT(N'Matter ', s.SourceMatterKey, N' from ', s.MatterSource, @Message),
           Payload = s.RawPayload, RelatedMatterKey = s.SourceMatterKey
      FROM ops.DeadLetter dl
      JOIN #src s ON dl.Source = s.Source AND dl.Entity = 'Bill' AND dl.SourceKey = s.SourceBillKey
     WHERE s.MatterId IS NULL AND dl.Status IN ('New', 'ReplayRequested');

    INSERT ops.DeadLetter (FirstSyncRunId, LastSyncRunId, Source, Entity, SourceKey, RelatedMatterKey, ErrorType, ErrorMessage, Payload)
    SELECT @SyncRunId, @SyncRunId, s.Source, 'Bill', s.SourceBillKey, s.SourceMatterKey, 'OrphanBill',
           CONCAT(N'Matter ', s.SourceMatterKey, N' from ', s.MatterSource, @Message), s.RawPayload
      FROM #src s
     WHERE s.MatterId IS NULL
       AND NOT EXISTS (SELECT 1 FROM ops.DeadLetter dl
                        WHERE dl.Source = s.Source AND dl.Entity = 'Bill' AND dl.SourceKey = s.SourceBillKey
                          AND dl.Status IN ('New', 'ReplayRequested'));

    MERGE core.Bill WITH (HOLDLOCK) AS t
    USING (SELECT Source, SourceBillKey, MatterId, BillNumber, BillDate, Currency, FeesAmount, DisbursementsAmount,
                  TaxAmount, TotalAmount, AmountPaid, Status, SourceModifiedUtc, SourceFile, RowHash
             FROM #src WHERE MatterId IS NOT NULL) AS s
       ON t.Source = s.Source AND t.SourceBillKey = s.SourceBillKey
    WHEN MATCHED AND t.RowHash <> s.RowHash AND s.SourceModifiedUtc >= t.SourceModifiedUtc THEN
        UPDATE SET MatterId = s.MatterId, BillNumber = s.BillNumber, BillDate = s.BillDate, Currency = s.Currency,
                   FeesAmount = s.FeesAmount, DisbursementsAmount = s.DisbursementsAmount, TaxAmount = s.TaxAmount,
                   TotalAmount = s.TotalAmount, AmountPaid = s.AmountPaid, Status = s.Status,
                   SourceModifiedUtc = s.SourceModifiedUtc, SourceFile = ISNULL(s.SourceFile, t.SourceFile),
                   RowHash = s.RowHash, UpdatedAtUtc = SYSUTCDATETIME(), LastSyncRunId = @SyncRunId
    WHEN NOT MATCHED BY TARGET THEN
        INSERT (Source, SourceBillKey, MatterId, BillNumber, BillDate, Currency, FeesAmount, DisbursementsAmount,
                TaxAmount, TotalAmount, AmountPaid, Status, SourceModifiedUtc, SourceFile, RowHash, LastSyncRunId)
        VALUES (s.Source, s.SourceBillKey, s.MatterId, s.BillNumber, s.BillDate, s.Currency, s.FeesAmount,
                s.DisbursementsAmount, s.TaxAmount, s.TotalAmount, s.AmountPaid, s.Status, s.SourceModifiedUtc,
                s.SourceFile, s.RowHash, @SyncRunId)
    OUTPUT $action INTO @Changes;

    UPDATE dl
       SET Status = 'Resolved', ResolvedAtUtc = SYSUTCDATETIME(),
           ResolutionNote = LEFT(CONCAT(dl.ResolutionNote + N' | ', N'Auto-resolved: merged in sync run ', @SyncRunId), 1000)
      FROM ops.DeadLetter dl
      JOIN #src s ON dl.Source = s.Source AND dl.Entity = 'Bill' AND dl.SourceKey = s.SourceBillKey
     WHERE s.MatterId IS NOT NULL AND dl.Status IN ('New', 'ReplayRequested');

    COMMIT;

    SELECT Inserted = ISNULL(SUM(CASE WHEN Action = 'INSERT' THEN 1 ELSE 0 END), 0),
           Updated  = ISNULL(SUM(CASE WHEN Action = 'UPDATE' THEN 1 ELSE 0 END), 0),
           Failed   = @Orphans
      FROM @Changes;
END;
GO

/* Self-healing orphans: once a bill's matter has synced, queue the bill for replay. Run every cycle,
   after the source syncs, so a bill that arrived before its matter loads without anyone touching it. */
CREATE OR ALTER PROCEDURE ops.usp_RequeueOrphanBills
    @Source       varchar(20),
    @MatterSource varchar(20)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dl
       SET Status = 'ReplayRequested'
      FROM ops.DeadLetter dl
     WHERE dl.Source = @Source AND dl.Entity = 'Bill' AND dl.ErrorType = 'OrphanBill' AND dl.Status = 'New'
       AND EXISTS (SELECT 1 FROM core.Matter m WHERE m.Source = @MatterSource AND m.SourceMatterKey = dl.RelatedMatterKey);
    SELECT Requeued = @@ROWCOUNT;
END;
GO

/* A replayed bill that had no bill number was dead-lettered as "file#position". Once support adds the number
   it's tracked under that number instead, so the old dead letter is closed here, or it would sit in the
   replay queue for ever. */
CREATE OR ALTER PROCEDURE ops.usp_SupersedeDeadLetter
    @DeadLetterId bigint,
    @Note         nvarchar(1000)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE ops.DeadLetter
       SET Status = 'Resolved', ResolvedAtUtc = SYSUTCDATETIME(),
           ResolutionNote = LEFT(CONCAT(ResolutionNote + N' | ', @Note), 1000)
     WHERE DeadLetterId = @DeadLetterId AND Status IN ('New', 'ReplayRequested');
END;
GO

/* ===========================================================================
   File ledger
=========================================================================== */
CREATE OR ALTER PROCEDURE ops.usp_IsFileLoaded
    @Source   varchar(20),
    @FileHash binary(32)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM ops.FileIngest
                                   WHERE Source = @Source AND FileHash = @FileHash AND Status = 'Loaded')
                     THEN 1 ELSE 0 END AS bit);
END;
GO

CREATE OR ALTER PROCEDURE ops.usp_RecordFileIngest
    @Source        varchar(20),
    @FileName      nvarchar(260),
    @FileHash      binary(32) = NULL,
    @SizeBytes     bigint,
    @SyncRunId     bigint = NULL,
    @Status        varchar(20),
    @ExportId      nvarchar(50) = NULL,
    @DeclaredCount int = NULL,
    @BillsRead     int = 0,
    @BillsLoaded   int = 0,
    @BillsRejected int = 0,
    @Error         nvarchar(2000) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    INSERT ops.FileIngest (Source, FileName, FileHash, SizeBytes, SyncRunId, Status, ExportId, DeclaredCount,
                           BillsRead, BillsLoaded, BillsRejected, Error)
    VALUES (@Source, @FileName, @FileHash, @SizeBytes, @SyncRunId, @Status, @ExportId, @DeclaredCount,
            @BillsRead, @BillsLoaded, @BillsRejected, @Error);
END;
GO
