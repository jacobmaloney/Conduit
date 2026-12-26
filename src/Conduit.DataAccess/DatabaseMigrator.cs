using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Conduit.DataAccess
{
    /// <summary>
    /// Handles database schema migrations and updates
    /// </summary>
    public class DatabaseMigrator
    {
        private readonly string _connectionString;
        private readonly ILogger<DatabaseMigrator> _logger;

        public DatabaseMigrator(string connectionString, ILogger<DatabaseMigrator> logger)
        {
            _connectionString = connectionString;
            _logger = logger;
        }

        /// <summary>
        /// Analyzes the current database schema and returns needed migrations
        /// </summary>
        public async Task<SchemaAnalysisResult> AnalyzeSchemaAsync()
        {
            var result = new SchemaAnalysisResult();
            
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync();

            // Get all tables
            var tables = await connection.QueryAsync<string>(@"
                SELECT TABLE_NAME 
                FROM INFORMATION_SCHEMA.TABLES 
                WHERE TABLE_TYPE = 'BASE TABLE' AND TABLE_SCHEMA = 'dbo'
                ORDER BY TABLE_NAME");
            
            result.ExistingTables = tables.ToHashSet();

            // Get all columns for each table
            var columns = await connection.QueryAsync<ColumnInfo>(@"
                SELECT 
                    TABLE_NAME as TableName,
                    COLUMN_NAME as ColumnName,
                    DATA_TYPE as DataType,
                    CHARACTER_MAXIMUM_LENGTH as MaxLength,
                    IS_NULLABLE as IsNullable,
                    COLUMN_DEFAULT as DefaultValue
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = 'dbo'
                ORDER BY TABLE_NAME, ORDINAL_POSITION");

            foreach (var column in columns)
            {
                if (!result.TableColumns.ContainsKey(column.TableName))
                    result.TableColumns[column.TableName] = new HashSet<string>();
                
                result.TableColumns[column.TableName].Add(column.ColumnName);
            }

            // Check schema version
            if (result.ExistingTables.Contains("SchemaVersion"))
            {
                result.CurrentVersion = await connection.QuerySingleOrDefaultAsync<int?>(
                    "SELECT MAX(Version) FROM SchemaVersion") ?? 0;
            }

            return result;
        }

        /// <summary>
        /// Gets required migrations based on schema analysis
        /// </summary>
        public List<SchemaMigration> GetRequiredMigrations(SchemaAnalysisResult analysis)
        {
            var migrations = new List<SchemaMigration>();

            // Migration 1: Fix GroupMembers table
            if (analysis.ExistingTables.Contains("GroupMembers"))
            {
                var columns = analysis.TableColumns.GetValueOrDefault("GroupMembers", new HashSet<string>());
                
                if (columns.Contains("UserId") && !columns.Contains("Value"))
                {
                    migrations.Add(new SchemaMigration
                    {
                        Version = 2,
                        Name = "Fix GroupMembers table schema",
                        Description = "Rename UserId to Value and add Type/Primary columns",
                        SqlScript = @"
-- Fix GroupMembers table to match repository expectations
BEGIN TRANSACTION;

-- Drop constraints
DECLARE @constraint_name NVARCHAR(128);

-- Drop foreign key
SELECT @constraint_name = name FROM sys.foreign_keys 
WHERE parent_object_id = OBJECT_ID('dbo.GroupMembers') 
AND referenced_object_id = OBJECT_ID('dbo.Users');
IF @constraint_name IS NOT NULL
    EXEC('ALTER TABLE [dbo].[GroupMembers] DROP CONSTRAINT ' + @constraint_name);

-- Drop unique constraint
SELECT @constraint_name = name FROM sys.key_constraints 
WHERE parent_object_id = OBJECT_ID('dbo.GroupMembers') 
AND type = 'UQ';
IF @constraint_name IS NOT NULL
    EXEC('ALTER TABLE [dbo].[GroupMembers] DROP CONSTRAINT ' + @constraint_name);

-- Rename column
EXEC sp_rename 'dbo.GroupMembers.UserId', 'Value', 'COLUMN';

-- Add new columns
IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.GroupMembers') AND name = 'Type')
    ALTER TABLE [dbo].[GroupMembers] ADD [Type] NVARCHAR(50) NULL DEFAULT 'User';

IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.GroupMembers') AND name = 'Primary')
    ALTER TABLE [dbo].[GroupMembers] ADD [Primary] BIT NULL DEFAULT 0;

-- Drop unused column
IF EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.GroupMembers') AND name = 'Added')
BEGIN
    -- Drop default constraint first
    SELECT @constraint_name = name FROM sys.default_constraints 
    WHERE parent_object_id = OBJECT_ID('dbo.GroupMembers') 
    AND parent_column_id = (SELECT column_id FROM sys.columns WHERE object_id = OBJECT_ID('dbo.GroupMembers') AND name = 'Added');
    IF @constraint_name IS NOT NULL
        EXEC('ALTER TABLE [dbo].[GroupMembers] DROP CONSTRAINT ' + @constraint_name);
    
    ALTER TABLE [dbo].[GroupMembers] DROP COLUMN [Added];
END

-- Recreate constraints
ALTER TABLE [dbo].[GroupMembers] ADD CONSTRAINT [UQ_GroupMembers_GroupValue] UNIQUE ([GroupId], [Value]);

COMMIT TRANSACTION;"
                    });
                }
            }

            // Migration 2: Add Owner to Groups table
            if (analysis.ExistingTables.Contains("Groups"))
            {
                var columns = analysis.TableColumns.GetValueOrDefault("Groups", new HashSet<string>());
                
                if (!columns.Contains("OwnerId"))
                {
                    migrations.Add(new SchemaMigration
                    {
                        Version = 3,
                        Name = "Add Owner to Groups",
                        Description = "Add OwnerId column to Groups table",
                        SqlScript = @"
-- Add OwnerId column to Groups table
IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Groups') AND name = 'OwnerId')
BEGIN
    ALTER TABLE [dbo].[Groups] ADD [OwnerId] UNIQUEIDENTIFIER NULL;
    ALTER TABLE [dbo].[Groups] ADD CONSTRAINT [FK_Groups_Owner] FOREIGN KEY ([OwnerId]) REFERENCES [Users]([Id]);
    CREATE INDEX [IX_Groups_OwnerId] ON [Groups]([OwnerId]);
END"
                    });
                }

                if (!columns.Contains("Type"))
                {
                    migrations.Add(new SchemaMigration
                    {
                        Version = 4,
                        Name = "Add Type to Groups",
                        Description = "Add Type column to Groups table",
                        SqlScript = @"
-- Add Type column to Groups table
IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Groups') AND name = 'Type')
BEGIN
    ALTER TABLE [dbo].[Groups] ADD [Type] NVARCHAR(50) NULL;
END"
                    });
                }
            }

            // Migration 3: Add Manager to Users table
            if (analysis.ExistingTables.Contains("Users"))
            {
                var columns = analysis.TableColumns.GetValueOrDefault("Users", new HashSet<string>());
                
                if (!columns.Contains("ManagerId"))
                {
                    migrations.Add(new SchemaMigration
                    {
                        Version = 5,
                        Name = "Add Manager to Users",
                        Description = "Add ManagerId column to Users table",
                        SqlScript = @"
-- Add ManagerId column to Users table
IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Users') AND name = 'ManagerId')
BEGIN
    ALTER TABLE [dbo].[Users] ADD [ManagerId] UNIQUEIDENTIFIER NULL;
    ALTER TABLE [dbo].[Users] ADD CONSTRAINT [FK_Users_Manager] FOREIGN KEY ([ManagerId]) REFERENCES [Users]([Id]);
    CREATE INDEX [IX_Users_ManagerId] ON [Users]([ManagerId]);
END"
                    });
                }
            }

            // Migration 4: Fix ApiTokens table schema
            if (analysis.ExistingTables.Contains("ApiTokens"))
            {
                var columns = analysis.TableColumns.GetValueOrDefault("ApiTokens", new HashSet<string>());
                
                if (!columns.Contains("CreatedAt") && columns.Contains("Created"))
                {
                    migrations.Add(new SchemaMigration
                    {
                        Version = 6,
                        Name = "Fix ApiTokens column names",
                        Description = "Rename columns in ApiTokens table to match repository",
                        SqlScript = @"
-- Fix ApiTokens table column names
BEGIN TRANSACTION;

-- Rename columns
IF EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.ApiTokens') AND name = 'Created')
    EXEC sp_rename 'dbo.ApiTokens.Created', 'CreatedAt', 'COLUMN';

IF EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.ApiTokens') AND name = 'LastUsed')
    EXEC sp_rename 'dbo.ApiTokens.LastUsed', 'LastUsedAt', 'COLUMN';

IF EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.ApiTokens') AND name = 'Expires')
    EXEC sp_rename 'dbo.ApiTokens.Expires', 'ExpiresAt', 'COLUMN';

COMMIT TRANSACTION;"
                    });
                }
            }

            // Migration 5: Add IsAdmin to Users
            if (analysis.ExistingTables.Contains("Users"))
            {
                var columns = analysis.TableColumns.GetValueOrDefault("Users", new HashSet<string>());

                if (!columns.Contains("IsAdmin"))
                {
                    migrations.Add(new SchemaMigration
                    {
                        Version = 7,
                        Name = "Add IsAdmin to Users",
                        Description = "Add IsAdmin column for portal administrators",
                        SqlScript = @"
IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Users') AND name = 'IsAdmin')
BEGIN
    ALTER TABLE [dbo].[Users] ADD [IsAdmin] BIT NOT NULL CONSTRAINT [DF_Users_IsAdmin] DEFAULT 0;
    CREATE INDEX [IX_Users_IsAdmin] ON [Users]([IsAdmin]) WHERE [IsAdmin] = 1;
END"
                    });
                }
            }

            // Migration 6 (v8): Multi-tenant — Connected Systems
            // Adds the Tenants table (UI label = "Connected Systems"), plus TenantId
            // foreign keys on Users, Groups, and ApiTokens, plus a Scope column on
            // ApiTokens. Seeds a default tenant so existing rows survive the NOT NULL
            // constraint. Idempotent at every step.
            migrations.Add(new SchemaMigration
            {
                Version = 8,
                Name = "Multi-tenant (Connected Systems) baseline",
                Description = "Add Tenants table + TenantId on Users/Groups/ApiTokens + Scope on ApiTokens",
                SqlScript = @"
-- 1. Tenants table
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'Tenants')
BEGIN
    CREATE TABLE [dbo].[Tenants] (
        [Id]           UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(),
        [Name]         NVARCHAR(200)    NOT NULL,
        [Slug]         NVARCHAR(100)    NOT NULL,
        [Description]  NVARCHAR(500)    NULL,
        [SystemType]   NVARCHAR(20)     NOT NULL CONSTRAINT [DF_Tenants_SystemType] DEFAULT 'Emulator',
        [Domain]       NVARCHAR(300)    NULL,
        [IsActive]     BIT              NOT NULL CONSTRAINT [DF_Tenants_IsActive] DEFAULT 1,
        [Created]      DATETIME2        NOT NULL CONSTRAINT [DF_Tenants_Created] DEFAULT GETUTCDATE(),
        [LastModified] DATETIME2        NOT NULL CONSTRAINT [DF_Tenants_LastModified] DEFAULT GETUTCDATE(),
        CONSTRAINT [PK_Tenants] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [UQ_Tenants_Slug] UNIQUE ([Slug])
    );
    CREATE INDEX [IX_Tenants_IsActive] ON [Tenants]([IsActive]);
END

-- 2. Seed default tenant so existing Users/Groups/ApiTokens have a parent.
-- Fixed GUID so cross-DB references in code can be deterministic.
IF NOT EXISTS (SELECT 1 FROM [dbo].[Tenants] WHERE [Id] = '00000000-0000-0000-0000-000000000001')
BEGIN
    INSERT INTO [dbo].[Tenants] ([Id], [Name], [Slug], [Description], [SystemType], [IsActive])
    VALUES (
        '00000000-0000-0000-0000-000000000001',
        'Default',
        'default',
        'Default Connected System for pre-multi-tenant data',
        'Emulator',
        1
    );
END

-- 3. Users.TenantId
IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Users') AND name = 'TenantId')
BEGIN
    ALTER TABLE [dbo].[Users]
        ADD [TenantId] UNIQUEIDENTIFIER NOT NULL
        CONSTRAINT [DF_Users_TenantId] DEFAULT '00000000-0000-0000-0000-000000000001';
END
IF NOT EXISTS (SELECT * FROM sys.foreign_keys WHERE name = 'FK_Users_Tenants')
BEGIN
    ALTER TABLE [dbo].[Users] WITH CHECK
        ADD CONSTRAINT [FK_Users_Tenants] FOREIGN KEY ([TenantId]) REFERENCES [Tenants]([Id]);
END
IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_Users_TenantId' AND object_id = OBJECT_ID('dbo.Users'))
    CREATE INDEX [IX_Users_TenantId] ON [Users]([TenantId]);

-- 4. Groups.TenantId
IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Groups') AND name = 'TenantId')
BEGIN
    ALTER TABLE [dbo].[Groups]
        ADD [TenantId] UNIQUEIDENTIFIER NOT NULL
        CONSTRAINT [DF_Groups_TenantId] DEFAULT '00000000-0000-0000-0000-000000000001';
END
IF NOT EXISTS (SELECT * FROM sys.foreign_keys WHERE name = 'FK_Groups_Tenants')
BEGIN
    ALTER TABLE [dbo].[Groups] WITH CHECK
        ADD CONSTRAINT [FK_Groups_Tenants] FOREIGN KEY ([TenantId]) REFERENCES [Tenants]([Id]);
END
IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_Groups_TenantId' AND object_id = OBJECT_ID('dbo.Groups'))
    CREATE INDEX [IX_Groups_TenantId] ON [Groups]([TenantId]);

-- 5. ApiTokens.TenantId (nullable — NULL = admin/all-tenants)
IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.ApiTokens') AND name = 'TenantId')
BEGIN
    ALTER TABLE [dbo].[ApiTokens] ADD [TenantId] UNIQUEIDENTIFIER NULL;
END
IF NOT EXISTS (SELECT * FROM sys.foreign_keys WHERE name = 'FK_ApiTokens_Tenants')
BEGIN
    ALTER TABLE [dbo].[ApiTokens] WITH CHECK
        ADD CONSTRAINT [FK_ApiTokens_Tenants] FOREIGN KEY ([TenantId]) REFERENCES [Tenants]([Id]);
END
IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_ApiTokens_TenantId' AND object_id = OBJECT_ID('dbo.ApiTokens'))
    CREATE INDEX [IX_ApiTokens_TenantId] ON [ApiTokens]([TenantId]);

-- 6. ApiTokens.Scope ('Admin' | 'Tenant' | 'ArsProxy'; default 'Tenant')
IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('dbo.ApiTokens') AND name = 'Scope')
BEGIN
    ALTER TABLE [dbo].[ApiTokens]
        ADD [Scope] NVARCHAR(20) NOT NULL
        CONSTRAINT [DF_ApiTokens_Scope] DEFAULT 'Tenant';
END
"
            });

            // Migration 7 (v9): SqlAccounts tracking table for the /sql/v1/ emulator.
            // Holds metadata only — actual SQL login state lives in sys.sql_logins on the
            // configured target instance (see SystemConfiguration key SqlEmulator.ConnectionString).
            migrations.Add(new SchemaMigration
            {
                Version = 9,
                Name = "SqlAccounts tracking table",
                Description = "Adds the SqlAccounts table backing the /sql/v1/ emulator endpoint.",
                SqlScript = @"
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SqlAccounts')
BEGIN
    CREATE TABLE [dbo].[SqlAccounts] (
        [Id]       UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(),
        [TenantId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [DF_SqlAccounts_TenantId] DEFAULT '00000000-0000-0000-0000-000000000001',
        [Username] NVARCHAR(128)    NOT NULL,
        [Disabled] BIT              NOT NULL CONSTRAINT [DF_SqlAccounts_Disabled] DEFAULT 0,
        [Created]  DATETIME2        NOT NULL CONSTRAINT [DF_SqlAccounts_Created] DEFAULT GETUTCDATE(),
        CONSTRAINT [PK_SqlAccounts] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_SqlAccounts_Tenants] FOREIGN KEY ([TenantId]) REFERENCES [Tenants]([Id]),
        CONSTRAINT [UQ_SqlAccounts_TenantUsername] UNIQUE ([TenantId], [Username])
    );
    CREATE INDEX [IX_SqlAccounts_TenantId] ON [SqlAccounts]([TenantId]);
END
"
            });

            // Migration 8 (v10): PortalAdmins separation. Portal/web-UI admin accounts move
            // to their own table so SCIM data ops (Delete All Users, DELETE /scim/v2/Users/{id},
            // tenant resets) can never lock the operator out of their own server again. The
            // Users table keeps PasswordHash / PasswordSalt / IsAdmin columns for now so we
            // can roll back the credential read; a later migration can drop them once we're
            // confident nothing reads them.
            migrations.Add(new SchemaMigration
            {
                Version = 10,
                Name = "PortalAdmins separation",
                Description = "Creates PortalAdmins table and migrates existing IsAdmin=1 users into it. Users table is for SCIM only after this.",
                SqlScript = @"
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'PortalAdmins')
BEGIN
    CREATE TABLE [dbo].[PortalAdmins] (
        [Id]            UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(),
        [UserName]      NVARCHAR(128)    NOT NULL,
        [DisplayName]   NVARCHAR(256)    NULL,
        [PasswordHash]  NVARCHAR(512)    NOT NULL,
        [PasswordSalt]  NVARCHAR(512)    NOT NULL,
        [Active]        BIT              NOT NULL CONSTRAINT [DF_PortalAdmins_Active] DEFAULT 1,
        [Created]       DATETIME2        NOT NULL CONSTRAINT [DF_PortalAdmins_Created] DEFAULT SYSUTCDATETIME(),
        [LastModified]  DATETIME2        NOT NULL CONSTRAINT [DF_PortalAdmins_LastModified] DEFAULT SYSUTCDATETIME(),
        [LastLoginAt]   DATETIME2        NULL,
        CONSTRAINT [PK_PortalAdmins] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [UQ_PortalAdmins_UserName] UNIQUE ([UserName])
    );
END;

-- Copy any IsAdmin=1 user with a stored credential into PortalAdmins, skipping rows
-- that already exist in the destination (the migration is rerun-safe).
IF EXISTS (SELECT 1 FROM sys.tables WHERE name = 'Users')
   AND EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Users') AND name = 'IsAdmin')
BEGIN
    INSERT INTO [dbo].[PortalAdmins] (Id, UserName, DisplayName, PasswordHash, PasswordSalt, Active, Created, LastModified)
    SELECT u.Id, u.UserName, u.DisplayName, u.PasswordHash, u.PasswordSalt,
           ISNULL(u.Active, 1), ISNULL(u.Created, SYSUTCDATETIME()), ISNULL(u.LastModified, SYSUTCDATETIME())
    FROM [dbo].[Users] u
    WHERE u.IsAdmin = 1
      AND u.PasswordHash IS NOT NULL
      AND u.PasswordSalt IS NOT NULL
      AND NOT EXISTS (SELECT 1 FROM [dbo].[PortalAdmins] pa WHERE LOWER(pa.UserName) = LOWER(u.UserName));

    -- Remove the admin rows from Users so they don't pollute SCIM /Users responses.
    -- FK references would block this — clean those out first.
    DELETE gm
    FROM [dbo].[GroupMembers] gm
    INNER JOIN [dbo].[Users] u ON u.Id = gm.Value
    WHERE u.IsAdmin = 1;

    UPDATE [dbo].[Groups]
       SET [OwnerId] = NULL
     WHERE [OwnerId] IN (SELECT Id FROM [dbo].[Users] WHERE IsAdmin = 1);

    UPDATE [dbo].[Users]
       SET [ManagerId] = NULL
     WHERE [ManagerId] IN (SELECT Id FROM [dbo].[Users] WHERE IsAdmin = 1);

    DELETE FROM [dbo].[Users] WHERE IsAdmin = 1;
END;
"
            });

            // Migration 9 (v11): Persistent brute-force protection state. Replaces the
            // in-memory LoginThrottle so failure counters survive process restarts and
            // multiple processes (eventually) can share the same lockout view.
            //
            // LoginAttempts is a rolling-window log of every attempt (success or failure)
            // per (UsernameLower, IpAddress). LoginLockouts records active hard-lockouts;
            // a row's LockedUntil is the wall-clock time at which the bucket reopens.
            migrations.Add(new SchemaMigration
            {
                Version = 11,
                Name = "LoginAttempts + LoginLockouts",
                Description = "Persistent brute-force protection state — survives restarts.",
                SqlScript = @"
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'LoginAttempts')
BEGIN
    CREATE TABLE [dbo].[LoginAttempts] (
        [Id]            UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(),
        [UsernameLower] NVARCHAR(256)    NOT NULL,
        [IpAddress]     NVARCHAR(64)     NOT NULL,
        [AttemptedAt]   DATETIME2        NOT NULL CONSTRAINT [DF_LoginAttempts_AttemptedAt] DEFAULT SYSUTCDATETIME(),
        [Success]       BIT              NOT NULL,
        CONSTRAINT [PK_LoginAttempts] PRIMARY KEY CLUSTERED ([Id])
    );
    CREATE INDEX [IX_LoginAttempts_UserIpTime]
        ON [LoginAttempts]([UsernameLower], [IpAddress], [AttemptedAt] DESC)
        INCLUDE ([Success]);
    CREATE INDEX [IX_LoginAttempts_AttemptedAt]
        ON [LoginAttempts]([AttemptedAt]);
END;

IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'LoginLockouts')
BEGIN
    CREATE TABLE [dbo].[LoginLockouts] (
        [UsernameLower] NVARCHAR(256)    NOT NULL,
        [IpAddress]     NVARCHAR(64)     NOT NULL,
        [LockedUntil]   DATETIME2        NOT NULL,
        [LockedAt]      DATETIME2        NOT NULL CONSTRAINT [DF_LoginLockouts_LockedAt] DEFAULT SYSUTCDATETIME(),
        [FailureCount]  INT              NOT NULL CONSTRAINT [DF_LoginLockouts_FailureCount] DEFAULT 0,
        CONSTRAINT [PK_LoginLockouts] PRIMARY KEY CLUSTERED ([UsernameLower], [IpAddress])
    );
    CREATE INDEX [IX_LoginLockouts_LockedUntil] ON [LoginLockouts]([LockedUntil]);
END;
"
            });

            // Migration 10 (v12): Legal-hold flag on Tenants. A Connected System with
            // LegalHold = 1 cannot be cleared or hard-deleted from the UI — the operator
            // has to explicitly take the flag off (an audit-logged action in itself)
            // before any destructive operation runs. The intended use is "this system
            // holds historical events that can't be reproduced; refuse to drop the data."
            migrations.Add(new SchemaMigration
            {
                Version = 12,
                Name = "Tenants.LegalHold",
                Description = "Adds the LegalHold flag to Tenants — destructive ops refuse when set.",
                SqlScript = @"
IF NOT EXISTS (
    SELECT 1 FROM sys.columns
    WHERE object_id = OBJECT_ID('dbo.Tenants') AND name = 'LegalHold')
BEGIN
    ALTER TABLE [dbo].[Tenants]
        ADD [LegalHold] BIT NOT NULL
        CONSTRAINT [DF_Tenants_LegalHold] DEFAULT 0;
END;
"
            });

            // Migration 13: Make Users.UserName and Groups.DisplayName unique PER TENANT,
            // not globally. The original CreateDatabase.sql had:
            //   CONSTRAINT UQ_Users_UserName UNIQUE (UserName)
            //   CONSTRAINT UQ_Groups_DisplayName UNIQUE (DisplayName)
            // which broke SCIM multi-tenancy - a userName like "aaamaster" provisioned
            // into one Connected System could not be provisioned into another, since
            // the constraint was global. Tenant isolation is the whole point of the
            // /t/{slug}/ route. Replace with composite (TenantId, UserName / DisplayName)
            // uniqueness so different tenants are independent identity stores.
            migrations.Add(new SchemaMigration
            {
                Version = 13,
                Name = "Tenant-scoped uniqueness on Users.UserName + Groups.DisplayName",
                Description = "Replace global UQ_Users_UserName / UQ_Groups_DisplayName with composite (TenantId, ...) uniqueness so the same userName/displayName can legitimately exist in two tenants.",
                SqlScript = @"
-- Users: drop the global uniqueness in whichever form it exists (table
-- constraint via CONSTRAINT clause OR a free-standing UNIQUE INDEX created
-- by a different deploy path), then create the composite index.
IF EXISTS (SELECT 1 FROM sys.key_constraints
           WHERE name = 'UQ_Users_UserName' AND parent_object_id = OBJECT_ID('dbo.Users'))
BEGIN
    ALTER TABLE [dbo].[Users] DROP CONSTRAINT [UQ_Users_UserName];
END
ELSE IF EXISTS (SELECT 1 FROM sys.indexes
                WHERE name = 'UQ_Users_UserName' AND object_id = OBJECT_ID('dbo.Users'))
BEGIN
    DROP INDEX [UQ_Users_UserName] ON [dbo].[Users];
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_Users_TenantId_UserName' AND object_id = OBJECT_ID('dbo.Users'))
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX [UQ_Users_TenantId_UserName] ON [dbo].[Users]([TenantId], [UserName]);
END;

-- Groups: same treatment (constraint or index form).
IF EXISTS (SELECT 1 FROM sys.key_constraints
           WHERE name = 'UQ_Groups_DisplayName' AND parent_object_id = OBJECT_ID('dbo.Groups'))
BEGIN
    ALTER TABLE [dbo].[Groups] DROP CONSTRAINT [UQ_Groups_DisplayName];
END
ELSE IF EXISTS (SELECT 1 FROM sys.indexes
                WHERE name = 'UQ_Groups_DisplayName' AND object_id = OBJECT_ID('dbo.Groups'))
BEGIN
    DROP INDEX [UQ_Groups_DisplayName] ON [dbo].[Groups];
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_Groups_TenantId_DisplayName' AND object_id = OBJECT_ID('dbo.Groups'))
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX [UQ_Groups_TenantId_DisplayName] ON [dbo].[Groups]([TenantId], [DisplayName]);
END;
"
            });

            // Migration 14: V002 — Sync metadata (the symmetric-router schema).
            // Conduit owns five tables from V002 forward: SyncProjects, SyncRuns,
            // SyncRunLogs, AttributeMappings, ConnectionCredentials. Plus a sixth,
            // SyncProjectScopes, that holds per-project source-side scope filters
            // (e.g. LDAP base DN + filter for AD). Every table is workspace-capable
            // via WorkspaceId (nullable for now — single-workspace installer).
            //
            // Per the conduit-symmetric-router-architecture decision:
            //   - NO Objects table in Conduit ever.
            //   - Connector tenants don't persist row data; data flows through to the sink.
            //   - Emulator tenants keep using the existing Users/Groups/GroupMembers tables.
            migrations.Add(new SchemaMigration
            {
                Version = 14,
                Name = "V002 sync metadata",
                Description = "Adds the five sync-metadata tables (SyncProjects, SyncRuns, SyncRunLogs, AttributeMappings, ConnectionCredentials) plus SyncProjectScopes for source-side filters.",
                SqlScript = @"
-- 1. SyncProjects — every project flows SourceTenantId → SinkTenantId.
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SyncProjects')
BEGIN
    CREATE TABLE [dbo].[SyncProjects] (
        [Id]               UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(),
        [WorkspaceId]      UNIQUEIDENTIFIER NULL,
        [Name]             NVARCHAR(200)    NOT NULL,
        [Description]      NVARCHAR(1000)   NULL,
        [SourceTenantId]   UNIQUEIDENTIFIER NOT NULL,
        [SinkTenantId]     UNIQUEIDENTIFIER NOT NULL,
        [ObjectClass]      NVARCHAR(50)     NOT NULL CONSTRAINT [DF_SyncProjects_ObjectClass] DEFAULT 'User',
        [CronSchedule]     NVARCHAR(100)    NULL,
        [IsEnabled]        BIT              NOT NULL CONSTRAINT [DF_SyncProjects_IsEnabled] DEFAULT 1,
        [IsRunning]        BIT              NOT NULL CONSTRAINT [DF_SyncProjects_IsRunning] DEFAULT 0,
        [LastRunAt]        DATETIME2        NULL,
        [LastRunStatus]    NVARCHAR(50)     NULL,
        [LastRunId]        UNIQUEIDENTIFIER NULL,
        [NextScheduledRunAt] DATETIME2      NULL,
        [TotalRuns]        INT              NOT NULL CONSTRAINT [DF_SyncProjects_TotalRuns] DEFAULT 0,
        [SuccessfulRuns]   INT              NOT NULL CONSTRAINT [DF_SyncProjects_SuccessfulRuns] DEFAULT 0,
        [FailedRuns]       INT              NOT NULL CONSTRAINT [DF_SyncProjects_FailedRuns] DEFAULT 0,
        [CreatedAt]        DATETIME2        NOT NULL CONSTRAINT [DF_SyncProjects_CreatedAt] DEFAULT SYSUTCDATETIME(),
        [LastModified]     DATETIME2        NOT NULL CONSTRAINT [DF_SyncProjects_LastModified] DEFAULT SYSUTCDATETIME(),
        CONSTRAINT [PK_SyncProjects] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_SyncProjects_SourceTenant] FOREIGN KEY ([SourceTenantId]) REFERENCES [Tenants]([Id]),
        CONSTRAINT [FK_SyncProjects_SinkTenant]   FOREIGN KEY ([SinkTenantId])   REFERENCES [Tenants]([Id])
    );
    CREATE INDEX [IX_SyncProjects_SourceTenantId] ON [SyncProjects]([SourceTenantId]);
    CREATE INDEX [IX_SyncProjects_SinkTenantId]   ON [SyncProjects]([SinkTenantId]);
    CREATE INDEX [IX_SyncProjects_IsEnabled]      ON [SyncProjects]([IsEnabled]) WHERE [IsEnabled] = 1;
    CREATE INDEX [IX_SyncProjects_WorkspaceId]    ON [SyncProjects]([WorkspaceId]);
END;

-- 2. SyncRuns — one row per execution attempt. Lives forever (history).
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SyncRuns')
BEGIN
    CREATE TABLE [dbo].[SyncRuns] (
        [Id]               UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(),
        [WorkspaceId]      UNIQUEIDENTIFIER NULL,
        [SyncProjectId]    UNIQUEIDENTIFIER NOT NULL,
        [Status]           NVARCHAR(50)     NOT NULL CONSTRAINT [DF_SyncRuns_Status] DEFAULT 'Running',
        [TriggeredBy]      NVARCHAR(100)    NOT NULL CONSTRAINT [DF_SyncRuns_TriggeredBy] DEFAULT 'Manual',
        [StartedAt]        DATETIME2        NOT NULL CONSTRAINT [DF_SyncRuns_StartedAt] DEFAULT SYSUTCDATETIME(),
        [CompletedAt]      DATETIME2        NULL,
        [DurationMs]       BIGINT           NULL,
        [ObjectsRead]      INT              NOT NULL CONSTRAINT [DF_SyncRuns_ObjectsRead] DEFAULT 0,
        [ObjectsCreated]   INT              NOT NULL CONSTRAINT [DF_SyncRuns_ObjectsCreated] DEFAULT 0,
        [ObjectsUpdated]   INT              NOT NULL CONSTRAINT [DF_SyncRuns_ObjectsUpdated] DEFAULT 0,
        [ObjectsSkipped]   INT              NOT NULL CONSTRAINT [DF_SyncRuns_ObjectsSkipped] DEFAULT 0,
        [ObjectsFailed]    INT              NOT NULL CONSTRAINT [DF_SyncRuns_ObjectsFailed] DEFAULT 0,
        [ErrorMessage]     NVARCHAR(MAX)    NULL,
        CONSTRAINT [PK_SyncRuns] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_SyncRuns_SyncProjects] FOREIGN KEY ([SyncProjectId]) REFERENCES [SyncProjects]([Id])
    );
    CREATE INDEX [IX_SyncRuns_SyncProjectId] ON [SyncRuns]([SyncProjectId]);
    CREATE INDEX [IX_SyncRuns_StartedAt]     ON [SyncRuns]([StartedAt] DESC);
    CREATE INDEX [IX_SyncRuns_Status]        ON [SyncRuns]([Status]);
