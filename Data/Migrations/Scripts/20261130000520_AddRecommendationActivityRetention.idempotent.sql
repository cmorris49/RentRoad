BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261130000520_AddRecommendationActivityRetention'
)
BEGIN
    ALTER TABLE [UserActivities] DROP CONSTRAINT [FK_UserActivities_AspNetUsers_UserId];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261130000520_AddRecommendationActivityRetention'
)
BEGIN
    CREATE INDEX [IX_UserActivities_CreatedAtUtc] ON [UserActivities] ([CreatedAtUtc]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261130000520_AddRecommendationActivityRetention'
)
BEGIN
    ALTER TABLE [UserActivities] ADD CONSTRAINT [FK_UserActivities_AspNetUsers_UserId] FOREIGN KEY ([UserId]) REFERENCES [AspNetUsers] ([Id]) ON DELETE CASCADE;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261130000520_AddRecommendationActivityRetention'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261130000520_AddRecommendationActivityRetention', N'10.0.14');
END;

COMMIT;
GO

