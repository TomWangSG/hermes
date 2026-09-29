/**********************************************************************************
    Hermes v1.3 - separate send batches from messages

    Run on the Hermes database, after v1.2.

    ONE COLUMN, AND IT EXISTS TO MAKE THE RETRY LIMIT MEAN WHAT IT SAYS.

    Distribution groups recipients by the documents they are configured to receive,
    so pressing Send once can produce several mails: a contact set up for the
    certificate of conformance must not receive the commercial invoice. Each mail
    needs its own EmailSend row, because each has its own recipients, its own
    attachments and its own success or failure.

    UQ_EmailSend_Attempt (PacketId, AttemptNumber) therefore forces AttemptNumber to
    number MESSAGES, not button presses. That left Distribution:MaxSendAttempts
    counting the wrong thing: a packet that fans out to three recipient groups
    consumed the whole allowance of three on its first send and could never be sent
    again, reported as "already been sent 3 times" when it had been sent once.

    SendBatch fixes it. Every message written by one Send shares a batch number; the
    retry limit counts DISTINCT batches. AttemptNumber keeps its meaning and its
    unique constraint, so nothing that reads the send history changes.

    BACKFILL. Existing rows are stamped with their own AttemptNumber as the batch,
    which treats every historical message as its own send. That is the pessimistic
    reading - it can only make a packet look closer to the limit, never further from
    it - and it is correct for any packet whose sends really were separate presses.
    Local test data written before this script may therefore need its EmailSend rows
    cleared; deployed environments have none, because distribution ships with v1.3.

    Re-runnable: every change is guarded.
**********************************************************************************/

USE [Hermes]
GO

SET NOCOUNT ON;
GO

----------------------------------------------------------------------------------
-- 1. The column. NULL first so the backfill can run, then tightened to NOT NULL.
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.EmailSend', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'dbo.EmailSend')
                     AND name = N'SendBatch')
BEGIN
    ALTER TABLE dbo.EmailSend ADD SendBatch INT NULL;
    PRINT 'Added dbo.EmailSend.SendBatch';
END
ELSE
BEGIN
    PRINT 'dbo.EmailSend.SendBatch already present - no change';
END
GO

----------------------------------------------------------------------------------
-- 2. Backfill. One batch per existing message, as described above.
----------------------------------------------------------------------------------
IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID(N'dbo.EmailSend')
             AND name = N'SendBatch')
BEGIN
    UPDATE dbo.EmailSend
       SET SendBatch = AttemptNumber
     WHERE SendBatch IS NULL;

    PRINT CONCAT('Backfilled ', @@ROWCOUNT, ' EmailSend row(s)');
END
GO

----------------------------------------------------------------------------------
-- 3. Tighten. A message always belongs to a batch.
----------------------------------------------------------------------------------
IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID(N'dbo.EmailSend')
             AND name = N'SendBatch'
             AND is_nullable = 1)
   AND NOT EXISTS (SELECT 1 FROM dbo.EmailSend WHERE SendBatch IS NULL)
BEGIN
    ALTER TABLE dbo.EmailSend ALTER COLUMN SendBatch INT NOT NULL;
    PRINT 'dbo.EmailSend.SendBatch is now NOT NULL';
END
GO

IF OBJECT_ID(N'dbo.EmailSend', N'U') IS NOT NULL
   AND EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.EmailSend') AND name = N'SendBatch')
   AND NOT EXISTS (SELECT 1 FROM sys.default_constraints
                   WHERE name = N'DF_EmailSend_SendBatch')
BEGIN
    -- Only so a hand-written INSERT during support work cannot fail on the column.
    -- The application always supplies a batch explicitly.
    ALTER TABLE dbo.EmailSend
        ADD CONSTRAINT DF_EmailSend_SendBatch DEFAULT (1) FOR SendBatch;
    PRINT 'Created DF_EmailSend_SendBatch';
END
GO

----------------------------------------------------------------------------------
-- 4. The retry limit counts DISTINCT SendBatch per packet, so that is the lookup.
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.EmailSend', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_EmailSend_Packet_Batch')
BEGIN
    CREATE NONCLUSTERED INDEX IX_EmailSend_Packet_Batch
        ON dbo.EmailSend (PacketId, SendBatch);
    PRINT 'Created IX_EmailSend_Packet_Batch';
END
GO

PRINT 'Hermes v1.3 schema complete.';
GO
