using System;
using System.Linq;
using System.Web.Http;

using Rock.Model;
using Rock.Utility;

namespace com.razayya.ProjectManagement.Rest
{
    /// <summary>
    /// Adds the board card check to Rock's API when Rock starts.
    /// </summary>
    public class BoardCardSecurityStartup : IRockStartup
    {
        public int StartupOrder => 0;

        public void OnStartup()
        {
            // An error here would stop the other plugins' startup steps, so log it instead.
            try
            {
                var filters = GlobalConfiguration.Configuration.Filters;

                if ( !filters.Any( f => f.Instance is BoardCardSecurityFilter ) )
                {
                    filters.Add( new BoardCardSecurityFilter() );
                }
            }
            catch ( Exception ex )
            {
                ExceptionLogService.LogException( new Exception( "The project board card check could not be turned on.", ex ) );
            }
        }
    }
}
