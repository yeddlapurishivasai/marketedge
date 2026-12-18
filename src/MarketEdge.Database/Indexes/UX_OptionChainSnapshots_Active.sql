CREATE UNIQUE NONCLUSTERED INDEX [UX_OptionChainSnapshots_Active]
    ON [options].[OptionChainSnapshots] ([UserKey], [BrokerUserId], [LoginAt], [IndexCode])
    WHERE [Status] IN (N'queued', N'running');
