-- Freeze the original projection (including NULLs) and row order for each table.
-- Re-evaluate the exact same query after the upgrade, when new columns also exist.
SET NOCOUNT ON;
CREATE TABLE dbo.RehearsalEvidence (TableId int PRIMARY KEY, QueryText nvarchar(max), Digest binary(32));
DECLARE @id int, @name nvarchar(300), @cols nvarchar(max), @keys nvarchar(max),
        @query nvarchar(max), @digest binary(32);
DECLARE tables_cursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT object_id, QUOTENAME(SCHEMA_NAME(schema_id))+'.'+QUOTENAME(name) FROM sys.tables
    WHERE schema_id = SCHEMA_ID('portfolio') OR object_id = OBJECT_ID('dbo.UnrelatedCanary');
OPEN tables_cursor;
FETCH NEXT FROM tables_cursor INTO @id,@name;
WHILE @@FETCH_STATUS = 0 BEGIN
    SELECT @cols = STRING_AGG(QUOTENAME(name),',') WITHIN GROUP (ORDER BY column_id)
        FROM sys.columns WHERE object_id=@id;
    SELECT @keys = STRING_AGG(QUOTENAME(COL_NAME(@id,c.column_id)),',') WITHIN GROUP (ORDER BY c.key_ordinal)
        FROM sys.indexes i JOIN sys.index_columns c ON i.object_id=c.object_id AND i.index_id=c.index_id
        WHERE i.object_id=@id AND i.is_primary_key=1 AND c.key_ordinal>0;
    SET @query = 'SELECT @d = HASHBYTES(''SHA2_256'',COALESCE((SELECT '+@cols+' FROM '+@name+' ORDER BY '+@keys+
                 ' FOR JSON PATH, INCLUDE_NULL_VALUES),N''[]''))';
    IF @query IS NULL THROW 51000, 'Missing key or projection for evidence table.', 1;
    EXEC sp_executesql @query,N'@d binary(32) OUTPUT',@d=@digest OUTPUT;
    INSERT dbo.RehearsalEvidence VALUES (@id,@query,@digest);
    FETCH NEXT FROM tables_cursor INTO @id,@name;
END
CLOSE tables_cursor;
DEALLOCATE tables_cursor;
