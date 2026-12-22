using System.ComponentModel;
using System.Linq;
using System.Text;

using com.razayya.ProjectManagement.Services;

using Rock.Data;
using Rock.Jobs;

namespace com.razayya.ProjectManagement.Jobs
{
    /// <summary>
    /// Safety net for the project lock. Locks normally update as a project is saved, so any
    /// project this job has to correct is one that was open, or had the wrong people, until now.
    /// </summary>
    [DisplayName( "Check Project Locks" )]
    [Description( "Finds projects of the Locked Project Types that have no lock, a lock that doesn't match their requester and assignees, or attached files that aren't locked, and corrects them." )]
    public class CheckProjectLocks : RockJob
    {
        public override void Execute()
        {
            using ( var rockContext = new RockContext() )
            {
                var service = new ProjectLockService( rockContext );
                var changes = service.UpdateLocks();
                var refreshed = service.RefreshStaleLocks();

                var sb = new StringBuilder();

                foreach ( var group in changes.GroupBy( c => c.Change ).OrderBy( g => g.Key ) )
                {
                    sb.AppendLine( $"{group.Key}: {group.Count():N0} ({FormatIds( group.Select( c => c.ProjectId ) )})" );
                }

                if ( refreshed.Any() )
                {
                    sb.AppendLine( $"Security refreshed: {refreshed.Count:N0} ({FormatIds( refreshed )})" );
                }

                Result = sb.Length > 0 ? sb.ToString().Trim() : "Every project lock and file lock is up to date.";
            }
        }

        private static string FormatIds( System.Collections.Generic.IEnumerable<int> ids )
        {
            var list = ids.OrderBy( i => i ).ToList();

            return "projects " + string.Join( ", ", list.Take( 25 ) ) + ( list.Count > 25 ? ", ..." : string.Empty );
        }
    }
}
