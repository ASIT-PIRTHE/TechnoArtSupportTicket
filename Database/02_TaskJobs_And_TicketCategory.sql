/* ============================================================================
   TechnoArt Support Ticket System
   Script: 02_TaskJobs_And_TicketCategory.sql
   Purpose:
     1. Create dedicated [dbo].[TaskJobs] master table with JOB-YYYY-00000001 keys
        (paralleling TK-2026-00000040 task keys) and TicketCategory classification.
     2. Add [Category] column to [dbo].[Tickets] so jobs filter dynamically by
        the ticket's category.
     3. Add [JobId] foreign-key column to [dbo].[Tasks] referencing [dbo].[TaskJobs](JobId)
        so every task records which predefined Job template it was created from.
     4. Seed the 15 starter engineering & support jobs (idempotent).
     5. Create [dbo].[sp_job_operations] (GET_JOBS, CREATE_JOB, TOGGLE_JOB).
     6. Reference patch snippets for CREATE_TICKET, GET_TICKET_DETAILS & CREATE_TASK.
   ============================================================================ */

SET NOCOUNT ON;
GO

/* ----------------------------------------------------------------------------
   STEP 1: Create [dbo].[TaskJobs] Master Table
   ---------------------------------------------------------------------------- */
IF OBJECT_ID('dbo.TaskJobs', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.TaskJobs
    (
        JobId          NVARCHAR(50)  NOT NULL CONSTRAINT PK_TaskJobs PRIMARY KEY, -- e.g. JOB-2026-00000001
        JobTitle       NVARCHAR(250) NOT NULL,
        TicketCategory NVARCHAR(100) NOT NULL CONSTRAINT DF_TaskJobs_Category DEFAULT ('General'),
        Description    NVARCHAR(500) NULL,
        IsActive       BIT           NOT NULL CONSTRAINT DF_TaskJobs_IsActive DEFAULT (1),
        CreatedBy      NVARCHAR(100) NULL,
        CreatedAt      DATETIME2     NOT NULL CONSTRAINT DF_TaskJobs_CreatedAt DEFAULT (GETUTCDATE())
    );

    CREATE INDEX IX_TaskJobs_Category_Active ON dbo.TaskJobs (TicketCategory, IsActive);
END
GO

/* ----------------------------------------------------------------------------
   STEP 2: Add [Category] column to [dbo].[Tickets]
   ---------------------------------------------------------------------------- */
IF COL_LENGTH('dbo.Tickets', 'Category') IS NULL
BEGIN
    ALTER TABLE dbo.Tickets
        ADD Category NVARCHAR(100) NULL CONSTRAINT DF_Tickets_Category DEFAULT ('General');
END
GO

/* ----------------------------------------------------------------------------
   STEP 3: Auto-detect Tasks table & Link -> [dbo].[TaskJobs] via [JobId] FK
   Checks common table names (Tasks, TicketTasks, Ticket_Tasks, SupportTasks, Task)
   or any user table containing 'Task' (excluding TaskJobs & WorkLogs).
   ---------------------------------------------------------------------------- */
DECLARE @TaskSchema NVARCHAR(128), @TaskTable NVARCHAR(128);

SELECT TOP 1
    @TaskSchema = s.name,
    @TaskTable  = t.name
FROM sys.tables t
INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE t.name <> 'TaskJobs'
  AND t.name NOT LIKE '%WorkLog%'
  AND t.name NOT LIKE '%History%'
  AND t.name NOT LIKE '%Comment%'
  AND (
        t.name IN ('Tasks', 'TicketTasks', 'Ticket_Tasks', 'SupportTasks', 'Task', 'tbl_Tasks', 'tblTasks')
        OR t.name LIKE '%Task%'
      )
ORDER BY
    CASE
        WHEN t.name = 'Tasks'        THEN 1
        WHEN t.name = 'TicketTasks'  THEN 2
        WHEN t.name = 'Ticket_Tasks' THEN 3
        WHEN t.name = 'SupportTasks' THEN 4
        WHEN t.name = 'Task'         THEN 5
        ELSE 10
    END;

IF @TaskTable IS NOT NULL
BEGIN
    DECLARE @FullTaskTable NVARCHAR(300) = QUOTENAME(@TaskSchema) + N'.' + QUOTENAME(@TaskTable);
    DECLARE @FkName NVARCHAR(200)        = N'FK_' + @TaskTable + N'_TaskJobs';
    DECLARE @IxName NVARCHAR(200)        = N'IX_' + @TaskTable + N'_JobId';
    DECLARE @AlterSql NVARCHAR(MAX);

    IF COL_LENGTH(@FullTaskTable, 'JobId') IS NULL
    BEGIN
        SET @AlterSql = N'ALTER TABLE ' + @FullTaskTable + N' ADD JobId NVARCHAR(50) NULL;';
        EXEC sp_executesql @AlterSql;
    END

    IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = @FkName)
    BEGIN
        SET @AlterSql = N'ALTER TABLE ' + @FullTaskTable + N' WITH CHECK ADD CONSTRAINT ' + QUOTENAME(@FkName) + N' FOREIGN KEY (JobId) REFERENCES dbo.TaskJobs(JobId);';
        EXEC sp_executesql @AlterSql;
    END

    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = @IxName AND object_id = OBJECT_ID(@FullTaskTable))
    BEGIN
        SET @AlterSql = N'CREATE INDEX ' + QUOTENAME(@IxName) + N' ON ' + @FullTaskTable + N' (JobId);';
        EXEC sp_executesql @AlterSql;
    END

    PRINT N'SUCCESS: Linked ' + @FullTaskTable + N'.JobId -> dbo.TaskJobs(JobId).';