END;

-- 3. SyncRunLogs — per-run line log. One row per log entry.
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SyncRunLogs')
BEGIN
    CREATE TABLE [dbo].[SyncRunLogs] (
        [Id]          BIGINT           IDENTITY(1,1) NOT NULL,
        [SyncRunId]   UNIQUEIDENTIFIER NOT NULL,
        [Level]       NVARCHAR(20)     NOT NULL CONSTRAINT [DF_SyncRunLogs_Level] DEFAULT 'Info',
        [Message]     NVARCHAR(MAX)    NOT NULL,
        [Timestamp]   DATETIME2        NOT NULL CONSTRAINT [DF_SyncRunLogs_Timestamp] DEFAULT SYSUTCDATETIME(),
        CONSTRAINT [PK_SyncRunLogs] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_SyncRunLogs_SyncRuns] FOREIGN KEY ([SyncRunId]) REFERENCES [SyncRuns]([Id]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_SyncRunLogs_SyncRunId]  ON [SyncRunLogs]([SyncRunId], [Id]);
END;

-- 4. AttributeMappings — per-project source-attr → sink-attr mapping.
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'AttributeMappings')
BEGIN
    CREATE TABLE [dbo].[AttributeMappings] (
        [Id]              UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(),
        [SyncProjectId]   UNIQUEIDENTIFIER NOT NULL,
        [SourceAttribute] NVARCHAR(200)    NOT NULL,
        [SinkAttribute]   NVARCHAR(200)    NOT NULL,
        [TransformExpr]   NVARCHAR(MAX)    NULL,
        [IsRequired]      BIT              NOT NULL CONSTRAINT [DF_AttributeMappings_IsRequired] DEFAULT 0,
        [SortOrder]       INT              NOT NULL CONSTRAINT [DF_AttributeMappings_SortOrder] DEFAULT 0,
        CONSTRAINT [PK_AttributeMappings] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_AttributeMappings_SyncProjects] FOREIGN KEY ([SyncProjectId]) REFERENCES [SyncProjects]([Id]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_AttributeMappings_SyncProjectId] ON [AttributeMappings]([SyncProjectId]);
