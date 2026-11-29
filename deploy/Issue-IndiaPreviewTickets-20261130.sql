-- One approved operator action, not a seed, grant, or general ticket issuer.
-- The caller owns a serializable transaction. Ticket IDs, issue time and SQL identity
-- are the durable issue receipts. Repetition never updates or replaces a receipt.
-- Production issuance is closed. Later headroom approval covers only the two
-- original receipts, not newly generated IDs, and is not a billing receipt.
SET XACT_ABORT ON;
SET NOCOUNT ON;
IF @@TRANCOUNT <> 1 OR XACT_STATE() <> 1 THROW 51000, 'Caller transaction required.', 1;
DECLARE @portfolio uniqueidentifier='0cc8d4e0-b32f-4008-a30c-49e0920f3e62',
        @plan uniqueidentifier='d96acbda-719a-486c-bbfb-d7c2d3960b8c',
        @tenant uniqueidentifier='d526fa6e-1799-4b62-b774-984a64102a2d',
        @expectedOwner uniqueidentifier='6d3713e2-24d1-4bca-bc0b-2b1b544383a9',
        @session date='20261130', @issuedAt datetimeoffset=SYSUTCDATETIME(), @actor uniqueidentifier,
        @ticketMicroUsd int=200000, @incrementalMicroUsd int=400000, @lock int, @count int;
IF CONVERT(int,SERVERPROPERTY('EngineEdition'))=5
BEGIN
    IF @@SERVERNAME<>N'market-edge-dr-sql-server-01' OR DB_NAME()<>N'MarketEdge'
       OR DATALENGTH(SUSER_SID())<>16 OR SUSER_SNAME()<>ORIGINAL_LOGIN()
       THROW 51000, 'Wrong Azure SQL target or principal.', 1;
    SET @actor=CONVERT(uniqueidentifier,SUSER_SID());
END
ELSE IF @@SERVERNAME=N'LAPTOP-BB71KV44' AND LEN(DB_NAME())=51 AND DB_NAME() LIKE 'ME[_]TicketRehearsal[_]%'
    SET @actor=@expectedOwner; -- Only the disposable synthetic Windows-authenticated rehearsal.
ELSE THROW 51000, 'Not the approved target or the local rehearsal.', 1;
IF @actor IS NULL OR @actor<>@expectedOwner THROW 51000, 'Signed-in owner required.', 1;
EXEC @lock=sys.sp_getapplock @Resource=N'MarketEdge.IndiaPreviewTickets.20261130',
    @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=8000;
IF @lock<0 THROW 51000, 'Could not acquire issuance lock.', 1;
IF NOT EXISTS (
    SELECT 1 FROM portfolio.Portfolios p WITH (UPDLOCK,HOLDLOCK)
    JOIN portfolio.Plans pl WITH (UPDLOCK,HOLDLOCK) ON pl.PortfolioId=p.Id
    WHERE p.Id=@portfolio AND p.TenantId=@tenant AND p.OwnerId=@actor
      AND p.Market=N'india' AND p.Strategy=N'long_swing' AND p.Archived=0
      AND pl.Id=@plan AND pl.TargetSession=@session AND pl.Active=1)
    THROW 51000, 'India owner, portfolio, accepted plan or session mismatch.', 1;
IF NOT EXISTS (SELECT 1 FROM portfolio.WatchlistBudgetReservations WITH (UPDLOCK,HOLDLOCK)
    WHERE PortfolioId=@portfolio AND TargetSession=@session AND MaxMicroUsd=150000
      AND ReservedAt='2026-11-29T15:23:37.0651783Z' AND ActorId='a0ea0c0f-4aa3-4644-8876-a09bd2fd8be2')
    THROW 51000, 'Original reservation missing or changed.', 1;
SELECT @count=COUNT(*) FROM portfolio.WatchlistPreviewTestTickets WITH (UPDLOCK,HOLDLOCK)
    WHERE PortfolioId=@portfolio AND TargetSession=@session;
IF @count NOT IN (0,2) OR EXISTS (
    SELECT 1 FROM portfolio.WatchlistPreviewTestTickets WHERE PortfolioId=@portfolio AND TargetSession=@session
      AND (AcceptedPlanId<>@plan OR IssuedBy<>@actor OR Slot NOT IN (1,2)))
    THROW 51000, 'Unexpected existing issuance; never top up or replace tickets.', 1;
IF CONVERT(int,SERVERPROPERTY('EngineEdition'))=5 AND (
    @count<>2 OR @count*@ticketMicroUsd<>@incrementalMicroUsd OR EXISTS (
    SELECT 1 FROM portfolio.WatchlistPreviewTestTickets WHERE PortfolioId=@portfolio AND TargetSession=@session
      AND (IssuedAt<>'2026-11-29T16:02:51.2887995Z'
        OR (Slot=1 AND Id<>'11380387-e3b7-4da0-ad7c-06efd0049072')
        OR (Slot=2 AND Id<>'49026c85-9b98-47df-9bcf-1ef32005400f'))))
    THROW 51000, 'Extra headroom applies only to the two original issue receipts; no reissuance.', 1;
IF @count=0
BEGIN
    IF CONVERT(date,SWITCHOFFSET(@issuedAt,'+05:30'))>@session THROW 51000, 'Test session is past.', 1;
    INSERT portfolio.WatchlistPreviewTestTickets (Id,PortfolioId,TargetSession,AcceptedPlanId,Slot,IssuedAt,IssuedBy)
    SELECT NEWID(),@portfolio,@session,@plan,s.Slot,@issuedAt,@actor FROM (VALUES (1),(2)) s(Slot);
    IF @@ROWCOUNT<>2 THROW 51000, 'Incomplete ticket issuance.', 1;
END;
SELECT Id AS TicketId, Slot, PortfolioId, AcceptedPlanId, TargetSession, IssuedAt, IssuedBy,
       CONVERT(bit,CASE WHEN ConsumedAt IS NULL THEN 0 ELSE 1 END) AS Consumed,
       N'Manual India force-preview authorization (not spend)' AS AuditLabel,
       @ticketMicroUsd AS AuthorizedMicroUsdPerTicket, @incrementalMicroUsd AS MaxIncrementalMicroUsd,
       150000 AS UnchangedOriginalReservationMicroUsd
FROM portfolio.WatchlistPreviewTestTickets WHERE PortfolioId=@portfolio AND TargetSession=@session ORDER BY Slot;
