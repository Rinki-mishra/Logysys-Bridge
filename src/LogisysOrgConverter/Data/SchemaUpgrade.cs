using Microsoft.EntityFrameworkCore;

namespace LogisysOrgConverter.Data;

// EnsureCreated only builds an empty database, so columns and tables added later are brought in here.
public static class SchemaUpgrade
{
    private static readonly string[] RunRowColumns =
    [
        "IF COL_LENGTH('dbo.RunRows', 'RequesterEmail') IS NULL ALTER TABLE dbo.RunRows ADD [RequesterEmail] nvarchar(320) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'RequesterName') IS NULL ALTER TABLE dbo.RunRows ADD [RequesterName] nvarchar(200) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'ImportStatus') IS NULL ALTER TABLE dbo.RunRows ADD [ImportStatus] nvarchar(20) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'ImportMessage') IS NULL ALTER TABLE dbo.RunRows ADD [ImportMessage] nvarchar(max) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'ImportUpdatedAtUtc') IS NULL ALTER TABLE dbo.RunRows ADD [ImportUpdatedAtUtc] datetime2 NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'EmailedAtUtc') IS NULL ALTER TABLE dbo.RunRows ADD [EmailedAtUtc] datetime2 NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'LedgerJson') IS NULL ALTER TABLE dbo.RunRows ADD [LedgerJson] nvarchar(max) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'LedgerLinkedAtUtc') IS NULL ALTER TABLE dbo.RunRows ADD [LedgerLinkedAtUtc] datetime2 NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'LedgerRequestedAtUtc') IS NULL ALTER TABLE dbo.RunRows ADD [LedgerRequestedAtUtc] datetime2 NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'CellsJson') IS NULL ALTER TABLE dbo.RunRows ADD [CellsJson] nvarchar(max) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'GstinVerifyStatus') IS NULL ALTER TABLE dbo.RunRows ADD [GstinVerifyStatus] nvarchar(40) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'GstinVerifyMessage') IS NULL ALTER TABLE dbo.RunRows ADD [GstinVerifyMessage] nvarchar(max) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'CreatedNoticeSentAtUtc') IS NULL ALTER TABLE dbo.RunRows ADD [CreatedNoticeSentAtUtc] datetime2 NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'CreatedNoticeStatus') IS NULL ALTER TABLE dbo.RunRows ADD [CreatedNoticeStatus] nvarchar(200) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'ApprovalDetails') IS NULL ALTER TABLE dbo.RunRows ADD [ApprovalDetails] nvarchar(max) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'ApprovalRequestedAtUtc') IS NULL ALTER TABLE dbo.RunRows ADD [ApprovalRequestedAtUtc] datetime2 NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'ApprovalDecidedAtUtc') IS NULL ALTER TABLE dbo.RunRows ADD [ApprovalDecidedAtUtc] datetime2 NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'DocumentsJson') IS NULL ALTER TABLE dbo.RunRows ADD [DocumentsJson] nvarchar(max) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'NotesUploadStatus') IS NULL ALTER TABLE dbo.RunRows ADD [NotesUploadStatus] nvarchar(40) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'NotesUploadMessage') IS NULL ALTER TABLE dbo.RunRows ADD [NotesUploadMessage] nvarchar(max) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'CodMarkStatus') IS NULL ALTER TABLE dbo.RunRows ADD [CodMarkStatus] nvarchar(40) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'CodMarkMessage') IS NULL ALTER TABLE dbo.RunRows ADD [CodMarkMessage] nvarchar(max) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'LedgerLinkStatus') IS NULL ALTER TABLE dbo.RunRows ADD [LedgerLinkStatus] nvarchar(40) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'LedgerLinkMessage') IS NULL ALTER TABLE dbo.RunRows ADD [LedgerLinkMessage] nvarchar(max) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'BranchAddress1') IS NULL ALTER TABLE dbo.RunRows ADD [BranchAddress1] nvarchar(max) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'BranchAddress2') IS NULL ALTER TABLE dbo.RunRows ADD [BranchAddress2] nvarchar(max) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'BranchAddress3') IS NULL ALTER TABLE dbo.RunRows ADD [BranchAddress3] nvarchar(max) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'PostalCode') IS NULL ALTER TABLE dbo.RunRows ADD [PostalCode] nvarchar(40) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'Telephone') IS NULL ALTER TABLE dbo.RunRows ADD [Telephone] nvarchar(80) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'AddressUpdateStatus') IS NULL ALTER TABLE dbo.RunRows ADD [AddressUpdateStatus] nvarchar(40) NULL;",
        "IF COL_LENGTH('dbo.RunRows', 'AddressUpdateMessage') IS NULL ALTER TABLE dbo.RunRows ADD [AddressUpdateMessage] nvarchar(max) NULL;"
    ];

    public static async Task ApplyAsync(AppDbContext db, CancellationToken cancellationToken = default)
    {
        foreach (var statement in RunRowColumns)
        {
            await db.Database.ExecuteSqlRawAsync(statement, cancellationToken);
        }

        await db.Database.ExecuteSqlRawAsync(
            """
            IF OBJECT_ID('dbo.EmailNotifications', 'U') IS NULL
            BEGIN
                CREATE TABLE dbo.EmailNotifications (
                    [Id] int IDENTITY(1,1) NOT NULL CONSTRAINT PK_EmailNotifications PRIMARY KEY,
                    [RunId] uniqueidentifier NOT NULL,
                    [RecipientEmail] nvarchar(320) NOT NULL,
                    [RecipientName] nvarchar(200) NULL,
                    [Organisations] nvarchar(max) NOT NULL,
                    [Subject] nvarchar(400) NOT NULL,
                    [Body] nvarchar(max) NOT NULL,
                    [Delivery] nvarchar(20) NOT NULL,
                    [Status] nvarchar(20) NOT NULL,
                    [Error] nvarchar(max) NULL,
                    [CreatedAtUtc] datetime2 NOT NULL
                );
                CREATE INDEX IX_EmailNotifications_RunId ON dbo.EmailNotifications ([RunId]);
            END
            """,
            cancellationToken);

        await db.Database.ExecuteSqlRawAsync(
            "IF COL_LENGTH('dbo.Runs', 'UpdatesFile') IS NULL ALTER TABLE dbo.Runs ADD [UpdatesFile] varbinary(max) NULL;",
            cancellationToken);

        await db.Database.ExecuteSqlRawAsync(
            """
            IF OBJECT_ID('dbo.ExistingOrganisations', 'U') IS NULL
            BEGIN
                CREATE TABLE dbo.ExistingOrganisations (
                    [Id] int IDENTITY(1,1) NOT NULL CONSTRAINT PK_ExistingOrganisations PRIMARY KEY,
                    [Name] nvarchar(300) NOT NULL,
                    [NameKey] nvarchar(300) NOT NULL,
                    [AddedAtUtc] datetime2 NOT NULL
                );
                CREATE UNIQUE INDEX IX_ExistingOrganisations_NameKey ON dbo.ExistingOrganisations ([NameKey]);
            END
            """,
            cancellationToken);

        await db.Database.ExecuteSqlRawAsync(
            """
            IF OBJECT_ID('dbo.GoogleConnections', 'U') IS NULL
            CREATE TABLE dbo.GoogleConnections (
                [Id] int IDENTITY(1,1) NOT NULL CONSTRAINT PK_GoogleConnections PRIMARY KEY,
                [Email] nvarchar(320) NOT NULL,
                [ProtectedRefreshToken] nvarchar(max) NOT NULL,
                [ConnectedAtUtc] datetime2 NOT NULL
            );
            """,
            cancellationToken);
    }
}
