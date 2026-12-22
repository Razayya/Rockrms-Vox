using Rock.Plugin;

namespace com.razayya.ProjectManagement.Migrations
{
    /// <summary>
    /// Lets the file lock cover every project type, not only the Locked Project Types. It's off
    /// until the Lock All Project Files global attribute is turned on, because files used outside
    /// their project (a web page, an email) have to be copied out first.
    /// </summary>
    [MigrationNumber( 3, "1.16.0" )]
    public class LockAllProjectFiles : Migration
    {
        public override void Up()
        {
            RockMigrationHelper.AddGlobalAttribute(
                Rock.SystemGuid.FieldType.BOOLEAN,
                string.Empty,
                string.Empty,
                "Lock All Project Files",
                "When on, a file attached to any project opens only for people who can view that project. When off, that applies only to the Locked Project Types. The Check Project Locks job applies a change on its next run.",
                0,
                "False",
                SystemGuid.Attribute.LOCK_ALL_PROJECT_FILES,
                "com_razayya_LockAllProjectFiles",
                false );

            Sql( $@"
CREATE OR ALTER PROCEDURE [dbo].[_com_razayya_ProjectManagement_spUpdateProjectFileLocks]
    @ProjectId INT = NULL,   -- one project, or NULL for every project
    @ReportOnly BIT = 0      -- 1 = list the projects with files that should be locked but are open, and change nothing
AS
BEGIN
    /*
        A locked file has its project as its parent record, so it opens only for people who can view
        that project. Files on projects of the Locked Project Types are always locked. Files on every
        other project are locked while the Lock All Project Files global attribute is on; turning it
        off and running this again opens them as before.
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
    FROM [dbo].[_com_razayya_ProjectManagement_fnLockedProjects]() lp
    UNION
    SELECT p.[Id]
    FROM [dbo].[_com_blueboxmoon_ProjectManagement_Project] p
    WHERE EXISTS (
        SELECT 1
        FROM [Attribute] a
        LEFT JOIN [AttributeValue] av ON av.[AttributeId] = a.[Id] AND av.[EntityId] IS NULL
        WHERE a.[Guid] = '{SystemGuid.Attribute.LOCK_ALL_PROJECT_FILES}'
            AND COALESCE( NULLIF( av.[Value], '' ), a.[DefaultValue] ) IN ( 'True', 'Yes', '1' ) );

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

            Sql( $@"
UPDATE [AutomationTrigger]
SET [Description] = 'Limits a file attached to a locked project, or to any project while Lock All Project Files is on, to the people who can view the project. Don''t turn this off: the file would open for anyone with the link until the Check Project Locks job runs.'
WHERE [Guid] = '{SystemGuid.AutomationTrigger.PROJECT_FILE_ATTACHED}';" );
        }

        public override void Down()
        {
            // Without the setting the procedure covers only the Locked Project Types, so running it opens the rest.
            RockMigrationHelper.DeleteAttribute( SystemGuid.Attribute.LOCK_ALL_PROJECT_FILES );
            Sql( "EXEC [dbo].[_com_razayya_ProjectManagement_spUpdateProjectFileLocks];" );
        }
    }
}
