CREATE UNIQUE NONCLUSTERED INDEX [UX_IndexAnalysisRuns_Active]
    ON [options].[IndexAnalysisRuns] ([UserKey], [IndexCode], [Slot])
    WHERE [Status] = N'running';
