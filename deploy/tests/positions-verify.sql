SET NOCOUNT ON;
DECLARE @query nvarchar(max), @before binary(32), @after binary(32);
DECLARE evidence CURSOR LOCAL FAST_FORWARD FOR SELECT QueryText,Digest FROM dbo.RehearsalEvidence;
OPEN evidence;
FETCH NEXT FROM evidence INTO @query,@before;
WHILE @@FETCH_STATUS = 0 BEGIN
    EXEC sp_executesql @query,N'@d binary(32) OUTPUT',@d=@after OUTPUT;
    IF @after IS NULL OR @before IS NULL OR @before <> @after THROW 51000, 'Legacy rows changed.', 1;
    FETCH NEXT FROM evidence INTO @query,@before;
END
CLOSE evidence;
DEALLOCATE evidence;
IF (SELECT COUNT(*) FROM portfolio.Positions WHERE Origin=N'swing' AND InstrumentType=N'stock'
    AND Direction=N'long' AND ContractMultiplier=1) <> 2
    THROW 51000, 'Legacy position defaults not preserved.', 1;
IF (SELECT COUNT(*) FROM portfolio.Grants WHERE CanReadPositions=0 AND CanOpenPositions=0
    AND CanClosePositions=0 AND CanUpdatePositions=0) <> 2
    OR EXISTS (SELECT 1 FROM portfolio.Fills WHERE RequestHash IS NOT NULL)
    THROW 51000, 'Legacy grant or fill defaults not preserved.', 1;
IF EXISTS (SELECT 1 FROM portfolio.PositionMarks)
    THROW 51000, 'Unexpected backfill of paper position mark receipts.', 1;
IF (SELECT COUNT(*) FROM portfolio.Ticks WHERE WindowStart IS NULL AND ResultJson IS NULL) <> 2
    THROW 51000, 'Legacy tick slots or receipt defaults changed.', 1;
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE schema_id=SCHEMA_ID('portfolio') AND (is_disabled=1 OR is_not_trusted=1))
    OR EXISTS (SELECT 1 FROM sys.foreign_keys WHERE schema_id=SCHEMA_ID('portfolio') AND (is_disabled=1 OR is_not_trusted=1))
    THROW 51000, 'Untrusted or disabled constraint.', 1;
SELECT COUNT(*) AS PreservedTableDigests FROM dbo.RehearsalEvidence;
