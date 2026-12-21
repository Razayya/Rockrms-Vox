using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Web.Http.Controllers;
using System.Web.Http.Filters;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Rock;
using Rock.Data;
using Rock.Model;
using Rock.Rest;
using Rock.Security;
using Rock.Utility;
using Rock.Web.Cache;

using Authorization = Rock.Security.Authorization;

namespace com.razayya.ProjectManagement.Rest
{
    /// <summary>
    /// Refuses to move or remove a project board card for a person who cannot edit the board.
    /// The Project Management plugin (8.0.1) checks this when a card is added, but not when one
    /// is moved or removed. The rule here is the plugin's own: Edit or Administrate on the board.
    /// Anything that cannot be worked out is refused.
    /// </summary>
    public class BoardCardSecurityFilter : ActionFilterAttribute
    {
        private const string BoardViewBlockName = "com.blueboxmoon.ProjectManagement.Blocks.ProjectBoardView";

        private const string BoardEntityName = "com.blueboxmoon.ProjectManagement.Model.ProjectBoard";

        private const string CardBoardSql = @"
SELECT col.[ProjectBoardId]
FROM [_com_blueboxmoon_ProjectManagement_ProjectBoardCard] c
INNER JOIN [_com_blueboxmoon_ProjectManagement_ProjectBoardColumn] col ON col.[Id] = c.[ProjectBoardColumnId]
WHERE c.[Guid] = @Guid OR c.[Id] = @Id";

        private const string ColumnBoardSql = @"
SELECT col.[ProjectBoardId]
FROM [_com_blueboxmoon_ProjectManagement_ProjectBoardColumn] col
WHERE col.[Guid] = @Guid OR col.[Id] = @Id";

        public override void OnActionExecuting( HttpActionContext actionContext )
        {
            // Every API request comes through here, so leave as early as possible.
            var actionName = GetArgument( actionContext, "actionName" );
            var isMove = string.Equals( actionName, "MoveCard", StringComparison.OrdinalIgnoreCase );
            var isRemove = string.Equals( actionName, "RemoveCard", StringComparison.OrdinalIgnoreCase );

            if ( !isMove && !isRemove )
            {
                return;
            }

            try
            {
                if ( !IsBoardViewBlock( GetArgument( actionContext, "blockGuid" ) ) )
                {
                    return;
                }

                if ( !CanEditBoards( actionContext, isMove ) )
                {
                    var message = isMove
                        ? "You are not authorized to move cards on this project board."
                        : "You are not authorized to remove cards from this project board.";

                    actionContext.Response = actionContext.Request.CreateErrorResponse( HttpStatusCode.Forbidden, message );
                }
            }
            catch ( Exception ex )
            {
                ExceptionLogService.LogException( new Exception( "The project board card check failed, so the change was refused.", ex ) );
                actionContext.Response = actionContext.Request.CreateErrorResponse( HttpStatusCode.InternalServerError, "The card could not be changed." );
            }
        }

        /// <summary>
        /// Whether the person can edit the board of every card and column named in the request.
        /// </summary>
        private static bool CanEditBoards( HttpActionContext actionContext, bool isMove )
        {
            var person = ( actionContext.ControllerContext.Controller as ApiControllerBase )?.RockRequestContext?.CurrentPerson;

            if ( person == null )
            {
                return false;
            }

            using ( var rockContext = new RockContext() )
            {
                var boardIds = new HashSet<int>();

                if ( !AddBoardIds( rockContext, CardBoardSql, GetValues( actionContext, "cardId" ), boardIds ) )
                {
                    return false;
                }

                if ( isMove && !AddBoardIds( rockContext, ColumnBoardSql, GetValues( actionContext, "targetColumnId" ), boardIds ) )
                {
                    return false;
                }

                var boardEntityTypeId = EntityTypeCache.GetId( BoardEntityName );

                return boardEntityTypeId.HasValue && boardIds.All( id =>
                {
                    var board = Reflection.GetIEntityForEntityType( boardEntityTypeId.Value, id, rockContext ) as ISecured;

                    return board != null
                        && ( board.IsAuthorized( Authorization.EDIT, person ) || board.IsAuthorized( Authorization.ADMINISTRATE, person ) );
                } );
            }
        }

        /// <summary>
        /// Adds the board of each key. False when there are no keys or one of them is not found.
        /// </summary>
        private static bool AddBoardIds( RockContext rockContext, string sql, List<string> keys, HashSet<int> boardIds )
        {
            foreach ( var key in keys )
            {
                var guid = key.AsGuidOrNull();
                var id = guid.HasValue ? null : IdHasher.Instance.GetId( key ) ?? key.AsIntegerOrNull();

                if ( !guid.HasValue && !id.HasValue )
                {
                    return false;
                }

                var found = rockContext.Database.SqlQuery<int>(
                    sql,
                    new SqlParameter( "@Guid", System.Data.SqlDbType.UniqueIdentifier ) { Value = ( object ) guid ?? DBNull.Value },
                    new SqlParameter( "@Id", System.Data.SqlDbType.Int ) { Value = ( object ) id ?? DBNull.Value } )
                    .ToList();

                if ( !found.Any() )
                {
                    return false;
                }

                boardIds.UnionWith( found );
            }

            return keys.Any();
        }

        /// <summary>
        /// Every value the request gives for a parameter. Rock lets the query string override the
        /// body and compares names with this same comparer, so both places have to be read.
        /// </summary>
        private static List<string> GetValues( HttpActionContext actionContext, string name )
        {
            var comparer = StringComparer.InvariantCultureIgnoreCase;

            var values = actionContext.Request.GetQueryNameValuePairs()
                .Where( q => comparer.Equals( q.Key, name ) )
                .Select( q => q.Value ?? string.Empty )
                .ToList();

            var body = GetArgument( actionContext, "parameters" );

            if ( body.IsNotNullOrWhiteSpace() )
            {
                using ( var reader = new JsonTextReader( new StringReader( body ) ) { DateParseHandling = DateParseHandling.None } )
                {
                    if ( JToken.ReadFrom( reader ) is JObject json )
                    {
                        values.AddRange( json.Properties()
                            .Where( p => comparer.Equals( p.Name, name ) )
                            .Select( p => p.Value.ToString() ) );
                    }
                }
            }

            return values;
        }

        private static bool IsBoardViewBlock( string blockGuid )
        {
            var guid = blockGuid.AsGuidOrNull();
            var entityTypeId = guid.HasValue ? BlockCache.Get( guid.Value )?.BlockType?.EntityTypeId : null;

            return entityTypeId.HasValue && EntityTypeCache.Get( entityTypeId.Value )?.Name == BoardViewBlockName;
        }

        private static string GetArgument( HttpActionContext actionContext, string name )
        {
            return actionContext.ActionArguments.TryGetValue( name, out var value ) ? value?.ToString() : null;
        }
    }
}
