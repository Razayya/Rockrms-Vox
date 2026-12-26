using Rock.Plugin;

namespace com.razayya.ProjectManagement.Migrations
{
    /// <summary>
    /// Extends the project lock to attached files. Rock only checks who is asking for a file when
    /// the file's type or its parent record calls for it, and project attachments do neither, so
    /// they open for anyone with the link. Making the locked project the file's parent means the
    /// file can be opened only by people who can view that project.
    /// </summary>
    [MigrationNumber( 2, "1.16.0" )]
    public class AddProjectFileLocks : Migration
    {
        public override void Up()
        {
            Sql( @"
CREATE OR ALTER PROCEDURE [dbo].[_com_razayya_ProjectManagement_spUpdateProjectFileLocks]
    @ProjectId INT = NULL,   -- one project, or NULL for every project
    @ReportOnly BIT = 0      -- 1 = list the locked projects with files that are open and change nothing
AS
BEGIN
    /*
        A file attached to a locked project gets that project as its parent record. When the project
        moves to a type that isn't locked, the parent is cleared and the file opens as before.
        Takes effect at once: Rock reads the parent from the database on every request.

        Files in comments are covered too, because the plugin records them as attachments.
    */
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @EntityTypeId INT = ( SELECT [Id] FROM [EntityType] WHERE [Name] = 'com.blueboxmoon.ProjectManagement.Model.Project' );

    IF @EntityTypeId IS NULL
    BEGIN
        RAISERROR( 'Project file locks: the project entity type was not found.', 16, 1 );
        RETURN;
    END

    SELECT lp.[ProjectId] INTO #Locked
    FROM [dbo].[_com_razayya_ProjectManagement_fnLockedProjects]() lp;

    -- Every file to change. A file on two locked projects keeps whichever it already has.
    SELECT x.[BinaryFileId], x.[ProjectId], x.[NewParentId]
    INTO #Fix
    FROM (
        SELECT a.[BinaryFileId],
            COALESCE( MAX( CASE WHEN a.[ProjectId] = @ProjectId THEN a.[ProjectId] END ), MIN( a.[ProjectId] ) ) AS [ProjectId],
            COALESCE( MAX( CASE WHEN a.[ProjectId] = @ProjectId THEN a.[ProjectId] END ), MIN( a.[ProjectId] ) ) AS [NewParentId]
        FROM [dbo].[_com_blueboxmoon_ProjectManagement_Attachment] a
        INNER JOIN #Locked l ON l.[ProjectId] = a.[ProjectId]
        INNER JOIN [BinaryFile] bf ON bf.[Id] = a.[BinaryFileId]
        WHERE NOT EXISTS (
            SELECT 1
            FROM [dbo].[_com_blueboxmoon_ProjectManagement_Attachment] a2
            INNER JOIN #Locked l2 ON l2.[ProjectId] = a2.[ProjectId]
            WHERE a2.[BinaryFileId] = bf.[Id] AND bf.[ParentEntityTypeId] = @EntityTypeId AND bf.[ParentEntityId] = a2.[ProjectId] )
        GROUP BY a.[BinaryFileId]

        UNION ALL

        SELECT DISTINCT a.[BinaryFileId], bf.[ParentEntityId], CAST( NULL AS INT )
        FROM [dbo].[_com_blueboxmoon_ProjectManagement_Attachment] a
        INNER JOIN [BinaryFile] bf ON bf.[Id] = a.[BinaryFileId]
        WHERE bf.[ParentEntityTypeId] = @EntityTypeId
            AND NOT EXISTS ( SELECT 1 FROM #Locked l WHERE l.[ProjectId] = bf.[ParentEntityId] )
            AND NOT EXISTS (
                SELECT 1
                FROM [dbo].[_com_blueboxmoon_ProjectManagement_Attachment] a2
                INNER JOIN #Locked l2 ON l2.[ProjectId] = a2.[ProjectId]
                WHERE a2.[BinaryFileId] = a.[BinaryFileId] )
    ) x
    WHERE @ProjectId IS NULL OR x.[ProjectId] = @ProjectId;

    IF @ReportOnly = 0
    BEGIN
        UPDATE bf
        SET bf.[ParentEntityTypeId] = CASE WHEN f.[NewParentId] IS NULL THEN NULL ELSE @EntityTypeId END,
            bf.[ParentEntityId] = f.[NewParentId]
        FROM [BinaryFile] bf
        INNER JOIN #Fix f ON f.[BinaryFileId] = bf.[Id];
    END

    SELECT f.[ProjectId],
        CASE WHEN f.[NewParentId] IS NULL THEN 'Files unlocked' ELSE 'Files locked' END AS [Change],
        COUNT( * ) AS [Files]
    FROM #Fix f
    WHERE @ReportOnly = 0 OR f.[NewParentId] IS NOT NULL
    GROUP BY f.[ProjectId], CASE WHEN f.[NewParentId] IS NULL THEN 'Files unlocked' ELSE 'Files locked' END;
END
" );

            // An attachment is saved on its own, without saving its project.
            LockTriggerHelper.AddTriggerWithLock(
                this,
                SystemGuid.AutomationTrigger.PROJECT_FILE_ATTACHED,
                SystemGuid.AutomationEvent.PROJECT_FILE_ATTACHED_LOCK,
                "Project Lock - File Attached",
                "Limits a file attached to a locked project to that project's people. Don't turn this off: the file would open for anyone with the link until the Check Project Locks job runs.",
                SystemGuid.EntityType.ENTITY_CHANGE_TRIGGER,
                LockTriggerHelper.EntityChangeConfigurationSql( "com.blueboxmoon.ProjectManagement.Model.Attachment" ) );

            Sql( $@"
UPDATE [ServiceJob]
SET [Description] = 'Finds projects of the Locked Project Types that have no lock, a lock that doesn''t match their requester and assignees, or attached files that aren''t locked, and corrects them.'
WHERE [Guid] = '{SystemGuid.ServiceJob.CHECK_PROJECT_LOCKS}'" );
        }

        public override void Down()
        {
            Sql( $@"
DELETE FROM [AutomationEvent] WHERE [Guid] = '{SystemGuid.AutomationEvent.PROJECT_FILE_ATTACHED_LOCK}';
DELETE FROM [AutomationTrigger] WHERE [Guid] = '{SystemGuid.AutomationTrigger.PROJECT_FILE_ATTACHED}';
UPDATE bf
SET bf.[ParentEntityTypeId] = NULL, bf.[ParentEntityId] = NULL
FROM [BinaryFile] bf
INNER JOIN [dbo].[_com_blueboxmoon_ProjectManagement_Attachment] a ON a.[BinaryFileId] = bf.[Id]
WHERE bf.[ParentEntityTypeId] = ( SELECT [Id] FROM [EntityType] WHERE [Name] = 'com.blueboxmoon.ProjectManagement.Model.Project' );
DROP PROCEDURE IF EXISTS [dbo].[_com_razayya_ProjectManagement_spUpdateProjectFileLocks];" );
        }
    }
}
