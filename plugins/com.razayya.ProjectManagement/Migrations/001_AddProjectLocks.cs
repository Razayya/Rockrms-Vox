using Rock.Plugin;

namespace com.razayya.ProjectManagement.Migrations
{
    /// <summary>
    /// Adds the project lock: the setting that says which project types are locked, the functions
    /// and procedure that work out and write the rules, the two automation triggers that run it as
    /// a project is saved, and the job that corrects anything the triggers missed. Nothing is
    /// locked until a project type is added to the Locked Project Types global attribute.
    /// </summary>
    [MigrationNumber( 1, "1.16.0" )]
    public class AddProjectLocks : Migration
    {
        public override void Up()
        {
            RockMigrationHelper.AddGlobalAttribute(
                Rock.SystemGuid.FieldType.TEXT,
                string.Empty,
                string.Empty,
                "Locked Project Types",
                "The Guids of the Project Management project types, separated by commas, whose projects are each limited to Rock Administration, the requester and the assignees.",
                0,
                string.Empty,
                SystemGuid.Attribute.LOCKED_PROJECT_TYPES,
                "com_razayya_LockedProjectTypes",
                false );

            // The projects whose type is locked.
            Sql( $@"
CREATE OR ALTER FUNCTION [dbo].[_com_razayya_ProjectManagement_fnLockedProjects]()
RETURNS TABLE
AS
RETURN
    SELECT p.[Id] AS [ProjectId], p.[ProjectTypeId]
    FROM [dbo].[_com_blueboxmoon_ProjectManagement_Project] p
    INNER JOIN [dbo].[_com_blueboxmoon_ProjectManagement_ProjectType] pt ON pt.[Id] = p.[ProjectTypeId]
    WHERE pt.[Guid] IN (
        SELECT TRY_CAST( LTRIM( RTRIM( s.[value] ) ) AS UNIQUEIDENTIFIER )
        FROM [dbo].[Attribute] a
        LEFT JOIN [dbo].[AttributeValue] av ON av.[AttributeId] = a.[Id] AND av.[EntityId] IS NULL
        CROSS APPLY STRING_SPLIT( COALESCE( av.[Value], a.[DefaultValue], '' ), ',' ) s
        WHERE a.[Guid] = '{SystemGuid.Attribute.LOCKED_PROJECT_TYPES}'
    )
" );

            // The requester and assignees of each locked project.
            Sql( @"
CREATE OR ALTER FUNCTION [dbo].[_com_razayya_ProjectManagement_fnLockedProjectPeople]()
RETURNS TABLE
AS
RETURN
    SELECT x.[ProjectId], pa.[PersonId], MIN( x.[PersonAliasId] ) AS [PersonAliasId]
    FROM (
        SELECT lp.[ProjectId], p.[RequestedByPersonAliasId] AS [PersonAliasId]
        FROM [dbo].[_com_razayya_ProjectManagement_fnLockedProjects]() lp
        INNER JOIN [dbo].[_com_blueboxmoon_ProjectManagement_Project] p ON p.[Id] = lp.[ProjectId]
        UNION ALL
        SELECT lp.[ProjectId], a.[PersonAliasId]
        FROM [dbo].[_com_razayya_ProjectManagement_fnLockedProjects]() lp
        INNER JOIN [dbo].[_com_blueboxmoon_ProjectManagement_ProjectAssignee] a ON a.[ProjectId] = lp.[ProjectId]
    ) x
    INNER JOIN [dbo].[PersonAlias] pa ON pa.[Id] = x.[PersonAliasId]
    GROUP BY x.[ProjectId], pa.[PersonId]
" );

            // Locked projects a person must not see. For pages that read projects with SQL, which
            // don't go through Rock's security. It doesn't depend on the lock having been written.
            Sql( $@"
CREATE OR ALTER FUNCTION [dbo].[_com_razayya_ProjectManagement_fnHiddenProjects]( @PersonId INT )
RETURNS TABLE
AS
RETURN
    SELECT lp.[ProjectId]
    FROM [dbo].[_com_razayya_ProjectManagement_fnLockedProjects]() lp
    WHERE NOT EXISTS (
            SELECT 1
            FROM [dbo].[_com_razayya_ProjectManagement_fnLockedProjectPeople]() pp
            WHERE pp.[ProjectId] = lp.[ProjectId] AND pp.[PersonId] = @PersonId )
        AND NOT EXISTS (
            SELECT 1
            FROM [dbo].[GroupMember] gm
            INNER JOIN [dbo].[Group] g ON g.[Id] = gm.[GroupId]
            WHERE g.[Guid] = '{Rock.SystemGuid.Group.GROUP_ADMINISTRATORS}' AND gm.[PersonId] = @PersonId
                AND gm.[GroupMemberStatus] = 1 AND gm.[IsArchived] = 0 )
" );

            Sql( $@"
CREATE OR ALTER PROCEDURE [dbo].[_com_razayya_ProjectManagement_spUpdateProjectLocks]
    @ProjectId INT = NULL,   -- one project, or NULL for every project
    @ReportOnly BIT = 0      -- 1 = list every locked project with its status and change nothing
AS
BEGIN
    /*
        Locked project: View, Edit and Comment are allowed to Rock Administration, the requester and
        the assignees, then denied to everyone else. The lock owns all three actions on these
        projects, so rules added by hand are replaced; add the person as an assignee instead.
        A project that moves to a type that isn't locked loses only the rules written here.

        Returns the projects that changed. Rock doesn't see rules written by SQL until its security
        cache is refreshed: the plugin does that itself, and after calling this from a script, run
        the Check Project Locks job.
    */
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Key NVARCHAR(100) = N'com.razayya.ProjectLock';
    DECLARE @EntityTypeId INT = ( SELECT [Id] FROM [EntityType] WHERE [Name] = 'com.blueboxmoon.ProjectManagement.Model.Project' );
    DECLARE @AdminGroupId INT = ( SELECT [Id] FROM [Group] WHERE [Guid] = '{Rock.SystemGuid.Group.GROUP_ADMINISTRATORS}' );
    DECLARE @Now DATETIME = CAST( SYSDATETIMEOFFSET() AT TIME ZONE 'Eastern Standard Time' AS DATETIME );

    IF @EntityTypeId IS NULL OR @AdminGroupId IS NULL
    BEGIN
        RAISERROR( 'Project locks: the project entity type or the Rock Administration group was not found.', 16, 1 );
        RETURN;
    END

    BEGIN TRANSACTION;

    -- One writer at a time, so two saves of the same project can't both add rules.
    DECLARE @Lock INT;
    EXEC @Lock = sp_getapplock @Resource = N'com.razayya.ProjectLock', @LockMode = 'Exclusive', @LockTimeout = 15000;
    IF @Lock < 0
    BEGIN
        ROLLBACK TRANSACTION;
        RAISERROR( 'Project locks: another update is still running.', 16, 1 );
        RETURN;
    END

    SELECT lp.[ProjectId] INTO #Locked
    FROM [dbo].[_com_razayya_ProjectManagement_fnLockedProjects]() lp
    WHERE @ProjectId IS NULL OR lp.[ProjectId] = @ProjectId;

    SELECT pp.[ProjectId], pp.[PersonId], pp.[PersonAliasId],
        CAST( ROW_NUMBER() OVER ( PARTITION BY pp.[ProjectId] ORDER BY pp.[PersonId] ) AS INT ) AS [Rank]
    INTO #People
    FROM [dbo].[_com_razayya_ProjectManagement_fnLockedProjectPeople]() pp
    WHERE @ProjectId IS NULL OR pp.[ProjectId] = @ProjectId;

    SELECT r.[ProjectId], act.[Action], r.[Rank], r.[AllowOrDeny], r.[SpecialRole], r.[GroupId], r.[PersonId], r.[PersonAliasId]
    INTO #Want
    FROM (
        SELECT l.[ProjectId], 0 AS [Rank], 'A' AS [AllowOrDeny], 0 AS [SpecialRole], @AdminGroupId AS [GroupId], CAST( NULL AS INT ) AS [PersonId], CAST( NULL AS INT ) AS [PersonAliasId]
        FROM #Locked l
        UNION ALL
        SELECT pp.[ProjectId], pp.[Rank], 'A', 0, NULL, pp.[PersonId], pp.[PersonAliasId]
        FROM #People pp
        UNION ALL
        SELECT l.[ProjectId], 1 + COUNT( pp.[PersonId] ), 'D', 1, NULL, NULL, NULL
        FROM #Locked l
        LEFT JOIN #People pp ON pp.[ProjectId] = l.[ProjectId]
        GROUP BY l.[ProjectId]
    ) r
    CROSS JOIN ( VALUES ( N'View' ), ( N'Edit' ), ( N'Comment' ) ) act( [Action] );

    SELECT a.[Id], a.[EntityId] AS [ProjectId], a.[Action], a.[AllowOrDeny], a.[SpecialRole], a.[GroupId], pa.[PersonId], a.[ForeignKey],
        CAST( ROW_NUMBER() OVER ( PARTITION BY a.[EntityId], a.[Action] ORDER BY a.[Order], a.[Id] ) - 1 AS INT ) AS [Rank],
        CASE WHEN l.[ProjectId] IS NULL THEN 0 ELSE 1 END AS [IsLockedType]
    INTO #Have
    FROM [Auth] a
    LEFT JOIN #Locked l ON l.[ProjectId] = a.[EntityId]
    LEFT JOIN [PersonAlias] pa ON pa.[Id] = a.[PersonAliasId]
    WHERE a.[EntityTypeId] = @EntityTypeId AND a.[EntityId] IS NOT NULL AND a.[Action] IN ( N'View', N'Edit', N'Comment' )
        AND ( @ProjectId IS NULL OR a.[EntityId] = @ProjectId )
        AND ( a.[ForeignKey] = @Key OR l.[ProjectId] IS NOT NULL );

    -- Locked projects whose saved rules aren't exactly the wanted ones.
    SELECT d.[ProjectId],
        CASE WHEN EXISTS ( SELECT 1 FROM #Have h WHERE h.[ProjectId] = d.[ProjectId] AND h.[Action] = N'View' AND h.[AllowOrDeny] = 'D' AND h.[SpecialRole] = 1 )
            THEN 'Wrong people' ELSE 'Not locked' END AS [Problem]
    INTO #Fix
    FROM (
        SELECT DISTINCT COALESCE( w.[ProjectId], h.[ProjectId] ) AS [ProjectId]
        FROM #Want w
        FULL OUTER JOIN #Have h
            ON h.[ProjectId] = w.[ProjectId] AND h.[Action] = w.[Action] AND h.[Rank] = w.[Rank]
            AND h.[AllowOrDeny] = w.[AllowOrDeny] AND h.[SpecialRole] = w.[SpecialRole]
            AND ISNULL( h.[GroupId], 0 ) = ISNULL( w.[GroupId], 0 ) AND ISNULL( h.[PersonId], 0 ) = ISNULL( w.[PersonId], 0 )
        WHERE w.[ProjectId] IS NULL OR h.[ProjectId] IS NULL
    ) d
    INNER JOIN #Locked l ON l.[ProjectId] = d.[ProjectId];

    IF @ReportOnly = 1
    BEGIN
        COMMIT TRANSACTION; -- nothing was changed; a rollback would undo the caller's work too

        SELECT l.[ProjectId], COALESCE( f.[Problem], 'Locked' ) AS [Status]
        FROM #Locked l
        LEFT JOIN #Fix f ON f.[ProjectId] = l.[ProjectId]
        ORDER BY CASE WHEN f.[ProjectId] IS NULL THEN 1 ELSE 0 END, l.[ProjectId] DESC;
        RETURN;
    END

    DELETE a
    FROM [Auth] a
    INNER JOIN #Have h ON h.[Id] = a.[Id]
    LEFT JOIN #Fix f ON f.[ProjectId] = h.[ProjectId]
    WHERE f.[ProjectId] IS NOT NULL OR h.[IsLockedType] = 0;

    INSERT INTO [Auth] ( [EntityTypeId], [EntityId], [Order], [Action], [AllowOrDeny], [SpecialRole], [GroupId], [PersonAliasId], [Guid], [CreatedDateTime], [ModifiedDateTime], [ForeignKey] )
    SELECT @EntityTypeId, w.[ProjectId], w.[Rank], w.[Action], w.[AllowOrDeny], w.[SpecialRole], w.[GroupId], w.[PersonAliasId], NEWID(), @Now, @Now, @Key
    FROM #Want w
    INNER JOIN #Fix f ON f.[ProjectId] = w.[ProjectId];

    COMMIT TRANSACTION;

    SELECT f.[ProjectId], CASE f.[Problem] WHEN 'Not locked' THEN 'Locked' ELSE 'People updated' END AS [Change]
    FROM #Fix f
    UNION ALL
    SELECT DISTINCT h.[ProjectId], 'Unlocked'
    FROM #Have h
    WHERE h.[IsLockedType] = 0;
END
" );

            RockMigrationHelper.UpdateEntityType(
                "com.razayya.ProjectManagement.Automation.LockProjectEvent",
                "Update Project Lock",
                "com.razayya.ProjectManagement.Automation.LockProjectEvent, com.razayya.ProjectManagement, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
                false,
                false,
                SystemGuid.EntityType.LOCK_PROJECT_EVENT );

            // Rock only registers automation parts when someone opens the automation settings page, so
            // the Project Management plugin's trigger may not be in the database yet.
            RockMigrationHelper.UpdateEntityType(
                "com.blueboxmoon.ProjectManagement.Automation.Triggers.ProjectAssignmentChangedTrigger",
                "Project Assignment Changed",
                "com.blueboxmoon.ProjectManagement.Automation.Triggers.ProjectAssignmentChangedTrigger, com.blueboxmoon.ProjectManagement",
                false,
                false,
                SystemGuid.EntityType.BBM_PROJECT_ASSIGNMENT_CHANGED_TRIGGER );

            // A saved project covers new projects and a change of type or requester. Assignees are
            // link rows without an entity of their own, so they need the plugin's own trigger.
            AddTriggerWithLock(
                SystemGuid.AutomationTrigger.PROJECT_SAVED,
                SystemGuid.AutomationEvent.PROJECT_SAVED_LOCK,
                "Project Lock - Project Saved",
                "Updates the project lock when a project is added or changed. Don't turn this off: locked projects would stay open to all staff until the Check Project Locks job runs.",
                SystemGuid.EntityType.ENTITY_CHANGE_TRIGGER,
                "SELECT '{\"entityType\":\"' + LOWER( CAST( [Guid] AS NVARCHAR(36) ) ) + '\",\"triggeredOn\":\"3\",\"filterMode\":\"0\"}' FROM [EntityType] WHERE [Name] = 'com.blueboxmoon.ProjectManagement.Model.Project'" );

            AddTriggerWithLock(
                SystemGuid.AutomationTrigger.PROJECT_ASSIGNEES_CHANGED,
                SystemGuid.AutomationEvent.PROJECT_ASSIGNEES_CHANGED_LOCK,
                "Project Lock - Assignees Changed",
                "Updates the project lock when someone is assigned to or removed from a project. Don't turn this off: people removed from a locked project would keep access until the Check Project Locks job runs.",
                SystemGuid.EntityType.BBM_PROJECT_ASSIGNMENT_CHANGED_TRIGGER,
                "SELECT '{\"changeType\":\"2\"}'" );

            Sql( $@"
IF NOT EXISTS ( SELECT 1 FROM [ServiceJob] WHERE [Guid] = '{SystemGuid.ServiceJob.CHECK_PROJECT_LOCKS}' )
BEGIN
    INSERT INTO [ServiceJob] (
        [IsSystem], [IsActive], [Name], [Description], [Class], [CronExpression],
        [NotificationStatus], [Guid], [CreatedDateTime], [ModifiedDateTime], [EnableHistory], [HistoryCount]
    ) VALUES (
        0, 0,
        'Check Project Locks',
        'Finds projects of the Locked Project Types that have no lock, or a lock that doesn''t match their requester and assignees, and corrects them.',
        'com.razayya.ProjectManagement.Jobs.CheckProjectLocks',
        '0 0/5 * 1/1 * ? *',
        1,
        '{SystemGuid.ServiceJob.CHECK_PROJECT_LOCKS}',
        GETDATE(), GETDATE(), 1, 500
    );
END" );
        }

        public override void Down()
        {
            Sql( $@"
DELETE FROM [Auth] WHERE [ForeignKey] = N'com.razayya.ProjectLock';
DELETE FROM [AutomationEvent] WHERE [Guid] IN ( '{SystemGuid.AutomationEvent.PROJECT_SAVED_LOCK}', '{SystemGuid.AutomationEvent.PROJECT_ASSIGNEES_CHANGED_LOCK}' );
DELETE FROM [AutomationTrigger] WHERE [Guid] IN ( '{SystemGuid.AutomationTrigger.PROJECT_SAVED}', '{SystemGuid.AutomationTrigger.PROJECT_ASSIGNEES_CHANGED}' );
DELETE FROM [ServiceJob] WHERE [Guid] = '{SystemGuid.ServiceJob.CHECK_PROJECT_LOCKS}';
DROP PROCEDURE IF EXISTS [dbo].[_com_razayya_ProjectManagement_spUpdateProjectLocks];
DROP FUNCTION IF EXISTS [dbo].[_com_razayya_ProjectManagement_fnHiddenProjects];
DROP FUNCTION IF EXISTS [dbo].[_com_razayya_ProjectManagement_fnLockedProjectPeople];
DROP FUNCTION IF EXISTS [dbo].[_com_razayya_ProjectManagement_fnLockedProjects];" );

            RockMigrationHelper.DeleteAttribute( SystemGuid.Attribute.LOCKED_PROJECT_TYPES );
        }

        private void AddTriggerWithLock( string triggerGuid, string eventGuid, string name, string description, string triggerComponentGuid, string configurationSql )
        {
            Sql( $@"
DECLARE @TriggerComponentId INT = ( SELECT [Id] FROM [EntityType] WHERE [Guid] = '{triggerComponentGuid}' );
DECLARE @EventComponentId INT = ( SELECT [Id] FROM [EntityType] WHERE [Guid] = '{SystemGuid.EntityType.LOCK_PROJECT_EVENT}' );
DECLARE @Configuration NVARCHAR(MAX) = ( {configurationSql} );

IF @TriggerComponentId IS NULL OR @EventComponentId IS NULL OR @Configuration IS NULL
BEGIN
    RAISERROR( 'Project locks: the automation parts of Rock or the Project Management plugin were not found.', 16, 1 );
    RETURN;
END

IF NOT EXISTS ( SELECT 1 FROM [AutomationTrigger] WHERE [Guid] = '{triggerGuid}' )
BEGIN
    INSERT INTO [AutomationTrigger] ( [Name], [Description], [IsActive], [ComponentEntityTypeId], [ComponentConfigurationJson], [CreatedDateTime], [ModifiedDateTime], [Guid] )
    VALUES ( '{name}', '{description.Replace( "'", "''" )}', 1, @TriggerComponentId, @Configuration, GETDATE(), GETDATE(), '{triggerGuid}' );
END

IF NOT EXISTS ( SELECT 1 FROM [AutomationEvent] WHERE [Guid] = '{eventGuid}' )
BEGIN
    INSERT INTO [AutomationEvent] ( [AutomationTriggerId], [IsActive], [Order], [ComponentEntityTypeId], [ComponentConfigurationJson], [CreatedDateTime], [ModifiedDateTime], [Guid] )
    SELECT [Id], 1, 0, @EventComponentId, '{{}}', GETDATE(), GETDATE(), '{eventGuid}'
    FROM [AutomationTrigger] WHERE [Guid] = '{triggerGuid}';
END" );
        }
    }
}
