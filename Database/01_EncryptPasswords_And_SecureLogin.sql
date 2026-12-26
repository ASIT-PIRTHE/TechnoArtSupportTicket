/* ============================================================================
   TechnoArt Support Ticket System
   Script: 01_EncryptPasswords_And_SecureLogin.sql
   Purpose:
     1. Ensure [PasswordHash] (BCrypt, 60 chars) and [Password] (SHA-512 hex, 128 chars)
        columns are wide enough and add lockout/audit columns on [dbo].[Users].
     2. Migrate ALL existing plaintext passwords in [Users].[Password] to SHA-512 hex
        and clear any non-BCrypt plaintext from [Users].[PasswordHash].
        (Zero plaintext passwords remain in DB immediately after running this script.)
     3. Create [dbo].[sp_auth_secure_login] for Backend AuthController.cs
        (supports BCrypt + SHA-512 verification, automatic first-login BCrypt upgrade,
        and brute-force DB lockout tracking).
     4. Reference snippets for updating CREATE_USER, UPDATE_USER, UPDATE_USER_PROFILE,
        and ADMIN_RESET_PASSWORD to store BCrypt in [PasswordHash] and SHA-512 in [Password].
   ============================================================================ */

SET NOCOUNT ON;
GO

/* ----------------------------------------------------------------------------
   STEP 1: Ensure schema supports BCrypt (60) + SHA-512 (128) + Lockout columns
   NOTE: Adjust table name [dbo].[Users] if your table uses a different name.
   ---------------------------------------------------------------------------- */
IF COL_LENGTH('dbo.Users', 'PasswordHash') IS NULL
    ALTER TABLE dbo.Users ADD PasswordHash NVARCHAR(255) NULL;
ELSE
    ALTER TABLE dbo.Users ALTER COLUMN PasswordHash NVARCHAR(255) NULL;

IF COL_LENGTH('dbo.Users', 'Password') IS NULL
    ALTER TABLE dbo.Users ADD [Password] NVARCHAR(255) NULL;
ELSE
    ALTER TABLE dbo.Users ALTER COLUMN [Password] NVARCHAR(255) NULL;

IF COL_LENGTH('dbo.Users', 'FailedLoginCount') IS NULL
    ALTER TABLE dbo.Users ADD FailedLoginCount INT NOT NULL CONSTRAINT DF_Users_FailedLoginCount DEFAULT (0);

IF COL_LENGTH('dbo.Users', 'LockoutEndUtc') IS NULL
    ALTER TABLE dbo.Users ADD LockoutEndUtc DATETIME2 NULL;

IF COL_LENGTH('dbo.Users', 'PasswordChangedAt') IS NULL
    ALTER TABLE dbo.Users ADD PasswordChangedAt DATETIME2 NULL;
GO

/* ----------------------------------------------------------------------------
   STEP 2: One-Time Migration — Remove ALL Plaintext Passwords from DB
   - Converts any plaintext [Password] into lowercase 128-char SHA-512 hex
     (skips rows already 128-char hex so script is safe to re-run).
   - Clears any non-BCrypt plaintext sitting in [PasswordHash] so the user's
     first login verifies SHA-512 and automatically writes a fresh BCrypt hash
     into [PasswordHash].
   ---------------------------------------------------------------------------- */
BEGIN TRANSACTION;
BEGIN TRY
    -- If Password is NULL/empty but PasswordHash contains legacy plaintext (not BCrypt), copy to Password first
    UPDATE dbo.Users
    SET [Password] = PasswordHash
    WHERE ([Password] IS NULL OR LTRIM(RTRIM([Password])) = '')
      AND PasswordHash IS NOT NULL
      AND LTRIM(RTRIM(PasswordHash)) <> ''
      AND NOT (LEN(LTRIM(RTRIM(PasswordHash))) = 60 AND LEFT(LTRIM(RTRIM(PasswordHash)), 4) IN ('$2a$', '$2b$', '$2y$'));

    -- Hash every non-SHA512 [Password] using SHA2_512 (UTF-8 / ASCII varchar bytes, lowercase hex)
    UPDATE dbo.Users
    SET [Password] = LOWER(CONVERT(VARCHAR(128), HASHBYTES('SHA2_512', CAST([Password] AS VARCHAR(MAX))), 2)),
        PasswordChangedAt = ISNULL(PasswordChangedAt, GETUTCDATE())
    WHERE [Password] IS NOT NULL
      AND LTRIM(RTRIM([Password])) <> ''
      AND NOT (LEN(LTRIM(RTRIM([Password]))) = 128 AND LTRIM(RTRIM([Password])) NOT LIKE '%[^0-9a-fA-F]%');

    -- Clear any non-BCrypt value from [PasswordHash] (zero plaintext left anywhere)
    UPDATE dbo.Users
    SET PasswordHash = NULL
    WHERE PasswordHash IS NOT NULL
      AND NOT (LEN(LTRIM(RTRIM(PasswordHash))) = 60 AND LEFT(LTRIM(RTRIM(PasswordHash)), 4) IN ('$2a$', '$2b$', '$2y$'));

    COMMIT TRANSACTION;
    PRINT 'SUCCESS: All plaintext passwords migrated to SHA-512 in [Password]; [PasswordHash] ready for BCrypt auto-upgrade.';
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
GO

