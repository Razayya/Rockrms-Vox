// <copyright>
// Copyright by BEMA Software Services
//
// Licensed under the Rock Community License (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
// http://www.rockrms.com/license
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
// </copyright>
//
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Drawing;
using System.Linq;
using System.Web.Http;
using Ical.Net.CalendarComponents;
using Rock;
using Rock.Data;
using Rock.Enums;
using Rock.Model;
using Rock.Rest.Filters;
using Rock.Security;
using Rock.Web.Cache;

namespace com.razayya.GroupFinder.Controllers
{
    /// <summary>
    /// The controller class for the GroupTools
    /// </summary>
    [RoutePrefix( "api/com_razayya/GroupFinder" )]

    public class RazayyaGroupFinderController : Rock.Rest.ApiControllerBase
    {

        #region API Calls
        [Authenticate, Secured]
        [System.Web.Http.Route( "GetGroupsInformationV4" )]
        public IQueryable<GroupInformation> GetGroupsInformationV4(
            string groupTypeIds = "",
            string campusIds = "",
            string parentGroupIds = "",
            string meetingDays = "",
            string categoryIds = "",
            string age = "",
            string zipCode = "",
            double milesFrom = 5,
            int? offset = null,
            int? limit = null,
            int characterLimit = 150,
            string keywords = "",
            bool showPrivateGroups = false,
            bool showInactiveGroups = false,
            string optionalFilterAttributeKey = null,
            string optionalFilterIds = null,
            string alternateCategoryKey = null,
            string secondaryCategoryAttributeKey = null,
            string secondaryCategoryFilterIds = null,
            bool includeGroupsWithoutCampus = false,
            bool limitByCapacity = false,
            bool includePendingMembersInGroupCapacity = false,
            bool calculateCapacityByPerson = false,
            bool includeGroupsWithoutCapacity = false,
            string requestedAttributeIds = "",
            string defaultColor = "#428bca",
            string groupTypeDefinedValueId = "",
            string groupIds = "",
            bool skipLeaders = false,
            bool skipMeetingLocations = false,
            bool skipGroupMemberCount = false,
            bool skipLifeStage = false,
            bool skipSchedule = false,
            bool skipCategories = false,
            bool useDefinedValues = true)
        {
            var currentPerson = GetPerson();

            var rockContext = new RockContext();
            var groupInfoList = new List<GroupInformation>();
            var definedValueService = new DefinedValueService( rockContext );
            int entityTypeId = EntityTypeCache.GetId( typeof( Group ) ) ?? 0;

            var qryOptions = new GroupQueryOptions
            {
                GroupTypeIds = groupTypeIds,
                GroupIds = groupIds,
                CampusIds = campusIds,
                ParentGroupIds = parentGroupIds,
                MeetingDays = meetingDays,
                Age = age,
                Keywords = keywords,
                Zipcode = zipCode,
                milesFrom = milesFrom,
                CategoryKey = alternateCategoryKey.IsNotNullOrWhiteSpace() ? alternateCategoryKey : "Category",
                CategoryIds = categoryIds,
                OptionalFilterAttributeKey = optionalFilterAttributeKey,
                OptionalFilterIds = optionalFilterIds,
                SecondaryCategoryAttributeKey = secondaryCategoryAttributeKey,
                SecondaryCategoryFilterIds = secondaryCategoryFilterIds,
                GrabDefinedValues = useDefinedValues,

                ShowPrivateGroups = showPrivateGroups,
                ShowInactiveGroups = showInactiveGroups,
                IncludeGroupsWithoutCampus = includeGroupsWithoutCampus,
                LimitByCapacity = limitByCapacity,
                IncludePendingMembersInGroupCapacity = includePendingMembersInGroupCapacity,
                CalculateCapacityByPerson = calculateCapacityByPerson,
                IncludeGroupsWithoutCapacity = includeGroupsWithoutCapacity,

                SkipLeaders = skipLeaders,
                SkipMeetingLocations = skipMeetingLocations,
                SkipGroupMemberCount = skipGroupMemberCount,
                SkipLifeStage = skipLifeStage,
                SkipSchedule = skipSchedule,
                SkipCategories = skipCategories
            };

            if ( groupTypeDefinedValueId.IsNotNullOrWhiteSpace() )
            {
                var definedValueId = groupTypeDefinedValueId.AsInteger();
                var definedValue = definedValueService.Get( definedValueId );
                if ( definedValue != null )
                {
                    definedValue.LoadAttributes();
                    var definedValueGroupTypes = definedValue.GetAttributeValue( "GroupTypes" );
                    var definedValueSortByGroupTypeOrder = definedValue.GetAttributeValue( "PrimarySortByType" ).AsBoolean();
                    if ( definedValueGroupTypes.IsNotNullOrWhiteSpace() && definedValueGroupTypes.SplitDelimitedValues().AsIntegerList().Any() )
                    {
                        qryOptions.GroupTypeIds = definedValueGroupTypes;
                    }

                    if ( definedValueSortByGroupTypeOrder )
                    {
                        qryOptions.SortByGroupTypeOrder = true;
                    }
                }
            }

            IQueryable<Group> qry = FilterGroups( rockContext, currentPerson, qryOptions );

            var parameters = new Dictionary<string, object>();
            parameters.Add( "GroupTypeIds", qryOptions.GroupTypeIds );
            parameters.Add( "CategoryKey", qryOptions.CategoryKey );
            parameters.Add( "SortByGroupTypeOrder", qryOptions.SortByGroupTypeOrder ? 1 : 0 );
            parameters.Add( "GroupIds", qry.Select( g => g.Id ).ToList().AsDelimited( "," ) );
            var query = @" Create table #CategoryAttributeIdTable (CategoryId Int)
                                Insert into #CategoryAttributeIdTable
                                Select a.Id 
                                from Attribute a 
                                Join EntityType et on et.Id = a.EntityTypeId 
                                Where [Key] = @CategoryKey 
                                and et.Name = 'Rock.Model.Group';

                        With GroupTypeOrder as (
                        Select *, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) as GroupTypeOrder from ufnUtility_CsvToTable(@GroupTypeIds)
                        )
                        Select g.Id
	                        , g.Name
                            , Case When @SortByGroupTypeOrder = 1 then gto.GroupTypeOrder else 0 end as GroupTypeSortOrder
	                        , Case When av.Value like '%99BC9586-3C23-4BE4-BEB3-2285FBBCD1C9%' then 1 else 0 end as IsFeatured
	                        , Case When av.Value like '%3F3EFCE6-8DEB-4F3E-A6F8-E9E6FE3A1852%' then 1 else 0 end as IsNew
                        From [Group] g
                        Join GroupTypeOrder gto on gto.Item = g.GroupTypeId
                        Left Join AttributeValue av on av.EntityId = g.Id and av.AttributeId in (Select CategoryId from #CategoryAttributeIdTable)
                        Where g.Id in (Select value from string_split(@GroupIds,','))
                        Order By GroupTypeSortOrder, IsFeatured desc, IsNew desc, g.Name ";

            var sortingTableQry = DbService.GetDataTable( query, CommandType.Text, parameters, 30 ).AsEnumerable().AsQueryable();

            if ( offset.HasValue )
            {
                sortingTableQry = sortingTableQry.Skip( offset.Value );
            }

            if ( limit.HasValue )
            {
                sortingTableQry = sortingTableQry.Take( limit.Value );
            }

            var sortingTableList = sortingTableQry.Select( s => new GroupSortInfo
            {
                GroupId = s["Id"].ToStringSafe().AsInteger(),
                SortOrder = s["GroupTypeSortOrder"].ToStringSafe().AsInteger(),
                IsFeatured = s["IsFeatured"].ToStringSafe().AsBoolean( false ),
                IsNew = s["IsNew"].ToStringSafe().AsBoolean( false ),
            } ).ToList();

            var selectedGroupIds = sortingTableList.Select( s => s.GroupId ).ToList();

            qry = qry.Where( g => selectedGroupIds.Contains( g.Id ) );

            var requestedAttributeIdList = requestedAttributeIds.SplitDelimitedValues().AsIntegerList();
            Dictionary<string, AttributeInformation> requestedAttributeList = new Dictionary<string, AttributeInformation>();
            Dictionary<string, AttributeCache> attributeCacheList = new Dictionary<string, AttributeCache>();
            foreach ( var requestedAttributeId in requestedAttributeIdList )
            {
                var requestedAttribute = GetAttributeInformation( currentPerson, requestedAttributeId );
                if ( requestedAttribute.Key != null )
                {
                    requestedAttributeList.AddOrReplace( requestedAttribute.Key, requestedAttribute );
                    attributeCacheList.AddOrReplace( requestedAttribute.Key, AttributeCache.Get( requestedAttribute.Id ) );
                }
            }

            var groups = qry.ToList();
            var groupDetails = LoadGroupDetails( rockContext, groups );
            foreach ( var group in groups )
            {
                var matchingQry = sortingTableList.Where( s => s.GroupId == group.Id ).FirstOrDefault();

                var groupInfo = new GroupInformation();
                groupInfo.Id = group.Id;
                groupInfo.Guid = group.Guid;
                groupInfo.GroupTypeId = group.GroupTypeId;
                groupInfo.GroupTypeSortOrder = matchingQry != null ? matchingQry.SortOrder : 0;
                groupInfo.CampusId = group.CampusId;
                groupInfo.Campus = group.CampusId.HasValue ? CampusCache.Get( group.CampusId.Value )?.Name : "";
                groupInfo.Name = group.Name;
                groupInfo.Capacity = group.GroupCapacity;

                groupInfo.Description = group.Description.Truncate( characterLimit );
                groupInfo.Color = defaultColor;

                if ( !qryOptions.SkipLeaders )
                {
                    groupInfo.GroupLeaders = GetGroupLeaders( groupDetails.Members[group.Id] );
                }

                if ( !qryOptions.SkipMeetingLocations )
                {
                    groupInfo.MeetingLocations = GetMeetingLocations( groupDetails.Locations[group.Id] );
                }

                if ( !qryOptions.SkipGroupMemberCount )
                {
                    groupInfo.GroupMemberCount = GetGroupMemberCount( qryOptions, groupDetails.Members[group.Id] );
                }

                if ( !qryOptions.SkipSchedule )
                {
                    BuildGroupSchedule( groupDetails.GetSchedule( group ), groupInfo );
                }


                if ( !qryOptions.SkipLifeStage || !qryOptions.SkipCategories || requestedAttributeIdList.Any() )
                {
                    if ( requestedAttributeIdList.Any() )
                    {
                        groupInfo.AttributeValues = GetRequestedAttributeValues( requestedAttributeIds, group, requestedAttributeList, attributeCacheList );
                    }

                    if ( !qryOptions.SkipCategories )
                    {
                        BuildCategories( qryOptions.CategoryKey, group, groupInfo );
                    }

                    if ( !qryOptions.SkipLifeStage )
                    {
                        groupInfo.LifeStage = GetGroupLifeStage( group );
                    }

                }

                groupInfoList.Add( groupInfo );
            }

            var groupInfoListQry = groupInfoList.AsQueryable().OrderBy( g => qryOptions.SortByGroupTypeOrder );
            if ( qryOptions.SortByGroupTypeOrder )
            {
                foreach ( var groupTypeId in qryOptions.GroupTypeIds.SplitDelimitedValues().AsIntegerList() )
                {
                    groupInfoListQry = groupInfoListQry.ThenByDescending( g => g.GroupTypeId == groupTypeId );
                }
            }

            groupInfoListQry = groupInfoListQry
                .OrderBy( g => g.GroupTypeSortOrder )
                .ThenByDescending( g => g.Category == "Featured" )
                .ThenByDescending( g => g.Category == "New" )
                .ThenBy( g => g.Name );


            return groupInfoListQry.AsQueryable();
            ;
        }