END
ELSE
BEGIN
    PRINT N'WARNING: No Tasks table found automatically. Run SELECT name FROM sys.tables ORDER BY name; and link JobId manually.';
END
GO

/* ----------------------------------------------------------------------------
   STEP 4: Seed Starter Predefined Jobs (Idempotent)
   ---------------------------------------------------------------------------- */
DECLARE @YearStr VARCHAR(4) = CAST(YEAR(GETUTCDATE()) AS VARCHAR(4));

;WITH SeedJobs AS
(
    SELECT 'JOB-' + @YearStr + '-00000001' AS JobId, N'Requirement Analysis & Issue Investigation' AS JobTitle, N'ALL'                    AS TicketCategory UNION ALL
    SELECT 'JOB-' + @YearStr + '-00000002',          N'Bug Reproduction & Root Cause Analysis',                 N'Bug / Defect'                           UNION ALL
    SELECT 'JOB-' + @YearStr + '-00000003',          N'Backend API / Business Logic Fix',                       N'Bug / Defect'                           UNION ALL
    SELECT 'JOB-' + @YearStr + '-00000004',          N'Frontend UI / Layout Adjustment',                        N'Feature / Enhancement'                  UNION ALL
    SELECT 'JOB-' + @YearStr + '-00000005',          N'Database Query / Stored Procedure Update',               N'Database / Data Fix'                    UNION ALL
    SELECT 'JOB-' + @YearStr + '-00000006',          N'Report / PDF / Export Layout Fix',                       N'Report / Export'                        UNION ALL
    SELECT 'JOB-' + @YearStr + '-00000007',          N'Data Patch / Migration & Verification',                  N'Database / Data Fix'                    UNION ALL
    SELECT 'JOB-' + @YearStr + '-00000008',          N'Permission / Role Access Configuration',                 N'Access / Permission'                    UNION ALL
    SELECT 'JOB-' + @YearStr + '-00000009',          N'QA & Regression Testing',                                N'Bug / Defect'                           UNION ALL
    SELECT 'JOB-' + @YearStr + '-00000010',          N'UAT Support & Client Demo',                              N'Feature / Enhancement'                  UNION ALL
    SELECT 'JOB-' + @YearStr + '-00000011',          N'Staging / Live Deployment & Release',                    N'Deployment / Server'                    UNION ALL
    SELECT 'JOB-' + @YearStr + '-00000012',          N'Server / IIS / Network Configuration',                   N'Deployment / Server'                    UNION ALL
    SELECT 'JOB-' + @YearStr + '-00000013',          N'Performance & Query Optimization',                       N'Database / Data Fix'                    UNION ALL
    SELECT 'JOB-' + @YearStr + '-00000014',          N'Documentation & User Training',                          N'Support / Consultation'                 UNION ALL
    SELECT 'JOB-' + @YearStr + '-00000015',          N'Client Follow-up & Closure Confirmation',                N'ALL'
)
INSERT INTO dbo.TaskJobs (JobId, JobTitle, TicketCategory, IsActive, CreatedBy)
SELECT s.JobId, s.JobTitle, s.TicketCategory, 1, 'SYSTEM'
FROM SeedJobs s
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.TaskJobs j
    WHERE j.JobId = s.JobId
       OR (LOWER(j.JobTitle) = LOWER(s.JobTitle) AND LOWER(j.TicketCategory) = LOWER(s.TicketCategory))
);
GO