END;

-- 5. ConnectionCredentials — AES-GCM ciphertext keyed by TenantId.
-- One row per (TenantId, CredentialName). The ciphertext blob is opaque to SQL;
-- the encryption key comes from configuration at runtime (see CredentialProtector).
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'ConnectionCredentials')
BEGIN
    CREATE TABLE [dbo].[ConnectionCredentials] (
        [Id]               UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(),
        [TenantId]         UNIQUEIDENTIFIER NOT NULL,
        [CredentialName]   NVARCHAR(100)    NOT NULL,
        [Ciphertext]       VARBINARY(MAX)   NOT NULL,
        [Nonce]            VARBINARY(12)    NOT NULL,
        [Tag]              VARBINARY(16)    NOT NULL,
        [CreatedAt]        DATETIME2        NOT NULL CONSTRAINT [DF_ConnectionCredentials_CreatedAt] DEFAULT SYSUTCDATETIME(),
        [LastModified]     DATETIME2        NOT NULL CONSTRAINT [DF_ConnectionCredentials_LastModified] DEFAULT SYSUTCDATETIME(),
        CONSTRAINT [PK_ConnectionCredentials] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_ConnectionCredentials_Tenants] FOREIGN KEY ([TenantId]) REFERENCES [Tenants]([Id]) ON DELETE CASCADE,
        CONSTRAINT [UQ_ConnectionCredentials_TenantName] UNIQUE ([TenantId], [CredentialName])
    );
    CREATE INDEX [IX_ConnectionCredentials_TenantId] ON [ConnectionCredentials]([TenantId]);
END;

-- 6. SyncProjectScopes — per-project source-side scope filters.
-- For AD: BaseDN + LdapFilter. For SCIM/HTTP connectors: query expression.
-- Single row per project for now; a future migration can multi-row this if multiple scopes are needed.
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SyncProjectScopes')
BEGIN
    CREATE TABLE [dbo].[SyncProjectScopes] (
        [Id]             UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(),
        [SyncProjectId]  UNIQUEIDENTIFIER NOT NULL,
        [BaseDN]         NVARCHAR(2000)   NULL,
        [LdapFilter]     NVARCHAR(2000)   NULL,
        [QueryExpression] NVARCHAR(MAX)   NULL,
        [PageSize]       INT              NOT NULL CONSTRAINT [DF_SyncProjectScopes_PageSize] DEFAULT 1000,
        [MaxObjects]     INT              NULL,
        [IncludeDeleted] BIT              NOT NULL CONSTRAINT [DF_SyncProjectScopes_IncludeDeleted] DEFAULT 0,
        [CreatedAt]      DATETIME2        NOT NULL CONSTRAINT [DF_SyncProjectScopes_CreatedAt] DEFAULT SYSUTCDATETIME(),
        [LastModified]   DATETIME2        NOT NULL CONSTRAINT [DF_SyncProjectScopes_LastModified] DEFAULT SYSUTCDATETIME(),
        CONSTRAINT [PK_SyncProjectScopes] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_SyncProjectScopes_SyncProjects] FOREIGN KEY ([SyncProjectId]) REFERENCES [SyncProjects]([Id]) ON DELETE CASCADE,
        CONSTRAINT [UQ_SyncProjectScopes_SyncProjectId] UNIQUE ([SyncProjectId])
    );
END;
"
            });

            // Migration 15: Phase 2 — incremental sync (cursors) + multi-credential
            // selection on SyncProjects. Additive only; existing rows default cleanly.
            //   - SyncRuns.Cursor + IsIncremental: opaque resume token persisted at
            //     end of run; orchestrator passes back to source on next run.
            //   - SyncProjects.SourceCredentialName / SinkCredentialName: optional
            //     pointer into ConnectionCredentials(TenantId, CredentialName) so a
            //     tenant can host multiple credentials (e.g. AWS IAM + AWS SSO).
            migrations.Add(new SchemaMigration
            {
                Version = 15,
                Name = "Phase 2 cursor + multi-credential pointers",
                Description = "Adds SyncRuns.Cursor + IsIncremental for delta sync; SyncProjects.SourceCredentialName + SinkCredentialName for multi-credential-per-tenant UX.",
                SqlScript = @"
IF COL_LENGTH('dbo.SyncRuns','Cursor') IS NULL
BEGIN
    ALTER TABLE [dbo].[SyncRuns] ADD [Cursor] NVARCHAR(MAX) NULL;
END;
IF COL_LENGTH('dbo.SyncRuns','IsIncremental') IS NULL
BEGIN
    ALTER TABLE [dbo].[SyncRuns] ADD [IsIncremental] BIT NOT NULL CONSTRAINT [DF_SyncRuns_IsIncremental] DEFAULT 0;
END;
IF COL_LENGTH('dbo.SyncProjects','SourceCredentialName') IS NULL
BEGIN
    ALTER TABLE [dbo].[SyncProjects] ADD [SourceCredentialName] NVARCHAR(100) NULL;
END;
IF COL_LENGTH('dbo.SyncProjects','SinkCredentialName') IS NULL
BEGIN
    ALTER TABLE [dbo].[SyncProjects] ADD [SinkCredentialName] NVARCHAR(100) NULL;
END;
"
            });

            // Migration 16: Phase 4 — async-job framework. Some sinks (notably AWS SSO
            // Admin's CreateAccountAssignment) return an opaque RequestId instead of
            // acting synchronously. The orchestrator persists a row here per submission;
            // AsyncJobPollerService advances each row to Succeeded/Failed by calling the
            // adapter's IConnectorAsyncJobResolver.
            migrations.Add(new SchemaMigration
            {
                Version = 16,
                Name = "Phase 4 async-job framework",
                Description = "Adds SyncRunAsyncJobs table for tracking adapter-submitted async jobs (e.g. AWS SSO assignment creations) that the AsyncJobPollerService advances out-of-band.",
                SqlScript = @"
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SyncRunAsyncJobs')
BEGIN
    CREATE TABLE [dbo].[SyncRunAsyncJobs] (
        [Id]               BIGINT IDENTITY(1,1) NOT NULL,
        [SyncRunId]        UNIQUEIDENTIFIER NOT NULL,
        [SyncProjectId]    UNIQUEIDENTIFIER NOT NULL,
        [TenantId]         UNIQUEIDENTIFIER NOT NULL,
        [SystemType]       NVARCHAR(100)    NOT NULL,
        [JobType]          NVARCHAR(100)    NOT NULL,
        [JobId]            NVARCHAR(500)    NOT NULL,
        [ObjectExternalId] NVARCHAR(500)    NULL,
        [State]            NVARCHAR(20)     NOT NULL CONSTRAINT [DF_SyncRunAsyncJobs_State] DEFAULT 'Pending',
        [ErrorMessage]     NVARCHAR(MAX)    NULL,
        [PayloadJson]      NVARCHAR(MAX)    NULL,
        [ResultJson]       NVARCHAR(MAX)    NULL,
        [SubmittedAt]      DATETIME2        NOT NULL CONSTRAINT [DF_SyncRunAsyncJobs_SubmittedAt] DEFAULT SYSUTCDATETIME(),
        [LastPolledAt]     DATETIME2        NULL,
        [CompletedAt]      DATETIME2        NULL,
        [PollAttempts]     INT              NOT NULL CONSTRAINT [DF_SyncRunAsyncJobs_PollAttempts] DEFAULT 0,
        CONSTRAINT [PK_SyncRunAsyncJobs] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_SyncRunAsyncJobs_SyncRuns] FOREIGN KEY ([SyncRunId]) REFERENCES [SyncRuns]([Id])
    );
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_SyncRunAsyncJobs_State_SubmittedAt' AND object_id = OBJECT_ID('dbo.SyncRunAsyncJobs'))
BEGIN
    CREATE INDEX [IX_SyncRunAsyncJobs_State_SubmittedAt] ON [dbo].[SyncRunAsyncJobs]([State], [SubmittedAt]);
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_SyncRunAsyncJobs_SyncRunId' AND object_id = OBJECT_ID('dbo.SyncRunAsyncJobs'))
BEGIN
    CREATE INDEX [IX_SyncRunAsyncJobs_SyncRunId] ON [dbo].[SyncRunAsyncJobs]([SyncRunId]);
END;
"
            });

            // Migration 17: Phase 7 — Workflows + WorkflowSteps tree per Sync Project.
            // Adds a workflow/step hierarchy (mirrors IC's SyncProjectWizard model) on
            // top of the existing SyncProjects table. AttributeMappings + SyncProjectScopes
            // get an optional WorkflowStepId so a mapping/scope can attach to a specific
            // step rather than the project as a whole.
            //
            // Backfill: every existing SyncProject gets ONE Default workflow and ONE
            // Default Mapping step. Existing AttributeMappings + SyncProjectScopes are
            // re-pointed at that step so projects keep working unchanged after upgrade.
            // The orchestrator's step-routing walk treats a one-workflow / one-step
            // project as identical to the Phase 6 source→mapping→sink loop.
            migrations.Add(new SchemaMigration
            {
                Version = 17,
                Name = "Phase 7 workflows + steps tree",
                Description = "Adds Workflows + WorkflowSteps tables, optional WorkflowStepId FK on AttributeMappings + SyncProjectScopes, and backfills a Default workflow + step per existing SyncProject.",
                SqlScript = @"
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'Workflows')
BEGIN
    CREATE TABLE [dbo].[Workflows] (
        [Id]            UNIQUEIDENTIFIER NOT NULL,
        [SyncProjectId] UNIQUEIDENTIFIER NOT NULL,
        [Name]          NVARCHAR(200)    NOT NULL,
        [Description]   NVARCHAR(1000)   NULL,
        [Ordinal]       INT              NOT NULL CONSTRAINT [DF_Workflows_Ordinal] DEFAULT 0,
        [Enabled]       BIT              NOT NULL CONSTRAINT [DF_Workflows_Enabled] DEFAULT 1,
        [CreatedAt]     DATETIME2        NOT NULL CONSTRAINT [DF_Workflows_CreatedAt] DEFAULT SYSUTCDATETIME(),
        [ModifiedAt]    DATETIME2        NOT NULL CONSTRAINT [DF_Workflows_ModifiedAt] DEFAULT SYSUTCDATETIME(),
        CONSTRAINT [PK_Workflows] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_Workflows_SyncProjects] FOREIGN KEY ([SyncProjectId]) REFERENCES [SyncProjects]([Id])
    );
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Workflows_SyncProjectId' AND object_id = OBJECT_ID('dbo.Workflows'))
BEGIN
    CREATE INDEX [IX_Workflows_SyncProjectId] ON [dbo].[Workflows]([SyncProjectId], [Ordinal]);
END;

IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'WorkflowSteps')
BEGIN
    CREATE TABLE [dbo].[WorkflowSteps] (
        [Id]              UNIQUEIDENTIFIER NOT NULL,
        [WorkflowId]      UNIQUEIDENTIFIER NOT NULL,
        [Name]            NVARCHAR(200)    NOT NULL,
        [StepType]        NVARCHAR(50)     NOT NULL CONSTRAINT [DF_WorkflowSteps_StepType] DEFAULT 'Mapping',
        [Ordinal]         INT              NOT NULL CONSTRAINT [DF_WorkflowSteps_Ordinal] DEFAULT 0,
        [Enabled]         BIT              NOT NULL CONSTRAINT [DF_WorkflowSteps_Enabled] DEFAULT 1,
        [Configuration]   NVARCHAR(MAX)    NULL,
        [CreatedAt]       DATETIME2        NOT NULL CONSTRAINT [DF_WorkflowSteps_CreatedAt] DEFAULT SYSUTCDATETIME(),
        [ModifiedAt]      DATETIME2        NOT NULL CONSTRAINT [DF_WorkflowSteps_ModifiedAt] DEFAULT SYSUTCDATETIME(),
        CONSTRAINT [PK_WorkflowSteps] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_WorkflowSteps_Workflows] FOREIGN KEY ([WorkflowId]) REFERENCES [Workflows]([Id])
    );
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkflowSteps_WorkflowId' AND object_id = OBJECT_ID('dbo.WorkflowSteps'))
BEGIN
    CREATE INDEX [IX_WorkflowSteps_WorkflowId] ON [dbo].[WorkflowSteps]([WorkflowId], [Ordinal]);
END;

-- Optional per-step FKs. Null = legacy/project-scoped (Phase 6 and earlier).
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE Name = 'WorkflowStepId' AND Object_ID = Object_ID('dbo.AttributeMappings'))
BEGIN
    ALTER TABLE [dbo].[AttributeMappings] ADD [WorkflowStepId] UNIQUEIDENTIFIER NULL;
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AttributeMappings_WorkflowStepId' AND object_id = OBJECT_ID('dbo.AttributeMappings'))
BEGIN
    CREATE INDEX [IX_AttributeMappings_WorkflowStepId] ON [dbo].[AttributeMappings]([WorkflowStepId]);
END;

IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE Name = 'WorkflowStepId' AND Object_ID = Object_ID('dbo.SyncProjectScopes'))
BEGIN
    ALTER TABLE [dbo].[SyncProjectScopes] ADD [WorkflowStepId] UNIQUEIDENTIFIER NULL;
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_SyncProjectScopes_WorkflowStepId' AND object_id = OBJECT_ID('dbo.SyncProjectScopes'))
BEGIN
    CREATE INDEX [IX_SyncProjectScopes_WorkflowStepId] ON [dbo].[SyncProjectScopes]([WorkflowStepId]);
END;

-- Backfill: one Default workflow + one Default Mapping step per existing project
-- that doesn't already have one. Re-points existing mappings + scopes at the
-- backfilled step. Idempotent — re-running this migration manually is a no-op.
DECLARE @projId UNIQUEIDENTIFIER;
DECLARE proj_cur CURSOR LOCAL FAST_FORWARD FOR
    SELECT p.Id FROM dbo.SyncProjects p
    WHERE NOT EXISTS (SELECT 1 FROM dbo.Workflows w WHERE w.SyncProjectId = p.Id);
OPEN proj_cur;
FETCH NEXT FROM proj_cur INTO @projId;
WHILE @@FETCH_STATUS = 0
BEGIN
    DECLARE @wfId UNIQUEIDENTIFIER = NEWID();
    DECLARE @stepId UNIQUEIDENTIFIER = NEWID();
    INSERT INTO dbo.Workflows (Id, SyncProjectId, Name, Description, Ordinal, Enabled, CreatedAt, ModifiedAt)
        VALUES (@wfId, @projId, N'Default', N'Backfilled by V17 migration.', 0, 1, SYSUTCDATETIME(), SYSUTCDATETIME());
    INSERT INTO dbo.WorkflowSteps (Id, WorkflowId, Name, StepType, Ordinal, Enabled, Configuration, CreatedAt, ModifiedAt)
        VALUES (@stepId, @wfId, N'Default', N'Mapping', 0, 1, NULL, SYSUTCDATETIME(), SYSUTCDATETIME());
    EXEC sp_executesql N'UPDATE dbo.AttributeMappings SET WorkflowStepId = @s WHERE SyncProjectId = @p AND WorkflowStepId IS NULL', N'@s uniqueidentifier, @p uniqueidentifier', @stepId, @projId;
    EXEC sp_executesql N'UPDATE dbo.SyncProjectScopes SET WorkflowStepId = @s WHERE SyncProjectId = @p AND WorkflowStepId IS NULL', N'@s uniqueidentifier, @p uniqueidentifier', @stepId, @projId;
    FETCH NEXT FROM proj_cur INTO @projId;
