-- Used only in the freshly created local upgrade rehearsal database.
SET XACT_ABORT ON;
SET NOCOUNT ON;
IF DB_NAME() NOT LIKE 'ME[_]PositionsRehearsal[_]%' OR COL_LENGTH('portfolio.Positions','Origin') IS NOT NULL
    THROW 51000, 'Expected a disposable pre-feature database.', 1;
BEGIN TRANSACTION;
DECLARE @p uniqueidentifier = NEWID(), @plan uniqueidentifier = NEWID(),
        @item uniqueidentifier = NEWID(), @position uniqueidentifier = NEWID(),
        @at datetimeoffset = '2026-11-27T15:00:00+00:00';
INSERT portfolio.Portfolios VALUES
    (@p,NEWID(),NEWID(),N'Legacy swing fixture','us','USD','long_swing',0,0,1,1,@at,NULL);
INSERT portfolio.Profiles VALUES (@p,1,N'Legacy instructions',N'fixture','19:00',@at);
INSERT portfolio.Plans VALUES (@plan,@p,'20261127','20261126',N'snapshot',N'digest',1,@at,1);
INSERT portfolio.PlanSelections VALUES (@p,@plan,'TEST',1,90,'legacy reason','stop',95,100,102,10);
INSERT portfolio.WatchlistItems VALUES
    (@item,@p,@plan,'TEST',1,90,'legacy reason','20261127','20261130','converted',100,102,95,10,'setup');
INSERT portfolio.Positions VALUES
    (@position,@p,@item,'TEST',10,100,95,96,'open',@at,NULL,101,@at,'fixture',1001,NULL),
    (NEWID(),@p,NULL,'PAST',2,100,95,96,'closed',@at,@at,99,@at,'fixture',201,-3.123456);
INSERT portfolio.Grants VALUES (@p,NEWID(),1,0), (@p,NEWID(),0,1);
INSERT portfolio.Fills VALUES (NEWID(),@p,@position,NEWID(),'buy',10,100,1,'fixture',@at,@at);
INSERT portfolio.CashLedger VALUES (NEWID(),@p,NEWID(),'entry',-1001,@at,'legacy entry');
INSERT portfolio.Commands VALUES (NEWID(),@p,@position,NEWID(),'pending',@at);
INSERT portfolio.Ticks VALUES (@p,NEWID(),'20261127','morning',@at),(@p,NEWID(),'20261127','afternoon',@at);
CREATE TABLE dbo.UnrelatedCanary (Id int PRIMARY KEY, Payload nvarchar(50) NOT NULL);
INSERT dbo.UnrelatedCanary VALUES (1,'must survive');
COMMIT;