/* ----------------------------------------------------------------------------
   STEP 5: Stored Procedure [dbo].[sp_job_operations]
   Matches ApiService APIDataAccParms signature!
   ---------------------------------------------------------------------------- */
CREATE OR ALTER PROCEDURE dbo.sp_job_operations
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
    @p_Desc10  NVARCHAR(MAX)  = NULL,
    -- Direct SSMS / legacy aliases
    @ProcID    NVARCHAR(50)   = NULL,
    @parm01    NVARCHAR(500)  = NULL,
    @parm02    NVARCHAR(500)  = NULL,
    @parm03    NVARCHAR(500)  = NULL,
    @parm04    NVARCHAR(500)  = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET @ProcID = COALESCE(NULLIF(@ProcID, ''), @p_ProcID);
    SET @parm01 = COALESCE(NULLIF(@parm01, ''), @p_Desc01);
    SET @parm02 = COALESCE(NULLIF(@parm02, ''), @p_Desc02);
    SET @parm03 = COALESCE(NULLIF(@parm03, ''), @p_Desc03);
    SET @parm04 = COALESCE(NULLIF(@parm04, ''), @p_Desc04);

    -- 1. List Jobs (optionally filtered by TicketCategory @parm01, or ALL when @parm02 = 'ALL')
    IF @ProcID = 'GET_JOBS'
    BEGIN
        SELECT
            j.JobId          AS job_id,
            j.JobTitle       AS job_title,
            j.TicketCategory AS ticket_category,
            j.Description    AS description,
            j.IsActive       AS is_active,
            j.CreatedBy      AS created_by,
            j.CreatedAt      AS created_at
        FROM dbo.TaskJobs j
        WHERE j.IsActive = 1
          AND (
                ISNULL(@parm02, '') = 'ALL'
                OR NULLIF(LTRIM(RTRIM(@parm01)), '') IS NULL
                OR LOWER(j.TicketCategory) = LOWER(LTRIM(RTRIM(@parm01)))
                OR LOWER(j.TicketCategory) IN ('all', 'general')
              )
        ORDER BY
            CASE WHEN LOWER(j.TicketCategory) = LOWER(ISNULL(@parm01, '')) THEN 0
                 WHEN LOWER(j.TicketCategory) IN ('all', 'general') THEN 1
                 ELSE 2 END,
            j.JobId ASC;
        RETURN;
    END

    -- 2. Create New Dynamic Job (Auto-generates JOB-YYYY-00000001)
    IF @ProcID = 'CREATE_JOB'
    BEGIN
        DECLARE @Title    NVARCHAR(250) = LTRIM(RTRIM(ISNULL(@parm01, '')));
        DECLARE @Category NVARCHAR(100) = ISNULL(NULLIF(LTRIM(RTRIM(@parm02)), ''), 'General');
        DECLARE @Desc     NVARCHAR(500) = LTRIM(RTRIM(ISNULL(@parm03, '')));
        DECLARE @By       NVARCHAR(100) = LTRIM(RTRIM(ISNULL(@parm04, '')));

        IF @Title = ''
        BEGIN
            SELECT CAST(0 AS BIT) AS success, N'Job title is required.' AS error;
            RETURN;
        END

        IF EXISTS (
            SELECT 1 FROM dbo.TaskJobs
            WHERE IsActive = 1
              AND LOWER(JobTitle) = LOWER(@Title)
              AND LOWER(TicketCategory) = LOWER(@Category)
        )
        BEGIN
            SELECT CAST(0 AS BIT) AS success, N'This job already exists under the selected category.' AS error;
            RETURN;
        END

        DECLARE @Prefix NVARCHAR(20) = 'JOB-' + CAST(YEAR(GETUTCDATE()) AS NVARCHAR(4)) + '-';
        DECLARE @NextSeq INT = ISNULL((
            SELECT MAX(TRY_CAST(SUBSTRING(JobId, LEN(@Prefix) + 1, 20) AS INT))
            FROM dbo.TaskJobs
            WHERE JobId LIKE @Prefix + '%'
        ), 0) + 1;

        DECLARE @NewJobId NVARCHAR(50) = @Prefix + RIGHT('00000000' + CAST(@NextSeq AS NVARCHAR(20)), 8);

        INSERT INTO dbo.TaskJobs (JobId, JobTitle, TicketCategory, Description, IsActive, CreatedBy)
        VALUES (@NewJobId, @Title, @Category, NULLIF(@Desc, ''), 1, NULLIF(@By, ''));

        SELECT
            CAST(1 AS BIT) AS success,
            @NewJobId      AS job_id,
            @Title         AS job_title,
            @Category      AS ticket_category,
            @Desc          AS description;
        RETURN;
    END

    -- 3. Soft-Delete / Deactivate a Job
    IF @ProcID = 'TOGGLE_JOB'
    BEGIN
        UPDATE dbo.TaskJobs
        SET IsActive = CASE WHEN IsActive = 1 THEN 0 ELSE 1 END
        WHERE JobId = @parm01;

        SELECT CAST(1 AS BIT) AS success;
        RETURN;
    END
