using System;
using System.Collections.Generic;
using System.ComponentModel;

using com.razayya.ProjectManagement.Services;

using Rock.Core.Automation;
using Rock.Data;
using Rock.Model;
using Rock.Net;
using Rock.ViewModels.Controls;

namespace com.razayya.ProjectManagement.Automation
{
    /// <summary>
    /// Automation event that locks the project passed by the trigger to its own people. When the
    /// trigger passes an attachment, only that project's files are locked. Projects whose type
    /// isn't in the Locked Project Types global attribute are left alone.
    /// </summary>
    [DisplayName( "Update Project Lock" )]
    [Description( "Limits a project to Rock Administration, its requester and its assignees when its type is one of the Locked Project Types." )]
    [Rock.SystemGuid.EntityTypeGuid( SystemGuid.EntityType.LOCK_PROJECT_EVENT )]
    public class LockProjectEvent : AutomationEventComponent
    {
        public override string IconCssClass => "ti ti-lock";

        public override string GetEventName( Dictionary<string, string> privateConfiguration, RockContext rockContext )
        {
            return "Update Project Lock";
        }

        public override string GetEventDescription( Dictionary<string, string> privateConfiguration, RockContext rockContext )
        {
            return "Limits the project to Rock Administration, its requester and its assignees.";
        }

        public override AutomationEventExecutor CreateExecutor( int automationEventId, Dictionary<string, string> privateConfiguration, RockContext rockContext )
        {
            return new LockProjectExecutor();
        }

        public override DynamicComponentDefinitionBag GetComponentDefinition( Dictionary<string, string> privateConfiguration, RockContext rockContext, RockRequestContext requestContext )
        {
            return new DynamicComponentDefinitionBag
            {
                Url = requestContext.ResolveRockUrl( "~/Plugins/com_razayya/ProjectManagement/lockProjectEvent.js" ),
                Options = new Dictionary<string, string>()
            };
        }
    }

    internal class LockProjectExecutor : AutomationEventExecutor
    {
        public override void Execute( AutomationRequest request )
        {
            var entity = request.Entity;

            if ( entity == null || entity.Id == 0 )
            {
                return;
            }

            var isAttachment = entity.TypeName == ProjectLockService.AttachmentEntityTypeName;

            if ( !isAttachment && entity.TypeName != ProjectLockService.ProjectEntityTypeName )
            {
                return;
            }

            try
            {
                using ( var rockContext = new RockContext() )
                {
                    var service = new ProjectLockService( rockContext );

                    if ( !isAttachment )
                    {
                        service.UpdateLocks( entity.Id );
                        return;
                    }

                    var projectId = service.GetAttachmentProjectId( entity.Id );

                    if ( projectId.HasValue )
                    {
                        service.UpdateFileLocks( projectId );
                    }
                }
            }
            catch ( Exception ex )
            {
                // Rock discards errors thrown by automation events, so record it here. The
                // Check Project Locks job retries the project on its next run.
                ExceptionLogService.LogException( new Exception( $"{( isAttachment ? "Project attachment" : "Project" )} {entity.Id} could not be locked to its project's people. The Check Project Locks job will retry it.", ex ) );
            }
        }
    }
}
