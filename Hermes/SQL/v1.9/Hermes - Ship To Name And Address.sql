/**********************************************************************************
    Hermes v1.9 - snapshot the ship-to name and address

    Run on the Hermes database, after v1.8.

    ONE COLUMN, PLUS A COLUMN THAT HAS BEEN EMPTY SINCE v1.0.

    SRS R5 lists Ship-To Name and Ship-To Name/Address among the shipment information
    a packet shows. Neither has ever appeared, and the reason turned out to be that
    Hermes never asked for them: SLCustAddrs is named in configuration and on the IDO
    allowlist, and CustomerAddressRow exists in the code, but nothing ever loaded it.
    CustNameSnapshot has therefore been NULL on every packet ever created.

    The reader now loads addresses for the ship-tos an order set resolves to, so both
    columns finally carry a value.

    WHY A FORMATTED BLOCK RATHER THAN SEVEN COLUMNS. Syteline holds the address as
    Addr_1 to Addr_4, City, State, Zip and Country. Hermes never posts to the address
    and never reasons about its parts - it exists so a person reading a packet can see
    WHICH of a customer's sites the shipment went to. Storing the rendered block keeps
    the snapshot honest about what it is, and avoids seven mostly-empty columns; most
    records use two of the four address lines.

    The trade-off is that the parts cannot be filtered on later - a report by country
    or state would need the address re-read from Syteline. That is accepted: a report
    of that kind should come from the ERP, which owns the data, rather than from a
    snapshot taken whenever a packet happened to be opened.

    SNAPSHOT, NOT A LOOKUP. Like every other *Snapshot column here, this is captured
    when the packet is created and never refreshed. A customer that moves premises
    does not rewrite where last year's shipments went.

    NO BACKFILL. Existing packets keep an empty address; there is no way to know what
    the ship-to looked like when they were created, and taking today's value would put
    a wrong answer somewhere that looks authoritative.

    Re-runnable: every change is guarded.
**********************************************************************************/

USE [Hermes]
GO

SET NOCOUNT ON;
GO

IF OBJECT_ID(N'dbo.ShipmentPacket', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'dbo.ShipmentPacket')
                     AND name = N'ShipToAddressSnapshot')
BEGIN
    -- 500 is generous: four address lines, a town line and a country, at Syteline's
    -- own widths, come to rather less.
    ALTER TABLE dbo.ShipmentPacket ADD ShipToAddressSnapshot NVARCHAR(500) NULL;
    PRINT 'Added dbo.ShipmentPacket.ShipToAddressSnapshot';
END
ELSE
BEGIN
    PRINT 'dbo.ShipmentPacket.ShipToAddressSnapshot already present - no change';
END
GO

----------------------------------------------------------------------------------
-- Report how many packets predate this, so the empty column is expected rather
-- than mistaken for a fault later.
----------------------------------------------------------------------------------
DECLARE @without INT =
    (SELECT COUNT(*) FROM dbo.ShipmentPacket WHERE CustNameSnapshot IS NULL);

PRINT CONCAT(@without, ' existing packet(s) have no ship-to name. They were created '
           + 'before the address was read and are not backfilled; packets opened from '
           + 'now on will carry both.');
GO

PRINT 'Hermes v1.9 schema complete.';
GO
