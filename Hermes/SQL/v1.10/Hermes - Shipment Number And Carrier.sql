/**********************************************************************************
    Hermes v1.10 - shipment number, and carrier names for ship codes

    Run on the Hermes database, after v1.9.

    TWO THINGS, BOTH FROM SRS R5's LIST OF SHIPMENT INFORMATION.

    ------------------------------------------------------------------ 1. Shipment Number

    Syteline's IND_st_hdr_mst carries st_num, which is a shipment SEQUENCE within an
    order - 1 for the first shipment against that order, 2 for the next. Across the
    whole table there are only 19 distinct values in 131,779 rows, so it is not an
    identifier on its own and is only meaningful beside its order number.

    It goes on PacketTrackingNumber rather than on the packet, because that is where
    it belongs: every row of IND_st_hdr_mst carries BOTH st_num and tracking_number,
    so each tracking number already knows which shipment it came from.

    A packet can genuinely span several. The Hermes packet grain is
    (site, order, ship date), and 6,520 of 120,976 such grains in the dev database
    cover more than one st_num - one covers seventeen. A single scalar column on the
    packet would have had to pick one and be wrong for those.

    Nullable, because a shipment row with no usable tracking number produces no
    PacketTrackingNumber row at all, and older rows predate this column.

    ------------------------------------------------------------------ 2. Carrier

    R5 asks for Carrier. Hermes captures ship_code - FDXG, UPXS, DHLE - which is a
    ship-VIA code, not a carrier name, and means nothing to anyone who has not
    memorised it.

    Syteline has the mapping in shipcode_mst, but reading it would need a fourth IDO
    added to the allowlist and a Read privilege granted to the Hermes application
    account. This table is the cheaper route, agreed with the business: a Hermes-side
    lookup seeded from shipcode_mst as it stands today.

    THE TRADE-OFF IS REAL AND SHOULD BE UNDERSTOOD. This is a copy. A ship code added
    in Syteline tomorrow will show as its bare code here until somebody adds the row,
    which is why the screen falls back to the code rather than showing a blank. There
    are 231 codes in use across the shipment history and 11 of them have no
    description even in Syteline; those seed with their own code as the name.

    Re-runnable: the seed inserts only codes that are not already present, so a row
    edited by hand is never overwritten.
**********************************************************************************/

USE [Hermes]
GO

SET NOCOUNT ON;
GO

----------------------------------------------------------------------------------
-- 1. The shipment sequence, against the tracking number it shipped under.
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.PacketTrackingNumber', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns
                   WHERE object_id = OBJECT_ID(N'dbo.PacketTrackingNumber')
                     AND name = N'ShipmentNumber')
BEGIN
    ALTER TABLE dbo.PacketTrackingNumber ADD ShipmentNumber INT NULL;
    PRINT 'Added dbo.PacketTrackingNumber.ShipmentNumber';
END
ELSE
BEGIN
    PRINT 'dbo.PacketTrackingNumber.ShipmentNumber already present - no change';
END
GO

----------------------------------------------------------------------------------
-- 2. Ship code to carrier. Keyed on the code, which is what the shipment carries.
----------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.ShipCarrier', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ShipCarrier
    (
        ShipCode     NVARCHAR(8)   NOT NULL,

        -- What a person would call it: "FedEx Ground", "DHL Express".
        Description  NVARCHAR(100) NOT NULL,

        -- The carrier behind the service, where Syteline knows one: FX, UPS, DHL.
        -- Null for codes that are not a carrier at all - Customer Pick Up, Cust
        -- Collects, Customer Paid Freight.
        CarrierCode  NVARCHAR(10)  NULL,

        IsActive     BIT           NOT NULL
            CONSTRAINT DF_ShipCarrier_IsActive DEFAULT (1),

        CreatedOn    DATETIME2(3)  NOT NULL
            CONSTRAINT DF_ShipCarrier_CreatedOn DEFAULT (SYSUTCDATETIME()),
        CreatedBy    NVARCHAR(100) NOT NULL
            CONSTRAINT DF_ShipCarrier_CreatedBy DEFAULT (N'v1.10 seed'),
        ModifiedOn   DATETIME2(3)  NULL,
        ModifiedBy   NVARCHAR(100) NULL,

        CONSTRAINT PK_ShipCarrier PRIMARY KEY CLUSTERED (ShipCode)
    );
    PRINT 'Created dbo.ShipCarrier';
