using Rock.Plugin;

namespace com.razayya.ProjectManagement.Migrations
{
    /// <summary>Adds the automation triggers that run the project lock.</summary>
    internal static class LockTriggerHelper
    {
        /// <summary>SQL for an Entity Change trigger that fires when a record of this type is added or changed.</summary>
        public static string EntityChangeConfigurationSql( string entityTypeName )
        {
            return "SELECT '{\"entityType\":\"' + LOWER( CAST( [Guid] AS NVARCHAR(36) ) ) + '\",\"triggeredOn\":\"3\",\"filterMode\":\"0\"}' FROM [EntityType] WHERE [Name] = '" + entityTypeName + "'";
        }

        /// <summary>Adds a trigger, with the Update Project Lock event on it, unless it's already there.</summary>
        public static void AddTriggerWithLock( Migration migration, string triggerGuid, string eventGuid, string name, string description, string triggerComponentGuid, string configurationSql )
        {
            migration.Sql( $@"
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
