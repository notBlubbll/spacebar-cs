-- Non-channel read states: the resource id is a guild/user/notification id, not a channel id.
ALTER TABLE dbo.[read_states] ALTER COLUMN [channel_id] bigint NULL;
IF COL_LENGTH('dbo.read_states','resource_id') IS NULL
    ALTER TABLE dbo.[read_states] ADD [resource_id] bigint NULL;
GO
UPDATE dbo.[read_states] SET resource_id = channel_id WHERE resource_id IS NULL;
-- SQL Server treats NULLs as equal in a unique index, so filter the channel key.
DROP INDEX [idx_0abf8b443321bd3cf7f81ee17a] ON dbo.[read_states];
CREATE UNIQUE INDEX [idx_0abf8b443321bd3cf7f81ee17a] ON dbo.[read_states] ([channel_id], [user_id]) WHERE [channel_id] IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_read_states_resource' AND object_id=OBJECT_ID('dbo.read_states'))
    CREATE UNIQUE INDEX [idx_read_states_resource] ON dbo.[read_states] ([resource_id], [user_id], [read_state_type]) WHERE [resource_id] IS NOT NULL;