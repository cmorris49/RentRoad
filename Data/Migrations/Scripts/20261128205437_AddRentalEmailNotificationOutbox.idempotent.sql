BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261128205437_AddRentalEmailNotificationOutbox'
)
BEGIN
    CREATE TABLE [RentalEmailNotifications] (
        [MessageId] int NOT NULL,
        [RecipientId] nvarchar(450) NOT NULL,
        [CreatedAtUtc] datetime2 NOT NULL,
        [NextAttemptAtUtc] datetime2 NOT NULL,
        [SentAtUtc] datetime2 NULL,
        [LeaseId] uniqueidentifier NULL,
        [LeaseExpiresAtUtc] datetime2 NULL,
        [Attempts] int NOT NULL,
        [State] int NOT NULL,
        CONSTRAINT [PK_RentalEmailNotifications] PRIMARY KEY ([MessageId]),
        CONSTRAINT [CK_RentalEmailNotifications_Attempts] CHECK ([Attempts] >= 0 AND [Attempts] <= 5),
        CONSTRAINT [CK_RentalEmailNotifications_Lease] CHECK (([LeaseId] IS NULL AND [LeaseExpiresAtUtc] IS NULL) OR ([LeaseId] IS NOT NULL AND [LeaseExpiresAtUtc] IS NOT NULL)),
        CONSTRAINT [CK_RentalEmailNotifications_State] CHECK ([State] IN (0, 1, 2, 3)),
        CONSTRAINT [FK_RentalEmailNotifications_AspNetUsers_RecipientId] FOREIGN KEY ([RecipientId]) REFERENCES [AspNetUsers] ([Id]) ON DELETE NO ACTION,
        CONSTRAINT [FK_RentalEmailNotifications_Messages_MessageId] FOREIGN KEY ([MessageId]) REFERENCES [Messages] ([MessageId]) ON DELETE NO ACTION
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261128205437_AddRentalEmailNotificationOutbox'
)
BEGIN
    CREATE INDEX [IX_RentalEmailNotifications_RecipientId] ON [RentalEmailNotifications] ([RecipientId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261128205437_AddRentalEmailNotificationOutbox'
)
BEGIN
    CREATE INDEX [IX_RentalEmailNotifications_State_NextAttemptAtUtc_LeaseExpiresAtUtc] ON [RentalEmailNotifications] ([State], [NextAttemptAtUtc], [LeaseExpiresAtUtc]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261128205437_AddRentalEmailNotificationOutbox'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261128205437_AddRentalEmailNotificationOutbox', N'10.0.14');
END;

COMMIT;
GO