        [Authenticate, Secured]
        [System.Web.Http.Route( "GetGroupFinderInformationV4" )]
        public GroupFinderInformation GetGroupFinderInformationV4(
            string groupTypeIds = "",
            string campusIds = "",
            string parentGroupIds = "",
            string meetingDays = "",
            string categoryIds = "",
            string age = "",
            int? offset = null,
            int? limit = null,
            int characterLimit = 150,
            string keywords = "",
            bool showPrivateGroups = false,
            bool showInactiveGroups = false,
            string optionalFilterAttributeKey = null,
            string optionalFilterIds = null,
            string alternateCategoryKey = null,
            string secondaryCategoryAttributeKey = null,
            string secondaryCategoryFilterIds = null,
            bool includeGroupsWithoutCampus = false,
            bool limitByCapacity = false,
            bool includePendingMembersInGroupCapacity = false,
            bool includeGroupsWithoutCapacity = false,
            string groupTypeDefinedValueId = "",
            bool useDefinedValues = true )
        {
            var groupFinderInfo = new GroupFinderInformation();
            groupFinderInfo.Limit = limit;
            groupFinderInfo.Offset = offset;

            var currentPerson = GetPerson();

            var rockContext = new RockContext();
            var groupInfoList = new List<GroupInformation>();
            var definedValueService = new DefinedValueService( rockContext );
            int entityTypeId = EntityTypeCache.GetId( typeof( Group ) ) ?? 0;

            var qryOptions = new GroupQueryOptions
            {
                GroupTypeIds = groupTypeIds,
                CampusIds = campusIds,
                ParentGroupIds = parentGroupIds,
                MeetingDays = meetingDays,
                Age = age,
                Keywords = keywords,

                CategoryKey = alternateCategoryKey.IsNotNullOrWhiteSpace() ? alternateCategoryKey : "Category",
                CategoryIds = categoryIds,
                OptionalFilterAttributeKey = optionalFilterAttributeKey,
                OptionalFilterIds = optionalFilterIds,
                SecondaryCategoryAttributeKey = secondaryCategoryAttributeKey,
                SecondaryCategoryFilterIds = secondaryCategoryFilterIds,
                GrabDefinedValues = useDefinedValues,

                ShowPrivateGroups = showPrivateGroups,
                ShowInactiveGroups = showInactiveGroups,
                IncludeGroupsWithoutCampus = includeGroupsWithoutCampus,
                LimitByCapacity = limitByCapacity,
                IncludePendingMembersInGroupCapacity = includePendingMembersInGroupCapacity,
                IncludeGroupsWithoutCapacity = includeGroupsWithoutCapacity
            };

            if ( groupTypeDefinedValueId.IsNotNullOrWhiteSpace() )
            {
                var definedValueId = groupTypeDefinedValueId.AsInteger();
                var definedValue = definedValueService.Get( definedValueId );
                if ( definedValue != null )
                {
                    definedValue.LoadAttributes();
                    var definedValueGroupTypes = definedValue.GetAttributeValue( "GroupTypes" );
                    var definedValueSortByGroupTypeOrder = definedValue.GetAttributeValue( "PrimarySortByType" ).AsBoolean();
                    if ( definedValueGroupTypes.IsNotNullOrWhiteSpace() && definedValueGroupTypes.SplitDelimitedValues().AsIntegerList().Any() )
                    {
                        qryOptions.GroupTypeIds = definedValueGroupTypes;
                    }

                    if ( definedValueSortByGroupTypeOrder )
                    {
                        qryOptions.SortByGroupTypeOrder = true;
                    }
                }
            }

            IQueryable<Group> qry = FilterGroups( rockContext, currentPerson, qryOptions );

            groupFinderInfo.GroupIds = qry.Select( g => g.Id ).ToList();
            groupFinderInfo.TotalCount = groupFinderInfo.GroupIds.Count();
            groupFinderInfo.GroupIdList = groupFinderInfo.GroupIds.AsDelimited( "," );

            var parameters = new Dictionary<string, object>();
            parameters.Add( "CategoryKey", qryOptions.CategoryKey );
            parameters.Add( "SecondaryCategoryKey", qryOptions.SecondaryCategoryAttributeKey );
            parameters.Add( "GroupIds", groupFinderInfo.GroupIdList );
            var query = @"      Create table #CategoryAttributeIdTable (CategoryId Int)
                                Insert into #CategoryAttributeIdTable
                                Select a.Id 
                                from Attribute a 
                                Join EntityType et on et.Id = a.EntityTypeId 
                                Where [Key] = @CategoryKey 
                                and et.Name = 'Rock.Model.Group'

                                Create Table #SecondaryCategoryAttributeIdTable (CategoryId int)
                                Insert into #SecondaryCategoryAttributeIdTable
                                Select a.Id 
                                from Attribute a 
                                Join EntityType et on et.Id = a.EntityTypeId 
                                Where [Key] = @SecondaryCategoryKey 
                                and et.Name = 'Rock.Model.Group'

                                Select g.Id
		                                ,s.WeeklyDayOfWeek
		                                ,s.iCalendarContent
		                                ,dv1.Guid as CategoryOption
		                                ,dv2.Guid as SecondaryCategoryOption
                                From [Group] g
                                Left Join Schedule s on g.ScheduleId = s.Id
                                Left Join AttributeValue av1 on av1.EntityId = g.Id and av1.AttributeId in (Select CategoryId from #CategoryAttributeIdTable)
								Left Join DefinedValue dv1 on dv1.Guid in (Select try_cast(value as Uniqueidentifier) From String_Split(av1.Value, ','))
                                Left Join AttributeValue av2 on av2.EntityId = g.Id and av2.AttributeId in (Select CategoryId from #SecondaryCategoryAttributeIdTable)
                                Left Join DefinedValue dv2 on dv2.Guid in (Select try_cast(value as Uniqueidentifier) From String_Split(av2.Value, ','))
                                Where g.Id in (Select value from string_split(@GroupIds,','))";

            var optionsQry = DbService.GetDataTable( query, CommandType.Text, parameters, 30 ).AsEnumerable().Select( s => new GroupOptionInfo
            {
                GroupId = s["Id"].ToStringSafe().AsInteger(),
                WeeklyDayOfWeek = s["WeeklyDayOfWeek"].ToStringSafe().AsIntegerOrNull(),
                ICalendarContent = s["iCalendarContent"].ToStringSafe(),
                CategoryOption = s["CategoryOption"].ToStringSafe(),
                SecondaryCategoryOption = s["SecondaryCategoryOption"].ToStringSafe(),
            } ).ToList();

            // Days come from both shapes of schedule: the queryable column, and the RRULE of
            // anything scheduled through iCal. Without the second the dropdown silently omits
            // any day whose groups all happen to be iCal-scheduled.
            var meetingDayValues = optionsQry.Where( g => g.WeeklyDayOfWeek.HasValue ).Select( g => ( DayOfWeek ) g.WeeklyDayOfWeek.Value ).Distinct().ToList();

            foreach ( var day in GetDaysOfWeekFromICalContents( optionsQry.Where( g => !g.WeeklyDayOfWeek.HasValue ).Select( g => g.ICalendarContent ) ) )
            {
                meetingDayValues.Add( day, true );
            }

            groupFinderInfo.MeetingDayOptions = meetingDayValues.OrderBy( w => w ).Select( w => new FilterOption
            {
                Text = w.ConvertToString( true ),
                Value = w.ConvertToInt().ToString()
            } ).ToList();

            var categoryGuids = optionsQry.Where( g => g.CategoryOption != null ).Select( g => g.CategoryOption ).Distinct().ToList().AsGuidList();
            groupFinderInfo.CategoryOptions = definedValueService.GetByGuids( categoryGuids ).OrderBy( dv => dv.Order ).Select( dv => new FilterOption
            {
                Text = dv.Value,
                Value = dv.Id.ToString()
            } ).ToList();

            var secondaryCategoryGuids = optionsQry.Where( g => g.SecondaryCategoryOption != null ).Select( g => g.SecondaryCategoryOption ).Distinct().ToList().AsGuidList();
            groupFinderInfo.SecondaryCategoryOptions = definedValueService.GetByGuids( secondaryCategoryGuids ).OrderBy( dv => dv.Order ).Select( dv => new FilterOption
            {
                Text = dv.Value,
                Value = dv.Id.ToString()
            } ).ToList();

            return groupFinderInfo;
        }

        [Authenticate, Secured]
        [System.Web.Http.Route( "GetGroupsInformationV3" )]
        public GroupFinderInformation GetGroupsInformationV3(
             string groupTypeIds = "",
            string campusIds = "",
            string parentGroupIds = "",
            string meetingDays = "",
            string categoryIds = "",
            string age = "",
            int? offset = null,
            int? limit = null,
            int characterLimit = 150,
            string keywords = "",
            bool showPrivateGroups = false,
            bool showInactiveGroups = false,
            string optionalFilterAttributeKey = null,
            string optionalFilterIds = null,
            string alternateCategoryKey = null,
            string secondaryCategoryAttributeKey = null,
            string secondaryCategoryFilterIds = null,
            bool includeGroupsWithoutCampus = false,
            bool limitByCapacity = false,
            bool includePendingMembersInGroupCapacity = false,
            bool includeGroupsWithoutCapacity = false,
            string requestedAttributeIds = "",
            string defaultColor = "#428bca",
            string groupTypeDefinedValueId = "",
            bool useDefinedValues = true )
        {
            var groupFinderInfo = new GroupFinderInformation();
            groupFinderInfo.Limit = limit;
            groupFinderInfo.Offset = offset;

            var currentPerson = GetPerson();

            var rockContext = new RockContext();
            var groupInfoList = new List<GroupInformation>();
            var definedValueService = new DefinedValueService( rockContext );
            int entityTypeId = EntityTypeCache.GetId( typeof( Group ) ) ?? 0;

            var qryOptions = new GroupQueryOptions
            {
                GroupTypeIds = groupTypeIds,
                CampusIds = campusIds,
                ParentGroupIds = parentGroupIds,
                MeetingDays = meetingDays,
                Age = age,
                Keywords = keywords,

                CategoryKey = alternateCategoryKey.IsNotNullOrWhiteSpace() ? alternateCategoryKey : "Category",
                CategoryIds = categoryIds,
                OptionalFilterAttributeKey = optionalFilterAttributeKey,
                OptionalFilterIds = optionalFilterIds,
                SecondaryCategoryAttributeKey = secondaryCategoryAttributeKey,
                SecondaryCategoryFilterIds = secondaryCategoryFilterIds,
                GrabDefinedValues = useDefinedValues,

                ShowPrivateGroups = showPrivateGroups,
                ShowInactiveGroups = showInactiveGroups,
                IncludeGroupsWithoutCampus = includeGroupsWithoutCampus,
                LimitByCapacity = limitByCapacity,
                IncludePendingMembersInGroupCapacity = includePendingMembersInGroupCapacity,
                IncludeGroupsWithoutCapacity = includeGroupsWithoutCapacity
            };

            if ( groupTypeDefinedValueId.IsNotNullOrWhiteSpace() )
            {
                var definedValueId = groupTypeDefinedValueId.AsInteger();
                var definedValue = definedValueService.Get( definedValueId );
                if ( definedValue != null )
                {
                    definedValue.LoadAttributes();
                    var definedValueGroupTypes = definedValue.GetAttributeValue( "GroupTypes" );
                    var definedValueSortByGroupTypeOrder = definedValue.GetAttributeValue( "PrimarySortByType" ).AsBoolean();
                    if ( definedValueGroupTypes.IsNotNullOrWhiteSpace() && definedValueGroupTypes.SplitDelimitedValues().AsIntegerList().Any() )
                    {
                        qryOptions.GroupTypeIds = definedValueGroupTypes;
                    }

                    if ( definedValueSortByGroupTypeOrder )
                    {
                        qryOptions.SortByGroupTypeOrder = true;
                    }

                }
            }

            IQueryable<Group> qry = FilterGroups( rockContext, currentPerson, qryOptions );

            var categoryValues = new AttributeValueService( rockContext ).Queryable().AsNoTracking()
                .Where( a => a.Attribute.Key == qryOptions.CategoryKey )
                .Where( a => a.Attribute.EntityTypeId == entityTypeId );

            var secondaryCategoryValues = new AttributeValueService( rockContext ).Queryable().AsNoTracking()
                .Where( a => a.Attribute.Key == qryOptions.SecondaryCategoryAttributeKey )
                .Where( a => a.Attribute.EntityTypeId == entityTypeId );

            var groupQry = from g in qry
                           join av in categoryValues on g.Id equals av.EntityId into gav
                           from x in gav.DefaultIfEmpty()
                           join sav in secondaryCategoryValues on g.Id equals sav.EntityId into gsav
                           from sx in gsav.DefaultIfEmpty()
                           select new
                           {
                               Group = g,
                               Categories = x.Value.ToUpper(),
                               SecondaryCategories = sx.Value.ToUpper()
                           };

            var orderedGroupQry = groupQry.OrderBy( g => qryOptions.SortByGroupTypeOrder );
            if ( qryOptions.SortByGroupTypeOrder )
            {
                foreach ( var groupTypeId in qryOptions.GroupTypeIds.SplitDelimitedValues().AsIntegerList() )
                {
                    orderedGroupQry = orderedGroupQry.ThenByDescending( g => g.Group.GroupTypeId == groupTypeId );
                }
            }

            groupQry = orderedGroupQry.ThenByDescending( g => g.Categories.Contains( "99BC9586-3C23-4BE4-BEB3-2285FBBCD1C9" ) )
             .ThenByDescending( g => g.Categories.Contains( "3F3EFCE6-8DEB-4F3E-A6F8-E9E6FE3A1852" ) )
             .ThenBy( g => g.Group.Name )
                .AsQueryable();

            groupFinderInfo.TotalCount = qry.Count();
            // Days come from both shapes of schedule: the queryable column, and the RRULE of
            // anything scheduled through iCal. Without the second the dropdown silently omits
            // any day whose groups all happen to be iCal-scheduled.
            var meetingDayValues = qry.Where( g => g.Schedule.WeeklyDayOfWeek.HasValue ).Select( g => g.Schedule.WeeklyDayOfWeek.Value ).Distinct().ToList();

            var iCalBodies = qry
                .Where( g => g.Schedule.WeeklyDayOfWeek == null && g.Schedule.iCalendarContent != null && g.Schedule.iCalendarContent != string.Empty )
                .Select( g => g.Schedule.iCalendarContent )
                .Distinct()
                .ToList();

            foreach ( var day in GetDaysOfWeekFromICalContents( iCalBodies ) )
            {
                meetingDayValues.Add( day, true );
            }

            groupFinderInfo.MeetingDayOptions = meetingDayValues.OrderBy( w => w ).Select( w => new FilterOption
            {
                Text = w.ConvertToString( true ),
                Value = w.ConvertToInt().ToString()
            } ).ToList();

            var categoryGuids = groupQry.Where( g => g.Categories != null ).Select( g => g.Categories ).Distinct().ToList().SelectMany( c => c.ToStringSafe().Split( ',' ) ).AsGuidList();
            groupFinderInfo.CategoryOptions = definedValueService.GetByGuids( categoryGuids ).Select( dv => new FilterOption
            {
                Text = dv.Value,
                Value = dv.Id.ToString()
            } ).ToList();

            var secondaryCategoryGuids = groupQry.Where( g => g.SecondaryCategories != null ).Select( g => g.SecondaryCategories ).Distinct().ToList().SelectMany( c => c.ToStringSafe().Split( ',' ) ).AsGuidList();
            groupFinderInfo.SecondaryCategoryOptions = definedValueService.GetByGuids( secondaryCategoryGuids ).Select( dv => new FilterOption
            {
                Text = dv.Value,
                Value = dv.Id.ToString()
            } ).ToList();

            if ( offset.HasValue )
            {
                groupQry = groupQry.Skip( offset.Value );
            }

            if ( limit.HasValue )
            {
                groupQry = groupQry.Take( limit.Value );
            }

            var requestedAttributeIdList = requestedAttributeIds.SplitDelimitedValues().AsIntegerList();
            Dictionary<string, AttributeInformation> requestedAttributeList = new Dictionary<string, AttributeInformation>();
            Dictionary<string, AttributeCache> attributeCacheList = new Dictionary<string, AttributeCache>();
            foreach ( var requestedAttributeId in requestedAttributeIdList )
            {
                var requestedAttribute = GetAttributeInformation( currentPerson, requestedAttributeId );
                if ( requestedAttribute.Key != null )
                {
                    requestedAttributeList.AddOrReplace( requestedAttribute.Key, requestedAttribute );
                    attributeCacheList.AddOrReplace( requestedAttribute.Key, AttributeCache.Get( requestedAttribute.Id ) );
                }
            }

            var groups = groupQry.ToList().Select( g => g.Group ).ToList();
            var groupDetails = LoadGroupDetails( rockContext, groups );
            foreach ( var group in groups )
            {
                var groupInfo = new GroupInformation();
                groupInfo.Id = group.Id;
                groupInfo.Guid = group.Guid;
                groupInfo.GroupTypeId = group.GroupTypeId;
                groupInfo.CampusId = group.CampusId;
                groupInfo.Campus = group.CampusId.HasValue ? CampusCache.Get( group.CampusId.Value )?.Name : "";
                groupInfo.Name = group.Name;
                groupInfo.Capacity = group.GroupCapacity;

                groupInfo.Description = group.Description.Truncate( characterLimit );
                groupInfo.Color = defaultColor;

                groupInfo.GroupLeaders = GetGroupLeaders( groupDetails.Members[group.Id] );
                groupInfo.MeetingLocations = GetMeetingLocations( groupDetails.Locations[group.Id] );
                groupInfo.GroupMemberCount = GetGroupMemberCount( qryOptions, groupDetails.Members[group.Id] );
                groupInfo.AttributeValues = GetRequestedAttributeValues( requestedAttributeIds, group, requestedAttributeList, attributeCacheList );
                groupInfo.LifeStage = GetGroupLifeStage( group );

                BuildGroupSchedule( groupDetails.GetSchedule( group ), groupInfo );
                BuildCategories( qryOptions.CategoryKey, group, groupInfo );

                groupInfoList.Add( groupInfo );
            }

            var groupInfoListQry = groupInfoList.AsQueryable().OrderBy( g => qryOptions.SortByGroupTypeOrder );
            if ( qryOptions.SortByGroupTypeOrder )
            {
                foreach ( var groupTypeId in qryOptions.GroupTypeIds.SplitDelimitedValues().AsIntegerList() )
                {
                    groupInfoListQry = groupInfoListQry.ThenByDescending( g => g.GroupTypeId == groupTypeId );
                }
            }

            groupInfoListQry = groupInfoListQry.ThenByDescending( g => g.Category == "Featured" )
                .ThenByDescending( g => g.Category == "New" )
                .ThenBy( g => g.Name );

            groupFinderInfo.Groups = groupInfoListQry.ToList();

            return groupFinderInfo;
        }

        /// <summary>
        /// Gets the groups information.
        /// </summary>
        /// <param name="groupTypeIds">The group type ids.</param>
        /// <param name="campusIds">The campus ids.</param>
        /// <param name="parentGroupIds">The parent group ids.</param>
        /// <param name="meetingDays">The meeting days.</param>
        /// <param name="offset">The offset.</param>
        /// <param name="limit">The limit.</param>
        /// <param name="showPrivateGroups">if set to <c>true</c> [show private groups].</param>
        /// <param name="showInactiveGroups">if set to <c>true</c> [show inactive groups].</param>
        /// <param name="limitByCapacity">if set to <c>true</c> [limit by capacity].</param>
        /// <param name="includePendingMembersInGroupCapacity">if set to <c>true</c> [include pending members in group capacity].</param>
        /// <param name="requestedAttributeIds">The requested attribute ids.</param>
        /// <returns>IQueryable&lt;GroupInformation&gt;.</returns>
        [Authenticate, Secured]
        [System.Web.Http.Route( "GetGroupsInformation" )]
        public IQueryable<GroupInformation> GetGroupsInformationV2(
          string groupTypeIds = "",
          string campusIds = "",
          string parentGroupIds = "",
          string meetingDays = "",
          int? offset = null,
          int? limit = null,
          bool showPrivateGroups = false,
          bool showInactiveGroups = false,
            bool limitByCapacity = false,
          bool includePendingMembersInGroupCapacity = false,
          string requestedAttributeIds = "" )
        {
            var currentPerson = GetPerson();
            var rockContext = new RockContext();
            var groupInfoList = new List<GroupInformation>();
            var definedValueService = new DefinedValueService( rockContext );
            int entityTypeId = EntityTypeCache.GetId( typeof( Group ) ) ?? 0;

            var qryOptions = new GroupQueryOptions
            {
                GroupTypeIds = groupTypeIds,
                CampusIds = campusIds,
                ParentGroupIds = parentGroupIds,
                MeetingDays = meetingDays,

                ShowPrivateGroups = showPrivateGroups,
                ShowInactiveGroups = showInactiveGroups,
                LimitByCapacity = limitByCapacity,
                IncludePendingMembersInGroupCapacity = includePendingMembersInGroupCapacity,
            };

            IQueryable<Group> qry = FilterGroups( rockContext, currentPerson, qryOptions );

            if ( offset.HasValue )
            {
                qry = qry.Skip( offset.Value );
            }

            if ( limit.HasValue )
            {
                qry = qry.Take( limit.Value );
            }

            var requestedAttributeIdList = requestedAttributeIds.SplitDelimitedValues().AsIntegerList();
            Dictionary<string, AttributeInformation> requestedAttributeList = new Dictionary<string, AttributeInformation>();
            Dictionary<string, AttributeCache> attributeCacheList = new Dictionary<string, AttributeCache>();
            foreach ( var requestedAttributeId in requestedAttributeIdList )
            {
                var requestedAttribute = GetAttributeInformation( currentPerson, requestedAttributeId );
                if ( requestedAttribute.Key != null )
                {
                    requestedAttributeList.AddOrReplace( requestedAttribute.Key, requestedAttribute );
                    attributeCacheList.AddOrReplace( requestedAttribute.Key, AttributeCache.Get( requestedAttribute.Id ) );
                }
            }

            var groups = qry.ToList();
            var groupDetails = LoadGroupDetails( rockContext, groups );
            foreach ( var group in groups )
            {
                var groupInfo = new GroupInformation();
                groupInfo.Id = group.Id;
                groupInfo.Guid = group.Guid;
                groupInfo.GroupTypeId = group.GroupTypeId;
                groupInfo.CampusId = group.CampusId;
                groupInfo.Campus = group.CampusId.HasValue ? CampusCache.Get( group.CampusId.Value )?.Name : "";
                groupInfo.Name = group.Name;
                groupInfo.Description = group.Description;
                groupInfo.Capacity = group.GroupCapacity;

                groupInfo.GroupLeaders = GetGroupLeaders( groupDetails.Members[group.Id] );
                groupInfo.MeetingLocations = GetMeetingLocations( groupDetails.Locations[group.Id] );
                groupInfo.GroupMemberCount = GetGroupMemberCount( qryOptions, groupDetails.Members[group.Id] );
                groupInfo.AttributeValues = GetRequestedAttributeValues( requestedAttributeIds, group, requestedAttributeList, attributeCacheList );

                BuildGroupSchedule( groupDetails.GetSchedule( group ), groupInfo );

                groupInfoList.Add( groupInfo );
            }

            var groupInfoQry = groupInfoList.AsQueryable()
                .OrderByDescending( g => g.Name )
                .AsQueryable();

            return groupInfoQry;
        }

        /// <summary>
        /// Gets the groups member count.
        /// </summary>
        /// <param name="groupId">The group identifier.</param>
        /// <returns>System.Nullable&lt;System.Int32&gt;.</returns>
        [Authenticate, Secured]
        [System.Web.Http.Route( "GetGroupsMemberCount" )]
        public int? GetGroupsMemberCount(
          int? groupId = null )
        {
            var currentPerson = GetPerson();
            int? memberCount = null;

            if ( groupId.HasValue )
            {
                var rockContext = new RockContext();
                var groupService = new GroupService( rockContext );

                var group = groupService.Get( groupId.Value );
                if ( group != null )
                {
                    if ( group.IsAuthorized( Authorization.VIEW, currentPerson ) )
                    {
                        memberCount = group.ActiveMembers().Count();
                    }
                }
            }

            return memberCount;
        }

        /// <summary>
        /// Gets the attribute information.
        /// </summary>
        /// <param name="attributeId">The attribute identifier.</param>
        /// <returns>AttributeInformation.</returns>
        [Authenticate, Secured]
        [System.Web.Http.Route( "GetAttributeInformation" )]
        public AttributeInformation GetAttributeInformation(
          int? attributeId = null )
        {
            var currentPerson = GetPerson();
            var attributeInformation = new AttributeInformation();

            if ( attributeId.HasValue )
            {
                attributeInformation = GetAttributeInformation( currentPerson, attributeId.Value );
            }

            return attributeInformation;
        }

        /// <summary>
        /// Gets the attributes information.
        /// </summary>
        /// <param name="attributeIds">The attribute ids.</param>
        /// <returns>List&lt;AttributeInformation&gt;.</returns>
        [Authenticate, Secured]
        [System.Web.Http.Route( "GetAttributeInformationList" )]
        public List<AttributeInformation> GetAttributesInformation(
          string attributeIds = "" )
        {
            var currentPerson = GetPerson();
            var attributeInformationList = new List<AttributeInformation>();

            var attributeIdList = attributeIds.SplitDelimitedValues().AsIntegerList();
            foreach ( var attributeId in attributeIdList )
            {
                var attributeInformation = GetAttributeInformation( currentPerson, attributeId );
                attributeInformationList.Add( attributeInformation );
            }

            return attributeInformationList;
        }

        /// <summary>
        /// Gets the groups.
        /// </summary>
        /// <param name="groupTypeIds">The group type ids.</param>
        /// <param name="campusIds">The campus ids.</param>
        /// <param name="parentGroupIds">The parent group ids.</param>
        /// <param name="meetingDays">The meeting days.</param>
        /// <param name="categoryIds">The category ids.</param>
        /// <param name="age">The age.</param>
        /// <param name="offset">The offset.</param>
        /// <param name="limit">The limit.</param>
        /// <param name="characterLimit">The character limit.</param>
        /// <param name="keywords">The keywords.</param>
        /// <param name="showPrivateGroups">if set to <c>true</c> [show private groups].</param>
        /// <param name="showInactiveGroups">if set to <c>true</c> [show inactive groups].</param>
        /// <param name="optionalFilterAttributeKey">The optional filter attribute key.</param>
        /// <param name="optionalFilterIds">The optional filter ids.</param>
        /// <param name="alternateCategoryKey">The alternate category key.</param>
        /// <param name="secondaryCategoryAttributeKey">The secondary category attribute key.</param>
        /// <param name="secondaryCategoryFilterIds">The secondary category filter ids.</param>
        /// <param name="includeGroupsWithoutCampus">if set to <c>true</c> [include groups without campus].</param>
        /// <param name="limitByCapacity">if set to <c>true</c> [limit by capacity].</param>
        /// <param name="includePendingMembersInGroupCapacity">if set to <c>true</c> [include pending members in group capacity].</param>
        /// <param name="requestedAttributeIds">The requested attribute ids.</param>
        /// <param name="defaultColor">The default color.</param>
        /// <returns>IQueryable&lt;GroupInformation&gt;.</returns>
        [Authenticate, Secured]
        [System.Web.Http.Route( "GetGroups" )]
        public IQueryable<GroupInformation> GetGroupsV1(
            string groupTypeIds = "",
            string campusIds = "",
            string parentGroupIds = "",
            string meetingDays = "",
            string categoryIds = "",
            string age = "",
            int? offset = null,
            int? limit = null,
            int characterLimit = 150,
            string keywords = "",
            string zipCode = "",
            double milesFrom = 5,
            bool showPrivateGroups = false,
            bool showInactiveGroups = false,
            string optionalFilterAttributeKey = null,
            string optionalFilterIds = null,
            string alternateCategoryKey = null,
            string secondaryCategoryAttributeKey = null,
            string secondaryCategoryFilterIds = null,
            bool includeGroupsWithoutCampus = false,
            bool limitByCapacity = false,
            bool includePendingMembersInGroupCapacity = false,
            string requestedAttributeIds = "",
            string defaultColor = "#428bca",
            bool useDefinedValues = true )
        {
            var currentPerson = GetPerson();

            var rockContext = new RockContext();
            var groupInfoList = new List<GroupInformation>();
            int entityTypeId = EntityTypeCache.GetId( typeof( Group ) ) ?? 0;

            var qryOptions = new GroupQueryOptions
            {
                GroupTypeIds = groupTypeIds,
                CampusIds = campusIds,
                ParentGroupIds = parentGroupIds,
                MeetingDays = meetingDays,
                Age = age,
                Keywords = keywords,
                Zipcode = zipCode,
                milesFrom = milesFrom,
                CategoryKey = alternateCategoryKey.IsNotNullOrWhiteSpace() ? alternateCategoryKey : "Category",
                CategoryIds = categoryIds,
                OptionalFilterAttributeKey = optionalFilterAttributeKey,
                OptionalFilterIds = optionalFilterIds,
                SecondaryCategoryAttributeKey = secondaryCategoryAttributeKey,
                SecondaryCategoryFilterIds = secondaryCategoryFilterIds,
                GrabDefinedValues = useDefinedValues,

                ShowPrivateGroups = showPrivateGroups,
                ShowInactiveGroups = showInactiveGroups,
                IncludeGroupsWithoutCampus = includeGroupsWithoutCampus,
                LimitByCapacity = limitByCapacity,
                IncludePendingMembersInGroupCapacity = includePendingMembersInGroupCapacity
            };

            IQueryable<Group> qry = FilterGroups( rockContext, currentPerson, qryOptions );

            var categoryValues = new AttributeValueService( rockContext ).Queryable().AsNoTracking()
                .Where( a => a.Attribute.Key == qryOptions.CategoryKey )
                .Where( a => a.Attribute.EntityTypeId == entityTypeId );

            var groupQry = from g in qry
                           join av in categoryValues on g.Id equals av.EntityId into gav
                           from x in gav.DefaultIfEmpty()
                           select new
                           {
                               Group = g,
                               Categories = x.Value.ToUpper()
                           };

            groupQry = groupQry.OrderByDescending( g => g.Categories.Contains( "99BC9586-3C23-4BE4-BEB3-2285FBBCD1C9" ) )
                    .ThenByDescending( g => g.Categories.Contains( "3F3EFCE6-8DEB-4F3E-A6F8-E9E6FE3A1852" ) )
                .ThenBy( g => g.Group.Name );

            if ( offset.HasValue )
            {
                groupQry = groupQry.Skip( offset.Value );
            }

            if ( limit.HasValue )
            {
                groupQry = groupQry.Take( limit.Value );
            }

            var requestedAttributeIdList = requestedAttributeIds.SplitDelimitedValues().AsIntegerList();
            Dictionary<string, AttributeInformation> requestedAttributeList = new Dictionary<string, AttributeInformation>();
            Dictionary<string, AttributeCache> attributeCacheList = new Dictionary<string, AttributeCache>();
            foreach ( var requestedAttributeId in requestedAttributeIdList )
            {
                var requestedAttribute = GetAttributeInformation( currentPerson, requestedAttributeId );
                if ( requestedAttribute.Key != null )
                {
                    requestedAttributeList.AddOrReplace( requestedAttribute.Key, requestedAttribute );
                    attributeCacheList.AddOrReplace( requestedAttribute.Key, AttributeCache.Get( requestedAttribute.Id ) );
                }
            }

            var groups = groupQry.Select( g => g.Group ).ToList();
            var groupDetails = LoadGroupDetails( rockContext, groups );
            foreach ( var group in groups )
            {
                var groupInfo = new GroupInformation();
                groupInfo.Id = group.Id;
                groupInfo.Guid = group.Guid;
                groupInfo.GroupTypeId = group.GroupTypeId;
                groupInfo.CampusId = group.CampusId;
                groupInfo.Campus = group.CampusId.HasValue ? CampusCache.Get( group.CampusId.Value )?.Name : "";
                groupInfo.Name = group.Name;
                groupInfo.Capacity = group.GroupCapacity;

                groupInfo.Description = group.Description.Truncate( characterLimit );
                groupInfo.Color = defaultColor;

                groupInfo.GroupLeaders = GetGroupLeaders( groupDetails.Members[group.Id] );
                groupInfo.MeetingLocations = GetMeetingLocations( groupDetails.Locations[group.Id] );
                groupInfo.GroupMemberCount = GetGroupMemberCount( qryOptions, groupDetails.Members[group.Id] );
                groupInfo.AttributeValues = GetRequestedAttributeValues( requestedAttributeIds, group, requestedAttributeList, attributeCacheList );
                groupInfo.LifeStage = GetGroupLifeStage( group );

                BuildGroupSchedule( groupDetails.GetSchedule( group ), groupInfo );
                BuildCategories( qryOptions.CategoryKey, group, groupInfo );

                groupInfoList.Add( groupInfo );
            }

            var groupInfoQry = groupInfoList.AsQueryable()
                .OrderByDescending( g => g.Category == "Featured" )
                .ThenByDescending( g => g.Category == "New" )
                .ThenBy( g => g.Name )
                .AsQueryable();

            return groupInfoQry;
        }

        /// <summary>
        /// Gets the group count.
        /// </summary>
        /// <param name="groupTypeIds">The group type ids.</param>
        /// <param name="campusIds">The campus ids.</param>
        /// <param name="parentGroupIds">The parent group ids.</param>
        /// <param name="meetingDays">The meeting days.</param>
        /// <param name="categoryIds">The category ids.</param>
        /// <param name="age">The age.</param>
        /// <param name="keywords">The keywords.</param>
        /// <param name="showPrivateGroups">if set to <c>true</c> [show private groups].</param>
        /// <param name="showInactiveGroups">if set to <c>true</c> [show inactive groups].</param>
        /// <param name="optionalFilterAttributeKey">The optional filter attribute key.</param>
        /// <param name="optionalFilterIds">The optional filter ids.</param>
        /// <param name="alternateCategoryKey">The alternate category key.</param>
        /// <param name="secondaryCategoryAttributeKey">The secondary category attribute key.</param>
        /// <param name="secondaryCategoryFilterIds">The secondary category filter ids.</param>
        /// <param name="includeGroupsWithoutCampus">if set to <c>true</c> [include groups without campus].</param>
        /// <param name="limitByCapacity">if set to <c>true</c> [limit by capacity].</param>
        /// <param name="includePendingMembersInGroupCapacity">if set to <c>true</c> [include pending members in group capacity].</param>
        /// <returns>System.Int32.</returns>
        [Authenticate, Secured]
        [System.Web.Http.Route( "GetGroupCount" )]
        public int GetGroupCount(
            string groupTypeIds = "",
            string campusIds = "",
            string parentGroupIds = "",
            string meetingDays = "",
            string categoryIds = "",
            string age = "",
            string keywords = "",
            string zipcode = "",
            double milesFrom = 5,
            bool showPrivateGroups = false,
            bool showInactiveGroups = false,
            string optionalFilterAttributeKey = null,
            string optionalFilterIds = null,
            string alternateCategoryKey = null,
            string secondaryCategoryAttributeKey = null,
            string secondaryCategoryFilterIds = null,
            bool includeGroupsWithoutCampus = false,
            bool limitByCapacity = false,
            bool includePendingMembersInGroupCapacity = false,
            bool includeGroupsWithoutCapacity = false,
            bool useDefinedValues = true )
        {
            var currentPerson = GetPerson();

            var qryOptions = new GroupQueryOptions
            {
                GroupTypeIds = groupTypeIds,
                CampusIds = campusIds,
                ParentGroupIds = parentGroupIds,
                MeetingDays = meetingDays,
                Age = age,
                Keywords = keywords,
                Zipcode = zipcode,
                milesFrom = milesFrom,
                CategoryKey = alternateCategoryKey.IsNotNullOrWhiteSpace() ? alternateCategoryKey : "Category",
                CategoryIds = categoryIds,
                OptionalFilterAttributeKey = optionalFilterAttributeKey,
                OptionalFilterIds = optionalFilterIds,
                SecondaryCategoryAttributeKey = secondaryCategoryAttributeKey,
                SecondaryCategoryFilterIds = secondaryCategoryFilterIds,
                GrabDefinedValues = useDefinedValues,

                ShowPrivateGroups = showPrivateGroups,
                ShowInactiveGroups = showInactiveGroups,
                IncludeGroupsWithoutCampus = includeGroupsWithoutCampus,
                LimitByCapacity = limitByCapacity,
                IncludePendingMembersInGroupCapacity = includePendingMembersInGroupCapacity,
                IncludeGroupsWithoutCapacity = includeGroupsWithoutCapacity
            };

            IQueryable<Group> qry = FilterGroups( new RockContext(), currentPerson, qryOptions );

            return qry.Count();
        }

        #endregion API Calls

        #region Internal Methods

        /// <summary>
        /// The only group attributes whose values these results may return (8768). The caller picks the
        /// attributes, and the results are public, so anything not listed here is left out.
        /// </summary>
        private static readonly HashSet<string> ApprovedAttributeKeys = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { "Specialties" };

        /// <summary>
        /// The only group attributes a caller may use as a category or a filter (8768).
        /// </summary>
        internal static readonly HashSet<string> ApprovedFilterKeys = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { "Category", "Specialties" };

        /// <summary>
        /// Rounds a coordinate to two decimals (roughly half a mile) so it cannot identify a house.
        /// </summary>
        /// <param name="coordinate">The latitude or longitude.</param>
        private static double? RoundCoordinate( double? coordinate )
        {
            return coordinate.HasValue ? Math.Round( coordinate.Value, 2, MidpointRounding.AwayFromZero ) : ( double? ) null;
        }

        /// <summary>
        /// The straight-line distance in miles between two points.
        /// </summary>
        private static double MilesBetween( double latitude1, double longitude1, double latitude2, double longitude2 )
        {
            const double toRadians = Math.PI / 180;
            var a = Math.Pow( Math.Sin( ( latitude2 - latitude1 ) * toRadians / 2 ), 2 )
                + Math.Cos( latitude1 * toRadians ) * Math.Cos( latitude2 * toRadians ) * Math.Pow( Math.Sin( ( longitude2 - longitude1 ) * toRadians / 2 ), 2 );
            return 2 * 3958.8 * Math.Asin( Math.Min( 1, Math.Sqrt( a ) ) );
        }

        /// <summary>
        /// Loads what the results need about these groups in one query per kind of record (8768). The groups
        /// are read without tracking, so reading group.Members or member.GroupRole in the loop instead costs a
        /// database trip for every group and every member. Also loads the groups' attributes.
        /// </summary>
        /// <param name="rockContext">The rock context.</param>
        /// <param name="groups">The groups on this page of results.</param>
        private static GroupDetails LoadGroupDetails( RockContext rockContext, List<Group> groups )
        {
            var distinctGroups = groups.GroupBy( g => g.Id ).Select( g => g.First() ).ToList();
            var groupIds = distinctGroups.Select( g => g.Id ).ToList();
            var scheduleIds = distinctGroups.Where( g => g.ScheduleId.HasValue ).Select( g => g.ScheduleId.Value ).Distinct().ToList();

            // The bulk loader cannot take the same group twice, so repeats share the first one's values.
            distinctGroups.LoadAttributes( rockContext );
            if ( distinctGroups.Count != groups.Count )
            {
                var loadedGroups = distinctGroups.ToDictionary( g => g.Id );
                foreach ( var group in groups )
                {
                    group.Attributes = loadedGroups[group.Id].Attributes;
                    group.AttributeValues = loadedGroups[group.Id].AttributeValues;
                }
            }

            return new GroupDetails
            {
                // Archived members are left out; deceased members are not, as before.
                Members = new GroupMemberService( rockContext ).Queryable( true ).AsNoTracking()
                    .Where( m => groupIds.Contains( m.GroupId ) )
                    .OrderBy( m => m.Id )
                    .Select( m => new GroupMemberDetail
                    {
                        GroupId = m.GroupId,
                        PersonId = m.PersonId,
                        GroupMemberStatus = m.GroupMemberStatus,
                        IsLeader = m.GroupRole.IsLeader,
                        FirstName = m.Person.FirstName,
                        NickName = m.Person.NickName,
                        LastName = m.Person.LastName
                    } )
                    .ToList()
                    .ToLookup( m => m.GroupId ),
                Locations = new GroupLocationService( rockContext ).Queryable().AsNoTracking()
                    .Where( l => groupIds.Contains( l.GroupId ) )
                    .OrderBy( l => l.Id )
                    .Select( l => new GroupLocationDetail
                    {
                        GroupId = l.GroupId,
                        City = l.Location.City,
                        State = l.Location.State,
                        PostalCode = l.Location.PostalCode,
                        HasGeoPoint = l.Location.GeoPoint != null,
                        Latitude = l.Location.GeoPoint.Latitude,
                        Longitude = l.Location.GeoPoint.Longitude
                    } )
                    .ToList()
                    .ToLookup( l => l.GroupId ),
                Schedules = new ScheduleService( rockContext ).Queryable().AsNoTracking()
                    .Where( s => scheduleIds.Contains( s.Id ) )
                    .ToList()
                    .ToDictionary( s => s.Id )
            };
        }

        private class GroupDetails
        {
            public ILookup<int, GroupMemberDetail> Members { get; set; }
            public ILookup<int, GroupLocationDetail> Locations { get; set; }
            public Dictionary<int, Schedule> Schedules { get; set; }

            public Schedule GetSchedule( Group group )
            {
                return group.ScheduleId.HasValue ? Schedules.GetValueOrNull( group.ScheduleId.Value ) : null;
            }
        }

        private class GroupMemberDetail
        {
            public int GroupId { get; set; }
            public int PersonId { get; set; }
            public GroupMemberStatus GroupMemberStatus { get; set; }
            public bool IsLeader { get; set; }
            public string FirstName { get; set; }
            public string NickName { get; set; }
            public string LastName { get; set; }
        }

        private class GroupLocationDetail
        {
            public int GroupId { get; set; }
            public string City { get; set; }
            public string State { get; set; }
            public string PostalCode { get; set; }
            public bool HasGeoPoint { get; set; }
            public double? Latitude { get; set; }
            public double? Longitude { get; set; }
        }

        /// <summary>
        /// Gets the attribute information.
        /// </summary>
        /// <param name="currentPerson">The current person.</param>
        /// <param name="requestedAttributeId">The requested attribute identifier.</param>
        /// <returns>AttributeInformation.</returns>
        private AttributeInformation GetAttributeInformation( Person currentPerson, int requestedAttributeId )
        {
            var attributeInformation = new AttributeInformation();

            var attributeCache = AttributeCache.Get( requestedAttributeId );
            if ( attributeCache != null )
            {
                if ( attributeCache.IsAuthorized( Authorization.VIEW, currentPerson ) )
                {
                    attributeInformation.Id = attributeCache.Id;
                    attributeInformation.Name = attributeCache.Name;
                    attributeInformation.Key = attributeCache.Key;
                    attributeInformation.IsPublic = attributeCache.IsPublic;
                    attributeInformation.FieldType = attributeCache.FieldType.Name;

                    attributeInformation.Options = new List<FilterOption>();
                    var configurationValues = attributeCache.QualifierValues;
                    if ( attributeCache.FieldType.Guid == Rock.SystemGuid.FieldType.DEFINED_VALUE.AsGuid() )
                    {
                        int? definedTypeId = configurationValues != null && configurationValues.ContainsKey( "definedtype" ) ? configurationValues["definedtype"].Value.AsIntegerOrNull() : null;
                        bool useDescription = configurationValues != null && configurationValues.ContainsKey( "displaydescription" ) && configurationValues["displaydescription"].Value.AsBoolean();
                        var dt = DefinedTypeCache.Get( definedTypeId.Value );
                        var definedValuesList = dt?.DefinedValues
                            .Where( a => a.IsActive )
                            .OrderBy( v => v.Order ).ThenBy( v => v.Value ).ToList();

                        if ( definedValuesList != null && definedValuesList.Any() )
                        {
                            foreach ( var definedValue in definedValuesList )
                            {
                                var filterOption = new FilterOption();
                                filterOption.Text = useDescription && definedValue.Description.IsNotNullOrWhiteSpace() ? definedValue.Description : definedValue.Value;
                                filterOption.Value = definedValue.Guid.ToString();
                                attributeInformation.Options.Add( filterOption );
                            }
                        }
                    }
                    else if ( attributeCache.FieldType.Guid == Rock.SystemGuid.FieldType.BOOLEAN.AsGuid() )
                    {
                        string trueText = "Yes";
                        var trueQualifierValue = attributeCache.QualifierValues["truetext"];
                        if ( trueQualifierValue != null )
                        {
                            trueText = trueQualifierValue.Value.ToStringOrDefault( "Yes" );
                        }

                        string falseText = "No";
                        var falseQualifierValue = attributeCache.QualifierValues["falsetext"];
                        if ( falseQualifierValue != null )
                        {
                            falseText = falseQualifierValue.Value.ToStringOrDefault( "No" );
                        }

                        var trueOption = new FilterOption();
                        trueOption.Text = trueText;
                        trueOption.Value = "True";
                        attributeInformation.Options.Add( trueOption );

                        var falseOption = new FilterOption();
                        falseOption.Text = falseText;
                        falseOption.Value = "False";
                        attributeInformation.Options.Add( falseOption );
                    }
                    else
                    {
                        var configuredValues = Rock.Field.Helper.GetConfiguredValues( configurationValues ); // I am not sure what needs to be done here.
                        foreach ( var configuredValue in configuredValues )
                        {
                            var filterOption = new FilterOption();
                            filterOption.Text = configuredValue.Key;
                            filterOption.Value = configuredValue.Value;
                            attributeInformation.Options.Add( filterOption );
                        }
                    }
                }
            }

            return attributeInformation;
        }

        /// <summary>
        /// Builds the categories.
        /// </summary>
        /// <param name="categoryKey">The category key.</param>
        /// <param name="group">The group.</param>
        /// <param name="groupInfo">The group information.</param>
        private static void BuildCategories( string categoryKey, Group group, GroupInformation groupInfo )
        {
            var categoryGuids = group.GetAttributeValue( categoryKey ).SplitDelimitedValues().AsGuidList();
            if ( categoryGuids.Any() )
            {
                var categories = categoryGuids.Distinct().Select( g => DefinedValueCache.Get( g ) ).Where( c => c != null ).OrderBy( c => c.Order ).ThenBy( c => c.Id ).ToList();
                if ( categories.Any() )
                {
                    var primaryCategory = categories.First();
                    groupInfo.Category = primaryCategory.Value;
                    groupInfo.Color = GetCategoryColor( primaryCategory );

                    List<CategoryColor> secondaryCategories = new List<CategoryColor>();
                    foreach ( var category in categories.Skip( 1 ) )
                    {
                        var secondaryCategory = new CategoryColor();
                        secondaryCategory.Category = category.Value;
                        secondaryCategory.Color = GetCategoryColor( category );
                        secondaryCategories.Add( secondaryCategory );
                    }

                    groupInfo.SecondaryCategories = secondaryCategories;
                }
            }
        }

        /// <summary>
        /// The weekdays an iCal recurrence meets on.
        ///
        /// Only Schedule.WeeklyDayOfWeek is queryable in SQL, so anything scheduled through
        /// iCal used to be invisible to the meeting-day filter even though its day was right
        /// there in the RRULE. Matching the raw string is not an option: monthly rules carry
        /// an ordinal prefix on BYDAY (2TU, 4WE, -1TH) and a rule can list several days
        /// (MO,WE), so a LIKE would both miss real matches and hit substrings. This resolves
        /// through iCal.NET instead, and is the single source of truth for both the displayed
        /// day and the filter so the two can never disagree.
        ///
        /// Returns empty when there is no fixed weekday — a FREQ=MONTHLY;BYMONTHDAY=15 rule
        /// genuinely has none, and callers render that as "Varies" / never match it.
        /// </summary>
        /// <param name="calendarEvent">The parsed calendar event.</param>
        private static List<DayOfWeek> GetDaysOfWeekFromICal( CalendarEvent calendarEvent )
        {
            var days = new List<DayOfWeek>();
            if ( calendarEvent == null || calendarEvent.Start == null )
            {
                return days;
            }

            if ( calendarEvent.RecurrenceRules.Any() )
            {
                foreach ( var weekDay in calendarEvent.RecurrenceRules[0].ByDay )
                {
                    days.Add( weekDay.DayOfWeek, true );
                }

                return days;
            }

            if ( calendarEvent.RecurrenceDates.Any() )
            {
                foreach ( var startTime in calendarEvent.RecurrenceDates.SelectMany( d => d.Select( d1 => d1.StartTime ) ) )
                {
                    days.Add( startTime.DayOfWeek, true );
                }

                days.Add( calendarEvent.Start.Value.DayOfWeek, true );
            }

            return days;
        }

        /// <summary>
        /// The distinct weekdays covered by a set of iCalendar bodies. Parses each distinct
        /// body once — the same schedule is commonly shared across many rows of a result set.
        /// </summary>
        /// <param name="iCalendarContents">The iCalendar bodies.</param>
        private static List<DayOfWeek> GetDaysOfWeekFromICalContents( IEnumerable<string> iCalendarContents )
        {
            var days = new List<DayOfWeek>();
            foreach ( var content in iCalendarContents.Where( c => c.IsNotNullOrWhiteSpace() ).Distinct() )
            {
                foreach ( var day in GetDaysOfWeekFromICal( InetCalendarHelper.CreateCalendarEvent( content ) ) )
                {
                    days.Add( day, true );
                }
            }

            return days;
        }

        /// <summary>
        /// Ids of the iCal-scheduled schedules behind <paramref name="groupQry"/> that meet on
        /// any of <paramref name="days"/>.
        ///
        /// Scoped to the schedules actually reachable from the caller's already-filtered group
        /// query, so only a handful of bodies are parsed per request rather than every schedule
        /// in the database. Schedules carrying WeeklyDayOfWeek are skipped — those match in SQL.
        /// </summary>
        /// <param name="rockContext">The rock context.</param>
        /// <param name="groupQry">The group query filtered so far.</param>
        /// <param name="days">The requested meeting days.</param>
        private static List<int> GetICalScheduleIdsMeetingOn( RockContext rockContext, IQueryable<Group> groupQry, List<DayOfWeek> days )
        {
            var scheduleIdQry = groupQry.Where( g => g.ScheduleId.HasValue ).Select( g => g.ScheduleId.Value );

            var candidates = new ScheduleService( rockContext ).Queryable().AsNoTracking()
                .Where( s => scheduleIdQry.Contains( s.Id )
                    && s.WeeklyDayOfWeek == null
                    && s.iCalendarContent != null
                    && s.iCalendarContent != string.Empty )
                .Select( s => new { s.Id, s.iCalendarContent } )
                .ToList();

            return candidates
                .Where( c => GetDaysOfWeekFromICal( InetCalendarHelper.CreateCalendarEvent( c.iCalendarContent ) ).Any( d => days.Contains( d ) ) )
                .Select( c => c.Id )
                .ToList();
        }

        /// <summary>
        /// Builds the group schedule.
        /// </summary>
        /// <param name="schedule">The group's schedule.</param>
        /// <param name="groupInfo">The group information.</param>
        private static void BuildGroupSchedule( Schedule schedule, GroupInformation groupInfo )
        {
            if ( schedule != null )
            {
                groupInfo.Frequency = "Custom";

                if ( schedule.WeeklyDayOfWeek.HasValue && schedule.WeeklyTimeOfDay.HasValue )
                {
                    groupInfo.Frequency = "Weekly";
                    groupInfo.DayOfWeek = schedule.WeeklyDayOfWeek.Value.ConvertToString().Substring( 0, 3 );

                    if ( schedule.WeeklyTimeOfDay.HasValue )
                    {
                        groupInfo.TimeOfDay = schedule.WeeklyTimeOfDay.Value.ToTimeString();
                    }
                }
                else
                {
                    CalendarEvent calendarEvent = schedule.GetICalEvent();
                    if ( calendarEvent != null && calendarEvent.Start != null )
                    {
                        string startTimeText = calendarEvent.Start.Value.TimeOfDay.ToTimeString();
                        groupInfo.TimeOfDay = startTimeText;

                        if ( calendarEvent.RecurrenceRules.Any() )
                        {
                            // some type of recurring schedule

                            var rrule = calendarEvent.RecurrenceRules[0];
                            if ( rrule.Interval == 1 )
                            {
                                groupInfo.Frequency = rrule.Frequency.ToString();
                            }
                            if ( rrule.Interval == 2 )
                            {
                                groupInfo.Frequency = string.Format( "Bi{0}", rrule.Frequency.ToString().ToLower() );
                            }

                            var ruleDays = GetDaysOfWeekFromICal( calendarEvent );
                            groupInfo.DayOfWeek = ruleDays.Count == 1
                                ? ruleDays.First().ConvertToString().Substring( 0, 3 )
                                : "Varies";
                        }
                        else
                        {
                            if ( calendarEvent.RecurrenceDates.Any() )
                            {
                                var weekDays = GetDaysOfWeekFromICal( calendarEvent );

                                if ( weekDays.Count() == 1 )
                                {
                                    groupInfo.DayOfWeek = weekDays.First().ConvertToString().Substring( 0, 3 );
                                }
                                else
                                {
                                    groupInfo.DayOfWeek = "Varies";
                                }
                            }
                        }
                    }
                }
            }
            else
            {
                groupInfo.DayOfWeek = "N/A";
                groupInfo.Frequency = "No Schedule";
            }
        }

        /// <summary>
        /// Gets the group life stage.
        /// </summary>
        /// <param name="group">The group.</param>
        /// <returns>System.String.</returns>
        private static string GetGroupLifeStage( Group group )
        {
            var groupInfoLifeStage = "";
            var maximumAge = group.GetAttributeValue( "MaximumAge" ).AsIntegerOrNull();
            var minimumAge = group.GetAttributeValue( "MinimumAge" ).AsIntegerOrNull();
            if ( minimumAge.HasValue || maximumAge.HasValue )
            {
                if ( !minimumAge.HasValue )
                {
                    groupInfoLifeStage = String.Format( "{0} & Under", maximumAge.Value );
                }
                else
                {
                    if ( !maximumAge.HasValue )
                    {
                        groupInfoLifeStage = String.Format( "{0} & Up", minimumAge.Value );
                    }
                    else
                    {
                        groupInfoLifeStage = String.Format( "{0} - {1}", minimumAge.Value, maximumAge.Value );
                    }
                }
            }
            else
            {
                groupInfoLifeStage = "";
            }

            return groupInfoLifeStage;
        }

        /// <summary>
        /// Gets the group member count.
        /// </summary>
        /// <param name="includePendingMembersInGroupCapacity">if set to <c>true</c> [include pending members in group capacity].</param>
        /// <param name="groupMembers">The group's members.</param>
        /// <returns>System.Int32.</returns>
        private static int GetGroupMemberCount( GroupQueryOptions groupQueryOptions, IEnumerable<GroupMemberDetail> groupMembers )
        {
            var groupInfoMemberCount = 0;
            if ( groupQueryOptions.IncludePendingMembersInGroupCapacity )
            {
                groupMembers = groupMembers.Where( gm => gm.GroupMemberStatus != GroupMemberStatus.Inactive );
            }
            else
            {
                groupMembers = groupMembers.Where( m => m.GroupMemberStatus == GroupMemberStatus.Active );
            }

            if ( groupQueryOptions.CalculateCapacityByPerson )
            {
                groupInfoMemberCount = groupMembers.Select( gm => gm.PersonId ).Distinct().Count();
            }
            else
            {
                groupInfoMemberCount = groupMembers.Count();
            }

            return groupInfoMemberCount;
        }

        /// <summary>
        /// Gets the meeting locations.
        /// </summary>
        /// <param name="meetingLocations">The group's locations.</param>
        /// <returns>List&lt;LocationInformation&gt;.</returns>
        private static List<LocationInformation> GetMeetingLocations( IEnumerable<GroupLocationDetail> meetingLocations )
        {
            var groupInfoMeetingLocations = new List<LocationInformation>();
            foreach ( var location in meetingLocations )
            {
                // 8768: town, state and ZIP only. Many groups meet in homes, and these results are public.
                var locationInfo = new LocationInformation();
                locationInfo.City = location.City;
                locationInfo.State = location.State;
                locationInfo.PostalCode = location.PostalCode.Left( 5 );
                if ( location.HasGeoPoint )
                {
                    locationInfo.Point = new MapCoordinate( RoundCoordinate( location.Latitude ), RoundCoordinate( location.Longitude ) );
                }

                groupInfoMeetingLocations.Add( locationInfo );
            }

            return groupInfoMeetingLocations;
        }

        /// <summary>
        /// Gets the group leaders.
        /// </summary>
        /// <param name="groupMembers">The group's members.</param>
        /// <returns>List&lt;GroupMemberInformation&gt;.</returns>
        private static List<GroupMemberInformation> GetGroupLeaders( IEnumerable<GroupMemberDetail> groupMembers )
        {
            var groupInfoGroupLeaders = new List<GroupMemberInformation>();
            foreach ( var member in groupMembers.Where( m => m.IsLeader ) )
            {
                var groupMemberInfo = new GroupMemberInformation();
                groupMemberInfo.FirstName = member.FirstName;
                groupMemberInfo.NickName = member.NickName;
                groupMemberInfo.LastName = member.LastName;
                groupInfoGroupLeaders.Add( groupMemberInfo );
            }

            return groupInfoGroupLeaders;
        }

        /// <summary>
        /// Gets the requested attribute values.
        /// </summary>
        /// <param name="requestedAttributeIds">The requested attribute ids.</param>
        /// <param name="group">The group.</param>
        /// <param name="requestedAttributeList">The requested attribute list.</param>
        /// <param name="attributeCacheList">The attribute cache list.</param>
        /// <returns>Dictionary&lt;System.String, AttributeValueInformation&gt;.</returns>
        private Dictionary<string, AttributeValueInformation> GetRequestedAttributeValues( string requestedAttributeIds, Group group, Dictionary<string, AttributeInformation> requestedAttributeList, Dictionary<string, AttributeCache> attributeCacheList )
        {

            var groupInfoAttributeValues = new Dictionary<string, AttributeValueInformation>();
            var groupEntityTypeId = EntityTypeCache.GetId( typeof( Group ) );
            foreach ( var requestedAttribute in requestedAttributeList )
            {
                if ( attributeCacheList.ContainsKey( requestedAttribute.Key ) )
                {
                    var attributeCache = attributeCacheList[requestedAttribute.Key];
                    if ( attributeCache.EntityTypeId != groupEntityTypeId || !ApprovedAttributeKeys.Contains( attributeCache.Key ) )
                    {
                        continue;
                    }

                    var field = attributeCache.FieldType.Field;

                    var attributeValue = new AttributeValueInformation();
                    attributeValue.Attribute = requestedAttribute.Value;
                    attributeValue.AttributeId = requestedAttribute.Value.Id;
                    attributeValue.AttributeKey = requestedAttribute.Value.Key;

                    attributeValue.RawValue = group.GetAttributeValue( attributeValue.AttributeKey );
                    attributeValue.FormattedValue = field.FormatValue( null, attributeCache.EntityTypeId, group.Id, attributeValue.RawValue, attributeCache.QualifierValues, false );

                    groupInfoAttributeValues.Add( requestedAttribute.Key, attributeValue );
                }
            }

            return groupInfoAttributeValues;
        }

        /// <summary>
        /// Gets the color of the category.
        /// </summary>
        /// <param name="category">The category.</param>
        /// <returns>System.String.</returns>
        private static string GetCategoryColor( DefinedValueCache category )
        {
            var rawValue = category.GetAttributeValue( "Color" );
            var colorString = string.Empty;
            if ( rawValue.IsNotNullOrWhiteSpace() )
            {
                if ( rawValue.Contains( "rgb" ) )
                {
                    var colorList = rawValue.Replace( "rgb(", "" ).Replace( ")", "" ).SplitDelimitedValues().AsIntegerList();
                    if ( colorList.Count == 3 )
                    {
                        Color myColor = Color.FromArgb( colorList[0], colorList[1], colorList[2] );
                        string hex = myColor.R.ToString( "X2" ) + myColor.G.ToString( "X2" ) + myColor.B.ToString( "X2" );

                        colorString = "#" + hex;
                    }
                }
                else
                {
                    colorString = rawValue;
                }
            }

            return colorString;
        }

        /// <summary>
        /// Filters the groups.
        /// </summary>
        /// <param name="person">The person.</param>
        /// <param name="groupTypeIds">The group type ids.</param>
        /// <param name="campusIds">The campus ids.</param>
        /// <param name="parentGroupIds">The parent group ids.</param>
        /// <param name="meetingDays">The meeting days.</param>
        /// <param name="categoryIds">The category ids.</param>
        /// <param name="age">The age.</param>
        /// <param name="keywords">The keywords.</param>
        /// <param name="showPrivateGroups">if set to <c>true</c> [show private groups].</param>
        /// <param name="showInactiveGroups">if set to <c>true</c> [show inactive groups].</param>
        /// <param name="rockContext">The rock context.</param>
        /// <param name="optionalFilterAttributeKey">The optional filter attribute key.</param>
        /// <param name="optionalFilterIds">The optional filter ids.</param>
        /// <param name="alternateCategoryKey">The alternate category key.</param>
        /// <param name="secondaryCategoryAttributeKey">The secondary category attribute key.</param>
        /// <param name="secondaryCategoryFilterIds">The secondary category filter ids.</param>
        /// <param name="includeGroupsWithoutCampus">if set to <c>true</c> [include groups without campus].</param>
        /// <param name="limitByCapacity">if set to <c>true</c> [limit by capacity].</param>
        /// <param name="includePendingMembersInGroupCapacity">if set to <c>true</c> [include pending members in group capacity].</param>
        /// <returns>IQueryable&lt;Group&gt;.</returns>
        private static IQueryable<Group> FilterGroups(
            RockContext rockContext,
             Person person,
            GroupQueryOptions qryOptions )
        {
            var groupTypes = new GroupTypeService( rockContext ).Queryable().ToList();
            var authorizedGroupTypeIds = groupTypes
               .Where( a => a.IsAuthorized( Rock.Security.Authorization.VIEW, person ) ).Select( a => a.Id ).ToList();

            // 7221: showPrivateGroups / showInactiveGroups arrive from the query string, and
            // these endpoints must stay anonymously reachable (the public group finder calls
            // them from the browser), so a caller could previously flip either flag and
            // enumerate private or inactive groups. Hidden groups are now released only for
            // group types the CALLER can EDIT — anonymous callers qualify for none, so the
            // flags degrade to public+active for the public finder while staff tools keep
            // working within their existing security scope.
            var elevatedGroupTypeIds = person == null
                ? new List<int>()
                : groupTypes.Where( a => a.IsAuthorized( Rock.Security.Authorization.EDIT, person ) ).Select( a => a.Id ).ToList();

            var groupService = new GroupService( rockContext );
            var definedValueService = new DefinedValueService( rockContext );
            var qry = groupService.Queryable().AsNoTracking();

            var groupTypeIdList = qryOptions.GroupTypeIds.SplitDelimitedValues().AsIntegerList();
            var groupIdList = qryOptions.GroupIds.SplitDelimitedValues().AsIntegerList();
            var campusIdList = qryOptions.CampusIds.SplitDelimitedValues().AsIntegerList();
            var parentGroupIdList = qryOptions.ParentGroupIds.SplitDelimitedValues().AsIntegerList();
            var meetingDayIntegerList = qryOptions.MeetingDays.SplitDelimitedValues().AsIntegerList();
            var meetingDayList = meetingDayIntegerList.Where( i => i >= 0 && i <= 6 ).Select( i => i.ToString().ConvertToEnum<DayOfWeek>() ).ToList();
            var includeNonWeeklySchedules = meetingDayIntegerList.Where( i => i > 6 ).Any();
            var categoryIdList = qryOptions.CategoryIds.SplitDelimitedValues().AsIntegerList();

            qry = qry.Where( g => authorizedGroupTypeIds.Contains( g.GroupTypeId ) );

            if ( groupTypeIdList.Any() )
            {
                qry = qry.Where( g => groupTypeIdList.Contains( g.GroupTypeId ) );
            }

            // Visibility gate (7221). Applied BEFORE the groupIds short-circuit below —
            // that early return used to skip these filters entirely, so an explicit
            // groupIds list was its own way to read private/inactive groups anonymously.
            if ( !qryOptions.ShowPrivateGroups )
            {
                qry = qry.Where( g => g.IsPublic );
            }
            else
            {
                qry = qry.Where( g => g.IsPublic || elevatedGroupTypeIds.Contains( g.GroupTypeId ) );
            }

            if ( !qryOptions.ShowInactiveGroups )
            {
                qry = qry.Where( g => g.IsActive );
            }
            else
            {
                qry = qry.Where( g => g.IsActive || elevatedGroupTypeIds.Contains( g.GroupTypeId ) );
            }

            // After filtering on security, if group ids were passed in, skip the remaining filtering and return those groups.
            if ( groupIdList.Any() )
            {
                return qry.Where( g => groupIdList.Contains( g.Id ) );
            }

            if ( qryOptions.LimitByCapacity )
            {
                qry = qry.Where( g => ( qryOptions.IncludeGroupsWithoutCapacity && g.GroupCapacity == null ) || g.GroupCapacity > g.Members.Where( gm => gm.IsArchived == false &&
                      (
                         gm.GroupMemberStatus == GroupMemberStatus.Active || ( qryOptions.IncludePendingMembersInGroupCapacity && gm.GroupMemberStatus == GroupMemberStatus.Pending )
                      )
                    ).Count() );
            }

            if ( campusIdList.Any() )
            {
                qry = qry.Where( g =>
                    ( g.CampusId.HasValue && campusIdList.Contains( g.CampusId.Value ) ) ||
                    ( !g.CampusId.HasValue && qryOptions.IncludeGroupsWithoutCampus )
                    );
            }

            if ( parentGroupIdList.Any() )
            {
                var descendantIds = new List<int>();
                foreach ( var parentGroupId in parentGroupIdList )
                {
                    descendantIds.AddRange( groupService.GetAllDescendentGroupIds( parentGroupId, true ) );
                }

                qry = qry.Where( g => descendantIds.Contains( g.Id ) );
            }

            if ( meetingDayList.Any() || includeNonWeeklySchedules )
            {
                qry = qry.Where( g => g.Schedule != null );

                if ( meetingDayList.Any() && !includeNonWeeklySchedules )
                {
                    // Groups scheduled through iCal keep their meeting day in the RRULE, not in
                    // WeeklyDayOfWeek, so this filter used to drop them entirely. They are
                    // resolved out of band and folded back in by Id, which keeps the result an
                    // IQueryable — every caller pages and counts against it in SQL.
                    var iCalScheduleIds = GetICalScheduleIdsMeetingOn( rockContext, qry, meetingDayList );

                    qry = qry.Where( g =>
                                        ( g.Schedule.WeeklyDayOfWeek != null && meetingDayList.Contains( g.Schedule.WeeklyDayOfWeek.Value ) ) ||
                                        ( g.ScheduleId.HasValue && iCalScheduleIds.Contains( g.ScheduleId.Value ) )
                                    );
                }

                if ( !meetingDayList.Any() && includeNonWeeklySchedules )
                {
                    qry = qry.Where( g => g.Schedule.iCalendarContent != null && g.Schedule.iCalendarContent != string.Empty );
                }

                if ( meetingDayList.Any() && includeNonWeeklySchedules )
                {
                    qry = qry.Where( g =>
                                        ( g.Schedule.WeeklyDayOfWeek != null && meetingDayList.Contains( g.Schedule.WeeklyDayOfWeek.Value ) ) ||
                                        ( g.Schedule.iCalendarContent != null && g.Schedule.iCalendarContent != string.Empty )
                                    );
                }
            }

            if ( categoryIdList.Any() )
            {
                qry = FilterOnAttributes( rockContext, definedValueService, qry, qryOptions.GrabDefinedValues, qryOptions.CategoryKey, categoryIdList );
            }

            if ( qryOptions.OptionalFilterAttributeKey.IsNotNullOrWhiteSpace() && qryOptions.OptionalFilterIds.IsNotNullOrWhiteSpace() )
            {
                var optionalFilterIdList = qryOptions.OptionalFilterIds.SplitDelimitedValues().AsIntegerList();
                if ( optionalFilterIdList.Any() )
                {
                    qry = FilterOnAttributes( rockContext, definedValueService, qry, qryOptions.GrabDefinedValues, qryOptions.OptionalFilterAttributeKey, optionalFilterIdList );
                }
            }

            if ( qryOptions.SecondaryCategoryAttributeKey.IsNotNullOrWhiteSpace() && qryOptions.SecondaryCategoryFilterIds.IsNotNullOrWhiteSpace() )
            {
                var secondaryCategoryIdList = qryOptions.SecondaryCategoryFilterIds.SplitDelimitedValues().AsIntegerList();
                if ( secondaryCategoryIdList.Any() )
                {
                    qry = FilterOnAttributes( rockContext, definedValueService, qry, qryOptions.GrabDefinedValues, qryOptions.SecondaryCategoryAttributeKey, secondaryCategoryIdList );
                }
            }

            var ageInt = qryOptions.Age.AsIntegerOrNull();
            if ( ageInt.HasValue )
            {
                int entityTypeId = EntityTypeCache.GetId( typeof( Group ) ) ?? 0;

                var excludedMinimumAgeIds = new AttributeValueService( rockContext ).Queryable().AsNoTracking()
                    .Where( a => a.Attribute.Key == "MinimumAge" )
                    .Where( a => a.Attribute.EntityTypeId == entityTypeId )
                    .Where( a => a.ValueAsNumeric.HasValue && a.ValueAsNumeric > ageInt.Value )
                    .Select( a => a.EntityId );

                var excludedMaximumAgeIds = new AttributeValueService( rockContext ).Queryable().AsNoTracking()
                    .Where( a => a.Attribute.Key == "MaximumAge" )
                    .Where( a => a.Attribute.EntityTypeId == entityTypeId )
                    .Where( a => a.ValueAsNumeric.HasValue && a.ValueAsNumeric < ageInt.Value )
                    .Select( a => a.EntityId );

                qry = qry.Where( g => !excludedMaximumAgeIds.Contains( g.Id ) && !excludedMinimumAgeIds.Contains( g.Id ) );
            }

            if ( qryOptions.Keywords.IsNotNullOrWhiteSpace() )
            {
                qry = qry.Where( g => g.Description.Contains( qryOptions.Keywords ) || g.Name.Contains(qryOptions.Keywords) );
            }

            if( qryOptions.Zipcode.IsNotNullOrWhiteSpace() )
            {
                var locationService = new LocationService( rockContext );
                try
                {
                    var coordinates = locationService.GetMapCoordinateFromPostalCode( qryOptions.Zipcode );
                    if ( coordinates.Latitude.HasValue && coordinates.Longitude.HasValue )
                    {
                        // Measured from the rounded point, not the real one (8768): the caller picks the ZIP code
                        // and the distance, so repeated searches could otherwise narrow down a home.
                        var nearbyGroupIds = qry
                            .SelectMany( g => g.GroupLocations
                                .Where( l => l.Location.GeoPoint != null )
                                .Select( l => new { GroupId = g.Id, l.Location.GeoPoint.Latitude, l.Location.GeoPoint.Longitude } ) )
                            .ToList()
                            .Where( l => l.Latitude.HasValue && l.Longitude.HasValue
                                && MilesBetween( coordinates.Latitude.Value, coordinates.Longitude.Value, RoundCoordinate( l.Latitude ).Value, RoundCoordinate( l.Longitude ).Value ) <= qryOptions.milesFrom )
                            .Select( l => l.GroupId )
                            .Distinct()
                            .ToList();

                        qry = qry.Where( g => nearbyGroupIds.Contains( g.Id ) );
                    }
                }
                catch ( Exception ex)
                {
                    
                }
                
            }

            return qry;
        }

        private static IQueryable<Group> FilterOnAttributes( RockContext rockContext, DefinedValueService definedValueService, IQueryable<Group> qry, bool grabDefinedValues, string attributeKey, List<int> valueIdList )
        {
            var valueList = valueIdList.Select( a => a.ToString() );
            if ( grabDefinedValues )
            {
                valueList = definedValueService.GetByIds( valueIdList ).Select( c => c.Guid.ToString().ToUpper() ).ToList();
            }

            return qry.WhereAttributeValue( rockContext, av => av.Attribute.Key == attributeKey && valueList.Any( c => av.Value.ToUpper().Contains(c) ) );
        }

        #endregion Internal Methods      
    }

    public class GroupQueryOptions
    {
        public string GroupTypeIds { get; set; } = "";
        public string GroupIds { get; set; } = "";
        public bool SortByGroupTypeOrder { get; set; } = false;
        public string CampusIds { get; set; } = "";
        public string ParentGroupIds { get; set; } = "";
        public string MeetingDays { get; set; } = "";
        public string CategoryIds { get; set; } = "";
        public string Age { get; set; } = "";
        public string Keywords { get; set; } = "";
        public string Zipcode { get; set; } = "";
        public double milesFrom = 5;
        public bool ShowPrivateGroups { get; set; } = false;
        public bool ShowInactiveGroups { get; set; } = false;
        // 8768: these keys come from the query string, so any key that is not approved is ignored.
        public string OptionalFilterAttributeKey
        {
            get => _optionalFilterAttributeKey;
            set => _optionalFilterAttributeKey = ApprovedKeyOrDefault( value, "" );
        }
        private string _optionalFilterAttributeKey = "";

        public string OptionalFilterIds { get; set; } = "";
        public string SecondaryCategoryAttributeKey
        {
            get => _secondaryCategoryAttributeKey;
            set => _secondaryCategoryAttributeKey = ApprovedKeyOrDefault( value, "" );
        }
        private string _secondaryCategoryAttributeKey = "";

        public string SecondaryCategoryFilterIds { get; set; } = "";
        public bool IncludeGroupsWithoutCampus { get; set; } = false;
        public bool LimitByCapacity { get; set; } = false;
        public bool IncludePendingMembersInGroupCapacity { get; set; } = false;
        public bool CalculateCapacityByPerson { get; set; } = false;
        public bool IncludeGroupsWithoutCapacity { get; set; } = false;
        public string CategoryKey
        {
            get => _categoryKey;
            set => _categoryKey = ApprovedKeyOrDefault( value, "Category" );
        }
        private string _categoryKey = "Category";

        private static string ApprovedKeyOrDefault( string key, string defaultKey )
        {
            return key != null && RazayyaGroupFinderController.ApprovedFilterKeys.Contains( key ) ? key : defaultKey;
        }

        public bool SkipLeaders { get; set; } = false;
        public bool SkipMeetingLocations { get; set; } = false;
        public bool SkipGroupMemberCount { get; set; } = false;
        public bool SkipLifeStage { get; set; } = false;
        public bool SkipSchedule { get; set; } = false;
        public bool SkipCategories { get; set; } = false;

        public bool GrabDefinedValues { get; set; } = true;
    }

    public class GroupFinderInformation
    {
        public int TotalCount { get; set; }
        public int? Limit { get; set; }
        public int? Offset { get; set; }
        public List<FilterOption> MeetingDayOptions { get; set; }
        public List<FilterOption> CategoryOptions { get; set; }
        public List<FilterOption> SecondaryCategoryOptions { get; set; }
        public List<GroupInformation> Groups { get; set; }
        public List<int> GroupIds { get; set; }
        public string GroupIdList { get; set; }

    }

    /// <summary>
    /// A class to store group data to be returned by the API
    /// </summary>
    public class GroupInformation
    {
        /// <summary>
        /// Gets or sets the identifier.
        /// </summary>
        /// <value>The identifier.</value>
        public int Id { get; set; }

        /// <summary>
        /// Gets or sets the unique identifier.
        /// </summary>
        /// <value>The unique identifier.</value>
        public Guid Guid { get; set; }

        /// <summary>
        /// Gets or sets the group type identifier.
        /// </summary>
        /// <value>The group type identifier.</value>
        public int GroupTypeId { get; set; }

        /// <summary>
        /// Gets or sets the group type sort order.
        /// </summary>
        /// <value>The group type sort order.</value>
        public int GroupTypeSortOrder { get; set; }

        /// <summary>
        /// Gets or sets the campus identifier.
        /// </summary>
        /// <value>The campus identifier.</value>
        public int? CampusId { get; set; }

        /// <summary>
        /// Gets or sets the campus.
        /// </summary>
        /// <value>The campus.</value>
        public string Campus { get; set; }

        /// <summary>
        /// Gets or sets the name.
        /// </summary>
        /// <value>The name.</value>
        public string Name { get; set; }

        /// <summary>
        /// Gets or sets the description.
        /// </summary>
        /// <value>The description.</value>
        public string Description { get; set; }

        /// <summary>
        /// Gets or sets the day of week.
        /// </summary>
        /// <value>The day of week.</value>
        public string DayOfWeek { get; set; }

        /// <summary>
        /// Gets or sets the time of day.
        /// </summary>
        /// <value>The time of day.</value>
        public string TimeOfDay { get; set; }

        /// <summary>
        /// Gets or sets the frequency.
        /// </summary>
        /// <value>The frequency.</value>
        public string Frequency { get; set; }

        /// <summary>
        /// Gets or sets the friendly schedule text.
        /// </summary>
        /// <value>The friendly schedule text.</value>
        public string FriendlyScheduleText { get; set; }

        /// <summary>
        /// Gets or sets the life stage.
        /// </summary>
        /// <value>The life stage.</value>
        public string LifeStage { get; set; }

        /// <summary>
        /// Gets or sets the category.
        /// </summary>
        /// <value>The category.</value>
        public string Category { get; set; }

        /// <summary>
        /// Gets or sets the secondary categories.
        /// </summary>
        /// <value>The secondary categories.</value>
        public List<CategoryColor> SecondaryCategories { get; set; }

        /// <summary>
        /// Gets or sets the color.
        /// </summary>
        /// <value>The color.</value>
        public string Color { get; set; }

        /// <summary>
        /// Gets or sets the capacity.
        /// </summary>
        /// <value>The capacity.</value>
        public int? Capacity { get; set; }

        /// <summary>
        /// Gets or sets the group member count.
        /// </summary>
        /// <value>The group member count.</value>
        public int? GroupMemberCount { get; set; }

        /// <summary>
        /// Gets or sets the attribute values.
        /// </summary>
        /// <value>The attribute values.</value>
        public Dictionary<string, AttributeValueInformation> AttributeValues { get; set; }
        /// <summary>
        /// Gets or sets the group leaders.
        /// </summary>
        /// <value>The group leaders.</value>
        public List<GroupMemberInformation> GroupLeaders { get; set; }
        /// <summary>
        /// Gets or sets the meeting locations.
        /// </summary>
        /// <value>The meeting locations.</value>
        public List<LocationInformation> MeetingLocations { get; set; }
    }

    /// <summary>
    /// Class CategoryColor.
    /// </summary>
    public class CategoryColor
    {
        /// <summary>
        /// Gets or sets the category.
        /// </summary>
        /// <value>The category.</value>
        public string Category { get; set; }
        /// <summary>
        /// Gets or sets the color.
        /// </summary>
        /// <value>The color.</value>
        public string Color { get; set; }
    }

    /// <summary>
    /// Class AttributeValueInformation.
    /// </summary>
    public class AttributeValueInformation
    {
        /// <summary>
        /// Gets or sets the attribute identifier.
        /// </summary>
        /// <value>The attribute identifier.</value>
        public int AttributeId { get; set; }
        /// <summary>
        /// Gets or sets the attribute key.
        /// </summary>
        /// <value>The attribute key.</value>
        public string AttributeKey { get; set; }
        /// <summary>
        /// Gets or sets the attribute.
        /// </summary>
        /// <value>The attribute.</value>
        public AttributeInformation Attribute { get; set; }
        /// <summary>
        /// Gets or sets the formatted value.
        /// </summary>
        /// <value>The formatted value.</value>
        public string FormattedValue { get; set; }

        /// <summary>
        /// Gets or sets the raw value.
        /// </summary>
        /// <value>The raw value.</value>
        public string RawValue { get; set; }
    }
    /// <summary>
    /// Class FilterOption.
    /// </summary>
    public class FilterOption
    {
        /// <summary>
        /// Gets or sets the text.
        /// </summary>
        /// <value>The text.</value>
        public string Text { get; set; }
        /// <summary>
        /// Gets or sets the value.
        /// </summary>
        /// <value>The value.</value>
        public string Value { get; set; }
    }

    public class GroupTypeSortOrder
    {
        public int GroupTypeId { get; set; }
        public int SortOrder { get; set; }
    }
    public class GroupSortInfo
    {
        public int GroupId { get; set; }
        public int SortOrder { get; set; }
        public bool IsFeatured { get; set; }
        public bool IsNew { get; set; }
    }
    public class GroupOptionInfo
    {
        public int GroupId { get; set; }
        public int? WeeklyDayOfWeek { get; set; }
        public string ICalendarContent { get; set; }
        public string CategoryOption { get; set; }
        public string SecondaryCategoryOption { get; set; }
    }

    /// <summary>
    /// Class GroupMemberInformation.
    /// </summary>
    public class GroupMemberInformation
    {
        /// <summary>
        /// Gets or sets the first name.
        /// </summary>
        /// <value>The first name.</value>
        public string FirstName { get; set; }
        /// <summary>
        /// Gets or sets the name of the nick.
        /// </summary>
        /// <value>The name of the nick.</value>
        public string NickName { get; set; }
        /// <summary>
        /// Gets or sets the last name.
        /// </summary>
        /// <value>The last name.</value>
        public string LastName { get; set; }
    }

    /// <summary>
    /// Class LocationInformation.
    /// </summary>
    public class LocationInformation
    {
        /// <summary>
        /// Gets or sets the city.
        /// </summary>
        /// <value>The city.</value>
        public string City { get; set; }
        /// <summary>
        /// Gets or sets the state.
        /// </summary>
        /// <value>The state.</value>
        public string State { get; set; }
        /// <summary>
        /// Gets or sets the postal code.
        /// </summary>
        /// <value>The postal code.</value>
        public string PostalCode { get; set; }
        public MapCoordinate Point { get; set; }
    }

    public class MapCoordinate
    {
        /// <summary>
        /// Gets or sets the latitude.
        /// </summary>
        /// <value>
        /// The latitude.
        /// </value>
        public double? Latitude { get; set; }

        /// <summary>
        /// Gets or sets the longitude.
        /// </summary>
        /// <value>
        /// The longitude.
        /// </value>
        public double? Longitude { get; set; }

        /// <summary>
        /// Initializes a new instance of the <see cref="MapCoordinate"/> class.
        /// </summary>
        public MapCoordinate()
        {

        }

        /// <summary>
        /// Initializes a new instance of the <see cref="MapCoordinate"/> class.
        /// </summary>
        /// <param name="latitude">The latitude.</param>
        /// <param name="longitude">The longitude.</param>
        public MapCoordinate( double? latitude, double? longitude )
        {
            Latitude = latitude;
            Longitude = longitude;
        }
    }

    /// <summary>
    /// Class AttributeInformation.
    /// </summary>
    public class AttributeInformation
    {
        /// <summary>
        /// Gets or sets the identifier.
        /// </summary>
        /// <value>The identifier.</value>
        public int Id { get; set; }
        /// <summary>
        /// Gets or sets the name.
        /// </summary>
        /// <value>The name.</value>
        public string Name { get; set; }
        /// <summary>
        /// Gets or sets the key.
        /// </summary>
        /// <value>The key.</value>
        public string Key { get; set; }
        /// <summary>
        /// Gets or sets the type of the field.
        /// </summary>
        /// <value>The type of the field.</value>
        public string FieldType { get; set; }
        /// <summary>
        /// Gets or sets a value indicating whether this instance is public.
        /// </summary>
        /// <value><c>true</c> if this instance is public; otherwise, <c>false</c>.</value>
        public bool IsPublic { get; set; }

        /// <summary>
        /// Gets or sets the options.
        /// </summary>
        /// <value>The options.</value>
        public List<FilterOption> Options { get; set; }
    }
}
