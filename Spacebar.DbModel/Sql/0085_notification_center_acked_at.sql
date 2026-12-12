-- pages/resources/notification-center.mdx: POST /users/@me/notification-center/items/{id}/ack
-- and the Notification Center Item object's "acked" field. Dismissal (DELETE .../items/{id})
-- reuses the existing dismissed_at column; acknowledgement must not remove the item from the
-- feed, so it gets its own nullable timestamp.
IF COL_LENGTH(N'dbo.notification_center_items', N'acked_at') IS NULL
    ALTER TABLE dbo.notification_center_items ADD [acked_at] datetime2(6) NULL;
GO