END
ELSE
BEGIN
    PRINT 'dbo.ShipCarrier already exists - no change';
END
GO

----------------------------------------------------------------------------------
-- 3. Seed, from shipcode_mst as it stood when this script was written. Only codes
--    not already present are inserted, so hand edits survive a re-run.
----------------------------------------------------------------------------------
DECLARE @seed TABLE (ShipCode NVARCHAR(8), Description NVARCHAR(100), CarrierCode NVARCHAR(10));

INSERT INTO @seed (ShipCode, Description, CarrierCode) VALUES
    (N'A&G', N'Air & Ground Transport', N'TNT'),
    (N'AAA', N'AAA Cooper Trucking', N'TGFG'),
    (N'ABF', N'ABF Trucking', N'ABF'),
    (N'ACT', N'ACTEAM Logistics', N'ACT'),
    (N'ADP', N'A.Duie Pyle Trucking', N'ADP'),
    (N'ADPL', N'A.Duie Pyle Logistics', N'ADPL'),
    (N'AEX', N'Anchor Express', N'AEX'),
    (N'AGIL', N'Agility International Transport', N'AGIL'),
    (N'AOCA', N'AOC Freight Corp', N'AOCA'),
    (N'BOS', N'Bossong''s Del''y', N'BOS'),
    (N'BSTA', N'Best Way-Air', N'BSTA'),
    (N'BSTG', N'Best Way-Ground', N'BSTG'),
    (N'BSTO', N'Best Way-Ocean', N'BSTO'),
    (N'BUY', N'Buyers Option', NULL),
    (N'BWA', N'Best Way Air', N'BSTA'),
    (N'BWG', N'Best Way Ground', N'BSTG'),
    (N'BWY', N'Best Way', NULL),
    (N'CEVA', N'CEVA Logistics', N'CVA'),
    (N'Chin', N'China Interocean', N'Chin'),
    (N'CHR', N'C.H.Robinson', N'CHR'),
    (N'CHTE', N'Cheetah Express', N'CHTE'),
    (N'CNW', N'Courier Network Global', N'CNW'),
    (N'CNWI', N'Courier NetWork Inc.', NULL),
    (N'COL', N'Cust Collects', NULL),
    (N'CON', N'Concordia International', N'CON'),
    (N'CONC', N'CONC', NULL),
    (N'CPR', N'Customer Paid Freight', NULL),
    (N'CPU', N'Customer Pick Up', NULL),
    (N'CROB', N'CH ROBINSON WORLDWIDE', N'RBTW'),
    (N'CRT', N'See Routing Ins.', NULL),
    (N'CT', N'Central Transport', N'CT'),
    (N'CTC', N'Custom Company', N'CTC'),
    (N'CUSH', N'Customer Prov Transport', NULL),
    (N'CVA', N'CEVA Freight', N'CVA'),
    (N'DAC', N'Dachser Logistics', N'DAC'),
    (N'DAO', N'DHL Danza Air/Ocean', N'DHL'),
    (N'DBS', N'D.B. SCHENKER''S', N'SCK'),
    (N'DFL', N'Dayton Freight Lines', N'DFL'),
    (N'DGF', N'DHL Global Forwarding', N'DHL'),
    (N'DHL', N'DHL - Ground', N'DHL'),
    (N'DHL2', N'DHL 2nd Day Air', N'DHL'),
    (N'DHLA', N'DHL - Air', N'DHL'),
    (N'DHLC', N'DHL Euroconnect', N'DHL'),
    (N'DHLE', N'DHL Express', N'DHL'),
    (N'DHLG', N'DHL GLOBAL FORWARDING', N'DHL'),
    (N'DHLI', N'DHL Import', N'DHL'),
    (N'DIMX', N'Dimerco Express', N'DIMX'),
    (N'DLT', N'Daylight Transport', N'DLT'),
    (N'DNS', N'DO NOT SHIP', NULL),
    (N'DSV', N'DSV Global Transport', N'DSV'),
    (N'EAF', N'Exp Air Freight', N'EAF'),
    (N'ELC', N'Express Line Corp', N'ELC'),
    (N'EMO', N'EMO Trans - Global', N'EMO'),
    (N'EPIN', N'Expeditors International', N'EXP'),
    (N'EPLK', N'Expolanka USA LLC', N'EPLK'),
    (N'EST', N'Estes Transport', N'EST'),
    (N'Este', N'Este', NULL),
    (N'EXP', N'Expeditor''s International', N'EXP'),
    (N'EXPR', N'Express Air Freight/Skyline Freight', NULL),
    (N'EXW', N'Ex - Warehouse', NULL),
    (N'F&S', N'First & Smile Logistics', N'F&S'),
    (N'FAS', N'Forward Air Solutions', N'FAS'),
    (N'FCT', N'First Call Transportation', N'FCT'),
    (N'FDX', N'FedEx - Best Way', N'FX'),
    (N'FDXE', N'FDXE', NULL),
    (N'FDXG', N'FedEx Ground', N'FX'),
    (N'FDXP', N'FedExp Priority', N'FX'),
    (N'FLG', N'Focus Logistics', N'FLG'),
    (N'FOST', N'Foster Freight', N'FOST'),
    (N'FREI', N'Freitan SA', N'FREI'),
    (N'FX', N'FX', NULL),
    (N'FX2D', N'FedExp 2nd Day', N'FX'),
    (N'FX3D', N'FedEx 3 Day', N'FX'),
    (N'FXCT', N'FedExp Collect', N'FX'),
    (N'FXEC', N'FedExp Economy', N'FX'),
    (N'FXF', N'FedExp Freight', N'FX'),
    (N'FXF1', N'FedExp Freight 1Day', N'FX'),
    (N'FXF2', N'FedExp Freight 2Day', N'FX'),
    (N'FXF3', N'FedExp Freight 3 Day', N'FX'),
    (N'FXFE', N'FedExp Freight Economy', N'FX'),
    (N'FXFI', N'FedExp Freight Int''l', N'FX'),
    (N'FXFP', N'FedExp Freight Priority', N'FX'),
    (N'FXFS', N'FedEx First Overnight', N'FX'),
    (N'FXGF', N'FedEx Ground Freight', N'FX'),
    (N'FXGR', N'FedEx Ground', N'FX'),
    (N'FXHZ', N'FedEx Hazard', N'FX'),
    (N'FXI', N'FedExp International', N'FX'),
    (N'FXIE', N'FedEx Int''l Economy', N'FX'),
    (N'FXIO', N'FedExp Int''l Overnight', N'FX'),
    (N'FXIP', N'FedExp Int''l Priority', N'FX'),
    (N'FXO', N'FedExp Overnight', N'FX'),
    (N'FXP1', N'FedExp Priority P-1', N'FX'),
    (N'FXSD', N'FedEx Std Overnight', N'FX'),
    (N'FXST', N'FedExp Sat Delivery', N'FX'),
    (N'FXSV', N'FedExp Saver', N'FX'),
    (N'GEFC', N'GEFCO Forwarding', N'GEFC'),
    (N'GLO', N'Global Freight', N'GLO'),
    (N'GTT', N'Gentos Trk', N'GTT'),
    (N'H&F', N'H&Friends Freight', N'H&F'),
    (N'HAND', N'Hand Deliver', NULL),
    (N'HANG', N'Hang Yang', N'HANG'),
    (N'Happ', N'Happy International Corp', NULL),
    (N'HC', N'HAND CARRY', NULL),
    (N'HOL', N'USF Holland', N'HOL'),
    (N'HOLL', N'HOLL', NULL),
    (N'HTL', N'Hot Line Freight', N'HTL'),
    (N'HWW', N'Hellmann Worldwide Logistics', N'HWW'),
    (N'ICA', N'ICA TRUCK', NULL),
    (N'ICAT', N'ICA Truck', NULL),
    (N'JAS', N'JAS Worldwide', N'JAS'),
    (N'JIT', N'JIT USA Logistics Corp', NULL),
    (N'K&N', N'KUEHNE & NAGEL', N'KNA'),
    (N'KENC', N'KENC', NULL),
    (N'KNA', N'Kuehne & Nagel', N'KNA'),
    (N'KUER', N'K&N Refrigerated Freight', N'KNA'),
    (N'KWE', N'Kintetsu World Express', N'KWE'),
    (N'LAX', N'Land Air Express', N'LAXG'),
    (N'M&R', N'M&R Forwarding', N'M&R'),
    (N'MFT', N'Mainfreight', N'MFT'),
    (N'MFTA', N'Mainfreight LTD - Air', N'MFT'),
    (N'MFTG', N'Mainfreight LTD - Ground', N'MFT'),
    (N'MFTO', N'MAINFREIGHT LTD - OCEAN', N'MFT'),
    (N'MGL', N'Mohawk Global Logistics', N'MGL'),
    (N'MOB', N'Mobile Air Transport', N'MOB'),
    (N'MOHA', N'Mohawk Global - Air', N'MGL'),
    (N'MOHG', N'Mohawk Global - Ground', N'MGL'),
    (N'MOHO', N'Mohawk Global - Ocean', N'MGL'),
    (N'MONR', N'Monroe Transportation', N'MONR'),
    (N'MOR', N'Morrison Express', N'MOR'),
    (N'MRN', N'Moran Transportation', N'MRN'),
    (N'MWM', N'Mid-West Motor', N'MWM'),
    (N'N/A', N'NO PHYSICAL SHIP', NULL),
    (N'NA', N'No Physical Ship', NULL),
    (N'NEMF', N'New England Motor Freight', N'NEMF'),
    (N'NIPP', N'Nippon Express', N'NIPP'),
    (N'NMT', N'N&M Transfer Co', N'NMT'),
    (N'NNR', N'NNR Global Logistics', N'NNR'),
    (N'NNR3', N'NNR Global 3-Day', N'NNR'),
    (N'NNR5', N'NNR Global 5-Day', N'NNR'),
    (N'NOTE', N'SEE ORDER NOTES', NULL),
    (N'NPME', N'New Penn Motor Express', N'NPME'),
    (N'OD', N'Suzhou Ocean Del.', NULL),
    (N'ODF', N'ODF', NULL),
    (N'ODFL', N'Old Dominion Freight Line', N'ODFL'),
    (N'P/U', N'PICK UP', NULL),
    (N'PAAF', N'Pilot Airfreight', N'PAAF'),
    (N'PAN', N'Panalpina', N'PAN'),
    (N'PEG', N'Pegasus Transportation', N'PEG'),
    (N'PRI', N'Primo', NULL),
    (N'PROT', N'ProTrans', N'PROT'),
    (N'PTG', N'Polaris Transportation Group', N'PTG'),
    (N'QWEX', N'QW Express', N'QWEX'),
    (N'R&M', N'R&M Trucking', N'R&M'),
    (N'RCS', N'RCS Logistics', N'RCS'),
    (N'RDFS', N'ROADRUNNER FRGHT', N'RDFS'),
    (N'RIST', N'Rist Transport', N'RIST'),
    (N'RLC', N'R&L Carrier', N'RLC'),
    (N'RMT', N'RMT', NULL),
    (N'ROH', N'Rohlig Logistics', N'ROH'),
    (N'ROHL', N'ROHLIG LOGISTICS', N'ROH'),
    (N'RRT', N'Roadrunner Freight', N'RRT'),
    (N'RUSH', N'Rush Logistics', N'RUSH'),
    (N'SAIA', N'Saia Inc', N'SAIA'),
    (N'SCFC', N'Securiforce Logistics', NULL),
    (N'SCK', N'Schenkers International', N'SCK'),
    (N'SEKO', N'SEKO Logistics', N'SEKO'),
    (N'SELF', N'SELF COLLECTION', NULL),
    (N'SNT', N'SCHNEIDERS LOGISTICS', N'SNT'),
    (N'SPF', N'Supplier Paid Freight', NULL),
    (N'STET', N'Stets Logistics', N'STET'),
    (N'SUTT', N'Sutton Transport', N'SUTT'),
    (N'TAX', N'Tax-Air', N'TAX'),
    (N'TBA', N'TO BE ADVISED', NULL),
    (N'TBD', N'TO BE DECIDED', NULL),
    (N'TEAL', N'Teal''s Express', N'TEAL'),
    (N'TFE', N'Transforce Express', N'TFE'),
    (N'TFS', N'TFS Logistics', N'TFS'),
    (N'TGBF', N'TRANS-BORDER GLOBAL FREIGHT', N'TGE'),
    (N'TGF', N'TransBorder Global Freight', N'TGFG'),
    (N'TNT', N'TNT Express', N'TNT'),
    (N'TNTA', N'TNT Air', N'TNT'),
    (N'TNTE', N'TNT Economy', N'TNT'),
    (N'TNTR', N'TNT EconExpr RD', N'TNT'),
    (N'TOLL', N'Toll Global Forwarding', N'TOLL'),
    (N'TRI', N'Tri-State Transportation', N'TRI'),
    (N'TRK', N'Truck', NULL),
    (N'TSEX', N'T.S Express', N'TSEX'),
    (N'UAE', N'Univ. Courier Ex', N'UAE'),
    (N'UFRT', N'U-Freight Air', N'UFT'),
    (N'UNS', N'Unishippers', N'UNS'),
    (N'UP2D', N'UPS 2 Day', N'UPS'),
    (N'UP3D', N'UPS 3 Day', N'UPS'),
    (N'UPAM', N'UPS Overnight Early AM', N'UPS'),
    (N'UPBL', N'UPS Blue 2nd Day', N'UPS'),
    (N'UPEF', N'UPS Express Freight', N'UPS'),
    (N'UPES', N'UPS Intl Express Saver', N'UPS'),
    (N'UPEX', N'UPEX', NULL),
    (N'UPF1', N'UPS 1 Day Freight', N'UPS'),
    (N'UPF2', N'UPS 2 Day Freight', N'UPS'),
    (N'UPF3', N'UPS 3 Day Freight', N'UPS'),
    (N'UPFC', N'UPS Intl Air Freight Consolidated', N'UPS'),
    (N'UPFD', N'UPS Intl Air Freight Direct', N'UPS'),
    (N'UPFT', N'UPS 1 Day Freight', N'UPS'),
    (N'UPGF', N'UPS Ground Freight', N'UFT'),
    (N'UPGR', N'UPS Ground Freight', N'UPS'),
    (N'UPOR', N'UPS Orange 3Day', N'UPS'),
    (N'UPRD', N'UPS Red Overnight', N'UPS'),
    (N'UPRS', N'UPS Red Saver', N'UPS'),
    (N'UPS', N'UPS Standard', N'UPS'),
    (N'UPSB', N'UPS - Best Way', N'UPS'),
    (N'UPSC', N'UPS SCS', N'UPS'),
    (N'UPSE', N'UPS Express', N'UPS'),
    (N'UPSG', N'UPS Ground', N'UPS'),
    (N'UPSN', N'UPS Sonic Air', N'UPS'),
    (N'UPSP', N'UPS Ship Point', N'UPS'),
    (N'UPSS', N'UPS Standard Air', N'UPS'),
    (N'UPST', N'UPS Sat. Delivery', N'UPS'),
    (N'UPSX', N'UPSX', NULL),
    (N'UPWE', N'UPS WorldWide Expedited', N'UPS'),
    (N'UPWW', N'UPS Worldwide', N'UPS'),
    (N'UPXI', N'UPS Express International', N'UPS'),
    (N'UPXS', N'UPS Express Saver', N'UPS'),
    (N'VAR', N'Various', NULL),
    (N'VC', N'Valley Cartage', N'VC'),
    (N'Ward', N'Ward', NULL),
    (N'WRD', N'Ward Trucking', N'WRD'),
    (N'XP21', N'Xpress21', N'XP21'),
    (N'XPO', N'XPO Logistics', NULL),
    (N'YFSL', N'YELLOW FREIGHT SYSTEMS', N'YRC'),
    (N'YHT', N'You Hing Transport', NULL),
    (N'YRC', N'Yellow Freight Systems', NULL);

INSERT INTO dbo.ShipCarrier (ShipCode, Description, CarrierCode)
SELECT s.ShipCode, s.Description, s.CarrierCode
  FROM @seed s
 WHERE NOT EXISTS (SELECT 1 FROM dbo.ShipCarrier c WHERE c.ShipCode = s.ShipCode);

-- @@ROWCOUNT has to be captured before anything else runs, and a subquery cannot
-- appear inside PRINT, so both figures go into variables first.
DECLARE @inserted INT = @@ROWCOUNT;
DECLARE @known INT = (SELECT COUNT(*) FROM dbo.ShipCarrier);

PRINT CONCAT('Seeded ', @inserted, ' ship code(s); ', @known, ' now known.');
GO

PRINT 'Hermes v1.10 schema complete.';
GO
