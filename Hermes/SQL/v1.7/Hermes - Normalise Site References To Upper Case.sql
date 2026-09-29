/**********************************************************************************
    Hermes v1.7 - one stored form for a site reference

    Run on the Hermes database, after v1.6.

    NO SCHEMA CHANGE. This corrects data and nothing else.

    Site references had been stored however they were typed. Customer 9033502 ended up
    with recipients under both "ecd" and "ECD", from a workbook import and a screen
    entry respectively.

    SQL Server's collation here is case-insensitive, so the two have been comparing
    equal and the problem has stayed invisible: the checklist lookup that matches a
    packet's site against customer configuration runs in the database, where "ecd" = "ECD".

    It will not stay invisible. Any comparison evaluated IN MEMORY is case-sensitive -
    a LINQ filter over a loaded list, a dictionary keyed on the site, a grouping in a
    report. The unit tests already run against the in-memory provider, which is
    case-sensitive, so the two halves of the application disagree about whether these
    are the same site. The failure that eventually surfaces would be a customer's
    documents quietly not being required, which is the worst kind: silent, and wrong in
    the safe-looking direction.

    From v1.7 the application upper-cases on the way in - the Customer Requirements
    screen, the CSV import, and packet creation. This brings existing rows into line.

    SAFE TO RUN. Collisions were checked for first: under the case-insensitive
    collation the unique indexes already treat "ecd" and "ECD" as the same value, so a
    pair that would clash after upper-casing would already have been rejected on
    insert. UPDATE cannot create a duplicate that INSERT would have refused.

    Upper case rather than lower, because a site reference is an identifier and every
    other system in the estate renders it that way - IND_st_hdr_mst, the Syteline
    configuration names, the labels on the shop floor.

    Re-runnable: upper-casing an already upper-cased value changes nothing.
**********************************************************************************/

USE [Hermes]
GO

SET NOCOUNT ON;
GO

----------------------------------------------------------------------------------
-- Report what is about to change, so the run is auditable from its own output.
-- BINARY_CHECKSUM forces a case-SENSITIVE comparison under a case-insensitive
-- collation, where SiteRef <> UPPER(SiteRef) would find nothing.
----------------------------------------------------------------------------------
DECLARE @packets INT, @requirements INT, @contacts INT;

SELECT @packets = COUNT(*) FROM dbo.ShipmentPacket
 WHERE SiteRef IS NOT NULL
   AND BINARY_CHECKSUM(SiteRef) <> BINARY_CHECKSUM(UPPER(SiteRef));

SELECT @requirements = COUNT(*) FROM dbo.CustomerDocumentRequirement
 WHERE SiteRef IS NOT NULL
   AND BINARY_CHECKSUM(SiteRef) <> BINARY_CHECKSUM(UPPER(SiteRef));

SELECT @contacts = COUNT(*) FROM dbo.CustomerContact
 WHERE SiteRef IS NOT NULL
   AND BINARY_CHECKSUM(SiteRef) <> BINARY_CHECKSUM(UPPER(SiteRef));

PRINT CONCAT('Rows not already upper case - packets: ', @packets,
             ', requirements: ', @requirements,
             ', contacts: ', @contacts);
GO

----------------------------------------------------------------------------------
-- ShipmentPacket. Part of UQ_ShipmentPacket_Event, which under this collation
-- already treats the two casings as one value, so no row can collide.
----------------------------------------------------------------------------------
UPDATE dbo.ShipmentPacket
   SET SiteRef = UPPER(SiteRef)
 WHERE SiteRef IS NOT NULL
   AND BINARY_CHECKSUM(SiteRef) <> BINARY_CHECKSUM(UPPER(SiteRef));

PRINT CONCAT('Normalised ', @@ROWCOUNT, ' ShipmentPacket row(s)');
GO

----------------------------------------------------------------------------------
-- CustomerDocumentRequirement. NULL means "every site" and must stay NULL.
----------------------------------------------------------------------------------
UPDATE dbo.CustomerDocumentRequirement
   SET SiteRef = UPPER(SiteRef)
 WHERE SiteRef IS NOT NULL
   AND BINARY_CHECKSUM(SiteRef) <> BINARY_CHECKSUM(UPPER(SiteRef));

PRINT CONCAT('Normalised ', @@ROWCOUNT, ' CustomerDocumentRequirement row(s)');
GO

----------------------------------------------------------------------------------
-- CustomerContact. Same rule; UX_CustomerContact_ActiveV2 covers active rows only.
----------------------------------------------------------------------------------
UPDATE dbo.CustomerContact
   SET SiteRef = UPPER(SiteRef)
 WHERE SiteRef IS NOT NULL
   AND BINARY_CHECKSUM(SiteRef) <> BINARY_CHECKSUM(UPPER(SiteRef));

PRINT CONCAT('Normalised ', @@ROWCOUNT, ' CustomerContact row(s)');
GO

----------------------------------------------------------------------------------
-- Prove it. Anything other than zero here means the script did not finish.
----------------------------------------------------------------------------------
DECLARE @remaining INT =
    (SELECT COUNT(*) FROM dbo.ShipmentPacket
      WHERE SiteRef IS NOT NULL AND BINARY_CHECKSUM(SiteRef) <> BINARY_CHECKSUM(UPPER(SiteRef)))
  + (SELECT COUNT(*) FROM dbo.CustomerDocumentRequirement
      WHERE SiteRef IS NOT NULL AND BINARY_CHECKSUM(SiteRef) <> BINARY_CHECKSUM(UPPER(SiteRef)))
  + (SELECT COUNT(*) FROM dbo.CustomerContact
      WHERE SiteRef IS NOT NULL AND BINARY_CHECKSUM(SiteRef) <> BINARY_CHECKSUM(UPPER(SiteRef)));

IF @remaining = 0
    PRINT 'Every site reference is upper case.';
ELSE
    PRINT CONCAT('WARNING: ', @remaining, ' row(s) are still mixed case.');
GO

PRINT 'Hermes v1.7 complete.';
GO