END
GO

/* ============================================================================
   STEP 6: Reference Patch Snippets for Existing [dbo].[sp_ticket_operations]
   ----------------------------------------------------------------------------
   A) Inside CREATE_TICKET:
      Save Ticket Category from @parm09 (or @Desc01):
        DECLARE @TicketCategory NVARCHAR(100) = ISNULL(NULLIF(LTRIM(RTRIM(@parm09)), ''), ISNULL(NULLIF(LTRIM(RTRIM(@Desc01)), ''), 'General'));
        -- Include [Category] = @TicketCategory in INSERT INTO dbo.Tickets (...)

   B) Inside CREATE_TASK:
      Link task to dbo.TaskJobs via @parm06 (or @Desc01):
        DECLARE @LinkedJobId NVARCHAR(50) = NULLIF(LTRIM(RTRIM(COALESCE(NULLIF(@parm06, ''), @Desc01))), '');
        IF @LinkedJobId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM dbo.TaskJobs WHERE JobId = @LinkedJobId)
            SET @LinkedJobId = NULL;
        -- Include [JobId] = @LinkedJobId in INSERT INTO dbo.Tasks (...)

   C) Inside GET_TICKET_DETAILS & GET_TICKETS:
      - Return t.Category AS category on ticket rows.
      - Join LEFT JOIN dbo.TaskJobs j ON j.JobId = tk.JobId on linked tasks
        and include tk.JobId AS job_id, j.JobTitle AS job_title, j.TicketCategory AS job_category!
   ============================================================================ */
