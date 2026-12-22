using System;
using System.Data.SqlClient;
using System.Linq;
using System.Threading.Tasks;
using System.Web;

using Microsoft.Owin;

using Owin;

using Rock;
using Rock.Data;
using Rock.Model;
using Rock.Utility;
using Rock.Web.Cache;

using com.razayya.ProjectManagement.Services;

namespace com.razayya.ProjectManagement.Rest
{
    /// <summary>
    /// Project comments and emails link to files on the public website address, but staff sign in on
    /// the internal one, and a sign-in on one doesn't count on the other. A locked project file asked
    /// for on the public address by someone who isn't signed in there is sent to the internal address,
    /// where the same check decides whether it opens.
    /// </summary>
    public class ProjectFileRedirectStartup : IRockOwinStartup
    {
        private static readonly string[] FileHandlers = { "/GetFile.ashx", "/GetImage.ashx" };

        public int StartupOrder => 0;

        public void OnStartup( IAppBuilder app )
        {
            app.Use( async ( IOwinContext context, Func<Task> next ) =>
            {
                var url = GetRedirectUrl( context.Request );

                if ( url == null )
                {
                    await next();
                    return;
                }

                context.Response.Headers.Set( "Cache-Control", "no-store" );
                context.Response.Redirect( url );
            } );
        }

        private static string GetRedirectUrl( IOwinRequest request )
        {
            if ( !FileHandlers.Contains( request.Path.Value, StringComparer.OrdinalIgnoreCase ) || !request.Method.Equals( "GET", StringComparison.OrdinalIgnoreCase ) )
            {
                return null;
            }

            try
            {
                if ( HttpContext.Current?.User?.Identity?.IsAuthenticated == true )
                {
                    return null;
                }

                var globalAttributes = GlobalAttributesCache.Get();

                if ( !Uri.TryCreate( globalAttributes.GetValue( "PublicApplicationRoot" ), UriKind.Absolute, out var publicRoot )
                    || !Uri.TryCreate( globalAttributes.GetValue( "InternalApplicationRoot" ), UriKind.Absolute, out var internalRoot )
                    || !request.Uri.Host.Equals( publicRoot.Host, StringComparison.OrdinalIgnoreCase )
                    || publicRoot.Host.Equals( internalRoot.Host, StringComparison.OrdinalIgnoreCase )
                    || !IsLockedProjectFile( request.Query["guid"].AsGuidOrNull(), request.Query["id"].AsIntegerOrNull() ) )
                {
                    return null;
                }

                return internalRoot.GetLeftPart( UriPartial.Authority ) + request.Path.Value + request.QueryString.ToUriComponent();
            }
            catch ( Exception ex )
            {
                // Without the redirect Rock's own check still applies, so the file stays locked.
                ExceptionLogService.LogException( new Exception( "A project file link could not be checked for a redirect.", ex ) );
                return null;
            }
        }

        private static bool IsLockedProjectFile( Guid? fileGuid, int? fileId )
        {
            var projectEntityTypeId = EntityTypeCache.GetId( ProjectLockService.ProjectEntityTypeName );

            if ( !projectEntityTypeId.HasValue || ( !fileGuid.HasValue && !fileId.HasValue ) )
            {
                return false;
            }

            using ( var rockContext = new RockContext() )
            {
                return rockContext.Database.SqlQuery<int>(
                    fileGuid.HasValue
                        ? "SELECT COUNT(*) FROM [BinaryFile] WHERE [Guid] = @File AND [ParentEntityTypeId] = @EntityTypeId"
                        : "SELECT COUNT(*) FROM [BinaryFile] WHERE [Id] = @File AND [ParentEntityTypeId] = @EntityTypeId",
                    new SqlParameter( "@File", fileGuid.HasValue ? ( object ) fileGuid.Value : fileId.Value ),
                    new SqlParameter( "@EntityTypeId", projectEntityTypeId.Value ) )
                    .First() > 0;
            }
        }
    }
}
