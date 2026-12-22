using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Linq;

using Rock.Data;
using Rock.Model;
using Rock.Security;
using Rock.Web.Cache;

namespace com.razayya.ProjectManagement.Services
{
    /// <summary>
    /// Keeps the security rules of locked projects (View, Edit and Comment limited to Rock
    /// Administration, the requester and the assignees) in step with the project's people.
    /// The rules themselves are worked out by the stored procedure, so the import script and
    /// this code always write the same lock. Rock keeps security in a cache that it only
    /// refreshes when told to, so every change here is followed by a refresh of that project.
    /// Files attached to a locked project are limited to the same people. While Lock All Project
    /// Files is on, files on every other project are limited to the people who can view it.
    /// </summary>
    public class ProjectLockService
    {
        public const string ProjectEntityTypeName = "com.blueboxmoon.ProjectManagement.Model.Project";

        public const string AttachmentEntityTypeName = "com.blueboxmoon.ProjectManagement.Model.Attachment";

        private static readonly string[] LockActions = { Authorization.VIEW, Authorization.EDIT, "Comment" };

        private readonly RockContext _rockContext;

        public ProjectLockService( RockContext rockContext )
        {
            _rockContext = rockContext;
        }

        /// <summary>
        /// Brings the lock of one project and its files up to date, or every project's when no id is given.
        /// </summary>
        /// <returns>The projects whose rules or files were changed.</returns>
        public List<ProjectLockChange> UpdateLocks( int? projectId = null )
        {
            var changes = _rockContext.Database.SqlQuery<ProjectLockChange>(
                "EXEC [dbo].[_com_razayya_ProjectManagement_spUpdateProjectLocks] @ProjectId",
                new SqlParameter( "@ProjectId", System.Data.SqlDbType.Int ) { Value = ( object ) projectId ?? DBNull.Value } )
                .ToList();

            var entityTypeId = GetProjectEntityTypeId();

            foreach ( var change in changes )
            {
                Refresh( entityTypeId, change.ProjectId );
            }

            // Rock reads a file's parent on every request, so there is nothing to refresh for these.
            changes.AddRange( UpdateFileLocks( projectId ) );

            return changes;
        }

        /// <summary>
        /// Locks the files of one project, or of every project when no id is given.
        /// </summary>
        /// <returns>The projects whose files were changed.</returns>
        public List<ProjectLockChange> UpdateFileLocks( int? projectId = null )
        {
            return _rockContext.Database.SqlQuery<ProjectLockChange>(
                "EXEC [dbo].[_com_razayya_ProjectManagement_spUpdateProjectFileLocks] @ProjectId",
                new SqlParameter( "@ProjectId", System.Data.SqlDbType.Int ) { Value = ( object ) projectId ?? DBNull.Value } )
                .ToList();
        }

        /// <summary>
        /// Gets the project an attachment belongs to.
        /// </summary>
        public int? GetAttachmentProjectId( int attachmentId )
        {
            return _rockContext.Database.SqlQuery<int?>(
                "SELECT [ProjectId] FROM [dbo].[_com_blueboxmoon_ProjectManagement_Attachment] WHERE [Id] = @AttachmentId",
                new SqlParameter( "@AttachmentId", attachmentId ) )
                .FirstOrDefault();
        }

        /// <summary>
        /// Refreshes any locked project whose rules in Rock's security cache differ from the
        /// database. This happens when the rules were written by a SQL script, such as an import.
        /// </summary>
        /// <returns>The ids of the projects that were refreshed.</returns>
        public List<int> RefreshStaleLocks()
        {
            var entityTypeId = GetProjectEntityTypeId();
            var refreshed = new List<int>();

            var projectIds = _rockContext.Database.SqlQuery<int>(
                "SELECT [ProjectId] FROM [dbo].[_com_razayya_ProjectManagement_fnLockedProjects]()" ).ToList();

            var rulesByProject = new AuthService( _rockContext ).Queryable()
                .Where( a => a.EntityTypeId == entityTypeId && a.EntityId.HasValue && LockActions.Contains( a.Action ) )
                .Select( a => new { EntityId = a.EntityId.Value, a.Action, a.Order, a.Id } )
                .ToList()
                .ToLookup( a => a.EntityId );

            foreach ( var projectId in projectIds )
            {
                var isStale = LockActions.Any( action =>
                {
                    var saved = rulesByProject[projectId]
                        .Where( r => r.Action == action )
                        .OrderBy( r => r.Order ).ThenBy( r => r.Id )
                        .Select( r => r.Id );

                    var cached = Authorization.AuthRules( entityTypeId, projectId, action ).Select( r => r.Id );

                    return !saved.SequenceEqual( cached );
                } );

                if ( isStale )
                {
                    Refresh( entityTypeId, projectId );
                    refreshed.Add( projectId );
                }
            }

            return refreshed;
        }

        private void Refresh( int entityTypeId, int projectId )
        {
            foreach ( var action in LockActions )
            {
                Authorization.RefreshAction( entityTypeId, projectId, action );
            }
        }

        private static int GetProjectEntityTypeId()
        {
            var entityTypeId = EntityTypeCache.GetId( ProjectEntityTypeName );

            if ( !entityTypeId.HasValue )
            {
                throw new InvalidOperationException( "The Project Management plugin is not installed, so projects can't be locked." );
            }

            return entityTypeId.Value;
        }
    }

    /// <summary>One project whose lock, or whose files' lock, was added, changed or removed.</summary>
    public class ProjectLockChange
    {
        public int ProjectId { get; set; }

        public string Change { get; set; }
    }
}