END;
CLOSE proj_cur;
DEALLOCATE proj_cur;
"
            });

            // Migration 18: External identity providers (optional SSO). Mirrors
            // IdentityCenter's IdentityProviders table shape so the admin CRUD + the
            // dynamic startup registration line up with the IC pattern. SSO is OPTIONAL:
            // an empty table means the portal keeps using local username/password only.
            //
            //   - Name doubles as the OIDC auth-scheme name (unique).
            //   - Type is 'OIDC' | 'AzureAD' | 'OAuth'.
            //   - Configuration is a JSON blob; the ClientSecret field inside it is
            //     encrypted at rest by ISecretProtector (ASP.NET Core Data Protection)
            //     before it is ever written here. SQL never sees plaintext secrets.
            migrations.Add(new SchemaMigration
            {
                Version = 18,
                Name = "IdentityProviders (optional SSO)",
                Description = "Adds the IdentityProviders table backing optional external-IdP (OIDC/AzureAD) portal sign-in. ClientSecret in Configuration JSON is encrypted at rest.",
                SqlScript = @"
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'IdentityProviders')
BEGIN
    CREATE TABLE [dbo].[IdentityProviders] (
        [Id]            UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(),
        [Name]          NVARCHAR(128)    NOT NULL,
        [Type]          NVARCHAR(40)     NOT NULL CONSTRAINT [DF_IdentityProviders_Type] DEFAULT 'OIDC',
        [IsEnabled]     BIT              NOT NULL CONSTRAINT [DF_IdentityProviders_IsEnabled] DEFAULT 0,
        [IsPrimary]     BIT              NOT NULL CONSTRAINT [DF_IdentityProviders_IsPrimary] DEFAULT 0,
        [Configuration] NVARCHAR(MAX)    NOT NULL CONSTRAINT [DF_IdentityProviders_Configuration] DEFAULT '{}',
        [Metadata]      NVARCHAR(MAX)    NULL,
        [CreatedAt]     DATETIME2        NOT NULL CONSTRAINT [DF_IdentityProviders_CreatedAt] DEFAULT SYSUTCDATETIME(),
        [CreatedBy]     NVARCHAR(256)    NULL,
        [ModifiedAt]    DATETIME2        NOT NULL CONSTRAINT [DF_IdentityProviders_ModifiedAt] DEFAULT SYSUTCDATETIME(),
        [ModifiedBy]    NVARCHAR(256)    NULL,
        CONSTRAINT [PK_IdentityProviders] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [UQ_IdentityProviders_Name] UNIQUE ([Name])
    );
    CREATE INDEX [IX_IdentityProviders_IsEnabled] ON [IdentityProviders]([IsEnabled]) WHERE [IsEnabled] = 1;
END;
"
            });

            // Migration 20: Phase 5 perf — sink-side skip-unchanged. NO Objects lake.
            // SinkRecordHashes stores only a per-(project, sink, externalId) SHA-256
            // fingerprint of the last successfully written sink payload, so an
            // incremental run can avoid re-pushing records that map to a byte-identical
            // payload. Project/sink-scoped only — not a central object store. The
            // SkipUnchanged flag on SyncProjects opts a project into this behaviour
            // (off by default so connectors that can't support it safely just upsert).
            //
            // SET QUOTED_IDENTIFIER ON is the first statement so CREATE UNIQUE INDEX
            // succeeds inside the migration's single-batch transaction.
            migrations.Add(new SchemaMigration
            {
                Version = 20,
                Name = "Phase 5 perf: sink record hashes + skip-unchanged",
                Description = "Adds SinkRecordHashes (per project+sink+externalId content hash) and SyncProjects.SkipUnchanged opt-in flag for sink-side skip-unchanged.",
                SqlScript = @"
SET QUOTED_IDENTIFIER ON;

IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SinkRecordHashes')
BEGIN
    CREATE TABLE [dbo].[SinkRecordHashes] (
        [Id]            UNIQUEIDENTIFIER NOT NULL CONSTRAINT [DF_SinkRecordHashes_Id] DEFAULT NEWID(),
        [SyncProjectId] UNIQUEIDENTIFIER NOT NULL,
        [SinkTenantId]  UNIQUEIDENTIFIER NOT NULL,
        [ExternalId]    NVARCHAR(400)    NOT NULL,
        [ContentHash]   CHAR(44)         NOT NULL,
        [UpdatedAt]     DATETIME2        NOT NULL CONSTRAINT [DF_SinkRecordHashes_UpdatedAt] DEFAULT SYSUTCDATETIME(),
        CONSTRAINT [PK_SinkRecordHashes] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [FK_SinkRecordHashes_SyncProjects] FOREIGN KEY ([SyncProjectId]) REFERENCES [SyncProjects]([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_SinkRecordHashes_Scope' AND object_id = OBJECT_ID('dbo.SinkRecordHashes'))
BEGIN
    CREATE UNIQUE INDEX [UX_SinkRecordHashes_Scope]
        ON [dbo].[SinkRecordHashes]([SyncProjectId], [SinkTenantId], [ExternalId]);
END;

IF COL_LENGTH('dbo.SyncProjects','SkipUnchanged') IS NULL
BEGIN
    ALTER TABLE [dbo].[SyncProjects]
        ADD [SkipUnchanged] BIT NOT NULL CONSTRAINT [DF_SyncProjects_SkipUnchanged] DEFAULT 0;
END;
"
            });

            // Migration 21: IC-parity multi-select scope (workflow → step → scope).
            // Ports IdentityCenter's 4-state OU-tree scope model onto Conduit's
            // SyncProjectScopes. Two changes:
            //
            //   (a) Two new JSON columns — IncludedBaseDNs + ExcludedBaseDNs —
            //       mirroring IC's SyncStep.SearchBases / ExcludedSearchBases.
            //       Each is a JSON array of container DNs. Included DNs each become
            //       a Subtree LDAP base; Excluded DNs prune any object at/under them.
            //       The 4-state (Included / Inherited / Blocked / NotSelected) is
            //       derived from these two sets exactly as IC does — Inherited is a
            //       computed UI state (ancestor is Included), never stored. The
            //       legacy single BaseDN is retained as the first-included fallback.
            //
            //   (b) DROP the project-only unique constraint
            //       UQ_SyncProjectScopes_SyncProjectId. Phase 7 (V17) re-pointed
            //       scopes at WorkflowSteps but left this UNIQUE(SyncProjectId) in
            //       place, which silently caps a project at ONE scope row total —
            //       fatal for multiple per-step scopes. Replace it with two filtered
            //       unique indexes: at most one project-level row (WorkflowStepId
            //       NULL) and at most one row per WorkflowStep. This preserves the
            //       "one scope per step / one per project" invariant the repos rely
            //       on (their MERGE keys are WorkflowStepId, and SyncProjectId+NULL)
            //       while finally allowing many scope rows under one project.
            //
            // Fully idempotent: column adds guarded by COL_LENGTH, constraint drop
            // guarded by sys.key_constraints, index creates guarded by sys.indexes.
            migrations.Add(new SchemaMigration
            {
                Version = 21,
                Name = "IC-parity multi-select scope (included/blocked DN sets)",
                Description = "Adds SyncProjectScopes.IncludedBaseDNs + ExcludedBaseDNs (JSON DN arrays, IC SearchBases/ExcludedSearchBases parity); drops the project-only UQ_SyncProjectScopes_SyncProjectId and replaces it with filtered unique indexes per project-level row and per workflow step, enabling multiple scope rows per project.",
                SqlScript = @"
-- (a) New multi-select scope columns (JSON arrays of container DNs).
IF COL_LENGTH('dbo.SyncProjectScopes','IncludedBaseDNs') IS NULL
BEGIN
    ALTER TABLE [dbo].[SyncProjectScopes] ADD [IncludedBaseDNs] NVARCHAR(MAX) NULL;
END;

IF COL_LENGTH('dbo.SyncProjectScopes','ExcludedBaseDNs') IS NULL
BEGIN
    ALTER TABLE [dbo].[SyncProjectScopes] ADD [ExcludedBaseDNs] NVARCHAR(MAX) NULL;
END;

-- (b) Drop the project-only unique constraint that caps a project at one scope row.
IF EXISTS (SELECT 1 FROM sys.key_constraints
            WHERE name = 'UQ_SyncProjectScopes_SyncProjectId'
              AND parent_object_id = OBJECT_ID('dbo.SyncProjectScopes'))
BEGIN
    ALTER TABLE [dbo].[SyncProjectScopes] DROP CONSTRAINT [UQ_SyncProjectScopes_SyncProjectId];
END;

-- Replace with filtered uniques: at most one project-level row (WorkflowStepId NULL)
-- and at most one row per WorkflowStep. Many scope rows may now live under one project.
IF NOT EXISTS (SELECT 1 FROM sys.indexes
                WHERE name = 'UX_SyncProjectScopes_ProjectLevel'
                  AND object_id = OBJECT_ID('dbo.SyncProjectScopes'))
BEGIN
    CREATE UNIQUE INDEX [UX_SyncProjectScopes_ProjectLevel]
        ON [dbo].[SyncProjectScopes]([SyncProjectId])
        WHERE [WorkflowStepId] IS NULL;
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
                WHERE name = 'UX_SyncProjectScopes_Step'
                  AND object_id = OBJECT_ID('dbo.SyncProjectScopes'))
BEGIN
    CREATE UNIQUE INDEX [UX_SyncProjectScopes_Step]
        ON [dbo].[SyncProjectScopes]([WorkflowStepId])
        WHERE [WorkflowStepId] IS NOT NULL;
END;
"
            });

            // Migration 22: Per-endpoint IdentityCenter table selection. Moves the
            // IC table choice (Objects | Identities) OFF the connection credential and
            // ONTO the Sync Project's two endpoints, so ONE IdentityCenter connection
            // can be source=Identities AND sink=Objects in a single project
            // (IC/Identities → IC/Objects). The columns are only meaningful when that
            // endpoint's connector is IdentityCenter; null/ignored for every other
            // connector. Back-compat: NULL is read as "Objects" by the connector, so
            // pre-existing AD→IC/Objects projects keep working unchanged.
            //
            // Additive + idempotent: both column adds are guarded by COL_LENGTH.
            migrations.Add(new SchemaMigration
            {
                Version = 22,
                Name = "SyncProjects per-endpoint IC table (SourceTable/SinkTable)",
                Description = "Adds SyncProjects.SourceTable + SinkTable (nullable 'Objects'|'Identities'); relocates the IdentityCenter table choice from the connection credential to the project's source/sink endpoints. NULL = Objects (back-compat).",
                SqlScript = @"
IF COL_LENGTH('dbo.SyncProjects','SourceTable') IS NULL
BEGIN
    ALTER TABLE [dbo].[SyncProjects] ADD [SourceTable] NVARCHAR(20) NULL;
END;

IF COL_LENGTH('dbo.SyncProjects','SinkTable') IS NULL
BEGIN
    ALTER TABLE [dbo].[SyncProjects] ADD [SinkTable] NVARCHAR(20) NULL;
END;
"
            });

            // Migration 23: Per-STEP object class. The redesign collapses the old
            // one-project-per-object-class shape into ONE project whose Workflow holds
            // N Mapping steps — one per object class. The object class therefore moves
            // OFF the project and ONTO each step: a single AD→IC project can sync user,
            // group, computer, contact as four steps, each a complete per-class read.
            //
            //   (a) Add WorkflowSteps.ObjectClass NVARCHAR(50) NULL. The orchestrator
            //       resolves step.ObjectClass ?? project.ObjectClass at read time, so a
            //       NULL step transparently falls back to its project's class.
            //
            //   (b) Backfill every EXISTING step's ObjectClass from its parent project's
            //       SyncProjects.ObjectClass (joined via Workflows). This keeps every
            //       pre-existing per-class project runnable AFTER the orchestrator change
            //       — each legacy step now carries its own (project-derived) class, so it
            //       reads the right object class with no project fallback needed.
            //
            // SyncProjects.ObjectClass is INTENTIONALLY left in place (NOT dropped, NOT
            // made nullable) as the back-compat fallback. No grouping/merge migration is
            // performed: legacy one-class projects stay as they are; the operator re-runs
            // Auto-Generate for the new one-project shape and deletes the old ones by hand.
            //
            // Additive + idempotent: the column add is guarded by COL_LENGTH; the backfill
            // only touches steps whose ObjectClass is still NULL, so re-running is a no-op.
            migrations.Add(new SchemaMigration
            {
                Version = 23,
                Name = "WorkflowSteps per-step ObjectClass (one project, N per-class steps)",
                Description = "Adds WorkflowSteps.ObjectClass (nullable); backfills each existing step's class from its parent SyncProjects.ObjectClass via Workflows. SyncProjects.ObjectClass retained as back-compat fallback. No grouping/merge of existing projects.",
                SqlScript = @"
-- (a) New per-step object class. NULL falls back to the project's class at read time.
IF COL_LENGTH('dbo.WorkflowSteps','ObjectClass') IS NULL
BEGIN
    ALTER TABLE [dbo].[WorkflowSteps] ADD [ObjectClass] NVARCHAR(50) NULL;
END;
"
            });

            // (b) Backfill existing steps' ObjectClass from their parent project's class.
            // Split into its own migration so the ALTER above is committed before this
            // statement references the new column (same-batch DDL+DML on a just-added
            // column fails to compile in SQL Server). Only fills steps still NULL, so
            // it is idempotent and never clobbers an explicitly-set step class.
            migrations.Add(new SchemaMigration
            {
                Version = 24,
                Name = "Backfill WorkflowSteps.ObjectClass from parent project",
                Description = "Sets each existing step's ObjectClass to its parent SyncProjects.ObjectClass (joined via Workflows) where the step's ObjectClass is still NULL. Idempotent.",
                SqlScript = @"
IF COL_LENGTH('dbo.WorkflowSteps','ObjectClass') IS NOT NULL
BEGIN
    UPDATE st
       SET st.[ObjectClass] = p.[ObjectClass]
      FROM [dbo].[WorkflowSteps] st
      INNER JOIN [dbo].[Workflows]    w ON w.[Id] = st.[WorkflowId]
      INNER JOIN [dbo].[SyncProjects] p ON p.[Id] = w.[SyncProjectId]
     WHERE st.[ObjectClass] IS NULL
       AND p.[ObjectClass] IS NOT NULL;
END;
"
            });

            // Migration 25: Per-STEP incremental cursor. The redesign (V23/V24) gave
            // a single SyncProject ONE workflow with N Mapping steps — one complete
            // per-class read each (user, group, computer, contact…). The incremental
            // cursor, however, was still recovered/persisted at the PROJECT level: the
            // orchestrator read SyncRuns.[Cursor] from the last successful RUN and the
            // last step's resolved cursor clobbered every prior step's. With incremental
            // enabled on a multi-step project, the group step's high-water mark would
            // overwrite the user step's (and vice-versa), silently skipping changes.
            //
            // Fix: store the cursor on the STEP. Add WorkflowSteps.IncrementalCursor
            // (the opaque token — e.g. AD highestCommittedUSN / uSNChanged high-water
            // mark for THAT class) + CursorUpdatedAt (when it last advanced). The
            // orchestrator now loads the cursor for THIS WorkflowStepId before its pump
            // and saves the advanced cursor back keyed to the SAME step — each per-class
            // step reads + advances ONLY its own cursor.
            //
            // No backfill. The only pre-existing cursor is SyncRuns.[Cursor] on the last
            // successful run — a SINGLE value that is whichever step happened to run last
            // (the clobbered value). Seeding that onto every step would corrupt every
            // other class's high-water mark, so existing steps stay NULL. A NULL step
            // cursor = full enumeration next run, which is SAFE (and matches today's
            // default: incremental is OFF, AD runs full enumeration). SyncRuns.[Cursor]
            // is INTENTIONALLY left in place as the back-compat run-history record (NOT
            // dropped) — it is no longer the load/save authority for incremental.
            //
            // Additive + idempotent: both column adds are guarded by COL_LENGTH, so
            // re-running is a no-op. No statement here references the just-added column,
            // so no DDL+DML same-batch split (unlike V23→V24) is required.
            migrations.Add(new SchemaMigration
            {
                Version = 25,
                Name = "WorkflowSteps per-step incremental cursor (IncrementalCursor/CursorUpdatedAt)",
                Description = "Adds WorkflowSteps.IncrementalCursor (nullable opaque token) + CursorUpdatedAt (nullable UTC). Moves incremental-cursor load/save from the project-level SyncRuns.[Cursor] (one value, clobbered by the last step) to the STEP, so N per-class steps no longer share/clobber one high-water mark. No backfill (existing steps stay NULL = full enumeration next run, SAFE). SyncRuns.[Cursor] retained as back-compat run-history.",
                SqlScript = @"
IF COL_LENGTH('dbo.WorkflowSteps','IncrementalCursor') IS NULL
BEGIN
    ALTER TABLE [dbo].[WorkflowSteps] ADD [IncrementalCursor] NVARCHAR(MAX) NULL;
END;

IF COL_LENGTH('dbo.WorkflowSteps','CursorUpdatedAt') IS NULL
BEGIN
    ALTER TABLE [dbo].[WorkflowSteps] ADD [CursorUpdatedAt] DATETIME2 NULL;
END;
"
            });

            // Migration 26: per-CLASS sink record hashes. The V23 redesign made ONE
            // project pump N per-class Mapping steps (user, group, …), but
            // SinkRecordHashes stayed keyed (SyncProjectId, SinkTenantId, ExternalId)
            // — ONE registry per project+sink shared by every class. The orchestrator
            // diffs "prior ids" against the ids SEEN BY THE CURRENT STEP, so on a
            // two-class project the user step diffed the WHOLE project registry
            // against user-only ids and tombstoned every group record (and the group
            // step the users). Fix: scope the registry rows by ObjectClass.
            //
            //   (a) Add SinkRecordHashes.ObjectClass NVARCHAR(50) NULL. NULL = legacy
            //       row written before this migration; the repository matches legacy
            //       rows for ANY class and rewrites them with the real class on the
            //       next upsert, so they converge without a destructive reset.
            //   (b) Rebuild the unique index to include ObjectClass:
            //       (SyncProjectId, SinkTenantId, ObjectClass, ExternalId). Existing
            //       rows are unique on the old 3-column key, so widening the key
            //       cannot collide. Drop+create both guarded by sys.indexes.
            //
            // The GO split keeps the CREATE INDEX (which references the just-added
            // column) in its own batch — same-batch DDL referencing a just-added
            // column fails to bind in SQL Server. The V27 BACKFILL (DML) stays a
            // separate migration entirely, per the V23/V24 pattern.
            migrations.Add(new SchemaMigration
            {
                Version = 26,
                Name = "SinkRecordHashes per-class scope (ObjectClass column + 4-part unique index)",
                Description = "Adds SinkRecordHashes.ObjectClass (nullable; NULL = legacy any-class row) and rebuilds UX_SinkRecordHashes_Scope to (SyncProjectId, SinkTenantId, ObjectClass, ExternalId) so each per-class Mapping step diffs/tombstones ONLY its own class. Backfill is V27.",
                SqlScript = @"
SET QUOTED_IDENTIFIER ON;

IF COL_LENGTH('dbo.SinkRecordHashes','ObjectClass') IS NULL
BEGIN
    ALTER TABLE [dbo].[SinkRecordHashes] ADD [ObjectClass] NVARCHAR(50) NULL;
END;
GO
SET QUOTED_IDENTIFIER ON;

IF EXISTS (SELECT 1 FROM sys.indexes
            WHERE name = 'UX_SinkRecordHashes_Scope'
              AND object_id = OBJECT_ID('dbo.SinkRecordHashes'))
   AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic
                   JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                  WHERE ic.object_id = OBJECT_ID('dbo.SinkRecordHashes')
                    AND ic.index_id = (SELECT index_id FROM sys.indexes
                                        WHERE name = 'UX_SinkRecordHashes_Scope'
                                          AND object_id = OBJECT_ID('dbo.SinkRecordHashes'))
                    AND c.name = 'ObjectClass')
BEGIN
    DROP INDEX [UX_SinkRecordHashes_Scope] ON [dbo].[SinkRecordHashes];
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes
                WHERE name = 'UX_SinkRecordHashes_Scope'
                  AND object_id = OBJECT_ID('dbo.SinkRecordHashes'))
BEGIN
    CREATE UNIQUE INDEX [UX_SinkRecordHashes_Scope]
        ON [dbo].[SinkRecordHashes]([SyncProjectId], [SinkTenantId], [ObjectClass], [ExternalId]);
END;
"
            });

            // Migration 27: backfill V26's SinkRecordHashes.ObjectClass from the
            // owning project's class (lowercased — object classes are lowercase
            // native names everywhere else). Separate migration so the V26 ALTER is
            // committed before DML references the new column (V23/V24 pattern).
            // Only touches rows still NULL → idempotent; rows whose project has no
            // class stay NULL and keep legacy any-class matching until rewritten.
            migrations.Add(new SchemaMigration
            {
                Version = 27,
                Name = "Backfill SinkRecordHashes.ObjectClass from parent project",
                Description = "Sets each existing SinkRecordHashes row's ObjectClass to LOWER(SyncProjects.ObjectClass) where still NULL. Idempotent.",
                SqlScript = @"
IF COL_LENGTH('dbo.SinkRecordHashes','ObjectClass') IS NOT NULL
BEGIN
    UPDATE h
       SET h.[ObjectClass] = LOWER(p.[ObjectClass])
      FROM [dbo].[SinkRecordHashes] h
      INNER JOIN [dbo].[SyncProjects] p ON p.[Id] = h.[SyncProjectId]
     WHERE h.[ObjectClass] IS NULL
       AND p.[ObjectClass] IS NOT NULL
       AND LTRIM(RTRIM(p.[ObjectClass])) <> '';
END;
"
            });

            // Migration 28: SinkConnectionCredentialMap — bridges an IdentityCenter
            // source-connection name (the sanitized DirectoryConnections.Name IC stores)
            // to the Conduit source Tenant whose credential backs form-driven write-back.
            // The orchestrator self-populates this whenever a sync runs to an IC sink;
            // the agent-write executors resolve it (name → ConduitTenantId → credential).
            // UNIQUE(SourceConnectionName) is REQUIRED: one source name must resolve to
            // exactly one tenant — a collision is loud, never a silent mis-resolve.
            migrations.Add(new SchemaMigration
            {
                Version = 28,
                Name = "SinkConnectionCredentialMap",
                Description = "Maps an IC source-connection name to the Conduit source Tenant whose credential backs write-back. Populated by the orchestrator on every sync to an IC sink; resolved by the AD/SQL agent-write executors.",
                SqlScript = @"
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SinkConnectionCredentialMap')
BEGIN
    CREATE TABLE [dbo].[SinkConnectionCredentialMap] (
        [Id]                   UNIQUEIDENTIFIER NOT NULL CONSTRAINT [DF_SinkConnCredMap_Id] DEFAULT NEWID(),
        [SourceConnectionName] NVARCHAR(100)    NOT NULL,
        [ConduitTenantId]      UNIQUEIDENTIFIER NOT NULL,
        [CreatedAt]            DATETIME2        NOT NULL CONSTRAINT [DF_SinkConnCredMap_CreatedAt] DEFAULT SYSUTCDATETIME(),
        [LastModified]         DATETIME2        NOT NULL CONSTRAINT [DF_SinkConnCredMap_LastModified] DEFAULT SYSUTCDATETIME(),
        CONSTRAINT [PK_SinkConnectionCredentialMap] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [UQ_SinkConnCredMap_Name] UNIQUE ([SourceConnectionName])
    );
END;
"
            });

            // Migration 29: CredentialKeyring — stores the single active AES credential key
            // in the shared Conduit DB so every server connecting to that DB auto-decrypts
            // stored credentials with ZERO per-box setup (turnkey).
            //
            // ACCEPTED RISK (per Jacob's decision — option b): Key material is intentionally
            // co-located with ciphertext in the same DB (turnkey, zero per-box setup) —
            // accepted tradeoff. This table must never be exposed by any controller/export/
            // admin endpoint, and KeyMaterial must never be logged.
            //
            // This migration creates the EMPTY table ONLY. It never inserts key material —
            // the real key is seeded operationally on the deployment DB later. Never hardcode
            // key bytes here.
            migrations.Add(new SchemaMigration
            {
                Version = 29,
                Name = "CredentialKeyring",
                Description = "Stores the single active AES credential key in the shared Conduit DB for turnkey, zero-per-box auto-decrypt. ACCEPTED RISK: key material is intentionally co-located with ciphertext in the same DB (accepted tradeoff per Jacob's decision). Must never be exposed by any controller/export/admin endpoint, and KeyMaterial must never be logged. This migration creates the EMPTY table only and never inserts key material.",
                SqlScript = @"
-- ACCEPTED RISK: Key material is intentionally co-located with ciphertext in the same DB
-- (turnkey, zero per-box setup) — accepted tradeoff per Jacob's decision. This table must
-- never be exposed by any controller/export/admin endpoint, and KeyMaterial must never be
-- logged. This script creates the EMPTY table only; it never inserts key material.
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'CredentialKeyring')
BEGIN
    CREATE TABLE [dbo].[CredentialKeyring] (
        [KeyId]       INT IDENTITY(1,1) NOT NULL,
        [KeyMaterial] NVARCHAR(64)      NOT NULL,  -- base64 of 32 raw bytes
        [CreatedAt]   DATETIME2         NOT NULL CONSTRAINT [DF_CredentialKeyring_CreatedAt] DEFAULT SYSUTCDATETIME(),
        [IsActive]    BIT               NOT NULL CONSTRAINT [DF_CredentialKeyring_IsActive] DEFAULT 1,
        CONSTRAINT [PK_CredentialKeyring] PRIMARY KEY CLUSTERED ([KeyId])
    );
END;
"
            });

            // Migration 30: IC-connection license gate — validated-link entitlement.
            // An IdentityCenter connection is "licensed" iff Conduit has a SUCCESSFUL
            // AUTHENTICATED HANDSHAKE to a real IC instance for it (the IC connection's
            // Test IS the proof). We record that durably on the Tenant row so it
            // survives restarts:
            //   IcEntitlementValidatedAt — UTC of the validating handshake (NULL = not
            //     validated; an unvalidated IC connection can't be USED for runs).
            //   IcEntitlementBaseUrl     — the IC base URL the handshake reached (audit).
            //
            // GRANDFATHER: every PRE-EXISTING IdentityCenter tenant is stamped validated
            // NOW (SYSUTCDATETIME), so flipping enforcement NEVER breaks the current live
            // install or the parity demo (e.g. "IdentityCenter (Phase 2.2)"). New IC
            // connections created AFTER this migration start unvalidated and must pass a
            // handshake. Additive + idempotent.
            migrations.Add(new SchemaMigration
            {
                Version = 30,
                Name = "IC connection entitlement (validated link)",
                Description = "Adds Tenants.IcEntitlementValidatedAt + IcEntitlementBaseUrl for the IdentityCenter-connection license gate (validated authenticated handshake). Grandfathers every pre-existing IdentityCenter tenant as validated so enabling enforcement never breaks the current live install / parity demo.",
                SqlScript = @"
IF COL_LENGTH('dbo.Tenants','IcEntitlementValidatedAt') IS NULL
BEGIN
    ALTER TABLE [dbo].[Tenants] ADD [IcEntitlementValidatedAt] DATETIME2 NULL;
END;
IF COL_LENGTH('dbo.Tenants','IcEntitlementBaseUrl') IS NULL
BEGIN
    ALTER TABLE [dbo].[Tenants] ADD [IcEntitlementBaseUrl] NVARCHAR(500) NULL;
END;
GO
-- Grandfather pre-existing IdentityCenter connections: mark them validated so
-- enabling enforcement does not break a live install / the parity demo. Only
-- touches rows that are IC-typed AND not already validated; never overwrites a
-- real handshake timestamp, and never validates a non-IC system type.
UPDATE [dbo].[Tenants]
   SET [IcEntitlementValidatedAt] = SYSUTCDATETIME()
 WHERE [SystemType] = 'IdentityCenter'
   AND [IcEntitlementValidatedAt] IS NULL;
"
            });

            // Migration 31: per-connection inbound TARGET TABLE. The V22 SourceTable/
            // SinkTable on SyncProjects governs the SYNC path (one IC connection can be
            // source=Identities AND sink=Objects in one project) and is UNTOUCHED here.
            //
            // The INBOUND PROXY path (SCIM/REST POST → a connection's sink) has no
            // project to carry that per-side choice, so the table the proxy writes to is
            // a CONNECTION-level setting: Tenants.TargetTable ('Objects'|'Identities').
            // The proxy stamps IdentityCenterTableContext.Sink from this value before
            // calling the sink. NULL = Objects (back-compat). The wizard REQUIRES the
            // choice for IdentityCenter-typed connections; other types ignore it.
            migrations.Add(new SchemaMigration
            {
                Version = 31,
                Name = "Tenants per-connection inbound TargetTable (Objects|Identities)",
                Description = "Adds Tenants.TargetTable (nullable 'Objects'|'Identities'). Consumed ONLY on the inbound REST/SCIM proxy path to stamp IdentityCenterTableContext before the IC sink write. SyncProjects.SourceTable/SinkTable (V22) is unchanged and still governs the sync path. NULL = Objects (back-compat).",
                SqlScript = @"
IF COL_LENGTH('dbo.Tenants','TargetTable') IS NULL
BEGIN
    ALTER TABLE [dbo].[Tenants] ADD [TargetTable] NVARCHAR(20) NULL;
END;
"
            });

            migrations.Add(new SchemaMigration
            {
                Version = 32,
                Name = "Widen Tenants.SystemType to NVARCHAR(64)",
                Description = "The CertificationCenterSaaS connector's SystemType ('CertificationCenterSaaS', 23 chars) overflowed the original NVARCHAR(20) SystemType column, so creating that connection failed with a String-or-binary-data-would-be-truncated error. Widen to NVARCHAR(64) to fit current and future connector type names. Idempotent — only alters if currently narrower than 64 chars.",
                SqlScript = @"
IF EXISTS (
    SELECT 1 FROM sys.columns
    WHERE object_id = OBJECT_ID('dbo.Tenants') AND name = 'SystemType'
      AND max_length >= 0 AND max_length < 128  -- NVARCHAR max_length is bytes; 64 chars = 128 bytes
)
BEGIN
    ALTER TABLE [dbo].[Tenants] ALTER COLUMN [SystemType] NVARCHAR(64) NOT NULL;
END;
"
            });

            // Migration 33: per-connection permitted AD CREATION base DNs — the persistence side of the
            // deny-all containment control (design §8). Customer-owned, on the AGENT host. One row per
            // permitted base DN, keyed by the IC source-connection name. BaseDn is too long for a UNIQUE
            // index key (900-byte limit), so duplicates are prevented in the repository, not by a constraint.
            migrations.Add(new SchemaMigration
            {
                Version = 33,
                Name = "ProvisioningCreationBaseDns (creation containment allow-list)",
                Description = "Per-connection permitted AD creation base DNs — the persistence side of the deny-all containment control. Customer-owned on the agent host; authored via the Conduit settings UI, never pushed from IdentityCenter. Empty for a connection = deny-all for that connection.",
                SqlScript = @"
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'ProvisioningCreationBaseDns')
BEGIN
    CREATE TABLE [dbo].[ProvisioningCreationBaseDns] (
        [Id]                   UNIQUEIDENTIFIER NOT NULL CONSTRAINT [DF_ProvBaseDns_Id] DEFAULT NEWID(),
        [SourceConnectionName] NVARCHAR(100)    NOT NULL,
        [BaseDn]               NVARCHAR(1024)   NOT NULL,
        [CreatedAt]            DATETIME2        NOT NULL CONSTRAINT [DF_ProvBaseDns_CreatedAt] DEFAULT SYSUTCDATETIME(),
        [CreatedBy]            NVARCHAR(256)    NULL,
        CONSTRAINT [PK_ProvisioningCreationBaseDns] PRIMARY KEY CLUSTERED ([Id])
    );
    CREATE INDEX [IX_ProvBaseDns_Name] ON [dbo].[ProvisioningCreationBaseDns] ([SourceConnectionName]);
END;
"
            });

            // Migration 34: SqlSpnSnapshot — the SPN watcher's memory. Holds the last-seen set of
            // SQL Server hosts (by MSSQLSvc SPN) per AD connection so a fresh sweep can tell a
            // genuinely NEW instance from one already known, across restarts. State only — no
            // discovery/object data. A new SPN not in this table = an instance that just spun up.
            migrations.Add(new SchemaMigration
            {
                Version = 34,
                Name = "SqlSpnSnapshot (SPN watcher state)",
                Description = "Per-AD-connection remembered set of SQL SPN hosts. Lets the near-real-time SPN watcher diff sweeps to detect newly-registered SQL instances (spin-up) and retirements without re-interrogating every server. State only.",
                SqlScript = @"
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SqlSpnSnapshot')
BEGIN
    CREATE TABLE [dbo].[SqlSpnSnapshot] (
        [Id]             UNIQUEIDENTIFIER NOT NULL CONSTRAINT [DF_SqlSpnSnapshot_Id] DEFAULT NEWID(),
        [AdConnectionId] UNIQUEIDENTIFIER NOT NULL,
        [HostKey]        NVARCHAR(512)    NOT NULL,
        [Spn]            NVARCHAR(1024)   NULL,
        [FirstSeenAt]    DATETIME2        NOT NULL CONSTRAINT [DF_SqlSpnSnapshot_FirstSeenAt] DEFAULT SYSUTCDATETIME(),
        [LastSeenAt]     DATETIME2        NOT NULL CONSTRAINT [DF_SqlSpnSnapshot_LastSeenAt] DEFAULT SYSUTCDATETIME(),
        CONSTRAINT [PK_SqlSpnSnapshot] PRIMARY KEY CLUSTERED ([Id]),
        CONSTRAINT [UQ_SqlSpnSnapshot_Conn_Host] UNIQUE ([AdConnectionId], [HostKey])
    );
END;
"
            });

            // Migration 35: separate source read scope from sink write placement.
            // Earlier builds reused SyncProjectScopes.BaseDN for both concepts. Preserve
            // existing AD-destination behavior by backfilling once, then let BaseDN mean
            // only "where the source read starts" going forward.
            migrations.Add(new SchemaMigration
            {
                Version = 35,
                Name = "Explicit sync-project target container",
                Description = "Adds SyncProjects.TargetContainer for hierarchical sinks and backfills existing Active Directory sink projects from their legacy source BaseDN.",
                SqlScript = @"
IF COL_LENGTH('dbo.SyncProjects','TargetContainer') IS NULL
BEGIN
    ALTER TABLE [dbo].[SyncProjects] ADD [TargetContainer] NVARCHAR(1024) NULL;
END;

GO

UPDATE p
   SET p.TargetContainer = s.BaseDN
  FROM [dbo].[SyncProjects] p
  INNER JOIN [dbo].[Tenants] t ON t.Id = p.SinkTenantId
  INNER JOIN [dbo].[SyncProjectScopes] s ON s.SyncProjectId = p.Id AND s.WorkflowStepId IS NULL
 WHERE t.SystemType = 'ActiveDirectory'
   AND p.TargetContainer IS NULL
   AND s.BaseDN IS NOT NULL;
"
            });

            // Migration 36 (SYNC-SERVICE-05): bind a local project to the IdentityCenter sync project
            // whose execution is pinned to this Conduit. One IC project binds to at most one local
            // project (filtered unique index); the binding is written only by
            // SyncProjectRepository.SetIdentityCenterBindingAsync. No Conduit UI yet.
            migrations.Add(new SchemaMigration
            {
                Version = 36,
                Name = "IdentityCenter project binding",
                Description = "Adds SyncProjects.IdentityCenterProjectId (nullable) plus a filtered unique index so an IdentityCenter sync project executes through at most one local project.",
                SqlScript = @"
IF COL_LENGTH('dbo.SyncProjects','IdentityCenterProjectId') IS NULL
BEGIN
    ALTER TABLE [dbo].[SyncProjects] ADD [IdentityCenterProjectId] UNIQUEIDENTIFIER NULL;
END;

GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_SyncProjects_IdentityCenterProjectId' AND object_id = OBJECT_ID('dbo.SyncProjects'))
BEGIN
    CREATE UNIQUE NONCLUSTERED INDEX [UX_SyncProjects_IdentityCenterProjectId]
        ON [dbo].[SyncProjects]([IdentityCenterProjectId])
        WHERE [IdentityCenterProjectId] IS NOT NULL;
END;
"
            });

            // Migration 37 (ZERO-TOUCH-01): a project the IdentityCenter mirror created carries the fingerprint of the
            // definition it was built from, so the next claim can tell "unchanged" from "rebuild" with one comparison.
            // NULL marks a project bound by hand, which the mirror never rewrites.
            migrations.Add(new SchemaMigration
            {
                Version = 37,
                Name = "IdentityCenter definition fingerprint",
                Description = "Adds SyncProjects.IdentityCenterDefinitionFingerprint (nullable, 64) for projects mirrored from an IdentityCenter definition.",
                SqlScript = @"
IF COL_LENGTH('dbo.SyncProjects','IdentityCenterDefinitionFingerprint') IS NULL
BEGIN
    ALTER TABLE [dbo].[SyncProjects] ADD [IdentityCenterDefinitionFingerprint] NVARCHAR(64) NULL;
END;
"
            });

            // Migration 38 (UC017-F47): delete detection across the containers of one split read. A container read is
            // a slice of the scope, so no single partition may tombstone; the group of one plan (IdentityCenter's
            // ParentJobId) is. Each partition records the ids it read per step and how it ended; the last one to finish
            // claims the group's finalization row (primary key = exactly once) and diffs against the step's baseline,
            // the ids of the last complete group of the same plan. Written only by PartitionGroupRepository.
            migrations.Add(new SchemaMigration
            {
                Version = 38,
                Name = "Partition group delete detection",
                Description = "Adds PartitionSeenIds, PartitionRunResults, PartitionGroupFinalizations and PartitionStepBaselines so the containers of one split read are delete-detected together, once, against the last complete read of the same plan.",
                SqlScript = @"
IF OBJECT_ID('dbo.PartitionSeenIds','U') IS NULL
BEGIN
    CREATE TABLE [dbo].[PartitionSeenIds] (
        [ProjectId]  UNIQUEIDENTIFIER NOT NULL,
        [GroupId]    UNIQUEIDENTIFIER NOT NULL,
        [StepId]     UNIQUEIDENTIFIER NOT NULL,
        [ExternalId] NVARCHAR(400)    NOT NULL,
        [RecordedAt] DATETIME2        NOT NULL CONSTRAINT [DF_PartitionSeenIds_RecordedAt] DEFAULT SYSUTCDATETIME(),
        CONSTRAINT [PK_PartitionSeenIds] PRIMARY KEY CLUSTERED ([GroupId], [StepId], [ExternalId])
    );
    CREATE NONCLUSTERED INDEX [IX_PartitionSeenIds_Project_Step] ON [dbo].[PartitionSeenIds]([ProjectId], [StepId], [GroupId]);
END;

GO

IF OBJECT_ID('dbo.PartitionRunResults','U') IS NULL
BEGIN
    CREATE TABLE [dbo].[PartitionRunResults] (
        [GroupId]              UNIQUEIDENTIFIER NOT NULL,
        [PartitionIndex]       INT              NOT NULL,
        [PartitionCount]       INT              NOT NULL,
        [RunId]                UNIQUEIDENTIFIER NOT NULL,
        [ProjectId]            UNIQUEIDENTIFIER NOT NULL,
        [Succeeded]            BIT              NOT NULL,
        [AllStepsCompleteRead] BIT              NOT NULL,
        [ContainerKey]         NVARCHAR(2000)   NOT NULL,
        [ArmedStepIds]         NVARCHAR(MAX)    NULL,
        [RecordedAt]           DATETIME2        NOT NULL CONSTRAINT [DF_PartitionRunResults_RecordedAt] DEFAULT SYSUTCDATETIME(),
        CONSTRAINT [PK_PartitionRunResults] PRIMARY KEY CLUSTERED ([GroupId], [PartitionIndex], [RunId])
    );
END;

GO

IF OBJECT_ID('dbo.PartitionGroupFinalizations','U') IS NULL
BEGIN
    CREATE TABLE [dbo].[PartitionGroupFinalizations] (
        [GroupId]         UNIQUEIDENTIFIER NOT NULL,
        [ProjectId]       UNIQUEIDENTIFIER NOT NULL,
        [PlanFingerprint] NVARCHAR(64)     NOT NULL,
        [FinalizedAt]     DATETIME2        NOT NULL CONSTRAINT [DF_PartitionGroupFinalizations_FinalizedAt] DEFAULT SYSUTCDATETIME(),
        [Outcome]         NVARCHAR(40)     NOT NULL,
        [DetailJson]      NVARCHAR(MAX)    NULL,
        CONSTRAINT [PK_PartitionGroupFinalizations] PRIMARY KEY CLUSTERED ([GroupId])
    );
END;

GO

IF OBJECT_ID('dbo.PartitionStepBaselines','U') IS NULL
BEGIN
    CREATE TABLE [dbo].[PartitionStepBaselines] (
        [ProjectId]       UNIQUEIDENTIFIER NOT NULL,
        [StepId]          UNIQUEIDENTIFIER NOT NULL,
        [GroupId]         UNIQUEIDENTIFIER NOT NULL,
        [PlanFingerprint] NVARCHAR(64)     NOT NULL,
        [UpdatedAt]       DATETIME2        NOT NULL CONSTRAINT [DF_PartitionStepBaselines_UpdatedAt] DEFAULT SYSUTCDATETIME(),
        CONSTRAINT [PK_PartitionStepBaselines] PRIMARY KEY CLUSTERED ([ProjectId], [StepId])
    );
END;
"
            });

            // Migration 39 (UC039-F104): a row of the creation allow-list can BLOCK a container instead of permitting
            // it. A block refuses the container and everything beneath it, even inside a permitted one. Existing rows
            // stay permits (default 0).
            migrations.Add(new SchemaMigration
            {
                Version = 39,
                Name = "Blocked containers in the creation allow-list",
                Description = "Adds ProvisioningCreationBaseDns.IsBlocked (default 0) so a container beneath a permitted one can be refused.",
                SqlScript = @"
IF COL_LENGTH('dbo.ProvisioningCreationBaseDns','IsBlocked') IS NULL
BEGIN
    ALTER TABLE [dbo].[ProvisioningCreationBaseDns]
        ADD [IsBlocked] BIT NOT NULL CONSTRAINT [DF_ProvBaseDns_IsBlocked] DEFAULT 0;
END;
"
            });

            // Migration 40 (RUN-AS-REPLAY-01): the sealed script-step accounts this job server has opened, so that none is
            // opened twice. Keyed by the SHA-256 of the sealed value's one-time public key; kept a day past its command's
            // time limit. Written only by ScriptRunAsUseRepository.
            migrations.Add(new SchemaMigration
            {
                Version = 40,
                Name = "Sealed script accounts opened once",
                Description = "Adds ScriptRunAsUses: one row per sealed script-step account this job server opened, so a sealed value lifted into another command, or a command put back in the queue, is refused.",
                SqlScript = @"
IF OBJECT_ID('dbo.ScriptRunAsUses','U') IS NULL
BEGIN
    CREATE TABLE [dbo].[ScriptRunAsUses] (
        [SealId]      CHAR(64)         NOT NULL,
        [CommandId]   UNIQUEIDENTIFIER NOT NULL,
        [NotAfterUtc] DATETIME2        NOT NULL,
        [UsedAt]      DATETIME2        NOT NULL CONSTRAINT [DF_ScriptRunAsUses_UsedAt] DEFAULT SYSUTCDATETIME(),
        CONSTRAINT [PK_ScriptRunAsUses] PRIMARY KEY CLUSTERED ([SealId])
    );
    CREATE NONCLUSTERED INDEX [IX_ScriptRunAsUses_NotAfterUtc] ON [dbo].[ScriptRunAsUses]([NotAfterUtc]);
END;
"
            });

            // LICENSE-RENEWALS-01: the Entra licence read now carries each product's trial flag, status and next renewal
            // or end date, and the licence template maps them. A step's mappings are fixed when it is created, so every
            // existing Entra licence step with mappings gets the same three rows here; a step without mappings already
            // passes every field through and is left alone.
            migrations.Add(new SchemaMigration
            {
                Version = 41,
                Name = "Licence steps map trial and renewal facts",
                Description = "Adds the SubscriptionIsTrial, SubscriptionStatus and SubscriptionNextLifecycleAt mappings to every existing Entra licence step that has mappings.",
                SqlScript = @"
;WITH steps AS (
    SELECT ws.Id AS StepId, w.SyncProjectId
    FROM   dbo.WorkflowSteps ws
    JOIN   dbo.Workflows w    ON w.Id = ws.WorkflowId
    JOIN   dbo.SyncProjects p ON p.Id = w.SyncProjectId
    JOIN   dbo.Tenants t      ON t.Id = p.SourceTenantId
    WHERE  ws.ObjectClass = 'license' AND ws.StepType = 'Mapping' AND t.SystemType = 'EntraID'
      AND  EXISTS (SELECT 1 FROM dbo.AttributeMappings m WHERE m.WorkflowStepId = ws.Id)
)
INSERT INTO dbo.AttributeMappings (Id, SyncProjectId, SourceAttribute, SinkAttribute, TransformExpr, IsRequired, SortOrder, WorkflowStepId)
SELECT NEWID(), s.SyncProjectId, a.Name, a.Name, NULL, 0,
       ISNULL((SELECT MAX(x.SortOrder) FROM dbo.AttributeMappings x WHERE x.WorkflowStepId = s.StepId), 0) + a.Ord,
       s.StepId
FROM   steps s
CROSS JOIN (VALUES ('SubscriptionIsTrial', 1), ('SubscriptionStatus', 2), ('SubscriptionNextLifecycleAt', 3)) a(Name, Ord)
WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Name);"
            });

            // LICENSE-GROUPS-01: the granting group and the assignment's state and error, added to existing licence
            // steps the same way as migration 41.
            migrations.Add(new SchemaMigration
            {
                Version = 42,
                Name = "Licence steps map the granting group",
                Description = "Adds the SourceGroupId, AssignmentState and AssignmentError mappings to every existing Entra licence step that has mappings.",
                SqlScript = @"
;WITH steps AS (
    SELECT ws.Id AS StepId, w.SyncProjectId
    FROM   dbo.WorkflowSteps ws
    JOIN   dbo.Workflows w    ON w.Id = ws.WorkflowId
    JOIN   dbo.SyncProjects p ON p.Id = w.SyncProjectId
    JOIN   dbo.Tenants t      ON t.Id = p.SourceTenantId
    WHERE  ws.ObjectClass = 'license' AND ws.StepType = 'Mapping' AND t.SystemType = 'EntraID'
      AND  EXISTS (SELECT 1 FROM dbo.AttributeMappings m WHERE m.WorkflowStepId = ws.Id)
)
INSERT INTO dbo.AttributeMappings (Id, SyncProjectId, SourceAttribute, SinkAttribute, TransformExpr, IsRequired, SortOrder, WorkflowStepId)
SELECT NEWID(), s.SyncProjectId, a.Name, a.Name, NULL, 0,
       ISNULL((SELECT MAX(x.SortOrder) FROM dbo.AttributeMappings x WHERE x.WorkflowStepId = s.StepId), 0) + a.Ord,
       s.StepId
FROM   steps s
CROSS JOIN (VALUES ('SourceGroupId', 1), ('AssignmentState', 2), ('AssignmentError', 3)) a(Name, Ord)
WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Name);"
            });

            // DEVICE-OWNERS-01: a device's registered owners, added to existing Entra device steps the same way as 41 and 42.
            migrations.Add(new SchemaMigration
            {
                Version = 43,
                Name = "Device steps map the registered owners",
                Description = "Adds the owners, ownerCount, ownerIds and ownerNames mappings to every existing Entra device step that has mappings.",
                SqlScript = @"
;WITH steps AS (
    SELECT ws.Id AS StepId, w.SyncProjectId
    FROM   dbo.WorkflowSteps ws
    JOIN   dbo.Workflows w    ON w.Id = ws.WorkflowId
    JOIN   dbo.SyncProjects p ON p.Id = w.SyncProjectId
    JOIN   dbo.Tenants t      ON t.Id = p.SourceTenantId
    WHERE  ws.ObjectClass = 'device' AND ws.StepType = 'Mapping' AND t.SystemType = 'EntraID'
      AND  EXISTS (SELECT 1 FROM dbo.AttributeMappings m WHERE m.WorkflowStepId = ws.Id)
)
INSERT INTO dbo.AttributeMappings (Id, SyncProjectId, SourceAttribute, SinkAttribute, TransformExpr, IsRequired, SortOrder, WorkflowStepId)
SELECT NEWID(), s.SyncProjectId, a.Name, a.Name, NULL, 0,
       ISNULL((SELECT MAX(x.SortOrder) FROM dbo.AttributeMappings x WHERE x.WorkflowStepId = s.StepId), 0) + a.Ord,
       s.StepId
FROM   steps s
CROSS JOIN (VALUES ('owners', 1), ('ownerCount', 2), ('ownerIds', 3), ('ownerNames', 4)) a(Name, Ord)
WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Name);"
            });

            // ENTRA-GROUP-FACTS-01: two read-only facts of an Entra group, added to existing Entra group steps the same way.
            migrations.Add(new SchemaMigration
            {
                Version = 44,
                Name = "Entra group steps map the admin-role and copied-from-AD facts",
                Description = "Adds the isAssignableToRole and onPremisesSyncEnabled mappings to every existing Entra group step that has mappings.",
                SqlScript = @"
;WITH steps AS (
    SELECT ws.Id AS StepId, w.SyncProjectId
    FROM   dbo.WorkflowSteps ws
    JOIN   dbo.Workflows w    ON w.Id = ws.WorkflowId
    JOIN   dbo.SyncProjects p ON p.Id = w.SyncProjectId
    JOIN   dbo.Tenants t      ON t.Id = p.SourceTenantId
    WHERE  ws.ObjectClass = 'group' AND ws.StepType = 'Mapping' AND t.SystemType = 'EntraID'
      AND  EXISTS (SELECT 1 FROM dbo.AttributeMappings m WHERE m.WorkflowStepId = ws.Id)
)
INSERT INTO dbo.AttributeMappings (Id, SyncProjectId, SourceAttribute, SinkAttribute, TransformExpr, IsRequired, SortOrder, WorkflowStepId)
SELECT NEWID(), s.SyncProjectId, a.Source, a.Sink, NULL, 0,
       ISNULL((SELECT MAX(x.SortOrder) FROM dbo.AttributeMappings x WHERE x.WorkflowStepId = s.StepId), 0) + a.Ord,
       s.StepId
FROM   steps s
CROSS JOIN (VALUES ('isAssignableToRole', 'IsAssignableToRole', 1), ('onPremisesSyncEnabled', 'OnPremisesSyncEnabled', 2)) a(Source, Sink, Ord)
WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Source);"
            });

            // NHI-FIRST-PARTY-01: who owns an enterprise application, added to existing Entra service principal steps the same way.
            migrations.Add(new SchemaMigration
            {
                Version = 45,
                Name = "Entra service principal steps map the owning organisation",
                Description = "Adds the appOwnerOrganizationId mapping to every existing Entra servicePrincipal step that has mappings.",
                SqlScript = @"
;WITH steps AS (
    SELECT ws.Id AS StepId, w.SyncProjectId
    FROM   dbo.WorkflowSteps ws
    JOIN   dbo.Workflows w    ON w.Id = ws.WorkflowId
    JOIN   dbo.SyncProjects p ON p.Id = w.SyncProjectId
    JOIN   dbo.Tenants t      ON t.Id = p.SourceTenantId
    WHERE  ws.ObjectClass = 'servicePrincipal' AND ws.StepType = 'Mapping' AND t.SystemType = 'EntraID'
      AND  EXISTS (SELECT 1 FROM dbo.AttributeMappings m WHERE m.WorkflowStepId = ws.Id)
)
INSERT INTO dbo.AttributeMappings (Id, SyncProjectId, SourceAttribute, SinkAttribute, TransformExpr, IsRequired, SortOrder, WorkflowStepId)
SELECT NEWID(), s.SyncProjectId, 'appOwnerOrganizationId', 'AppOwnerOrganizationId', NULL, 0,
       ISNULL((SELECT MAX(x.SortOrder) FROM dbo.AttributeMappings x WHERE x.WorkflowStepId = s.StepId), 0) + 1,
       s.StepId
FROM   steps s
WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = 'appOwnerOrganizationId');"
            });

            // SERVICE-PLAN-NAMES-01: a licensed product's service plans, added to existing Entra licence steps the
            // same way as migration 41.
            migrations.Add(new SchemaMigration
            {
                Version = 46,
                Name = "Licence steps map the product's service plans",
                Description = "Adds the ServicePlans mapping to every existing Entra licence step that has mappings.",
                SqlScript = @"
;WITH steps AS (
    SELECT ws.Id AS StepId, w.SyncProjectId
    FROM   dbo.WorkflowSteps ws
    JOIN   dbo.Workflows w    ON w.Id = ws.WorkflowId
    JOIN   dbo.SyncProjects p ON p.Id = w.SyncProjectId
    JOIN   dbo.Tenants t      ON t.Id = p.SourceTenantId
    WHERE  ws.ObjectClass = 'license' AND ws.StepType = 'Mapping' AND t.SystemType = 'EntraID'
      AND  EXISTS (SELECT 1 FROM dbo.AttributeMappings m WHERE m.WorkflowStepId = ws.Id)
)
INSERT INTO dbo.AttributeMappings (Id, SyncProjectId, SourceAttribute, SinkAttribute, TransformExpr, IsRequired, SortOrder, WorkflowStepId)
SELECT NEWID(), s.SyncProjectId, 'ServicePlans', 'ServicePlans', NULL, 0,
       ISNULL((SELECT MAX(x.SortOrder) FROM dbo.AttributeMappings x WHERE x.WorkflowStepId = s.StepId), 0) + 1,
       s.StepId
FROM   steps s
WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = 'ServicePlans');"
            });

            // ENTRA-READ-GAPS-01: the application, service principal, device and domain fields Microsoft documents and the
            // sync did not read, added to existing Entra steps the same way as 43 to 46.
            migrations.Add(new SchemaMigration
            {
                Version = 47,
                Name = "Entra steps map the newly read application, service principal, device and domain fields",
                Description = "Adds the ENTRA-READ-GAPS-01 mappings to every existing Entra application, servicePrincipal, device and domain step that has mappings.",
                SqlScript = @"
;WITH steps AS (
    SELECT ws.Id AS StepId, w.SyncProjectId, ws.ObjectClass
    FROM   dbo.WorkflowSteps ws
    JOIN   dbo.Workflows w    ON w.Id = ws.WorkflowId
    JOIN   dbo.SyncProjects p ON p.Id = w.SyncProjectId
    JOIN   dbo.Tenants t      ON t.Id = p.SourceTenantId
    WHERE  ws.StepType = 'Mapping' AND t.SystemType = 'EntraID'
      AND  EXISTS (SELECT 1 FROM dbo.AttributeMappings m WHERE m.WorkflowStepId = ws.Id)
)
INSERT INTO dbo.AttributeMappings (Id, SyncProjectId, SourceAttribute, SinkAttribute, TransformExpr, IsRequired, SortOrder, WorkflowStepId)
SELECT NEWID(), s.SyncProjectId, a.Source, a.Sink, NULL, 0,
       ISNULL((SELECT MAX(x.SortOrder) FROM dbo.AttributeMappings x WHERE x.WorkflowStepId = s.StepId), 0) + a.Ord,
       s.StepId
FROM   steps s
JOIN (VALUES
    ('application', 'requestedPermissions', 'requestedPermissions', 1),
    ('application', 'requestedDelegatedPermissionCount', 'requestedDelegatedPermissionCount', 2),
    ('application', 'requestedApplicationPermissionCount', 'requestedApplicationPermissionCount', 3),
    ('application', 'requestedResourceAppIds', 'requestedResourceAppIds', 4),
    ('application', 'appRoleNames', 'appRoleNames', 5),
    ('application', 'exposedScopeNames', 'exposedScopeNames', 6),
    ('application', 'redirectUris', 'redirectUris', 7),
    ('application', 'homePageUrl', 'homePageUrl', 8),
    ('application', 'logoutUrl', 'logoutUrl', 9),
    ('application', 'implicitAccessTokens', 'implicitAccessTokens', 10),
    ('application', 'implicitIdTokens', 'implicitIdTokens', 11),
    ('application', 'isFallbackPublicClient', 'isFallbackPublicClient', 12),
    ('application', 'verifiedPublisherName', 'verifiedPublisherName', 13),
    ('application', 'notes', 'notes', 14),
    ('application', 'serviceManagementReference', 'serviceManagementReference', 15),
    ('application', 'disabledByMicrosoftStatus', 'disabledByMicrosoftStatus', 16),
    ('application', 'groupMembershipClaims', 'groupMembershipClaims', 17),
    ('application', 'applicationTemplateId', 'applicationTemplateId', 18),
    ('application', 'isDeviceOnlyAuthSupported', 'isDeviceOnlyAuthSupported', 19),
    ('application', 'samlMetadataUrl', 'samlMetadataUrl', 20),
    ('servicePrincipal', 'appRoleAssignmentRequired', 'appRoleAssignmentRequired', 1),
    ('servicePrincipal', 'tags', 'Tags', 2),
    ('servicePrincipal', 'homepage', 'homepage', 3),
    ('servicePrincipal', 'loginUrl', 'loginUrl', 4),
    ('servicePrincipal', 'logoutUrl', 'logoutUrl', 5),
    ('servicePrincipal', 'replyUrls', 'replyUrls', 6),
    ('servicePrincipal', 'notes', 'notes', 7),
    ('servicePrincipal', 'notificationEmailAddresses', 'notificationEmailAddresses', 8),
    ('servicePrincipal', 'preferredSingleSignOnMode', 'preferredSingleSignOnMode', 9),
    ('servicePrincipal', 'verifiedPublisherName', 'verifiedPublisherName', 10),
    ('servicePrincipal', 'disabledByMicrosoftStatus', 'disabledByMicrosoftStatus', 11),
    ('servicePrincipal', 'signInAudience', 'SignInAudience', 12),
    ('servicePrincipal', 'description', 'Description', 13),
    ('servicePrincipal', 'alternativeNames', 'alternativeNames', 14),
    ('servicePrincipal', 'applicationTemplateId', 'applicationTemplateId', 15),
    ('servicePrincipal', 'appRoleNames', 'appRoleNames', 16),
    ('servicePrincipal', 'exposedScopeNames', 'exposedScopeNames', 17),
    ('device', 'deviceOwnership', 'deviceOwnership', 1),
    ('device', 'enrollmentType', 'enrollmentType', 2),
    ('device', 'enrollmentProfileName', 'enrollmentProfileName', 3),
    ('device', 'deviceCategory', 'deviceCategory', 4),
    ('device', 'profileType', 'profileType', 5),
    ('device', 'isRooted', 'isRooted', 6),
    ('device', 'mdmAppId', 'mdmAppId', 7),
    ('device', 'complianceExpirationDateTime', 'complianceExpirationDateTime', 8),
    ('device', 'onPremisesSyncEnabled', 'OnPremisesSyncEnabled', 9),
    ('device', 'onPremisesLastSyncDateTime', 'onPremisesLastSyncDateTime', 10),
    ('device', 'systemLabels', 'systemLabels', 11),
    ('device', 'deviceVersion', 'deviceVersion', 12),
    ('domain', 'availabilityStatus', 'availabilityStatus', 1),
    ('domain', 'isAdminManaged', 'isAdminManaged', 2),
    ('domain', 'isRoot', 'isRoot', 3),
    ('domain', 'passwordNotificationWindowInDays', 'passwordNotificationWindowInDays', 4),
    ('domain', 'passwordValidityPeriodInDays', 'passwordValidityPeriodInDays', 5),
    ('domain', 'stateStatus', 'stateStatus', 6),
    ('domain', 'stateOperation', 'stateOperation', 7),
    ('domain', 'stateLastActionDateTime', 'stateLastActionDateTime', 8)
) a(Class, Source, Sink, Ord) ON a.Class = s.ObjectClass
WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Source);"
            });

            // ENTRA-READ-GAPS-01, users and groups: the fields Microsoft documents and the sync did not read, added to
            // existing Entra user and group steps the same way as 47.
            migrations.Add(new SchemaMigration
            {
                Version = 48,
                Name = "Entra user and group steps map the newly read fields",
                Description = "Adds the ENTRA-READ-GAPS-01 mappings to every existing Entra user and group step that has mappings.",
                SqlScript = @"
;WITH steps AS (
    SELECT ws.Id AS StepId, w.SyncProjectId, ws.ObjectClass
    FROM   dbo.WorkflowSteps ws
    JOIN   dbo.Workflows w    ON w.Id = ws.WorkflowId
    JOIN   dbo.SyncProjects p ON p.Id = w.SyncProjectId
    JOIN   dbo.Tenants t      ON t.Id = p.SourceTenantId
    WHERE  ws.StepType = 'Mapping' AND t.SystemType = 'EntraID'
      AND  EXISTS (SELECT 1 FROM dbo.AttributeMappings m WHERE m.WorkflowStepId = ws.Id)
)
INSERT INTO dbo.AttributeMappings (Id, SyncProjectId, SourceAttribute, SinkAttribute, TransformExpr, IsRequired, SortOrder, WorkflowStepId)
SELECT NEWID(), s.SyncProjectId, a.Source, a.Sink, NULL, 0,
       ISNULL((SELECT MAX(x.SortOrder) FROM dbo.AttributeMappings x WHERE x.WorkflowStepId = s.StepId), 0) + a.Ord,
       s.StepId
FROM   steps s
JOIN (VALUES
    ('user', 'otherMails', 'otherMails', 1),
    ('user', 'signInIdentities', 'signInIdentities', 2),
    ('user', 'identityIssuers', 'identityIssuers', 3),
    ('user', 'passwordPolicies', 'passwordPolicies', 4),
    ('user', 'passwordNeverExpires', 'passwordNeverExpires', 5),
    ('user', 'strongPasswordDisabled', 'strongPasswordDisabled', 6),
    ('user', 'onPremisesLastSyncDateTime', 'onPremisesLastSyncDateTime', 7),
    ('user', 'onPremisesDomainName', 'onPremisesDomainName', 8),
    ('user', 'onPremisesUserPrincipalName', 'onPremisesUserPrincipalName', 9),
    ('user', 'onPremisesSecurityIdentifier', 'onPremisesSecurityIdentifier', 10),
    ('user', 'securityIdentifier', 'securityIdentifier', 11),
    ('user', 'imAddresses', 'imAddresses', 12),
    ('user', 'ageGroup', 'ageGroup', 13),
    ('user', 'preferredDataLocation', 'preferredDataLocation', 14),
    ('user', 'externalUserStateChangeDateTime', 'externalUserStateChangeDateTime', 15),
    ('user', 'signInSessionsValidFromDateTime', 'signInSessionsValidFromDateTime', 16),
    ('user', 'assignedLicenseCount', 'assignedLicenseCount', 17),
    ('user', 'assignedLicenseSkuIds', 'assignedLicenseSkuIds', 18),
    ('user', 'licenseAssignedByGroupCount', 'licenseAssignedByGroupCount', 19),
    ('user', 'licenseErrorCount', 'licenseErrorCount', 20),
    ('user', 'licenseErrors', 'licenseErrors', 21),
    ('user', 'onPremisesProvisioningErrorCount', 'onPremisesProvisioningErrorCount', 22),
    ('user', 'serviceProvisioningErrorCount', 'serviceProvisioningErrorCount', 23),
    ('group', 'visibility', 'visibility', 1),
    ('group', 'membershipRule', 'membershipRule', 2),
    ('group', 'membershipRuleProcessingState', 'membershipRuleProcessingState', 3),
    ('group', 'expirationDateTime', 'expirationDateTime', 4),
    ('group', 'renewedDateTime', 'renewedDateTime', 5),
    ('group', 'classification', 'classification', 6),
    ('group', 'onPremisesLastSyncDateTime', 'onPremisesLastSyncDateTime', 7),
    ('group', 'onPremisesDomainName', 'onPremisesDomainName', 8),
    ('group', 'onPremisesNetBiosName', 'onPremisesNetBiosName', 9),
    ('group', 'onPremisesSecurityIdentifier', 'onPremisesSecurityIdentifier', 10),
    ('group', 'securityIdentifier', 'securityIdentifier', 11),
    ('group', 'preferredDataLocation', 'preferredDataLocation', 12),
    ('group', 'preferredLanguage', 'preferredLanguage', 13),
    ('group', 'resourceProvisioningOptions', 'resourceProvisioningOptions', 14),
    ('group', 'resourceBehaviorOptions', 'resourceBehaviorOptions', 15),
    ('group', 'assignedLicenseCount', 'assignedLicenseCount', 16),
    ('group', 'assignedLicenseSkuIds', 'assignedLicenseSkuIds', 17),
    ('group', 'sensitivityLabels', 'sensitivityLabels', 18),
    ('group', 'onPremisesProvisioningErrorCount', 'onPremisesProvisioningErrorCount', 19),
    ('group', 'serviceProvisioningErrorCount', 'serviceProvisioningErrorCount', 20),
    ('group', 'theme', 'theme', 21)
) a(Class, Source, Sink, Ord) ON a.Class = s.ObjectClass
WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Source);"
            });

            // ENTRA-LEAVE-DATE-01: the leave date and custom security attributes, read once their permissions were granted,
            // added to existing Entra user steps the same way as 47 and 48.
            migrations.Add(new SchemaMigration
            {
                Version = 49,
                Name = "Entra user steps map the leave date and custom security attributes",
                Description = "Adds the ENTRA-LEAVE-DATE-01 mappings to every existing Entra user step that has mappings.",
                SqlScript = @"
;WITH steps AS (
    SELECT ws.Id AS StepId, w.SyncProjectId, ws.ObjectClass
    FROM   dbo.WorkflowSteps ws
    JOIN   dbo.Workflows w    ON w.Id = ws.WorkflowId
    JOIN   dbo.SyncProjects p ON p.Id = w.SyncProjectId
    JOIN   dbo.Tenants t      ON t.Id = p.SourceTenantId
    WHERE  ws.StepType = 'Mapping' AND t.SystemType = 'EntraID'
      AND  EXISTS (SELECT 1 FROM dbo.AttributeMappings m WHERE m.WorkflowStepId = ws.Id)
)
INSERT INTO dbo.AttributeMappings (Id, SyncProjectId, SourceAttribute, SinkAttribute, TransformExpr, IsRequired, SortOrder, WorkflowStepId)
SELECT NEWID(), s.SyncProjectId, a.Source, a.Sink, NULL, 0,
       ISNULL((SELECT MAX(x.SortOrder) FROM dbo.AttributeMappings x WHERE x.WorkflowStepId = s.StepId), 0) + a.Ord,
       s.StepId
FROM   steps s
JOIN (VALUES
    ('user', 'employeeLeaveDateTime', 'employeeLeaveDateTime', 1),
    ('user', 'customSecurityAttributes', 'customSecurityAttributes', 2),
    ('user', 'customSecurityAttributeCount', 'customSecurityAttributeCount', 3)
) a(Class, Source, Sink, Ord) ON a.Class = s.ObjectClass
WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Source);"
            });

            // AZURE-IDENTITY-CERT-01: the resource's managed identity, a certificate's dates and issuer, and host names,
            // added to existing Azure resource steps the same way as 47 to 49.
            migrations.Add(new SchemaMigration
            {
                Version = 50,
                Name = "Azure resource steps map managed identities, certificates and host names",
                Description = "Adds the AZURE-IDENTITY-CERT-01 mappings to every existing Azure resource step that has mappings.",
                SqlScript = @"
;WITH steps AS (
    SELECT ws.Id AS StepId, w.SyncProjectId, ws.ObjectClass
    FROM   dbo.WorkflowSteps ws
    JOIN   dbo.Workflows w    ON w.Id = ws.WorkflowId
    JOIN   dbo.SyncProjects p ON p.Id = w.SyncProjectId
    JOIN   dbo.Tenants t      ON t.Id = p.SourceTenantId
    WHERE  ws.StepType = 'Mapping' AND t.SystemType = 'AzureResourceGraph'
      AND  EXISTS (SELECT 1 FROM dbo.AttributeMappings m WHERE m.WorkflowStepId = ws.Id)
)
INSERT INTO dbo.AttributeMappings (Id, SyncProjectId, SourceAttribute, SinkAttribute, TransformExpr, IsRequired, SortOrder, WorkflowStepId)
SELECT NEWID(), s.SyncProjectId, a.Source, a.Sink, NULL, 0,
       ISNULL((SELECT MAX(x.SortOrder) FROM dbo.AttributeMappings x WHERE x.WorkflowStepId = s.StepId), 0) + a.Ord,
       s.StepId
FROM   steps s
JOIN (VALUES
    ('azureresource', 'kind', 'kind', 1),
    ('azureresource', 'identityType', 'identityType', 2),
    ('azureresource', 'identityPrincipalId', 'identityPrincipalId', 3),
    ('azureresource', 'identityClientId', 'identityClientId', 4),
    ('azureresource', 'userAssignedIdentities', 'userAssignedIdentities', 5),
    ('azureresource', 'userAssignedIdentityCount', 'userAssignedIdentityCount', 6),
    ('azureresource', 'hostNames', 'hostNames', 7),
    ('azureresource', 'certificateSubject', 'certificateSubject', 8),
    ('azureresource', 'certificateIssuer', 'certificateIssuer', 9),
    ('azureresource', 'certificateIssued', 'certificateIssued', 10),
    ('azureresource', 'certificateExpires', 'certificateExpires', 11),
    ('azureresource', 'certificateThumbprint', 'certificateThumbprint', 12)
) a(Class, Source, Sink, Ord) ON a.Class = s.ObjectClass
WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Source);"
            });

            // AZURE-SECURITY-SETTINGS-01: network access, TLS, HTTPS, shared keys and a SQL server's administrators,
            // added to existing Azure resource steps the same way as 50.
            migrations.Add(new SchemaMigration
            {
                Version = 51,
                Name = "Azure resource steps map network access, TLS and who administers a SQL server",
                Description = "Adds the AZURE-SECURITY-SETTINGS-01 mappings to every existing Azure resource step that has mappings.",
                SqlScript = @"
;WITH steps AS (
    SELECT ws.Id AS StepId, w.SyncProjectId, ws.ObjectClass
    FROM   dbo.WorkflowSteps ws
    JOIN   dbo.Workflows w    ON w.Id = ws.WorkflowId
    JOIN   dbo.SyncProjects p ON p.Id = w.SyncProjectId
    JOIN   dbo.Tenants t      ON t.Id = p.SourceTenantId
    WHERE  ws.StepType = 'Mapping' AND t.SystemType = 'AzureResourceGraph'
      AND  EXISTS (SELECT 1 FROM dbo.AttributeMappings m WHERE m.WorkflowStepId = ws.Id)
)
INSERT INTO dbo.AttributeMappings (Id, SyncProjectId, SourceAttribute, SinkAttribute, TransformExpr, IsRequired, SortOrder, WorkflowStepId)
SELECT NEWID(), s.SyncProjectId, a.Source, a.Sink, NULL, 0,
       ISNULL((SELECT MAX(x.SortOrder) FROM dbo.AttributeMappings x WHERE x.WorkflowStepId = s.StepId), 0) + a.Ord,
       s.StepId
FROM   steps s
JOIN (VALUES
    ('azureresource', 'publicNetworkAccess', 'publicNetworkAccess', 1),
    ('azureresource', 'networkDefaultAction', 'networkDefaultAction', 2),
    ('azureresource', 'privateEndpointCount', 'privateEndpointCount', 3),
    ('azureresource', 'minimumTlsVersion', 'minimumTlsVersion', 4),
    ('azureresource', 'httpsOnly', 'httpsOnly', 5),
    ('azureresource', 'allowBlobPublicAccess', 'allowBlobPublicAccess', 6),
    ('azureresource', 'allowSharedKeyAccess', 'allowSharedKeyAccess', 7),
    ('azureresource', 'allowCrossTenantReplication', 'allowCrossTenantReplication', 8),
    ('azureresource', 'accessKeyOldestCreated', 'accessKeyOldestCreated', 9),
    ('azureresource', 'sqlAdminLogin', 'sqlAdminLogin', 10),
    ('azureresource', 'entraAdminId', 'entraAdminId', 11),
    ('azureresource', 'entraAdminLogin', 'entraAdminLogin', 12),
    ('azureresource', 'entraAdminType', 'entraAdminType', 13),
    ('azureresource', 'entraOnlyAuthentication', 'entraOnlyAuthentication', 14)
) a(Class, Source, Sink, Ord) ON a.Class = s.ObjectClass
WHERE  NOT EXISTS (SELECT 1 FROM dbo.AttributeMappings y WHERE y.WorkflowStepId = s.StepId AND y.SourceAttribute = a.Source);"
            });

            // Filter migrations that haven't been applied yet
            return migrations.Where(m => m.Version > analysis.CurrentVersion).OrderBy(m => m.Version).ToList();
        }

        /// <summary>
        /// Applies migrations to the database
        /// </summary>
        public async Task<bool> ApplyMigrationsAsync(List<SchemaMigration> migrations)
        {
            if (!migrations.Any())
            {
                _logger.LogInformation("No migrations to apply");
                return true;
            }

            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync();

            foreach (var migration in migrations)
            {
                _logger.LogInformation($"Applying migration {migration.Version}: {migration.Name}");
                
                using var transaction = connection.BeginTransaction();
                try
                {
                    // Split by GO statements and execute each batch
                    var batches = migration.SqlScript.Split(new[] { "\nGO\n", "\nGO\r\n", "\r\nGO\r\n", "\r\nGO\n" }, 
                        StringSplitOptions.RemoveEmptyEntries);

                    foreach (var batch in batches)
                    {
                        if (!string.IsNullOrWhiteSpace(batch))
                        {
                            await connection.ExecuteAsync(batch, transaction: transaction);
                        }
                    }

                    // Record the migration
                    await connection.ExecuteAsync(@"
                        INSERT INTO SchemaVersion (Version, AppliedOn, Description)
                        VALUES (@Version, @AppliedOn, @Description)",
                        new { migration.Version, AppliedOn = DateTime.UtcNow, migration.Description },
                        transaction);

                    transaction.Commit();
                    _logger.LogInformation($"Migration {migration.Version} applied successfully");
                }
                catch (Exception ex)
                {
                    transaction.Rollback();
                    _logger.LogError(ex, $"Error applying migration {migration.Version}: {migration.Name}");
                    throw new Exception($"Migration {migration.Version} failed: {ex.Message}", ex);
                }
            }

            return true;
        }

        /// <summary>
        /// Ensures SchemaVersion table exists
        /// </summary>
        public async Task EnsureSchemaVersionTableAsync()
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync();

            var exists = await connection.QuerySingleAsync<int>(
                "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = 'SchemaVersion'") > 0;

            if (!exists)
            {
                await connection.ExecuteAsync(@"
                    CREATE TABLE [dbo].[SchemaVersion] (
                        [Version] INT NOT NULL,
                        [AppliedOn] DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
                        [Description] NVARCHAR(500) NULL,
                        CONSTRAINT [PK_SchemaVersion] PRIMARY KEY CLUSTERED ([Version])
                    )");

                // Mark initial schema as version 1
                await connection.ExecuteAsync(
                    "INSERT INTO SchemaVersion (Version, Description) VALUES (1, 'Initial schema creation')");
            }
        }
    }

    public class SchemaAnalysisResult
    {
        public HashSet<string> ExistingTables { get; set; } = new();
        public Dictionary<string, HashSet<string>> TableColumns { get; set; } = new();
        public int CurrentVersion { get; set; } = 0;
    }

    public class ColumnInfo
    {
        public string TableName { get; set; } = "";
        public string ColumnName { get; set; } = "";
        public string DataType { get; set; } = "";
        public int? MaxLength { get; set; }
        public string IsNullable { get; set; } = "";
        public string? DefaultValue { get; set; }
    }

    public class SchemaMigration
    {
        public int Version { get; set; }
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string SqlScript { get; set; } = "";
    }
}