/* ----------------------------------------------------------------------------
   STEP 3: Stored Procedure for Secure Login, Lockout & Auto-BCrypt Upgrade
   ---------------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE dbo.sp_auth_secure_login
    -- Direct SqlCommand parameters
    @ComCod    NVARCHAR(50)   = NULL,
    @ProcID    NVARCHAR(50)   = NULL,
    @parmJson1 NVARCHAR(MAX)  = NULL,
    @parmJson2 NVARCHAR(MAX)  = NULL,
    @parmBin01 VARBINARY(MAX) = NULL,
    @parm01    NVARCHAR(500)  = NULL,
    @parm02    NVARCHAR(500)  = NULL,
    @parm03    NVARCHAR(500)  = NULL,
    @parm04    NVARCHAR(500)  = NULL,
    @parm05    NVARCHAR(500)  = NULL,
    @parm06    NVARCHAR(500)  = NULL,
    @parm07    NVARCHAR(500)  = NULL,
    @parm08    NVARCHAR(500)  = NULL,
    @parm09    NVARCHAR(500)  = NULL,
    @parm10    NVARCHAR(500)  = NULL,
    @Desc01    NVARCHAR(500)  = NULL,
    @Desc02    NVARCHAR(500)  = NULL,
    @Desc03    NVARCHAR(500)  = NULL,
    @Desc04    NVARCHAR(500)  = NULL,
    @Desc05    NVARCHAR(500)  = NULL,
    -- TechnoArtSupprtAPI ProcessAccessAPI parameters
    @p_ComCod  NVARCHAR(100)  = NULL,
    @p_ProcID  NVARCHAR(100)  = NULL,
    @p_Djson1  NVARCHAR(MAX)  = NULL,
    @p_Djson2  NVARCHAR(MAX)  = NULL,
    @p_Dbin01  VARBINARY(MAX) = NULL,
    @p_Desc01  NVARCHAR(MAX)  = NULL,
    @p_Desc02  NVARCHAR(MAX)  = NULL,
    @p_Desc03  NVARCHAR(MAX)  = NULL,
    @p_Desc04  NVARCHAR(MAX)  = NULL,
    @p_Desc05  NVARCHAR(MAX)  = NULL,
    @p_Desc06  NVARCHAR(MAX)  = NULL,
    @p_Desc07  NVARCHAR(MAX)  = NULL,
    @p_Desc08  NVARCHAR(MAX)  = NULL,
    @p_Desc09  NVARCHAR(MAX)  = NULL,
    @p_Desc10  NVARCHAR(MAX)  = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET @ProcID = COALESCE(NULLIF(@ProcID, ''), @p_ProcID);
    SET @parm01 = COALESCE(NULLIF(@parm01, ''), @p_Desc01);
    SET @parm02 = COALESCE(NULLIF(@parm02, ''), @p_Desc02);
    SET @parm03 = COALESCE(NULLIF(@parm03, ''), @p_Desc03);
    SET @parm04 = COALESCE(NULLIF(@parm04, ''), @p_Desc04);
    SET @parm05 = COALESCE(NULLIF(@parm05, ''), @p_Desc05);
    DECLARE @MaxAttempts INT = ISNULL(TRY_CAST(@parm04 AS INT), 5);
    DECLARE @LockMinutes INT = ISNULL(TRY_CAST(@parm05 AS INT), 15);

    -- 1. Lookup user by UserId, Username, or Email (no password comparison in SQL!)
    --    Auto-detects FullName/Name and BranchId/OfficeBranchId columns so it matches any Users schema.
    IF @ProcID = 'GET_LOGIN_USER'
    BEGIN
        DECLARE @NameExpr NVARCHAR(200) =
            CASE
                WHEN COL_LENGTH('dbo.Users', 'FullName') IS NOT NULL THEN N'u.FullName'
                WHEN COL_LENGTH('dbo.Users', 'Name') IS NOT NULL THEN N'u.[Name]'
                WHEN COL_LENGTH('dbo.Users', 'full_name') IS NOT NULL THEN N'u.full_name'
                WHEN COL_LENGTH('dbo.Users', 'DisplayName') IS NOT NULL THEN N'u.DisplayName'
                ELSE N'u.Username'
            END;

        DECLARE @BranchCol NVARCHAR(100) =
            CASE
                WHEN COL_LENGTH('dbo.Users', 'BranchId') IS NOT NULL THEN N'BranchId'
                WHEN COL_LENGTH('dbo.Users', 'OfficeBranchId') IS NOT NULL THEN N'OfficeBranchId'
                WHEN COL_LENGTH('dbo.Users', 'branch_id') IS NOT NULL THEN N'branch_id'
                WHEN COL_LENGTH('dbo.Users', 'office_branch_id') IS NOT NULL THEN N'office_branch_id'
                WHEN COL_LENGTH('dbo.Users', 'HubId') IS NOT NULL THEN N'HubId'
                ELSE NULL
            END;

        DECLARE @BranchIdExpr   NVARCHAR(200) = CASE WHEN @BranchCol IS NOT NULL THEN N'u.' + QUOTENAME(@BranchCol) ELSE N'CAST(NULL AS NVARCHAR(100))' END;
        DECLARE @BranchJoinSql  NVARCHAR(400) = N'';
        DECLARE @BranchNameExpr NVARCHAR(200) = N'CAST(NULL AS NVARCHAR(200))';

        IF @BranchCol IS NOT NULL AND OBJECT_ID('dbo.Branches', 'U') IS NOT NULL
        BEGIN
            DECLARE @BrPk NVARCHAR(100) = CASE WHEN COL_LENGTH('dbo.Branches', 'Id') IS NOT NULL THEN N'Id'
                                               WHEN COL_LENGTH('dbo.Branches', 'BranchId') IS NOT NULL THEN N'BranchId'
                                               WHEN COL_LENGTH('dbo.Branches', 'branch_id') IS NOT NULL THEN N'branch_id'
                                               ELSE NULL END;
            DECLARE @BrNm NVARCHAR(100) = CASE WHEN COL_LENGTH('dbo.Branches', 'Name') IS NOT NULL THEN N'Name'
                                               WHEN COL_LENGTH('dbo.Branches', 'BranchName') IS NOT NULL THEN N'BranchName'
                                               WHEN COL_LENGTH('dbo.Branches', 'branch_name') IS NOT NULL THEN N'branch_name'
                                               ELSE NULL END;
            IF @BrPk IS NOT NULL AND @BrNm IS NOT NULL
            BEGIN
                SET @BranchJoinSql  = N' LEFT JOIN dbo.Branches b ON CAST(b.' + QUOTENAME(@BrPk) + N' AS NVARCHAR(100)) = CAST(u.' + QUOTENAME(@BranchCol) + N' AS NVARCHAR(100))';
                SET @BranchNameExpr = N'b.' + QUOTENAME(@BrNm);
            END
        END
        ELSE IF COL_LENGTH('dbo.Users', 'BranchName') IS NOT NULL
        BEGIN
            SET @BranchNameExpr = N'u.BranchName';
        END

        DECLARE @Sql NVARCHAR(MAX) = N'
            SELECT TOP 1
                u.UserId           AS user_id,
                u.Username         AS username,
                u.Email            AS email,
                ' + @NameExpr + N'       AS full_name,
                u.[Role]           AS role,
                u.TenantId         AS tenant_id,
                ' + @BranchIdExpr + N'   AS branch_id,
                ' + @BranchNameExpr + N' AS branch_name,
                u.IsActive         AS is_active,
                u.PasswordHash     AS password_hash,
                u.[Password]       AS password_sha512,
                u.FailedLoginCount AS failed_login_count,
                u.LockoutEndUtc    AS lockout_end_utc
            FROM dbo.Users u' + @BranchJoinSql + N'
            WHERE u.Username = @p01
               OR u.Email    = @p01
               OR CAST(u.UserId AS NVARCHAR(100)) = @p01;';

        EXEC sp_executesql @Sql, N'@p01 NVARCHAR(255)', @p01 = @parm01;
        RETURN;
    END

    -- 2. Upgrade / Rotate both encrypted columns ([PasswordHash] = BCrypt, [Password] = SHA-512)
    IF @ProcID = 'UPGRADE_PASSWORD_HASH'
    BEGIN
        UPDATE dbo.Users
        SET PasswordHash      = @parm02, -- BCrypt (60 chars)
            [Password]        = @parm03, -- SHA-512 hex (128 chars)
            PasswordChangedAt = GETUTCDATE()
        WHERE CAST(UserId AS NVARCHAR(100)) = @parm01
           OR Username = @parm01;

        SELECT CAST(1 AS BIT) AS success;
        RETURN;
    END

    -- 3. Record failed login attempt and lock account after @MaxAttempts attempts for @LockMinutes minutes
    IF @ProcID = 'RECORD_FAILED_LOGIN'
    BEGIN
        UPDATE dbo.Users
        SET FailedLoginCount = ISNULL(FailedLoginCount, 0) + 1,
            LockoutEndUtc    = CASE
                                   WHEN ISNULL(FailedLoginCount, 0) + 1 >= @MaxAttempts
                                   THEN DATEADD(MINUTE, @LockMinutes, GETUTCDATE())
                                   ELSE LockoutEndUtc
                               END
        WHERE CAST(UserId AS NVARCHAR(100)) = @parm01
           OR Username = @parm01;

        SELECT CAST(1 AS BIT) AS success;
        RETURN;
    END

    -- 4. Reset failed login counter upon successful login
    IF @ProcID = 'RESET_FAILED_LOGIN'
    BEGIN
        UPDATE dbo.Users
        SET FailedLoginCount = 0,
            LockoutEndUtc    = NULL
        WHERE CAST(UserId AS NVARCHAR(100)) = @parm01
           OR Username = @parm01;

        SELECT CAST(1 AS BIT) AS success;
        RETURN;
    END
END
GO

/* ============================================================================
   STEP 4: Reference Patch for Existing User Write Stored Procedures
   Apply inside your existing sp_ticket_operations & sp_user_operations:

   A) Inside CREATE_USER (sp_ticket_operations):
      - @parm07 contains BCrypt hash   -> store in [PasswordHash]
      - @Desc03 contains SHA-512 hex   -> store in [Password]
      (Fallback: if @Desc03 is blank and @parm07 is not BCrypt, hash with SHA2_512.)

        DECLARE @BcryptHash NVARCHAR(255) = CASE WHEN LEFT(LTRIM(RTRIM(@parm07)), 4) IN ('$2a$', '$2b$', '$2y$') THEN LTRIM(RTRIM(@parm07)) ELSE NULL END;
        DECLARE @Sha512Hash NVARCHAR(255) = CASE WHEN LEN(LTRIM(RTRIM(@Desc03))) = 128 THEN LOWER(LTRIM(RTRIM(@Desc03)))
                                                 WHEN NULLIF(LTRIM(RTRIM(@parm07)), '') IS NOT NULL AND @BcryptHash IS NULL
                                                      THEN LOWER(CONVERT(VARCHAR(128), HASHBYTES('SHA2_512', CAST(@parm07 AS VARCHAR(MAX))), 2))
                                                 ELSE NULL END;
        -- INSERT INTO dbo.Users (..., PasswordHash, [Password], PasswordChangedAt)
        -- VALUES (..., @BcryptHash, @Sha512Hash, GETUTCDATE());

   B) Inside UPDATE_USER & UPDATE_USER_PROFILE (sp_ticket_operations):
      - Only overwrite when NULLIF(LTRIM(RTRIM(@parm07)), '') IS NOT NULL:
        SET PasswordHash      = CASE WHEN NULLIF(LTRIM(RTRIM(@parm07)), '') IS NOT NULL THEN @BcryptHash ELSE PasswordHash END,
            [Password]        = CASE WHEN NULLIF(LTRIM(RTRIM(@Sha512Hash)), '') IS NOT NULL THEN @Sha512Hash ELSE [Password] END,
            PasswordChangedAt = CASE WHEN NULLIF(LTRIM(RTRIM(@parm07)), '') IS NOT NULL THEN GETUTCDATE() ELSE PasswordChangedAt END

   C) Inside ADMIN_RESET_PASSWORD (sp_user_operations):
      - @parm01 = UserId
      - @parm02 = BCrypt hash  -> [PasswordHash]
      - @parm03 = SHA-512 hex  -> [Password] (fallback: @Desc03)
        UPDATE dbo.Users
        SET PasswordHash      = @parm02,
            [Password]        = COALESCE(NULLIF(@parm03, ''), NULLIF(@Desc03, ''), [Password]),
            FailedLoginCount  = 0,
            LockoutEndUtc     = NULL,
            PasswordChangedAt = GETUTCDATE()
        WHERE CAST(UserId AS NVARCHAR(100)) = @parm01;
   ============================================================================ */
