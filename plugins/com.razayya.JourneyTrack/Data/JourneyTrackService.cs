using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;

using Newtonsoft.Json;

using com.razayya.JourneyTrack.CalculationTypes;
using com.razayya.JourneyTrack.Logic;
using com.razayya.JourneyTrack.Model;

using Rock;
using Rock.Data;
using Rock.Model;
using Rock.Web.Cache;

namespace com.razayya.JourneyTrack.Data
{
    /// <summary>
    /// Per-stage-evaluation prefetch bundle. Built once per stage in
    /// ProcessSubGroupInternal (one round trip each for calc attributes, manual
    /// skips, and — on single-person syncs — the person's sink values and media
    /// watch aggregates), then consumed by ExecuteCalculation and the calc
    /// components through the [ThreadStatic] ambient slot so component
    /// signatures stay unchanged. The engine is fully synchronous, so the slot
    /// never crosses threads; it is cleared in a finally and never outlives the
    /// stage evaluation that built it. Every consumer falls back to its own
    /// per-calc query when the slot is empty (admin blocks, previews, tags).
    /// </summary>
    internal class StageEvalContext
    {
        [ThreadStatic]
        public static StageEvalContext Current;

        /// <summary>CalcId -> active manually-skipped PersonIds (one query per stage).</summary>
        public Dictionary<int, HashSet<int>> ManualSkipPersonIdsByCalcId;

        /// <summary>The person a single-person sync is evaluating (null on population runs).</summary>
        public int? SinglePersonId;

        /// <summary>
        /// Single-person syncs only: sink AttributeId -> stored value for that person.
        /// A missing key means no AttributeValue row exists (callers use that to keep
        /// insert-vs-update semantics).
        /// </summary>
        public Dictionary<int, string> SinkValueByAttributeId;

        /// <summary>
        /// Single-person syncs only: MediaElementId -> boxed PersonWatchAggregate
        /// (null value = prefetched, person has no decodable watches). A missing key
        /// means the media element was not part of the prefetch.
        /// </summary>
        public Dictionary<int, object> MediaAggregateByElementId;
    }

    /// <summary>
    /// Shared service that encapsulates the sync engine's evaluation and write logic.
    /// Used by both the nightly job and on-demand UI execution.
    /// </summary>
    public class JourneyTrackService
    {
        /// <summary>
        /// Gets or sets the PersonAliasId of the user who triggered this run.
        /// Null when triggered by the nightly job.
        /// </summary>
        public int? RunByPersonAliasId { get; set; }

        /// <summary>
        /// Optional progress sink. When set (e.g. by the nightly job, which wires this
        /// to RockJob.UpdateLastStatusMessage), the engine reports milestone-level
        /// progress so a long full-population run is observable live on the Jobs
        /// Administration page. Left null on the single-person / mobile sync paths, so
        /// those carry zero overhead.
        /// </summary>
        public Action<string> OnProgress { get; set; }

        /// <summary>
        /// When true (set by the single-person render-path entry points), per-calc
        /// JourneyCalculationRun rows are only recorded for calcs that actually wrote
        /// a value or errored. A page render otherwise INSERTs one row per active calc
        /// (~60 per pathway page open) — pure overhead that had the run-log table
        /// growing from renders, not engine work. Job / admin runs keep full logging.
        /// </summary>
        private bool _suppressNoChangeRunLogs = false;

        /// <summary>
        /// When true, the engine evaluates and writes sink values as normal but never
        /// queues OnMatch / OnCompletion communications. Set by ad-hoc entry points —
        /// a person-profile render, an admin re-sync — where the run is a data-freshness
        /// pass, not the scheduled progression of the pathway.
        ///
        /// Without this, opening an admin page could fire a member-facing send: an
        /// ad-hoc sync sees the same blank-to-matched transition the nightly job would
        /// have seen hours later, and JourneyCommunicationLog dedup means the job then
        /// treats it as already sent. Sending stays the job's job.
        /// </summary>
        public bool SuppressCommunications { get; set; }

        /// <summary>
        /// Emits a progress message if a sink is wired. Never throws into the engine.
        /// </summary>
        private void Report( string message )
        {
            if ( OnProgress == null )
            {
                return;
            }
            try { OnProgress( message ); } catch { /* progress is best-effort */ }
        }

        /// <summary>
        /// Processes all active Journey Programs.
        /// </summary>
        public SyncResult ProcessAllGroups()
        {
            var result = new SyncResult();

            using ( var rockContext = new RockContext() )
            {
                var groups = new JourneyProgramService( rockContext ).Queryable()
                    .Where( g => g.IsActive )
                    .OrderBy( g => g.Order )
                    .ThenBy( g => g.Name )
                    .ToList();

                int groupIndex = 0;
                foreach ( var group in groups )
                {
                    groupIndex++;
                    try
                    {
                        Report( $"Program {groupIndex}/{groups.Count} '{group.Name}': starting" );

                        // A person merge leaves the merged-away profile's enrollment active beside the
                        // survivor's (Rock merges in a stored procedure, so no save hook sees it). Retire
                        // the extras every run so each person keeps one active enrollment.
                        if ( group.RequiresEnrollment )
                        {
                            try
                            {
                                var retired = RetireDuplicateEnrollments( group.Id );
                                if ( retired > 0 )
                                {
                                    result.Log.Add( $"Program '{group.Name}': retired {retired} duplicate enrollment(s) left by profile merges." );
                                    Report( $"Program '{group.Name}': retired {retired} duplicate enrollment(s)" );
                                }
                            }
                            catch ( Exception ex )
                            {
                                ExceptionLogService.LogException( ex );
                                result.Errors.Add( $"Group '{group.Name}': retiring duplicate enrollments failed: {ex.Message}" );
                            }
                        }

                        // Reconcile enrollments from the population spec BEFORE processing,
                        // so the run iterates the freshly-materialized active set.
                        if ( group.RequiresEnrollment && group.AutoEnrollFromPopulation )
                        {
                            Report( $"Program '{group.Name}': reconciling enrollments" );
                            var rec = ReconcileEnrollments( group.Id );
                            if ( rec.Added > 0 || rec.Reactivated > 0 || rec.SoftUnenrolled > 0 )
                            {
                                result.Log.Add( $"Reconcile '{group.Name}': +{rec.Added} added, +{rec.Reactivated} reactivated, -{rec.SoftUnenrolled} soft-unenrolled (active now {rec.ActiveAfter})." );
                            }
                            Report( $"Program '{group.Name}': enrollment reconciled (+{rec.Added} new, +{rec.Reactivated} reactivated, active {rec.ActiveAfter})" );
                            result.Errors.AddRange( rec.Errors );
                        }

                        var groupResult = ProcessGroup( group.Id );
                        result.Merge( groupResult );
                    }
                    catch ( Exception ex )
                    {
                        result.Errors.Add( $"Group '{group.Name}': {ex.Message}" );
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Processes a single person through a Journey Program.
        /// </summary>
        public SyncResult ProcessGroupForPerson( int calculationGroupId, int personId )
        {
            return ProcessProgramForPersonInternal( calculationGroupId, personId, maxStageOrder: int.MaxValue );
        }

        /// <summary>
        /// Processes a single Stage for a single person. Runs the cascade from Stage Order
        /// 0 up through the target Stage (inclusive) so prerequisite gating remains correct,
        /// then stops — later Stages are not evaluated. The per-calc-type cache (30s TTL)
        /// keeps repeat upstream evaluation cheap when the mobile app opens nearby pages
        /// in quick succession. Skips the program rollup write (intersection over a partial
        /// stagePassers map would be wrong) — that's reserved for full-program syncs.
        /// </summary>
        public SyncResult ProcessStageForPerson( int stageId, int personId )
        {
            using ( var rockContext = new RockContext() )
            {
                var stage = new StageService( rockContext ).Get( stageId );
                if ( stage == null )
                {
                    var r = new SyncResult();
                    r.Errors.Add( $"Stage Id {stageId} not found." );
                    return r;
                }
                if ( !stage.IsActive )
                {
                    var r = new SyncResult();
                    r.Errors.Add( $"Stage Id {stageId} ('{stage.Name}') is inactive." );
                    return r;
                }

                // Fast path: seed prerequisite gating from the person's stored stage
                // status and evaluate ONLY the target stage — the upstream cascade is
                // exactly what the stored state already answers. Falls back to the full
                // cascade when stored state is missing/incomplete (which also warms it).
                var seeded = TryProcessStageSeededForPerson( stage, personId );
                if ( seeded != null )
                {
                    return seeded;
                }

                return ProcessProgramForPersonInternal( stage.JourneyProgramId, personId, maxStageOrder: stage.Order );
            }
        }

        /// <summary>
        /// Stage-scoped single-person sync that seeds every earlier stage's pass state
        /// from the enrollment's StageStatusJson instead of re-evaluating the cascade,
        /// then evaluates just the target stage and merges its result back into the
        /// stored state. Earlier-stage staleness is bounded by the nightly full run and
        /// by each stage page syncing its own stage on open. Returns null when the
        /// person has no stored state covering every earlier active stage — the caller
        /// falls back to the full cascade.
        /// </summary>
        private SyncResult TryProcessStageSeededForPerson( Stage targetStage, int personId )
        {
            using ( var rockContext = new RockContext() )
            {
                var storedJson = new JourneyProgramEnrollmentService( rockContext ).Queryable().AsNoTracking()
                    .Where( e => e.JourneyProgramId == targetStage.JourneyProgramId && e.IsActive && e.PersonAlias.PersonId == personId )
                    .OrderBy( e => e.Id )
                    .Select( e => e.StageStatusJson )
                    .FirstOrDefault();

                var state = ParseStageStatus( storedJson );
                if ( state.Count == 0 )
                {
                    return null;
                }

                // Every earlier active stage (cascade order: Order, then Name) must be
                // covered by stored state, or we can't seed prerequisite gating.
                var earlierStages = new StageService( rockContext ).Queryable().AsNoTracking()
                    .Where( s => s.JourneyProgramId == targetStage.JourneyProgramId && s.IsActive
                        && s.Order <= targetStage.Order && s.Id != targetStage.Id )
                    .Select( s => s.Id )
                    .ToList();
                if ( earlierStages.Any( id => !state.ContainsKey( id ) ) )
                {
                    return null;
                }

                _suppressNoChangeRunLogs = true;
                var result = new SyncResult();
                var population = new HashSet<int> { personId };

                var seededPassers = new Dictionary<int, HashSet<int>>();
                foreach ( var stageIdEarlier in earlierStages )
                {
                    seededPassers[stageIdEarlier] = state[stageIdEarlier]
                        ? new HashSet<int> { personId }
                        : new HashSet<int>();
                }

                result.Log.Add( $"Stage '{targetStage.Name}': single-person seeded sync for PersonId {personId} — prerequisites from stored state ({earlierStages.Count} stage(s) seeded)" );

                SubGroupProcessResult subResult;
                try
                {
                    subResult = ProcessSubGroupInternal( targetStage, population, seededPassers, rockContext );
                }
                catch ( Exception ex )
                {
                    result.Errors.Add( $"SubGroup '{targetStage.Name}': {ex.Message}" );
                    return result;
                }
                result.Merge( subResult.Result );

                // Merge just the target stage back into stored state (never fail-open results).
                var stagePassers = new Dictionary<int, HashSet<int>> { [targetStage.Id] = subResult.Passers };
                var erroredStageIds = subResult.EvaluationFailed ? new HashSet<int> { targetStage.Id } : null;
                WriteEnrollmentStageStatusForPerson( targetStage.JourneyProgramId, personId, stagePassers, erroredStageIds, result, rockContext );

                return result;
            }
        }

        private SyncResult ProcessProgramForPersonInternal( int programId, int personId, int maxStageOrder )
        {
            var result = new SyncResult();
            _suppressNoChangeRunLogs = true;

            using ( var rockContext = new RockContext() )
            {
                var group = new JourneyProgramService( rockContext ).Get( programId );
                if ( group == null )
                {
                    result.Errors.Add( $"Journey Program Id {programId} not found." );
                    return result;
                }

                var singlePersonPopulation = new HashSet<int> { personId };
                var scopeNote = maxStageOrder == int.MaxValue
                    ? $"full program"
                    : $"stage-scoped (Order <= {maxStageOrder})";
                result.Log.Add( $"Group '{group.Name}': single-person sync for PersonId {personId} — {scopeNote}" );

                var subGroups = new StageService( rockContext ).Queryable()
                    .Where( sg => sg.JourneyProgramId == group.Id && sg.IsActive && sg.Order <= maxStageOrder )
                    .OrderBy( sg => sg.Order )
                    .ThenBy( sg => sg.Name )
                    .ToList();

                var subGroupPassers = new Dictionary<int, HashSet<int>>();
                var erroredStageIds = new HashSet<int>();
                Dictionary<int, Dictionary<int, bool>> storedState = null;

                foreach ( var subGroup in subGroups )
                {
                    try
                    {
                        var subResult = ProcessSubGroupInternal( subGroup, singlePersonPopulation, subGroupPassers, rockContext );
                        result.Merge( subResult.Result );
                        if ( subResult.EvaluationFailed )
                        {
                            erroredStageIds.Add( subGroup.Id );
                            storedState = storedState ?? LoadStoredStageStatus( group.Id, singlePersonPopulation, rockContext );
                            subGroupPassers[subGroup.Id] = HeldPassers( subGroup.Id, singlePersonPopulation, storedState );
                        }
                        else
                        {
                            subGroupPassers[subGroup.Id] = subResult.Passers;
                        }
                    }
                    catch ( Exception ex )
                    {
                        result.Errors.Add( $"SubGroup '{subGroup.Name}': {ex.Message}" );
                        erroredStageIds.Add( subGroup.Id );
                        storedState = storedState ?? LoadStoredStageStatus( group.Id, singlePersonPopulation, rockContext );
                        subGroupPassers[subGroup.Id] = HeldPassers( subGroup.Id, singlePersonPopulation, storedState );
                    }
                }

                // Persist the evaluated stages' pass state onto the enrollment row so read
                // surfaces (personjourneyprogress) serve stored state instead of re-running
                // the engine. Stage-scoped syncs merge only the stages they evaluated;
                // errored stages are excluded (their passer sets are fail-open).
                WriteEnrollmentStageStatusForPerson( group.Id, personId, subGroupPassers, erroredStageIds, result, rockContext );

                // Top-level rollup (Optimization O10: in-memory from stagePassers, zero extra queries).
                // Only safe when every Stage has been evaluated — a partial stagePassers map would
                // make the AllStagesPass intersection report false completions.
                if ( erroredStageIds.Any() )
                {
                    // The rollup stamp is sticky; never write it off a run with a held stage.
                    result.Log.Add( $"  (program rollup skipped — a stage failed this run)" );
                }
                else if ( maxStageOrder == int.MaxValue )
                {
                    WriteProgramRollup( group, singlePersonPopulation, subGroupPassers, result, rockContext );
                }
                else
                {
                    result.Log.Add( $"  (program rollup skipped — partial stage scope)" );
                }
            }

            // No cache flush on writes: Rock 17+ reads attribute VALUES from the DB in
            // LoadAttributes (only attribute definitions are cached, and sink writes
            // never change definitions), and every JourneyTrack read surface (tags,
            // drawers, template SQL, StageStatusJson) queries fresh. The historical
            // RockCache.ClearAllCachedItems() here protected nothing and made every
            // completion render (the loads that write) rebuild the site cache cold.
            return result;
        }

        /// <summary>
        /// Processes a single Journey Program by Id.
        /// </summary>
        public SyncResult ProcessGroup( int calculationGroupId )
        {
            var result = new SyncResult();

            using ( var rockContext = new RockContext() )
            {
                var group = new JourneyProgramService( rockContext ).Get( calculationGroupId );
                if ( group == null )
                {
                    result.Errors.Add( $"Journey Program Id {calculationGroupId} not found." );
                    return result;
                }

                Report( $"Program '{group.Name}': building base population" );
                var basePopulation = BuildBasePopulation( group, rockContext );
                result.Log.Add( $"Group '{group.Name}': base population {basePopulation.Count}" );
                Report( $"Program '{group.Name}': base population {basePopulation.Count:N0}" );

                var subGroups = new StageService( rockContext ).Queryable()
                    .Where( sg => sg.JourneyProgramId == group.Id && sg.IsActive )
                    .OrderBy( sg => sg.Order )
                    .ThenBy( sg => sg.Name )
                    .ToList();

                var subGroupPassers = new Dictionary<int, HashSet<int>>();
                var erroredStageIds = new HashSet<int>();
                Dictionary<int, Dictionary<int, bool>> storedState = null;
                var progSummary = new ProgramRunSummary { ProgramName = group.Name, Enrollees = basePopulation.Count };

                int stageIndex = 0;
                foreach ( var subGroup in subGroups )
                {
                    stageIndex++;
                    try
                    {
                        var subResult = ProcessSubGroupInternal( subGroup, basePopulation, subGroupPassers, rockContext, stageIndex, subGroups.Count );
                        result.Merge( subResult.Result );
                        if ( subResult.EvaluationFailed )
                        {
                            erroredStageIds.Add( subGroup.Id );
                            storedState = storedState ?? LoadStoredStageStatus( group.Id, basePopulation, rockContext );
                            subGroupPassers[subGroup.Id] = HeldPassers( subGroup.Id, basePopulation, storedState );
                        }
                        else
                        {
                            subGroupPassers[subGroup.Id] = subResult.Passers;
                        }
                        if ( subResult.Summary != null )
                        {
                            if ( subResult.EvaluationFailed )
                            {
                                subResult.Summary.Passers = subGroupPassers[subGroup.Id].Count;
                            }
                            progSummary.Stages.Add( subResult.Summary );
                        }
                    }
                    catch ( Exception ex )
                    {
                        result.Errors.Add( $"SubGroup '{subGroup.Name}': {ex.Message}" );
                        erroredStageIds.Add( subGroup.Id );
                        storedState = storedState ?? LoadStoredStageStatus( group.Id, basePopulation, rockContext );
                        subGroupPassers[subGroup.Id] = HeldPassers( subGroup.Id, basePopulation, storedState );
                        progSummary.Stages.Add( new StageRunSummary { Order = subGroup.Order, Name = subGroup.Name, Failed = true, Passers = subGroupPassers[subGroup.Id].Count } );
                    }
                }

                // Top-level rollup (Optimization O10: in-memory from stagePassers, zero extra queries).
                // The stamp is sticky, so a run with a held stage must not write it.
                if ( erroredStageIds.Any() )
                {
                    result.Log.Add( $"Program '{group.Name}': rollup skipped — a stage failed this run" );
                    progSummary.RollupHeld = true;
                }
                else
                {
                    WriteProgramRollup( group, basePopulation, subGroupPassers, result, rockContext, progSummary );
                }

                // Persist per-stage state for the whole population so render-path reads
                // (personjourneyprogress) stay a single-row lookup for every enrollee.
                Report( $"Program '{group.Name}': persisting enrollment stage status" );
                WriteEnrollmentStageStatusBulk( group, basePopulation, subGroupPassers, erroredStageIds, result, rockContext );
                result.ProgramSummaries.Add( progSummary );

                group.LastRunDateTime = RockDateTime.Now;
                rockContext.SaveChanges();
            }

            // No cache flush: see the single-person path note — attribute values are
            // DB-read in Rock 17+, so the historical unconditional
            // RockCache.ClearAllCachedItems() here wiped the site cache on every
            // engine run (48x/day at the 30-minute cadence) for zero benefit.

            PruneRunLog( result );
            return result;
        }

        /// <summary>
        /// Rolling retention for JourneyCalculationRun. At the 30-minute cadence the
        /// full run records one row per active calc per run (~2.5-3k/day) and nothing
        /// else prunes the table. Batched TOP deletes keep lock scope small; failures
        /// are logged and never fail the run.
        /// </summary>
        private void PruneRunLog( SyncResult result, int retainDays = 30 )
        {
            try
            {
                var cutoff = RockDateTime.Now.AddDays( -retainDays );
                int totalDeleted = 0;
                using ( var rockContext = new RockContext() )
                {
                    int deleted;
                    do
                    {
                        deleted = rockContext.Database.ExecuteSqlCommand(
                            "DELETE TOP (5000) FROM [_com_razayya_JourneyTrack_JourneyCalculationRun] WHERE [RunDateTime] < @p0",
                            cutoff );
                        totalDeleted += deleted;
                    }
                    while ( deleted == 5000 );
                }

                if ( totalDeleted > 0 )
                {
                    result.Log.Add( $"Run-log retention: pruned {totalDeleted} rows older than {retainDays} days." );
                }
            }
            catch ( Exception ex )
            {
                result.Log.Add( $"Run-log retention failed (non-fatal): {ex.Message}" );
                ExceptionLogService.LogException( ex );
            }
        }

        /// <summary>
        /// Finds all failed JourneyCalculationRuns (since a given date) and re-runs those calculations.
        /// Safe to call repeatedly — the batch-read/diff logic means already-written values are skipped.
        /// </summary>
        public SyncResult ReprocessFailedRuns( DateTime? since = null )
        {
            var result = new SyncResult();
            var cutoff = since ?? RockDateTime.Now.AddDays( -7 );

            List<int> failedJourneyCalculationIds;
            using ( var rockContext = new RockContext() )
            {
                failedJourneyCalculationIds = new JourneyCalculationRunService( rockContext ).Queryable().AsNoTracking()
                    .Where( r => !r.WasSuccessful && r.RunDateTime >= cutoff )
                    .Select( r => r.JourneyCalculationId )
                    .Distinct()
                    .ToList();
            }

            if ( !failedJourneyCalculationIds.Any() )
            {
                result.Log.Add( "No failed runs found to reprocess." );
                return result;
            }

            result.Log.Add( $"Reprocessing {failedJourneyCalculationIds.Count} JourneyCalculation(s) with failed runs since {cutoff:yyyy-MM-dd}." );

            foreach ( var calcId in failedJourneyCalculationIds )
            {
                try
                {
                    var calcResult = ProcessCalculation( calcId );
                    result.Merge( calcResult );
                }
                catch ( Exception ex )
                {
                    result.Errors.Add( $"Reprocess JourneyCalculationId {calcId}: {ex.Message}" );
                }
            }

            return result;
        }

        /// <summary>
        /// Processes a single SubGroup by Id, building its parent group's population context.
        /// </summary>
        public SyncResult ProcessSubGroup( int calculationSubGroupId )
        {
            using ( var rockContext = new RockContext() )
            {
                var subGroup = new StageService( rockContext ).Queryable()
                    .Include( sg => sg.JourneyProgram )
                    .FirstOrDefault( sg => sg.Id == calculationSubGroupId );

                if ( subGroup == null )
                {
                    return new SyncResult { Errors = { $"SubGroup Id {calculationSubGroupId} not found." } };
                }

                var basePopulation = BuildBasePopulation( subGroup.JourneyProgram, rockContext );
                var internalResult = ProcessSubGroupInternal( subGroup, basePopulation, new Dictionary<int, HashSet<int>>(), rockContext );
                return internalResult.Result;
            }
        }

        /// <summary>
        /// Processes a single JourneyCalculation by Id against the full parent population.
        /// </summary>
        public SyncResult ProcessCalculation( int calculationId, HashSet<int> personIdOverride = null )
        {
            using ( var rockContext = new RockContext() )
            {
                var calc = new JourneyCalculationService( rockContext ).Queryable()
                    .Include( c => c.CalculationTypeEntityType )
                    .Include( c => c.Stage.JourneyProgram )
                    .FirstOrDefault( c => c.Id == calculationId );

                if ( calc == null )
                {
                    return new SyncResult { Errors = { $"JourneyCalculation Id {calculationId} not found." } };
                }

                HashSet<int> population;
                if ( personIdOverride != null && personIdOverride.Count > 0 )
                {
                    population = personIdOverride;
                }
                else
                {
                    population = BuildBasePopulation( calc.Stage.JourneyProgram, rockContext );
                }

                return ExecuteCalculation( calc, population, rockContext );
            }
        }

        /// <summary>
        /// Processes a single JourneyCalculation for a single person.
        /// </summary>
        public SyncResult ProcessCalculationForPerson( int calculationId, int personId )
        {
            return ProcessCalculation( calculationId, new HashSet<int> { personId } );
        }

        /// <summary>
        /// Evaluates a JourneyCalculation without writing any values. Returns preview data.
        /// </summary>
        public PreviewResult PreviewCalculation( int calculationId, HashSet<int> personIdOverride = null, int maxResults = 200 )
        {
            var preview = new PreviewResult();

            using ( var rockContext = new RockContext() )
            {
                var calc = new JourneyCalculationService( rockContext ).Queryable()
                    .Include( c => c.CalculationTypeEntityType )
                    .Include( c => c.Stage.JourneyProgram )
                    .Include( c => c.PersonAttribute )
                    .FirstOrDefault( c => c.Id == calculationId );

                if ( calc == null )
                {
                    preview.ErrorMessage = $"JourneyCalculation Id {calculationId} not found.";
                    return preview;
                }

                // Build population
                HashSet<int> population;
                if ( personIdOverride != null && personIdOverride.Count > 0 )
                {
                    population = personIdOverride;
                }
                else
                {
                    population = BuildBasePopulation( calc.Stage.JourneyProgram, rockContext );
                }

                preview.TotalPopulation = population.Count;

                if ( maxResults == 0 )
                {
                    return preview;
                }

                // Resolve component and evaluate
                var entityType = EntityTypeCache.Get( calc.CalculationTypeEntityTypeId );
                var component = JourneyCalculationTypeComponent.GetComponent( entityType?.Name );
                if ( component == null )
                {
                    preview.ErrorMessage = $"Component '{entityType?.Name}' not found.";
                    return preview;
                }

                calc.LoadAttributes( rockContext );
                var matchedResults = component.Evaluate( rockContext, calc, population );
                JourneyCalculationTypeComponent.AddMergeFieldAttributeValues( calc, matchedResults, rockContext );
                preview.MatchedCount = matchedResults.Count;

                if ( !calc.PersonAttributeId.HasValue )
                {
                    // Transient calculation - no target attribute to preview.
                    preview.ErrorMessage = "This is a transient calculation (no Person Attribute target). Preview shows matched count only.";
                    return preview;
                }
                var targetAttribute = AttributeCache.Get( calc.PersonAttributeId.Value );
                if ( targetAttribute == null )
                {
                    preview.ErrorMessage = $"Target attribute Id {calc.PersonAttributeId.Value} not found.";
                    return preview;
                }

                // Build preview rows — sample matched + some non-matched
                var matchedSample = matchedResults.Keys.Take( maxResults - 20 ).ToList();
                var nonMatchedSample = population.Where( id => !matchedResults.ContainsKey( id ) ).Take( 20 ).ToList();
                var sampleIds = matchedSample.Concat( nonMatchedSample ).ToList();

                var persons = new PersonService( rockContext ).Queryable().AsNoTracking()
                    .Where( p => sampleIds.Contains( p.Id ) )
                    .Select( p => new { p.Id, p.NickName, p.LastName } )
                    .ToList();

                // Batch-load the single target attribute value for all sample persons
                var currentValueLookup = new AttributeValueService( rockContext ).Queryable().AsNoTracking()
                    .Where( av => av.AttributeId == targetAttribute.Id && av.EntityId.HasValue && sampleIds.Contains( av.EntityId.Value ) )
                    .ToDictionary( av => av.EntityId.Value, av => av.Value ?? string.Empty );

                foreach ( var person in persons )
                {
                    currentValueLookup.TryGetValue( person.Id, out var currentValue );
                    currentValue = currentValue ?? string.Empty;

                    string newValue;
                    string action;

                    if ( matchedResults.TryGetValue( person.Id, out var mergeFields ) )
                    {
                        newValue = ResolveMatchValue( calc, mergeFields );
                        action = string.Equals( currentValue, newValue, StringComparison.OrdinalIgnoreCase ) ? "No Change" : "Update";
                    }
                    else
                    {
                        if ( calc.NoMatchBehavior == NoMatchBehavior.LeaveUnchanged )
                        {
                            newValue = currentValue;
                            action = "Skip";
                        }
                        else
                        {
                            newValue = calc.NoMatchBehavior == NoMatchBehavior.ClearValue
                                ? string.Empty
                                : ResolveNoMatchValue( calc );
                            action = string.Equals( currentValue, newValue, StringComparison.OrdinalIgnoreCase )
                                ? "No Change"
                                : ( calc.NoMatchBehavior == NoMatchBehavior.ClearValue ? "Clear" : "Update" );
                        }
                    }

                    preview.Rows.Add( new PreviewRow
                    {
                        PersonId = person.Id,
                        PersonName = $"{person.NickName} {person.LastName}",
                        CurrentValue = currentValue,
                        NewValue = newValue,
                        Action = action
                    } );
                }

                preview.Rows = preview.Rows.OrderBy( r => r.Action ).ThenBy( r => r.PersonName ).ToList();
            }

            return preview;
        }

        #region Internal Methods

        private SubGroupProcessResult ProcessSubGroupInternal(
            Stage subGroup,
            HashSet<int> basePopulation,
            Dictionary<int, HashSet<int>> subGroupPassers,
            RockContext rockContext,
            int stageIndex = 0,
            int stageCount = 0 )
        {
            var result = new SyncResult();
            var stageLabel = stageCount > 0 ? $"Stage {stageIndex}/{stageCount} '{subGroup.Name}'" : $"Stage '{subGroup.Name}'";

            HashSet<int> workingPopulation;
            var prerequisiteIds = ( subGroup.PrerequisiteStageIds ?? string.Empty )
                .Split( new[] { ',' }, StringSplitOptions.RemoveEmptyEntries )
                .Select( s => s.Trim().AsInteger() )
                .Where( id => id > 0 )
                .ToList();

            if ( prerequisiteIds.Any() )
            {
                // Start with a copy of base population, then intersect with each prerequisite's passers.
                workingPopulation = new HashSet<int>( basePopulation );

                foreach ( var prereqId in prerequisiteIds )
                {
                    if ( subGroupPassers.TryGetValue( prereqId, out var passers ) )
                    {
                        workingPopulation.IntersectWith( passers );
                    }
                    else
                    {
                        result.Log.Add( $"  SubGroup '{subGroup.Name}': prerequisite SubGroup Id {prereqId} not found in processed results — skipping that prerequisite." );
                    }
                }
            }
            else
            {
                workingPopulation = new HashSet<int>( basePopulation );
            }

            if ( subGroup.AdditionalDataViewId.HasValue )
            {
                var dataView = new DataViewService( rockContext ).Get( subGroup.AdditionalDataViewId.Value );
                if ( dataView != null )
                {
                    try
                    {
                        var dvIds = dataView
                            .GetQuery( new DataViewGetQueryArgs { DbContext = rockContext, DatabaseTimeoutSeconds = 180 } )
                            .Select( e => e.Id )
                            .ToHashSet();
                        workingPopulation.IntersectWith( dvIds );
                    }
                    catch ( Exception ex )
                    {
                        result.Errors.Add( $"SubGroup '{subGroup.Name}' DataView error: {ex.Message}" );
                        ExceptionLogService.LogException( ex );

                        result.Log.Add( $"  SubGroup '{subGroup.Name}': SKIPPED — DataView query failed." );
                        return new SubGroupProcessResult
                        {
                            Result = result,
                            Passers = basePopulation,
                            EvaluationFailed = true,
                            Summary = new StageRunSummary { Order = subGroup.Order, Name = subGroup.Name, Failed = true }
                        };
                    }
                }
            }

            result.Log.Add( $"  SubGroup '{subGroup.Name}': working population {workingPopulation.Count}" );

            // Sequential early-exit: once the cascade drains the population, downstream calcs
            // produce zero matches anyway. Skip the per-calc evaluation overhead, keep Passers
            // empty, and let later Stages do the same.
            if ( workingPopulation.Count == 0 )
            {
                result.Log.Add( $"    (skipping {subGroup.Name} calc evaluation — empty working population)" );
                Report( $"{stageLabel}: skipped (no one reached this stage yet)" );
                int skippedCalcCount = new JourneyCalculationService( rockContext ).Queryable().AsNoTracking()
                    .Count( c => c.StageId == subGroup.Id && c.IsActive );
                return new SubGroupProcessResult
                {
                    Result = result,
                    Passers = new HashSet<int>(),
                    Summary = new StageRunSummary { Order = subGroup.Order, Name = subGroup.Name, CalcCount = skippedCalcCount, Skipped = true }
                };
            }

            var calculations = new JourneyCalculationService( rockContext ).Queryable()
                .Include( c => c.CalculationTypeEntityType )
                .Where( c => c.StageId == subGroup.Id && c.IsActive )
                .OrderBy( c => c.Order )
                .ThenBy( c => c.Name )
                .ToList();

            Report( $"{stageLabel}: evaluating {calculations.Count} calc(s) over {workingPopulation.Count:N0} people" );

            HashSet<int> completionPassers = null;
            var nonCompletionMatched = new List<HashSet<int>>();
            // Matched set per calc Id — consumed by the optional Stage logic tree,
            // which references calcs by Id and folds their sets with All/Any/…False.
            var matchedByCalcId = new Dictionary<int, HashSet<int>>();

            // Stage-level prefetch: collapse the per-calc scaffolding queries
            // (attribute loads, manual-skip lookups, and on single-person syncs the
            // sink reads and per-media interaction reads) into one round trip each
            // for the whole stage. ~80 queries -> ~6 on an 18-calc stage open.
            StageEvalContext.Current = BuildStageEvalContext( calculations, workingPopulation, rockContext, result );

            int calcIndex = 0;
            bool calcFailed = false;
            try
            {
                foreach ( var calc in calculations )
                {
                    calcIndex++;
                    try
                    {
                        Report( $"{stageLabel}: calc {calcIndex}/{calculations.Count} '{calc.Name}'" );
                        var calcResult = ExecuteCalculation( calc, workingPopulation, rockContext );
                        result.Merge( calcResult );

                        var matched = calcResult.MatchedPersonIds ?? new HashSet<int>();
                        matchedByCalcId[calc.Id] = matched;

                        var componentName = calc.CalculationTypeEntityType?.Name ?? string.Empty;
                        if ( componentName.Contains( "CompletionCalculation" ) )
                        {
                            completionPassers = calcResult.MatchedPersonIds;
                        }
                        else
                        {
                            nonCompletionMatched.Add( matched );
                        }
                    }
                    catch ( Exception ex )
                    {
                        result.Errors.Add( $"JourneyCalculation '{calc.Name}': {ex.Message}" );
                        calcFailed = true;
                    }
                }
            }
            finally
            {
                StageEvalContext.Current = null;
            }

            // A crashed calc drops out of the gate below, which would make the stage easier
            // to pass. Fail the stage instead: callers hold it at its last stored state,
            // keep that state unwritten, and skip the sticky rollup. No stage communication.
            if ( calcFailed )
            {
                result.Log.Add( $"    Stage '{subGroup.Name}': a calculation failed — stage held at last known state" );
                return new SubGroupProcessResult
                {
                    Result = result,
                    Passers = workingPopulation,
                    EvaluationFailed = true,
                    Summary = new StageRunSummary
                    {
                        Order = subGroup.Order,
                        Name = subGroup.Name,
                        CalcCount = calculations.Count,
                        Evaluated = workingPopulation.Count,
                        Written = result.Updated,
                        Unchanged = result.Skipped,
                        Failed = true
                    }
                };
            }

            HashSet<int> finalPassers;

            // Stage logic tree (Option A): when configured, a nested ANY/ALL tree over
            // the Stage's calcs defines the passer set. Leaves reference a calc by Id;
            // All=Intersect, Any=Union, AllFalse/AnyFalse complement against the
            // working population. This is the set-space analog of a DataView filter tree.
            var stageTree = string.IsNullOrWhiteSpace( subGroup.LogicTreeJson )
                ? null
                : LogicTree.Parse<StageLogicLeaf>( subGroup.LogicTreeJson, LogicGroupType.All );

            if ( stageTree != null && !LogicTree.IsEmpty( stageTree ) )
            {
                finalPassers = EvaluateStageLogic( stageTree, matchedByCalcId, workingPopulation );
                result.Log.Add( $"    Stage logic tree → {finalPassers.Count} passers" );
            }
            else
            {
                // Legacy gate (unchanged): when there's no Completion meta-calc, the Stage
                // is "passed" by the intersection of every non-Completion calc's matched
                // persons. This makes transient-only Stages (Shape A — e.g. a single
                // StepCompletion calc with no Person Attr sink) gate prerequisites
                // correctly. Previous behavior fail-opened to the full workingPopulation,
                // which broke chained Stages.
                if ( completionPassers == null && nonCompletionMatched.Count > 0 )
                {
                    completionPassers = new HashSet<int>( nonCompletionMatched[0] );
                    for ( int i = 1; i < nonCompletionMatched.Count; i++ )
                    {
                        completionPassers.IntersectWith( nonCompletionMatched[i] );
                    }
                }

                finalPassers = completionPassers ?? workingPopulation;
            }

            // Stage-level transition detection. A person newly entering this Stage's
            // passer set (vs prior runs) triggers OnCompleteSystemCommunication if set.
            // Dedup is handled by JourneyCommunicationLog (one row per Stage per person).
            if ( subGroup.OnCompleteSystemCommunicationId.HasValue && finalPassers != null && finalPassers.Count > 0 )
            {
                QueueCommunicationLogs(
                    CommunicationContextType.Stage,
                    subGroup.Id,
                    subGroup.OnCompleteSystemCommunicationId.Value,
                    finalPassers,
                    rockContext, result );
            }

            return new SubGroupProcessResult
            {
                Result = result,
                Passers = finalPassers,
                MatchedByCalcId = matchedByCalcId,
                Summary = new StageRunSummary
                {
                    Order = subGroup.Order,
                    Name = subGroup.Name,
                    CalcCount = calculations.Count,
                    Evaluated = workingPopulation.Count,
                    Passers = finalPassers?.Count ?? 0,
                    Written = result.Updated,
                    Unchanged = result.Skipped,
                    Skipped = false
                }
            };
        }

        /// <summary>
        /// Folds a Stage's logic tree into a passer set. Leaves resolve to a calc's
        /// matched-person set; groups combine in set-space: All=Intersect, Any=Union,
        /// AllFalse = population minus the union of children (in none), AnyFalse =
        /// population minus the intersection of children (not in all). An unconfigured
        /// or empty node matches nobody. Each call returns a fresh set, so the source
        /// matched sets are never mutated.
        /// </summary>
        private static HashSet<int> EvaluateStageLogic(
            LogicNode<StageLogicLeaf> node,
            Dictionary<int, HashSet<int>> matchedByCalcId,
            HashSet<int> population )
        {
            if ( node == null )
            {
                return new HashSet<int>();
            }

            if ( node.IsLeaf )
            {
                if ( node.Leaf != null && matchedByCalcId.TryGetValue( node.Leaf.CalcId, out var set ) )
                {
                    return new HashSet<int>( set );
                }
                return new HashSet<int>();
            }

            var children = node.Children ?? new List<LogicNode<StageLogicLeaf>>();
            if ( children.Count == 0 )
            {
                return new HashSet<int>();
            }

            switch ( node.Type.Value )
            {
                case LogicGroupType.All:
                {
                    HashSet<int> acc = null;
                    foreach ( var child in children )
                    {
                        var childSet = EvaluateStageLogic( child, matchedByCalcId, population );
                        if ( acc == null )
                        {
                            acc = childSet;
                        }
                        else
                        {
                            acc.IntersectWith( childSet );
                        }
                    }
                    return acc ?? new HashSet<int>();
                }

                case LogicGroupType.Any:
                {
                    var acc = new HashSet<int>();
                    foreach ( var child in children )
                    {
                        acc.UnionWith( EvaluateStageLogic( child, matchedByCalcId, population ) );
                    }
                    return acc;
                }

                case LogicGroupType.AllFalse:
                {
                    // People in NONE of the children: population minus the union.
                    var union = new HashSet<int>();
                    foreach ( var child in children )
                    {
                        union.UnionWith( EvaluateStageLogic( child, matchedByCalcId, population ) );
                    }
                    var res = new HashSet<int>( population );
                    res.ExceptWith( union );
                    return res;
                }

                case LogicGroupType.AnyFalse:
                {
                    // People NOT in all children: population minus the intersection.
                    HashSet<int> inter = null;
                    foreach ( var child in children )
                    {
                        var childSet = EvaluateStageLogic( child, matchedByCalcId, population );
                        if ( inter == null )
                        {
                            inter = childSet;
                        }
                        else
                        {
                            inter.IntersectWith( childSet );
                        }
                    }
                    var res = new HashSet<int>( population );
                    res.ExceptWith( inter ?? new HashSet<int>() );
                    return res;
                }

                default:
                    return new HashSet<int>();
            }
        }

        /// <summary>
        /// Builds the per-stage prefetch bundle consumed via StageEvalContext.Current.
        /// Attribute loads and manual skips are batched for every run shape; sink
        /// values and media aggregates are only prefetched on single-person syncs
        /// (population runs keep their size-aware per-calc reads). Any prefetch
        /// failure degrades to the per-calc fallback paths rather than failing the
        /// stage.
        /// </summary>
        private StageEvalContext BuildStageEvalContext(
            List<JourneyCalculation> calculations,
            HashSet<int> workingPopulation,
            RockContext rockContext,
            SyncResult result )
        {
            var ctx = new StageEvalContext();
            if ( calculations.Count == 0 )
            {
                return ctx;
            }

            try
            {
                // One attribute-value load for every calc in the stage (was one query per calc).
                calculations.LoadAttributes( rockContext );

                // One manual-skips read for the whole stage.
                var calcIds = calculations.Select( c => c.Id ).ToList();
                ctx.ManualSkipPersonIdsByCalcId = new JourneyCalculationSkipService( rockContext ).Queryable().AsNoTracking()
                    .Where( s => calcIds.Contains( s.JourneyCalculationId ) && s.IsActive )
                    .Select( s => new { s.JourneyCalculationId, s.PersonAlias.PersonId } )
                    .ToList()
                    .GroupBy( r => r.JourneyCalculationId )
                    .ToDictionary( g => g.Key, g => new HashSet<int>( g.Select( r => r.PersonId ) ) );

                if ( workingPopulation.Count == 1 )
                {
                    var personId = workingPopulation.First();
                    ctx.SinglePersonId = personId;

                    // One sink read across every sink attribute in the stage for this person.
                    var sinkAttrIds = calculations
                        .Where( c => c.PersonAttributeId.HasValue )
                        .Select( c => c.PersonAttributeId.Value )
                        .Distinct()
                        .ToList();
                    ctx.SinkValueByAttributeId = sinkAttrIds.Count == 0
                        ? new Dictionary<int, string>()
                        : new AttributeValueService( rockContext ).Queryable().AsNoTracking()
                            .Where( av => sinkAttrIds.Contains( av.AttributeId ) && av.EntityId == personId )
                            .Select( av => new { av.AttributeId, av.Value } )
                            .ToList()
                            .GroupBy( x => x.AttributeId )
                            .ToDictionary( g => g.Key, g => g.First().Value ?? string.Empty );

                    // One interactions read across every MediaWatched calc's media element.
                    MediaWatchedCalculation.PrefetchPersonAggregates( calculations, personId, rockContext, ctx );
                }
            }
            catch ( Exception ex )
            {
                // Prefetch is an optimization, never a correctness dependency.
                result.Log.Add( $"    (stage prefetch failed, using per-calc reads: {ex.Message})" );
                ctx.ManualSkipPersonIdsByCalcId = null;
                ctx.SinkValueByAttributeId = null;
                ctx.MediaAggregateByElementId = null;
            }

            return ctx;
        }

        private SyncResult ExecuteCalculation(
            JourneyCalculation calc,
            HashSet<int> workingPopulation,
            RockContext rockContext )
        {
            var runStart = RockDateTime.Now;
            try
            {
                return ExecuteCalculationCore( calc, workingPopulation, rockContext, runStart );
            }
            catch ( Exception ex )
            {
                // A calc that throws never reaches the run-record calls in the core, so without
                // this it leaves no row at all - indistinguishable from a stage the cascade
                // drained. Record the failure (which also makes it reprocessable), then rethrow
                // so every caller keeps its existing error handling.
                var failed = new SyncResult();
                failed.Errors.Add( $"JourneyCalculation '{calc.Name}' threw: {ex.Message}" );
                RecordJourneyCalculationRun( calc.Id, runStart, workingPopulation.Count, 0, failed );
                ExceptionLogService.LogException( ex );
                throw;
            }
        }

        private SyncResult ExecuteCalculationCore(
            JourneyCalculation calc,
            HashSet<int> workingPopulation,
            RockContext rockContext,
            DateTime runStart )
        {
            var result = new SyncResult();

            var entityType = EntityTypeCache.Get( calc.CalculationTypeEntityTypeId );
            if ( entityType == null )
            {
                result.Errors.Add( $"EntityType Id {calc.CalculationTypeEntityTypeId} not found." );
                RecordJourneyCalculationRun( calc.Id, runStart, workingPopulation.Count, 0, result );
                return result;
            }

            var component = JourneyCalculationTypeComponent.GetComponent( entityType.Name );
            if ( component == null )
            {
                result.Errors.Add( $"Component '{entityType.Name}' not found." );
                RecordJourneyCalculationRun( calc.Id, runStart, workingPopulation.Count, 0, result );
                return result;
            }

            // Batched by the stage prefetch; per-calc load only when invoked outside
            // a stage evaluation (previews, tags, admin runs).
            if ( calc.Attributes == null )
            {
                calc.LoadAttributes( rockContext );
            }

            // "Sticky" mode: if SkipIfTargetHasValue is set and the calc has a sink
            // attribute, exclude people who already have a non-blank value. Big win
            // for full-population syncs where most people are "done" with the step,
            // and for single-person syncs where the person has already completed it.
            var workingPopulationForEval = workingPopulation;
            HashSet<int> stickySkipIds = null;
            int skippedCount = 0;
            if ( calc.SkipIfTargetHasValue && calc.PersonAttributeId.HasValue && workingPopulation.Count > 0 )
            {
                // Size-aware read (avoids a large-IN clause), then keep only non-blank values.
                var existingForSkip = TryReadSinkValuesFromPrefetch( calc.PersonAttributeId.Value, workingPopulation )
                    ?? ReadExistingAttributeValues( calc.PersonAttributeId.Value, workingPopulation, rockContext );
                var skipPersonIds = new HashSet<int>( existingForSkip
                    .Where( kv => !string.IsNullOrEmpty( kv.Value ) )
                    .Select( kv => kv.Key ) );
                if ( skipPersonIds.Count > 0 )
                {
                    stickySkipIds = skipPersonIds;
                    workingPopulationForEval = new HashSet<int>( workingPopulation );
                    workingPopulationForEval.ExceptWith( skipPersonIds );
                    skippedCount = skipPersonIds.Count;
                }
            }

            // Skip Logic: presence-gated per-calc "Skip If" (PersonFilter-style). People matching the
            // skip conditions are removed from the component evaluation (perf) and folded into the matched
            // set below — so they PASS for stage completion and all set-based downstream gating — while
            // their sink attribute is left blank. Only calcs with a non-empty SkipFilterJson do any work,
            // so unconfigured calcs (the vast majority) are byte-for-byte the previous behavior.
            HashSet<int> skipFilterMatchedIds = null;
            if ( !string.IsNullOrWhiteSpace( calc.SkipFilterJson ) && workingPopulationForEval.Count > 0 )
            {
                var skipMatched = PersonFilterCalculation.EvaluatePopulation(
                    calc.SkipFilterJson, calc.SkipFilterMatchAll, workingPopulationForEval, rockContext );
                if ( skipMatched.Count > 0 )
                {
                    skipFilterMatchedIds = skipMatched;
                    if ( ReferenceEquals( workingPopulationForEval, workingPopulation ) )
                    {
                        workingPopulationForEval = new HashSet<int>( workingPopulation );
                    }
                    workingPopulationForEval.ExceptWith( skipFilterMatchedIds );
                }
            }

            // Manual skips (7038): staff-created per-person skips ride the same path as a
            // "Skip If" filter match — excluded from evaluation, folded into the matched set
            // below, sink left blank. Intersected against the FULL calc population (not the
            // post-sticky eval set) so a manually-skipped person always lands in the matched
            // set regardless of sticky-skip state. One indexed lookup per calc.
            HashSet<int> manualSkipIds = null;
            if ( workingPopulation.Count > 0 )
            {
                HashSet<int> manualSkips;
                var skipCtx = StageEvalContext.Current;
                if ( skipCtx?.ManualSkipPersonIdsByCalcId != null )
                {
                    manualSkips = skipCtx.ManualSkipPersonIdsByCalcId.TryGetValue( calc.Id, out var prefetchedSkips )
                        ? new HashSet<int>( prefetchedSkips )
                        : new HashSet<int>();
                }
                else
                {
                    manualSkips = new HashSet<int>( new JourneyCalculationSkipService( rockContext ).Queryable().AsNoTracking()
                        .Where( s => s.JourneyCalculationId == calc.Id && s.IsActive )
                        .Select( s => s.PersonAlias.PersonId )
                        .ToList() );
                }
                manualSkips.IntersectWith( workingPopulation );
                if ( manualSkips.Count > 0 )
                {
                    manualSkipIds = manualSkips;
                    if ( ReferenceEquals( workingPopulationForEval, workingPopulation ) )
                    {
                        workingPopulationForEval = new HashSet<int>( workingPopulation );
                    }
                    workingPopulationForEval.ExceptWith( manualSkipIds );
                }
            }

            // Short-circuit when sticky-skip / skip-filter / manual skips drained the population
            // entirely. Skipped people still count as passed, so fold them into the matched set
            // before returning.
            if ( workingPopulationForEval.Count == 0 && ( skippedCount > 0 || skipFilterMatchedIds != null || manualSkipIds != null ) )
            {
                if ( stickySkipIds != null )
                {
                    result.MatchedPersonIds.UnionWith( stickySkipIds );
                }
                if ( skipFilterMatchedIds != null )
                {
                    result.MatchedPersonIds.UnionWith( skipFilterMatchedIds );
                }
                if ( manualSkipIds != null )
                {
                    result.MatchedPersonIds.UnionWith( manualSkipIds );
                }
                result.Log.Add( $"    JourneyCalculation '{calc.Name}': 0/{workingPopulation.Count} evaluated (sticky-skipped {skippedCount}, skip-filtered {( skipFilterMatchedIds?.Count ?? 0 )}, manually-skipped {( manualSkipIds?.Count ?? 0 )})" );
                RecordJourneyCalculationRun( calc.Id, runStart, workingPopulation.Count, result.MatchedPersonIds.Count, result );
                return result;
            }

            var matchedResults = component.Evaluate( rockContext, calc, workingPopulationForEval );

            // Central merge-field enrichment: expose any configured person attributes to
            // the Result Lava Template, identically for every calculation type.
            JourneyCalculationTypeComponent.AddMergeFieldAttributeValues( calc, matchedResults, rockContext );

            result.MatchedPersonIds = new HashSet<int>( matchedResults.Keys );

            // Fold skipped people into the matched set (they pass without a sink write).
            //
            // Sticky-skip (SkipIfTargetHasValue) belongs here too: those people were held
            // back from evaluation precisely BECAUSE they already have a value — i.e. they
            // already satisfied this step. Leaving them out of MatchedPersonIds made them
            // fail the stage gate forever the moment the checkbox was ticked, silently
            // regressing everyone who had completed the step. Latent until now only because
            // no active calc sets the flag.
            if ( stickySkipIds != null )
            {
                result.MatchedPersonIds.UnionWith( stickySkipIds );
            }
            if ( skipFilterMatchedIds != null )
            {
                result.MatchedPersonIds.UnionWith( skipFilterMatchedIds );
            }
            if ( manualSkipIds != null )
            {
                result.MatchedPersonIds.UnionWith( manualSkipIds );
            }
            if ( skippedCount > 0 || manualSkipIds != null )
            {
                result.Log.Add( $"    JourneyCalculation '{calc.Name}': {matchedResults.Count}/{workingPopulationForEval.Count} matched (sticky-skipped {skippedCount} already-set, manually-skipped {( manualSkipIds?.Count ?? 0 )})" );
            }
            else
            {
                result.Log.Add( $"    JourneyCalculation '{calc.Name}': {matchedResults.Count}/{workingPopulation.Count} matched" );
            }

            // Sink-optional: when no target attribute is configured the calc is transient.
            // We still report matches (so Stage / Program rollups consume them) but skip
            // the read/diff/write cycle entirely. Transition detection here uses
            // JourneyCommunicationLog as the dedup key since there's no AV to diff against.
            if ( !calc.PersonAttributeId.HasValue )
            {
                if ( calc.OnMatchSystemCommunicationId.HasValue && matchedResults.Count > 0 )
                {
                    QueueCommunicationLogs(
                        CommunicationContextType.Calculation,
                        calc.Id,
                        calc.OnMatchSystemCommunicationId.Value,
                        matchedResults.Keys,
                        rockContext, result );
                }
                RecordJourneyCalculationRun( calc.Id, runStart, workingPopulation.Count, matchedResults.Count, result );
                return result;
            }

            var targetAttribute = AttributeCache.Get( calc.PersonAttributeId.Value );
            if ( targetAttribute == null )
            {
                result.Errors.Add( $"Target attribute Id {calc.PersonAttributeId.Value} not found." );
                RecordJourneyCalculationRun( calc.Id, runStart, workingPopulation.Count, matchedResults.Count, result );
                return result;
            }

            // Batch-read existing attribute values for this attribute, restricted to the
            // population. Served from the stage prefetch on single-person syncs; else
            // size-aware to avoid a large-IN clause on full-population syncs.
            Dictionary<int, string> existingValues = TryReadSinkValuesFromPrefetch( targetAttribute.Id, workingPopulation );
            if ( existingValues == null )
            {
                using ( var readContext = new RockContext() )
                {
                    existingValues = ReadExistingAttributeValues( targetAttribute.Id, workingPopulation, readContext );
                }
            }

            // Build the list of writes needed (resolve Lava templates first, then diff against existing).
            var pendingWrites = new List<AttributeWrite>();

            foreach ( var personId in workingPopulation )
            {
                // Skipped people pass via the matched set and get NO sink write. For filter
                // and manual skips that means the sink stays blank; for sticky skips it means
                // their existing value stands. Sticky especially must not fall through — it
                // never entered matchedResults, so a NoMatchBehavior.WriteLava calc would
                // stamp the no-match value over the very completion that made it sticky.
                if ( ( stickySkipIds != null && stickySkipIds.Contains( personId ) )
                    || ( skipFilterMatchedIds != null && skipFilterMatchedIds.Contains( personId ) )
                    || ( manualSkipIds != null && manualSkipIds.Contains( personId ) ) )
                {
                    continue;
                }

                string newValue = null;

                if ( matchedResults.TryGetValue( personId, out var mergeFields ) )
                {
                    newValue = ResolveMatchValue( calc, mergeFields );
                }
                else
                {
                    if ( calc.NoMatchBehavior == NoMatchBehavior.LeaveUnchanged )
                    {
                        result.Skipped++;
                        continue;
                    }
                    else if ( calc.NoMatchBehavior == NoMatchBehavior.ClearValue )
                    {
                        // Empty (not null) so it flows through the diff below: people who
                        // already have no value compare equal and are skipped, so a clearing
                        // calc never inserts empty rows across the population — it only
                        // updates the people who actually had a value.
                        newValue = string.Empty;
                    }
                    else
                    {
                        newValue = ResolveNoMatchValue( calc );
                    }
                }

                if ( newValue != null )
                {
                    existingValues.TryGetValue( personId, out var existingValue );
                    existingValue = existingValue ?? string.Empty;

                    if ( !string.Equals( existingValue, newValue, StringComparison.OrdinalIgnoreCase ) )
                    {
                        pendingWrites.Add( new AttributeWrite
                        {
                            PersonId = personId,
                            NewValue = newValue,
                            IsUpdate = existingValues.ContainsKey( personId )
                        } );
                    }
                    else
                    {
                        result.Skipped++;
                    }
                }
            }

            // Track which persons newly transitioned blank/no-match → matched, so we can
            // queue comm log rows after the writes commit. The set is built from the same
            // pendingWrites list we're about to execute.
            HashSet<int> newlyMatchedPersonIds = null;
            if ( calc.OnMatchSystemCommunicationId.HasValue )
            {
                newlyMatchedPersonIds = new HashSet<int>();
                foreach ( var write in pendingWrites )
                {
                    if ( !matchedResults.ContainsKey( write.PersonId ) ) continue;
                    existingValues.TryGetValue( write.PersonId, out var prior );
                    if ( string.IsNullOrEmpty( prior ) )
                    {
                        // Blank prior → person is newly matched. Queue.
                        newlyMatchedPersonIds.Add( write.PersonId );
                    }
                }
            }

            // Execute writes set-based (chunked, grouped by value) rather than one round-trip
            // per person. A failed chunk is logged and the rest continue.
            int writtenCount = BulkWriteAttributeValues( targetAttribute.Id, pendingWrites, result );
            result.Updated += writtenCount;

            // Queue comm log rows for the newly-matched persons (transition: blank → match).
            // Dedup vs prior logs is handled inside QueueCommunicationLogs.
            if ( newlyMatchedPersonIds != null && newlyMatchedPersonIds.Count > 0 )
            {
                QueueCommunicationLogs(
                    CommunicationContextType.Calculation,
                    calc.Id,
                    calc.OnMatchSystemCommunicationId.Value,
                    newlyMatchedPersonIds,
                    rockContext, result );
            }

            RecordJourneyCalculationRun( calc.Id, runStart, workingPopulation.Count, matchedResults.Count, result );

            return result;
        }

        /// <summary>
        /// Insert JourneyCommunicationLog rows for the given (context, system communication, persons)
        /// — but only for personIds that don't already have an existing log row for the same
        /// (ContextType, ContextId, PersonAliasId). Dedupe is done in a single round-trip read
        /// before bulk-inserting. Map PersonId → primary PersonAliasId via one cached lookup.
        /// </summary>
        private void QueueCommunicationLogs(
            CommunicationContextType contextType,
            int contextId,
            int systemCommunicationId,
            IEnumerable<int> candidatePersonIds,
            RockContext rockContext,
            SyncResult result )
        {
            // Ad-hoc runs (profile render, admin re-sync) freshen data but never send.
            // Guarded here rather than at the three call sites so no future trigger can
            // route around it. The nightly job leaves the flag clear and sends as usual.
            if ( SuppressCommunications ) return;

            var candidateSet = candidatePersonIds as ICollection<int> ?? candidatePersonIds.ToList();
            if ( candidateSet.Count == 0 ) return;

            // Look up persons who ALREADY have a log row for this trigger key — these are
            // the "already-notified" set we'll exclude. JourneyCommunicationLog dedup keys
            // off (ContextType, ContextId, PersonAliasId) so a given trigger fires once
            // per person even across multiple sync passes.
            var ctxTypeInt = ( int ) contextType;
            var alreadyLoggedPersonIds = new JourneyCommunicationLogService( rockContext ).Queryable().AsNoTracking()
                .Where( l => l.ContextType == contextType
                    && l.ContextId == contextId
                    && candidateSet.Contains( l.PersonAlias.PersonId ) )
                .Select( l => l.PersonAlias.PersonId )
                .ToList();

            var toQueue = candidateSet.Except( alreadyLoggedPersonIds ).ToList();
            if ( toQueue.Count == 0 ) return;

            // Map PersonId → primary PersonAliasId (one query)
            var aliasMap = new PersonAliasService( rockContext ).Queryable().AsNoTracking()
                .Where( pa => toQueue.Contains( pa.PersonId )
                    && pa.AliasPersonId.HasValue
                    && pa.AliasPersonId == pa.PersonId )
                .Select( pa => new { pa.PersonId, AliasId = pa.Id } )
                .ToDictionary( x => x.PersonId, x => x.AliasId );

            var nowUtc = RockDateTime.Now;
            var rows = new List<JourneyCommunicationLog>( toQueue.Count );
            foreach ( var personId in toQueue )
            {
                if ( !aliasMap.TryGetValue( personId, out var aliasId ) ) continue;
                rows.Add( new JourneyCommunicationLog
                {
                    ContextType = contextType,
                    ContextId = contextId,
                    PersonAliasId = aliasId,
                    SystemCommunicationId = systemCommunicationId,
                    QueuedDateTime = nowUtc,
                    Guid = System.Guid.NewGuid(),
                    CreatedDateTime = nowUtc,
                    ModifiedDateTime = nowUtc
                } );
            }
            if ( rows.Count == 0 ) return;

            try
            {
                rockContext.BulkInsert( rows );
                result.Log.Add( $"      queued {rows.Count} {contextType} comm log row(s) (template Id {systemCommunicationId})" );
            }
            catch ( Exception ex )
            {
                result.Errors.Add( $"Failed to queue {contextType} comm logs (template {systemCommunicationId}): {ex.Message}" );
                ExceptionLogService.LogException( ex );
            }
        }

        private HashSet<int> BuildBasePopulation( JourneyProgram group, RockContext rockContext )
        {
            // RequiresEnrollment programs: the enrollment table IS the base population.
            // Population filters on the program are the auto-enroll SPEC (used by
            // ReconcileEnrollments), not a runtime filter — anyone who needed to be
            // included was reconciled into the enrollment table already.
            if ( group.RequiresEnrollment )
            {
                var enrolledPersonIds = new JourneyProgramEnrollmentService( rockContext ).Queryable().AsNoTracking()
                    .Where( e => e.JourneyProgramId == group.Id && e.IsActive )
                    .Select( e => e.PersonAlias.PersonId )
                    .Distinct()
                    .ToList();
                return new HashSet<int>( enrolledPersonIds );
            }

            // Legacy: program iterates everyone matching its demographic filters.
            return BuildCandidatePopulation( group, rockContext );
        }

        /// <summary>
        /// Compute the set of Person Ids matching this program's demographic filters
        /// (RecordStatus / Connection / Campus / DataView). Shared by legacy
        /// BuildBasePopulation and by ReconcileEnrollments (auto-enroll spec).
        /// </summary>
        private HashSet<int> BuildCandidatePopulation( JourneyProgram group, RockContext rockContext )
        {
            var query = new PersonService( rockContext ).Queryable().AsNoTracking();

            if ( group.RecordStatusValueId.HasValue )
                query = query.Where( p => p.RecordStatusValueId == group.RecordStatusValueId.Value );
            if ( group.ConnectionStatusValueId.HasValue )
                query = query.Where( p => p.ConnectionStatusValueId == group.ConnectionStatusValueId.Value );
            if ( group.CampusId.HasValue )
                query = query.Where( p => p.PrimaryCampusId == group.CampusId.Value );

            var result = new HashSet<int>( query.Select( p => p.Id ).ToList() );

            if ( group.DataViewId.HasValue )
            {
                var dataView = new DataViewService( rockContext ).Get( group.DataViewId.Value );
                if ( dataView != null )
                {
                    try
                    {
                        var dvIds = dataView
                            .GetQuery( new DataViewGetQueryArgs { DbContext = rockContext, DatabaseTimeoutSeconds = 180 } )
                            .Select( e => e.Id )
                            .ToHashSet();
                        result.IntersectWith( dvIds );
                    }
                    catch ( Exception ex )
                    {
                        ExceptionLogService.LogException( ex );
                        throw new Exception( $"Group '{group.Name}' DataView failed: {ex.Message}", ex );
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Reconcile the enrollment table for this program against its population
        /// spec. Uses Rock's BulkInsert + chunked BulkUpdate so an initial
        /// reconciliation of 30k+ candidates completes in seconds rather than
        /// hanging EF for minutes.
        /// </summary>
        public ReconcileResult ReconcileEnrollments( int programId )
        {
            var result = new ReconcileResult();
            using ( var rockContext = new RockContext() )
            {
                var group = new JourneyProgramService( rockContext ).Get( programId );
                if ( group == null )
                {
                    result.Errors.Add( $"Journey Program Id {programId} not found." );
                    return result;
                }
                if ( !group.RequiresEnrollment || !group.AutoEnrollFromPopulation )
                {
                    result.Log.Add( $"Program '{group.Name}' has AutoEnrollFromPopulation=false — nothing to reconcile." );
                    return result;
                }

                var candidates = BuildCandidatePopulation( group, rockContext );
                result.CandidatePopulation = candidates.Count;
                result.Log.Add( $"Program '{group.Name}': candidate population {candidates.Count}" );

                // Snapshot current enrollment state (active + inactive) in one round trip.
                var existing = new JourneyProgramEnrollmentService( rockContext ).Queryable().AsNoTracking()
                    .Where( e => e.JourneyProgramId == group.Id )
                    .Select( e => new { e.Id, PersonId = e.PersonAlias.PersonId, e.IsActive } )
                    .ToList();

                var activeEnrolledPersonIds = new HashSet<int>(
                    existing.Where( e => e.IsActive ).Select( e => e.PersonId ) );
                var inactiveEnrolledRowsByPersonId = existing
                    .Where( e => !e.IsActive )
                    .GroupBy( e => e.PersonId )
                    .ToDictionary( g => g.Key, g => g.OrderByDescending( x => x.Id ).First().Id );

                // Partition candidates → new vs needs-reactivation
                var personIdsToInsert = new List<int>();
                var enrollmentIdsToReactivate = new List<int>();
                foreach ( var personId in candidates )
                {
                    if ( activeEnrolledPersonIds.Contains( personId ) ) continue;

                    if ( inactiveEnrolledRowsByPersonId.TryGetValue( personId, out var inactiveId ) )
                    {
                        enrollmentIdsToReactivate.Add( inactiveId );
                    }
                    else
                    {
                        personIdsToInsert.Add( personId );
                    }
                }

                var nowUtc = RockDateTime.Now;

                // BULK INSERT new rows. Load all primary aliases in one query
                // (one-shot ~50k rows, far cheaper than 30k `Contains` calls).
                if ( personIdsToInsert.Count > 0 )
                {
                    var primaryAliasMap = new PersonAliasService( rockContext ).Queryable().AsNoTracking()
                        .Where( pa => pa.AliasPersonId.HasValue && pa.AliasPersonId == pa.PersonId )
                        .Select( pa => new { pa.PersonId, AliasId = pa.Id } )
                        .ToDictionary( x => x.PersonId, x => x.AliasId );

                    var newRows = new List<JourneyProgramEnrollment>( personIdsToInsert.Count );
                    foreach ( var personId in personIdsToInsert )
                    {
                        if ( !primaryAliasMap.TryGetValue( personId, out var aliasId ) ) continue;
                        newRows.Add( new JourneyProgramEnrollment
                        {
                            JourneyProgramId = group.Id,
                            PersonAliasId = aliasId,
                            EnrolledDateTime = nowUtc,
                            IsActive = true,
                            Source = "AutoEnroll",
                            Guid = System.Guid.NewGuid(),
                            CreatedDateTime = nowUtc,
                            ModifiedDateTime = nowUtc
                        } );
                    }
                    if ( newRows.Count > 0 )
                    {
                        rockContext.BulkInsert( newRows );
                        result.Added = newRows.Count;
                    }
                }

                // BULK REACTIVATE inactive rows. Chunk by ~2000 to keep the
                // generated IN-list tractable.
                if ( enrollmentIdsToReactivate.Count > 0 )
                {
                    int batchSize = 2000;
                    for ( int offset = 0; offset < enrollmentIdsToReactivate.Count; offset += batchSize )
                    {
                        var chunk = enrollmentIdsToReactivate.Skip( offset ).Take( batchSize ).ToList();
                        var q = new JourneyProgramEnrollmentService( rockContext ).Queryable()
                            .Where( e => chunk.Contains( e.Id ) );
                        rockContext.BulkUpdate( q, e => new JourneyProgramEnrollment
                        {
                            IsActive = true,
                            UnenrolledDateTime = null,
                            ModifiedDateTime = nowUtc
                        } );
                        result.Reactivated += chunk.Count;
                    }
                }

                // BULK SOFT-UNENROLL the no-longer-matching people, if configured.
                if ( group.AutoUnenrollOnPopulationLeave )
                {
                    var staleIds = existing
                        .Where( e => e.IsActive && !candidates.Contains( e.PersonId ) )
                        .Select( e => e.Id )
                        .ToList();
                    int batchSize = 2000;
                    for ( int offset = 0; offset < staleIds.Count; offset += batchSize )
                    {
                        var chunk = staleIds.Skip( offset ).Take( batchSize ).ToList();
                        var q = new JourneyProgramEnrollmentService( rockContext ).Queryable()
                            .Where( e => chunk.Contains( e.Id ) );
                        rockContext.BulkUpdate( q, e => new JourneyProgramEnrollment
                        {
                            IsActive = false,
                            UnenrolledDateTime = nowUtc,
                            ModifiedDateTime = nowUtc
                        } );
                        result.SoftUnenrolled += chunk.Count;
                    }
                }

                result.ActiveAfter = activeEnrolledPersonIds.Count + result.Added + result.Reactivated - result.SoftUnenrolled;
                result.Log.Add( $"  Added {result.Added}, Reactivated {result.Reactivated}, Soft-Unenrolled {result.SoftUnenrolled}, ActiveAfter {result.ActiveAfter}" );
            }
            return result;
        }

        /// <summary>
        /// Keeps one active enrollment per person in the program: for anyone with more than one
        /// active row (a person merge moves the old profile's alias, and its enrollment, onto the
        /// survivor), the lowest Id stays and the rest are soft-unenrolled the same way
        /// AutoUnenrollOnPopulationLeave does it. The lowest Id is the row the engine writes stage
        /// status to. ReconcileEnrollments only reactivates a row for a person with no active row,
        /// so retired extras stay retired. Returns the number of rows retired.
        /// </summary>
        public int RetireDuplicateEnrollments( int programId )
        {
            using ( var rockContext = new RockContext() )
            {
                var activeRows = new JourneyProgramEnrollmentService( rockContext ).Queryable().AsNoTracking()
                    .Where( e => e.JourneyProgramId == programId && e.IsActive );

                var duplicatedPersonIds = activeRows
                    .GroupBy( e => e.PersonAlias.PersonId )
                    .Where( g => g.Count() > 1 )
                    .Select( g => g.Key )
                    .ToList();

                if ( duplicatedPersonIds.Count == 0 )
                {
                    return 0;
                }

                var extraIds = new List<int>();
                int batchSize = 2000;
                for ( int offset = 0; offset < duplicatedPersonIds.Count; offset += batchSize )
                {
                    var personChunk = duplicatedPersonIds.Skip( offset ).Take( batchSize ).ToList();
                    var rows = activeRows
                        .Where( e => personChunk.Contains( e.PersonAlias.PersonId ) )
                        .Select( e => new { e.Id, PersonId = e.PersonAlias.PersonId } )
                        .ToList();
                    extraIds.AddRange( rows
                        .GroupBy( r => r.PersonId )
                        .SelectMany( g => g.OrderBy( r => r.Id ).Skip( 1 ).Select( r => r.Id ) ) );
                }

                var nowUtc = RockDateTime.Now;
                for ( int offset = 0; offset < extraIds.Count; offset += batchSize )
                {
                    var chunk = extraIds.Skip( offset ).Take( batchSize ).ToList();
                    var q = new JourneyProgramEnrollmentService( rockContext ).Queryable()
                        .Where( e => chunk.Contains( e.Id ) && e.IsActive );
                    rockContext.BulkUpdate( q, e => new JourneyProgramEnrollment
                    {
                        IsActive = false,
                        UnenrolledDateTime = nowUtc,
                        ModifiedDateTime = nowUtc
                    } );
                }

                return extraIds.Count;
            }
        }

        /// <summary>
        /// "Reset Enrollment": removes enrollees from a program. Touches ONLY the enrollment
        /// table — no Person Attributes or calc data are changed. Hard delete (not
        /// soft-unenroll), so this is a clean reset:
        ///  - Auto-Enroll ON  (AutoEnrollFromPopulation): keep the auto-enrolled rows
        ///    (Source = "AutoEnroll") and remove the manually-added ones (any other / null
        ///    Source). Anyone still in the population is re-added fresh on the next reconcile.
        ///  - Auto-Enroll OFF: remove every enrollment row for the program.
        /// </summary>
        public ResetEnrollmentResult ResetEnrollment( int programId )
        {
            var result = new ResetEnrollmentResult();
            using ( var rockContext = new RockContext() )
            {
                var group = new JourneyProgramService( rockContext ).Get( programId );
                if ( group == null )
                {
                    result.Errors.Add( $"Journey Program Id {programId} not found." );
                    return result;
                }

                result.AutoEnrollMode = group.AutoEnrollFromPopulation;
                if ( group.AutoEnrollFromPopulation )
                {
                    result.KeptAutoEnrolled = new JourneyProgramEnrollmentService( rockContext ).Queryable().AsNoTracking()
                        .Count( e => e.JourneyProgramId == programId && e.Source == "AutoEnroll" );

                    // Keep auto-enrolled rows; remove manual (and null-Source) adds.
                    result.Removed = rockContext.Database.ExecuteSqlCommand(
                        "DELETE FROM [_com_razayya_JourneyTrack_JourneyProgramEnrollment] WHERE [JourneyProgramId] = @p0 AND ( [Source] IS NULL OR [Source] <> @p1 )",
                        programId, "AutoEnroll" );
                }
                else
                {
                    // No auto-enroll: clear everyone.
                    result.Removed = rockContext.Database.ExecuteSqlCommand(
                        "DELETE FROM [_com_razayya_JourneyTrack_JourneyProgramEnrollment] WHERE [JourneyProgramId] = @p0",
                        programId );
                }
            }
            return result;
        }

        private static string ResolveMatchValue( JourneyCalculation calc, Dictionary<string, object> mergeFields )
        {
            if ( !string.IsNullOrWhiteSpace( calc.ResultLavaTemplate ) )
            {
                return calc.ResultLavaTemplate.ResolveMergeFields( mergeFields );
            }

            return mergeFields.ContainsKey( "Matched" ) ? mergeFields["Matched"]?.ToString() : "True";
        }

        private static string ResolveNoMatchValue( JourneyCalculation calc )
        {
            if ( !string.IsNullOrWhiteSpace( calc.NoMatchLavaTemplate ) )
            {
                return calc.NoMatchLavaTemplate.ResolveMergeFields(
                    new Dictionary<string, object> { { "Matched", false } } );
            }

            return null;
        }

        /// <summary>
        /// Reads existing AttributeValue strings for an attribute, keyed by EntityId (PersonId),
        /// restricted to the given population. Avoids the large-IN-clause trap: for a big
        /// population a per-id IN() expands into tens of thousands of parameters that are slow
        /// to compile and transmit (this was the ~11s-per-calc cost on full-population syncs).
        /// For large populations we instead read every row for the attribute — an index seek
        /// bounded by the enrolled population for a dedicated sink attribute — and filter in
        /// memory. Small populations (single-person / collapsed downstream stages) keep the
        /// cheap IN() path so they never over-read.
        /// </summary>
        private Dictionary<int, string> ReadExistingAttributeValues( int attributeId, HashSet<int> population, RockContext rockContext )
        {
            const int inClauseThreshold = 2000;
            var query = new AttributeValueService( rockContext ).Queryable().AsNoTracking()
                .Where( av => av.AttributeId == attributeId && av.EntityId.HasValue );

            if ( population.Count <= inClauseThreshold )
            {
                var ids = population.ToList();
                return query.Where( av => ids.Contains( av.EntityId.Value ) )
                    .Select( av => new { av.EntityId, av.Value } )
                    .ToList()
                    .ToDictionary( av => av.EntityId.Value, av => av.Value ?? string.Empty );
            }

            return query
                .Select( av => new { av.EntityId, av.Value } )
                .ToList()
                .Where( av => population.Contains( av.EntityId.Value ) )
                .ToDictionary( av => av.EntityId.Value, av => av.Value ?? string.Empty );
        }

        /// <summary>
        /// Writes AttributeValue rows set-based instead of one ExecuteSqlCommand per person.
        /// Groups writes by target value (so each statement carries a single value parameter),
        /// then issues chunked multi-row INSERTs for new rows and chunked UPDATEs for changed
        /// rows — ~1000 entities per round-trip rather than one. This is the dominant win on
        /// full-population syncs (the program rollup alone was writing 30k+ rows one statement
        /// at a time). Mirrors the raw-SQL + IsPersistedValueDirty convention used elsewhere
        /// here: it bypasses EF change tracking and Rock save hooks; the dirty flag triggers a
        /// lazy recompute of the persisted Value* columns. A failed chunk is logged and the
        /// remaining chunks continue, matching the previous per-batch resilience.
        /// </summary>
        private int BulkWriteAttributeValues( int attributeId, List<AttributeWrite> writes, SyncResult result, Action<int> onProgress = null )
        {
            int written = 0;
            written += WriteAttributeValueChunks( attributeId, writes.Where( w => !w.IsUpdate ).GroupBy( w => w.NewValue ), false, result, written, onProgress );
            written += WriteAttributeValueChunks( attributeId, writes.Where( w => w.IsUpdate ).GroupBy( w => w.NewValue ), true, result, written, onProgress );
            return written;
        }

        private int WriteAttributeValueChunks( int attributeId, IEnumerable<IGrouping<string, AttributeWrite>> groups, bool isUpdate, SyncResult result, int alreadyWritten, Action<int> onProgress )
        {
            const int chunkSize = 1000;
            int writtenHere = 0;

            foreach ( var grp in groups )
            {
                var ids = grp.Select( w => w.PersonId ).ToList();
                for ( int i = 0; i < ids.Count; i += chunkSize )
                {
                    var chunk = ids.GetRange( i, Math.Min( chunkSize, ids.Count - i ) );

                    // args[0]=attributeId, args[1]=value, args[2..]=entityIds → @p0, @p1, @p2..
                    var args = new object[2 + chunk.Count];
                    args[0] = attributeId;
                    args[1] = (object)grp.Key ?? DBNull.Value;
                    for ( int k = 0; k < chunk.Count; k++ )
                    {
                        args[2 + k] = chunk[k];
                    }

                    string sql;
                    if ( isUpdate )
                    {
                        var inList = string.Join( ",", chunk.Select( ( _, k ) => $"@p{2 + k}" ) );
                        sql = $@"UPDATE [AttributeValue] SET [Value] = @p1, [ModifiedDateTime] = GETDATE(), [IsPersistedValueDirty] = 1
WHERE [AttributeId] = @p0 AND [EntityId] IN ({inList})";
                    }
                    else
                    {
                        var valuesList = string.Join( ",", chunk.Select( ( _, k ) => $"(@p{2 + k})" ) );
                        sql = $@"INSERT INTO [AttributeValue] ([IsSystem],[AttributeId],[EntityId],[Value],[Guid],[CreatedDateTime],[ModifiedDateTime],[IsPersistedValueDirty])
SELECT 0, @p0, v.EntityId, @p1, NEWID(), GETDATE(), GETDATE(), 1
FROM ( VALUES {valuesList} ) v(EntityId)
WHERE NOT EXISTS ( SELECT 1 FROM [AttributeValue] av WHERE av.[AttributeId] = @p0 AND av.[EntityId] = v.EntityId )";
                    }

                    try
                    {
                        using ( var writeContext = new RockContext() )
                        {
                            writeContext.Database.ExecuteSqlCommand( sql, args );
                        }
                        writtenHere += chunk.Count;
                        onProgress?.Invoke( alreadyWritten + writtenHere );
                    }
                    catch ( Exception ex )
                    {
                        result.Errors.Add( $"Bulk {( isUpdate ? "update" : "insert" )} of attribute {attributeId} failed for {chunk.Count} row(s): {ex.Message}" );
                        ExceptionLogService.LogException( ex );
                    }
                }
            }

            return writtenHere;
        }

        /// <summary>
        /// Existing sink values served from the stage prefetch — non-null only on a
        /// single-person sync whose prefetch covered this population. A missing
        /// person key means no AttributeValue row exists (preserves insert-vs-update
        /// semantics). Returns null when the caller must run its own read.
        /// </summary>
        private static Dictionary<int, string> TryReadSinkValuesFromPrefetch( int attributeId, HashSet<int> population )
        {
            var ctx = StageEvalContext.Current;
            if ( ctx?.SinglePersonId == null || ctx.SinkValueByAttributeId == null
                || population.Count != 1 || population.First() != ctx.SinglePersonId.Value )
            {
                return null;
            }

            return ctx.SinkValueByAttributeId.TryGetValue( attributeId, out var value )
                ? new Dictionary<int, string> { { ctx.SinglePersonId.Value, value } }
                : new Dictionary<int, string>();
        }

        private void RecordJourneyCalculationRun( int calculationId, DateTime runStart, int populationCount, int matchedCount, SyncResult result )
        {
            // Render-path (single-person) evaluations only log calcs that actually changed
            // something or errored — a no-change render row is noise, and each row costs a
            // fresh RockContext + INSERT round trip inside the page render.
            if ( _suppressNoChangeRunLogs && result.Updated == 0 && !result.Errors.Any() )
            {
                return;
            }

            try
            {
                using ( var runContext = new RockContext() )
                {
                    var run = new JourneyCalculationRun
                    {
                        JourneyCalculationId = calculationId,
                        RunDateTime = runStart,
                        CompletedDateTime = RockDateTime.Now,
                        RunByPersonAliasId = RunByPersonAliasId,
                        PopulationCount = populationCount,
                        MatchedCount = matchedCount,
                        UpdatedCount = result.Updated,
                        SkippedCount = result.Skipped,
                        ErrorCount = result.Errors.Count,
                        WasSuccessful = !result.Errors.Any(),
                        StatusMessage = result.Errors.Any()
                            ? string.Join( "\n", result.Errors )
                            : null
                    };

                    new JourneyCalculationRunService( runContext ).Add( run );
                    runContext.SaveChanges();
                }
            }
            catch ( Exception ex )
            {
                result.Errors.Add( $"Failed to record JourneyCalculationRun: {ex.Message}" );
            }
        }

        #endregion

        #region Internal Classes

        private class SubGroupProcessResult
        {
            public SyncResult Result { get; set; }
            public HashSet<int> Passers { get; set; }
            public StageRunSummary Summary { get; set; }
            /// <summary>
            /// True when the stage's evaluation failed and Passers is a fail-open
            /// placeholder (kept so prerequisites don't hard-block). Callers must
            /// not persist these passer sets as real state.
            /// </summary>
            public bool EvaluationFailed { get; set; }

            /// <summary>
            /// Per-calc matched sets for this stage (calc Id -> matched person Ids), as
            /// computed during evaluation. Surfaced so single-person callers get live
            /// per-step truth as a byproduct of the sync they already ran — the profile
            /// block needs it to tell an earned completion apart from a stale sink value
            /// that NoMatchBehavior.LeaveUnchanged left behind.
            /// </summary>
            public Dictionary<int, HashSet<int>> MatchedByCalcId { get; set; }
        }

        private class AttributeWrite
        {
            public int PersonId { get; set; }
            public string NewValue { get; set; }
            public bool IsUpdate { get; set; }
        }

        #endregion

        #region Read-only progress for UI surfaces

        /// <summary>
        /// Progress for one person across one Journey Program, for the Person Profile
        /// progress block (WP9).
        ///
        /// Default path serves the engine-maintained enrollment stage status — one indexed
        /// row read, no evaluation. <paramref name="forceLive"/> instead runs a real
        /// single-person sync of every Stage: it evaluates the cascade, WRITES sink
        /// AttributeValues, and persists stage status. (An earlier version of this comment
        /// claimed the method never writes — that was never true of the live path, which
        /// goes through ExecuteCalculation like any other sync.) Callers wanting live truth
        /// with no side effects at all want GetStageCalcProgressForPerson, which is built on
        /// DescribeProgress rather than Evaluate.
        ///
        /// Ad-hoc callers should set <see cref="SuppressCommunications"/> so a data-freshness
        /// pass can't trigger member-facing sends.
        /// </summary>
        public ProgramProgressResult GetProgramProgressForPerson( int programId, int personId, bool forceLive = false )
        {
            var result = new ProgramProgressResult { PersonId = personId, ProgramId = programId };
            _suppressNoChangeRunLogs = true;

            using ( var rockContext = new RockContext() )
            {
                var program = new JourneyProgramService( rockContext ).Get( programId );
                if ( program == null )
                {
                    result.NotFound = true;
                    return result;
                }
                result.ProgramName = program.Name;

                var population = new HashSet<int> { personId };
                var stages = new StageService( rockContext ).Queryable()
                    .Where( s => s.JourneyProgramId == program.Id && s.IsActive )
                    .OrderBy( s => s.Order )
                    .ThenBy( s => s.Name )
                    .ToList();

                // Fast path: serve the engine-maintained enrollment state (one indexed row
                // read) instead of re-running every calc. Only complete state is served —
                // a stage added since the person's last sync forces one live pass, which
                // then persists the fuller map below (self-healing).
                if ( !forceLive )
                {
                    var storedJson = new JourneyProgramEnrollmentService( rockContext ).Queryable().AsNoTracking()
                        .Where( e => e.JourneyProgramId == program.Id && e.IsActive && e.PersonAlias.PersonId == personId )
                        .OrderBy( e => e.Id )
                        .Select( e => e.StageStatusJson )
                        .FirstOrDefault();

                    var storedState = ParseStageStatus( storedJson );
                    if ( storedState.Count > 0 && stages.All( s => storedState.ContainsKey( s.Id ) ) )
                    {
                        bool sawIncompleteStored = false;
                        foreach ( var stage in stages )
                        {
                            var entry = new StageProgressEntry
                            {
                                StageId = stage.Id,
                                StageName = stage.Name,
                                Order = stage.Order,
                                Passed = storedState[stage.Id]
                            };
                            if ( !entry.Passed && !sawIncompleteStored )
                            {
                                entry.IsCurrent = true;
                                sawIncompleteStored = true;
                            }
                            result.Stages.Add( entry );
                        }

                        result.AllPassed = result.Stages.Count > 0 && result.Stages.All( s => s.Passed );
                        result.FromStoredState = true;
                        return result;
                    }
                }

                // Live path (no or incomplete stored state): evaluate every stage, then
                // persist what was computed so the next render takes the fast path.
                var stagePassers = new Dictionary<int, HashSet<int>>();
                var erroredStageIds = new HashSet<int>();
                Dictionary<int, Dictionary<int, bool>> heldState = null;
                bool sawIncomplete = false;

                foreach ( var stage in stages )
                {
                    var stageEntry = new StageProgressEntry { StageId = stage.Id, StageName = stage.Name, Order = stage.Order };

                    try
                    {
                        var subResult = ProcessSubGroupInternal( stage, population, stagePassers, rockContext );
                        if ( subResult.EvaluationFailed )
                        {
                            erroredStageIds.Add( stage.Id );
                            heldState = heldState ?? LoadStoredStageStatus( program.Id, population, rockContext );
                            stagePassers[stage.Id] = HeldPassers( stage.Id, population, heldState );
                        }
                        else
                        {
                            stagePassers[stage.Id] = subResult.Passers;
                        }
                        stageEntry.Passed = stagePassers[stage.Id].Contains( personId );

                        // Per-calc truth, free: the stage already computed these sets to
                        // feed its logic tree. Only record calcs that actually ran — a
                        // stage that short-circuited or failed leaves MatchedByCalcId null,
                        // and those calcs must stay absent so the UI reads them as unknown
                        // rather than lapsed. (See ProgramProgressResult.CalcMatched.)
                        if ( subResult.MatchedByCalcId != null && !subResult.EvaluationFailed )
                        {
                            foreach ( var kv in subResult.MatchedByCalcId )
                            {
                                result.CalcMatched[kv.Key] = kv.Value != null && kv.Value.Contains( personId );
                            }
                        }
                    }
                    catch ( Exception ex )
                    {
                        stageEntry.ErrorMessage = ex.Message;
                        erroredStageIds.Add( stage.Id );
                        heldState = heldState ?? LoadStoredStageStatus( program.Id, population, rockContext );
                        stagePassers[stage.Id] = HeldPassers( stage.Id, population, heldState );
                        stageEntry.Passed = stagePassers[stage.Id].Contains( personId );
                    }

                    if ( !stageEntry.Passed && !sawIncomplete )
                    {
                        stageEntry.IsCurrent = true;
                        sawIncomplete = true;
                    }

                    result.Stages.Add( stageEntry );
                }

                result.AllPassed = result.Stages.Count > 0 && result.Stages.All( s => s.Passed );

                WriteEnrollmentStageStatusForPerson( program.Id, personId, stagePassers, erroredStageIds, new SyncResult(), rockContext );
            }

            return result;
        }

        /// <summary>
        /// Read-only, per-calculation progress for one person — a uniform merge-field
        /// dictionary covering every calc type (see JourneyCalculationTypeComponent
        /// .DescribeProgress for the Matched/Current/Target contract). Unlike a sync,
        /// this never writes sink attributes, and unlike Evaluate it reports partial
        /// progress ("3 of 4 attendances") for persons who have not matched yet.
        /// Consumed by the {% journeycalcprogress %} Lava tag.
        /// </summary>
        /// <returns>The progress dictionary, or null when the calculation doesn't exist.</returns>
        public Dictionary<string, object> GetCalcProgressForPerson( int calculationId, int personId, bool includeStageStatus = false )
        {
            using ( var rockContext = new RockContext() )
            {
                var calc = new JourneyCalculationService( rockContext ).Queryable().AsNoTracking()
                    .Include( c => c.CalculationTypeEntityType )
                    .Include( c => c.Stage )
                    .FirstOrDefault( c => c.Id == calculationId );

                if ( calc == null )
                {
                    return null;
                }

                var stageStatus = includeStageStatus ? GetStageStatusEntry( calc.Stage, personId ) : null;
                return BuildCalcProgressEntry( calc, personId, stageStatus, rockContext );
            }
        }

        /// <summary>
        /// Read-only progress for every active calculation in a Stage, ordered by
        /// calc Order. Same per-entry shape as <see cref="GetCalcProgressForPerson"/>.
        /// </summary>
        public List<Dictionary<string, object>> GetStageCalcProgressForPerson( int stageId, int personId, bool includeStageStatus = false )
        {
            var entries = new List<Dictionary<string, object>>();

            using ( var rockContext = new RockContext() )
            {
                var calcs = new JourneyCalculationService( rockContext ).Queryable().AsNoTracking()
                    .Include( c => c.CalculationTypeEntityType )
                    .Include( c => c.Stage )
                    .Where( c => c.StageId == stageId && c.IsActive )
                    .OrderBy( c => c.Order )
                    .ThenBy( c => c.Id )
                    .ToList();

                var stageStatus = includeStageStatus && calcs.Count > 0
                    ? GetStageStatusEntry( calcs[0].Stage, personId )
                    : null;

                foreach ( var calc in calcs )
                {
                    // Per-calc isolation: one failing component (e.g. a cold-cache SQL
                    // timeout on a MediaWatched Interaction query) must not kill the
                    // whole stage list. The failed entry keeps its identity fields and
                    // carries the innermost error message in "Error".
                    try
                    {
                        entries.Add( BuildCalcProgressEntry( calc, personId, stageStatus, rockContext ) );
                    }
                    catch ( Exception ex )
                    {
                        entries.Add( new Dictionary<string, object>
                        {
                            { "CalcId", calc.Id },
                            { "CalcGuid", calc.Guid },
                            { "CalcName", calc.Name },
                            { "CalcIsActive", calc.IsActive },
                            { "CalcOrder", calc.Order },
                            { "StageId", calc.StageId },
                            { "StageGuid", calc.Stage?.Guid },
                            { "StageName", calc.Stage?.Name },
                            { "StageOrder", calc.Stage?.Order ?? 0 },
                            { "Matched", false },
                            { "Current", 0m },
                            { "Target", 1m },
                            { "ProgressPercent", 0m },
                            { "Error", GetInnermostMessage( ex ) }
                        } );
                    }
                }
            }

            return entries;
        }

        /// <summary>
        /// Walks to the innermost exception message — EF wraps SQL errors in
        /// EntityCommandExecutionException whose own message is useless.
        /// </summary>
        internal static string GetInnermostMessage( Exception ex )
        {
            while ( ex.InnerException != null )
            {
                ex = ex.InnerException;
            }
            return ex.Message;
        }

        /// <summary>
        /// Evaluates the person's whole program (read-only) and picks out the one
        /// Stage's pass/current entry. Costs a full program evaluation — only run
        /// when the caller asked for stage status.
        /// </summary>
        private StageProgressEntry GetStageStatusEntry( Stage stage, int personId )
        {
            if ( stage == null )
            {
                return null;
            }

            var programProgress = GetProgramProgressForPerson( stage.JourneyProgramId, personId );
            return programProgress.Stages.FirstOrDefault( s => s.StageId == stage.Id );
        }

        /// <summary>
        /// Assembles the uniform progress dictionary for one calc + person: calc/stage
        /// identity, the component's DescribeProgress fields, a clamped ProgressPercent,
        /// and the sink attribute's current value (when the calc writes one).
        /// </summary>
        private Dictionary<string, object> BuildCalcProgressEntry(
            JourneyCalculation calc,
            int personId,
            StageProgressEntry stageStatus,
            RockContext rockContext )
        {
            var entry = new Dictionary<string, object>
            {
                { "CalcId", calc.Id },
                { "CalcGuid", calc.Guid },
                { "CalcName", calc.Name },
                { "CalcIsActive", calc.IsActive },
                { "CalcOrder", calc.Order },
                { "StageId", calc.StageId },
                { "StageGuid", calc.Stage?.Guid },
                { "StageName", calc.Stage?.Name },
                { "StageOrder", calc.Stage?.Order ?? 0 },
                { "Matched", false },
                { "Current", 0m },
                { "Target", 1m }
            };

            var component = CalculationTypes.JourneyCalculationTypeComponent.GetComponent( calc.CalculationTypeEntityType?.Name );
            entry["CalcType"] = component?.Title ?? calc.CalculationTypeEntityType?.FriendlyName;

            if ( component != null )
            {
                if ( calc.Attributes == null )
                {
                    calc.LoadAttributes( rockContext );
                }

                var progress = component.DescribeProgress( rockContext, calc, personId );
                if ( progress != null )
                {
                    foreach ( var field in progress )
                    {
                        entry[field.Key] = field.Value;
                    }
                }
            }

            // Manual skip (7038): an active skip reads as satisfied on every progress
            // surface — the member's app stops prompting for the item — and is flagged
            // separately so UIs can render "Skipped" distinctly from earned completion.
            bool manuallySkipped = new JourneyCalculationSkipService( rockContext ).Queryable().AsNoTracking()
                .Any( s => s.JourneyCalculationId == calc.Id && s.IsActive && s.PersonAlias.PersonId == personId );
            entry["ManuallySkipped"] = manuallySkipped;
            if ( manuallySkipped )
            {
                entry["Matched"] = true;
            }

            // Skip Logic (engine parity): a person matching the calc's "Skip If" filter
            // passes the stage gate with a blank sink, so progress surfaces must report
            // them satisfied too — otherwise the drawers/tags contradict the engine's
            // verdict for skip-filtered people. Flagged separately like manual skips.
            bool skipFiltered = false;
            if ( !manuallySkipped && !string.IsNullOrWhiteSpace( calc.SkipFilterJson ) )
            {
                skipFiltered = PersonFilterCalculation.EvaluatePopulation(
                        calc.SkipFilterJson, calc.SkipFilterMatchAll, new HashSet<int> { personId }, rockContext )
                    .Contains( personId );
            }
            entry["SkipFiltered"] = skipFiltered;
            if ( skipFiltered )
            {
                entry["Matched"] = true;
            }

            // Progress toward the requirement, clamped to 0-100. Matched always
            // reads 100 even if the component's Current has since drifted below
            // Target-shaped math (e.g. sticky-skip semantics).
            bool matched = entry["Matched"] is bool matchedBool && matchedBool;
            decimal current = ToDecimalSafe( entry["Current"] );
            decimal target = ToDecimalSafe( entry["Target"] );
            entry["ProgressPercent"] = matched
                ? 100m
                : ( target > 0 ? Math.Min( 100m, Math.Round( current * 100m / target, 1 ) ) : 0m );

            // Current sink attribute value (null for transient calcs).
            string sinkKey = null;
            string sinkValue = null;
            string sinkTextValue = null;
            if ( calc.PersonAttributeId.HasValue )
            {
                sinkKey = AttributeCache.Get( calc.PersonAttributeId.Value )?.Key;
                var av = new AttributeValueService( rockContext ).GetByAttributeIdAndEntityId( calc.PersonAttributeId.Value, personId );
                sinkValue = av?.Value;
                sinkTextValue = string.IsNullOrWhiteSpace( av?.PersistedTextValue ) ? av?.Value : av.PersistedTextValue;
            }
            entry["SinkAttributeKey"] = sinkKey;
            entry["SinkValue"] = sinkValue;
            entry["SinkTextValue"] = sinkTextValue;

            if ( stageStatus != null )
            {
                entry["StagePassed"] = stageStatus.Passed;
                entry["StageIsCurrent"] = stageStatus.IsCurrent;
            }

            return entry;
        }

        private static decimal ToDecimalSafe( object value )
        {
            try
            {
                return Convert.ToDecimal( value );
            }
            catch
            {
                return 0m;
            }
        }

        #endregion

        #region Program-level rollup + housekeeping

        /// <summary>
        /// Writes the JourneyProgram's CompletionTargetPersonAttribute for every person
        /// in the base population. A person is "complete" when they appear in every
        /// Stage's passer set (AllStagesPass logic).
        /// <para>
        /// The target is a Date attribute, so the value written is the date the person
        /// first completed the program; not complete reads as blank. The stamp is sticky —
        /// once written it is never overwritten or cleared, so a completion survives a
        /// later lapse in a rolling criterion and never wobbles to a newer date.
        /// </para>
        /// </summary>
        private void WriteProgramRollup(
            JourneyProgram program,
            HashSet<int> basePopulation,
            Dictionary<int, HashSet<int>> stagePassers,
            SyncResult result,
            RockContext rockContext,
            ProgramRunSummary progSummary = null )
        {
            if ( !program.CompletionTargetPersonAttributeId.HasValue || basePopulation.Count == 0 )
            {
                return;
            }
            if ( stagePassers.Count == 0 )
            {
                return;
            }

            var targetAttribute = AttributeCache.Get( program.CompletionTargetPersonAttributeId.Value );
            if ( targetAttribute == null )
            {
                result.Errors.Add( $"Program rollup target attribute Id {program.CompletionTargetPersonAttributeId.Value} not found." );
                return;
            }

            // AllStagesPass: intersection of every stagePassers set
            var completed = new HashSet<int>( basePopulation );
            foreach ( var passers in stagePassers.Values )
            {
                completed.IntersectWith( passers );
            }

            // Read existing AVs (size-aware: avoids a large-IN clause on full-population syncs).
            Dictionary<int, string> existing;
            using ( var readContext = new RockContext() )
            {
                existing = ReadExistingAttributeValues( targetAttribute.Id, basePopulation, readContext );
            }

            // The rollup target is a Date attribute, like every stage sink in the program,
            // so completion is recorded as the date it happened rather than a True/False
            // flag. A Date field type cannot render the literal "True", which is why the
            // flag spelling read blank on every profile.
            var completionDate = RockDateTime.Now.ToString( "yyyy-MM-dd" );

            // Track persons transitioning to complete this run (previously blank, stamped
            // now) so we can queue rollup-level communications after the write.
            var newlyCompletedPersonIds = program.OnCompleteSystemCommunicationId.HasValue
                ? new HashSet<int>()
                : null;

            // Diff against existing → build the change list, then write it set-based.
            var pendingWrites = new List<AttributeWrite>();
            foreach ( var personId in basePopulation )
            {
                var isComplete = completed.Contains( personId );
                existing.TryGetValue( personId, out var oldValue );

                // Sticky. Anyone already carrying a value keeps it, untouched:
                //  - a stamped date is a historical fact, and must survive a later lapse in
                //    a rolling criterion (three stages gate on "actively attend a group",
                //    so people do fall back out of complete);
                //  - restamping would let the date wobble every time they re-qualify;
                //  - a legacy "True"/"False" written by the old flag spelling is left alone
                //    for the data correction to convert, so the deploy cannot overwrite a
                //    real completion date with today's.
                if ( !string.IsNullOrWhiteSpace( oldValue ) )
                {
                    continue;
                }

                // Blank and not complete: nothing to record. A Date attribute reads blank
                // as "has not completed", so there is no negative value to write.
                if ( !isComplete )
                {
                    continue;
                }

                newlyCompletedPersonIds?.Add( personId );

                pendingWrites.Add( new AttributeWrite
                {
                    PersonId = personId,
                    NewValue = completionDate,
                    IsUpdate = existing.ContainsKey( personId )
                } );
            }

            int totalToWrite = pendingWrites.Count;
            Report( $"Program '{program.Name}': writing rollup ({totalToWrite:N0} change(s), {completed.Count:N0} complete)" );
            int written = BulkWriteAttributeValues( targetAttribute.Id, pendingWrites, result,
                done =>
                {
                    if ( done == totalToWrite || done % 5000 == 0 )
                    {
                        Report( $"Program '{program.Name}': rollup written {done:N0}/{totalToWrite:N0}" );
                    }
                } );

            result.Updated += written;
            result.Log.Add( $"  Program rollup '{program.Name}': {completed.Count}/{basePopulation.Count} complete, {written} attribute values written." );

            if ( progSummary != null )
            {
                progSummary.HasRollup = true;
                progSummary.RollupAttributeName = targetAttribute.Name;
                progSummary.RollupCompleted = completed.Count;
                progSummary.RollupWritten = written;
            }

            // Program-level transition detection: rollup went False/blank → True this run
            if ( newlyCompletedPersonIds != null && newlyCompletedPersonIds.Count > 0 )
            {
                QueueCommunicationLogs(
                    CommunicationContextType.JourneyProgram,
                    program.Id,
                    program.OnCompleteSystemCommunicationId.Value,
                    newlyCompletedPersonIds,
                    rockContext, result );
            }
        }

        /// <summary>
        /// Merges the given per-stage passer sets into the person's enrollment
        /// StageStatusJson ({stageId: passed} map). Presence-gated: a person with no
        /// active enrollment row gets nothing persisted, and read surfaces fall back
        /// to a live evaluation. Stages in <paramref name="erroredStageIds"/> are
        /// skipped — their passer sets are fail-open placeholders, not real passes.
        /// </summary>
        private void WriteEnrollmentStageStatusForPerson(
            int programId,
            int personId,
            Dictionary<int, HashSet<int>> stagePassers,
            HashSet<int> erroredStageIds,
            SyncResult result,
            RockContext rockContext )
        {
            if ( stagePassers == null || stagePassers.Count == 0 )
            {
                return;
            }

            try
            {
                var enrollment = new JourneyProgramEnrollmentService( rockContext ).Queryable()
                    .Where( e => e.JourneyProgramId == programId && e.IsActive && e.PersonAlias.PersonId == personId )
                    .OrderBy( e => e.Id )
                    .FirstOrDefault();
                if ( enrollment == null )
                {
                    return;
                }

                var state = ParseStageStatus( enrollment.StageStatusJson );
                foreach ( var kv in stagePassers )
                {
                    if ( erroredStageIds != null && erroredStageIds.Contains( kv.Key ) )
                    {
                        continue;
                    }
                    state[kv.Key] = kv.Value != null && kv.Value.Contains( personId );
                }

                var newJson = JsonConvert.SerializeObject( state );
                if ( !string.Equals( newJson, enrollment.StageStatusJson ) )
                {
                    enrollment.StageStatusJson = newJson;
                    enrollment.StageStatusModifiedDateTime = RockDateTime.Now;
                    rockContext.SaveChanges();
                }
            }
            catch ( Exception ex )
            {
                result.Errors.Add( $"Failed to persist enrollment stage status: {ex.Message}" );
                ExceptionLogService.LogException( ex );
            }
        }

        /// <summary>
        /// Full-population variant: merges the run's stage passer sets into every
        /// enrolled person's StageStatusJson. Diff-gated (only changed rows written)
        /// and chunked as VALUES-join UPDATEs — the JSON differs per person, so
        /// there's no value-grouping to exploit like the attribute bulk writer has.
        /// </summary>
        private void WriteEnrollmentStageStatusBulk(
            JourneyProgram program,
            HashSet<int> basePopulation,
            Dictionary<int, HashSet<int>> stagePassers,
            HashSet<int> erroredStageIds,
            SyncResult result,
            RockContext rockContext )
        {
            if ( stagePassers == null || stagePassers.Count == 0 || basePopulation.Count == 0 )
            {
                return;
            }

            try
            {
                // One row per person: lowest active row Id wins (mirrors the single-person path).
                var rows = new JourneyProgramEnrollmentService( rockContext ).Queryable().AsNoTracking()
                    .Where( e => e.JourneyProgramId == program.Id && e.IsActive )
                    .Select( e => new { e.Id, e.PersonAlias.PersonId, e.StageStatusJson } )
                    .ToList()
                    .GroupBy( r => r.PersonId )
                    .Select( g => g.OrderBy( r => r.Id ).First() )
                    .ToList();

                var pending = new List<(int Id, string Json)>();
                foreach ( var row in rows )
                {
                    if ( !basePopulation.Contains( row.PersonId ) )
                    {
                        continue;
                    }

                    var state = ParseStageStatus( row.StageStatusJson );
                    foreach ( var kv in stagePassers )
                    {
                        if ( erroredStageIds != null && erroredStageIds.Contains( kv.Key ) )
                        {
                            continue;
                        }
                        state[kv.Key] = kv.Value != null && kv.Value.Contains( row.PersonId );
                    }

                    var newJson = JsonConvert.SerializeObject( state );
                    if ( !string.Equals( newJson, row.StageStatusJson ) )
                    {
                        pending.Add( (row.Id, newJson) );
                    }
                }

                int written = 0;
                var stamp = RockDateTime.Now.ToString( "yyyy-MM-ddTHH:mm:ss.fff" );
                const int chunkSize = 500;
                for ( int i = 0; i < pending.Count; i += chunkSize )
                {
                    var chunk = pending.Skip( i ).Take( chunkSize );
                    var values = string.Join( ",", chunk.Select( p => $"({p.Id}, N'{p.Json.Replace( "'", "''" )}')" ) );
                    var sql = $@"
UPDATE e SET [StageStatusJson] = v.[Json], [StageStatusModifiedDateTime] = '{stamp}'
FROM [_com_razayya_JourneyTrack_JourneyProgramEnrollment] e
INNER JOIN ( VALUES {values} ) AS v ([Id], [Json]) ON v.[Id] = e.[Id]";
                    written += rockContext.Database.ExecuteSqlCommand( sql );
                }

                if ( pending.Count > 0 )
                {
                    result.Log.Add( $"  Enrollment stage status '{program.Name}': {written}/{rows.Count} row(s) updated." );
                }
            }
            catch ( Exception ex )
            {
                result.Errors.Add( $"Failed to persist enrollment stage status (bulk): {ex.Message}" );
                ExceptionLogService.LogException( ex );
            }
        }

        /// <summary>Parses a StageStatusJson map, returning an empty map for null/invalid input.</summary>
        /// <summary>
        /// Stored stage state (StageStatusJson) per person for a program, one row per person
        /// (lowest active row Id wins, as in WriteEnrollmentStageStatusBulk). Loaded only when
        /// a stage fails, so the happy path pays nothing.
        /// </summary>
        private static Dictionary<int, Dictionary<int, bool>> LoadStoredStageStatus( int programId, HashSet<int> population, RockContext rockContext )
        {
            int? singlePersonId = population.Count == 1 ? population.First() : ( int? ) null;
            return new JourneyProgramEnrollmentService( rockContext ).Queryable().AsNoTracking()
                .Where( e => e.JourneyProgramId == programId && e.IsActive
                    && ( singlePersonId == null || e.PersonAlias.PersonId == singlePersonId ) )
                .Select( e => new { e.Id, e.PersonAlias.PersonId, e.StageStatusJson } )
                .ToList()
                .Where( r => population.Contains( r.PersonId ) )
                .GroupBy( r => r.PersonId )
                .ToDictionary( g => g.Key, g => ParseStageStatus( g.OrderBy( r => r.Id ).First().StageStatusJson ) );
        }

        /// <summary>
        /// Passers for a stage that failed this run: the people whose stored state says they
        /// passed it. Later stages gate on this rather than on the failed evaluation, so a
        /// failure freezes the Pathway at its last known state instead of loosening it.
        /// </summary>
        private static HashSet<int> HeldPassers( int stageId, HashSet<int> population, Dictionary<int, Dictionary<int, bool>> storedState )
        {
            var held = new HashSet<int>();
            foreach ( var personId in population )
            {
                if ( storedState.TryGetValue( personId, out var state )
                    && state.TryGetValue( stageId, out var passed ) && passed )
                {
                    held.Add( personId );
                }
            }
            return held;
        }

        private static Dictionary<int, bool> ParseStageStatus( string json )
        {
            if ( string.IsNullOrWhiteSpace( json ) )
            {
                return new Dictionary<int, bool>();
            }
            try
            {
                return JsonConvert.DeserializeObject<Dictionary<int, bool>>( json ) ?? new Dictionary<int, bool>();
            }
            catch
            {
                return new Dictionary<int, bool>();
            }
        }

        #endregion
    }

    #region Result Classes

    /// <summary>
    /// Result of a Reset Enrollment pass.
    /// </summary>
    public class ResetEnrollmentResult
    {
        /// <summary>Number of enrollment rows hard-deleted.</summary>
        public int Removed { get; set; }
        /// <summary>Auto-enrolled rows left in place (only meaningful when AutoEnrollMode).</summary>
        public int KeptAutoEnrolled { get; set; }
        /// <summary>True if the program auto-enrolls — i.e. only manual adds were removed.</summary>
        public bool AutoEnrollMode { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
    }

    /// <summary>
    /// Result of an enrollment reconciliation pass.
    /// </summary>
    public class ReconcileResult
    {
        public int CandidatePopulation { get; set; }
        public int ActiveAfter { get; set; }
        public int Added { get; set; }
        public int Reactivated { get; set; }
        public int SoftUnenrolled { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
        public List<string> Log { get; set; } = new List<string>();
    }

    /// <summary>
    /// Result of a sync engine execution.
    /// </summary>
    public class SyncResult
    {
        public int Updated { get; set; }
        public int Skipped { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
        public List<string> Log { get; set; } = new List<string>();
        public HashSet<int> MatchedPersonIds { get; set; } = new HashSet<int>();
        /// <summary>Per-program, per-stage breakdown for the job summary (populated by ProcessGroup).</summary>
        public List<ProgramRunSummary> ProgramSummaries { get; set; } = new List<ProgramRunSummary>();

        public void Merge( SyncResult other )
        {
            Updated += other.Updated;
            Skipped += other.Skipped;
            Errors.AddRange( other.Errors );
            Log.AddRange( other.Log );
            ProgramSummaries.AddRange( other.ProgramSummaries );
        }

        public override string ToString()
        {
            return $"{Updated} updated, {Skipped} skipped, {Errors.Count} error(s)";
        }
    }

    /// <summary>
    /// Per-program breakdown of a full ProcessGroup run, for a human-readable job summary.
    /// </summary>
    public class ProgramRunSummary
    {
        public string ProgramName { get; set; }
        public int Enrollees { get; set; }
        public List<StageRunSummary> Stages { get; set; } = new List<StageRunSummary>();
        public bool HasRollup { get; set; }
        public string RollupAttributeName { get; set; }
        public int RollupCompleted { get; set; }   // people who passed every stage
        public int RollupWritten { get; set; }      // rollup attribute values written this run
        public bool RollupHeld { get; set; }        // rollup skipped because a stage failed
    }

    /// <summary>
    /// Per-stage breakdown within a program run. Written/Unchanged count only this stage's
    /// own calc writes — the program rollup is reported separately on ProgramRunSummary.
    /// </summary>
    public class StageRunSummary
    {
        public int Order { get; set; }
        public string Name { get; set; }
        public int CalcCount { get; set; }
        public int Evaluated { get; set; }   // working population entering the stage
        public int Passers { get; set; }     // people who passed the stage gate
        public int Written { get; set; }     // attribute values written by this stage's calcs
        public int Unchanged { get; set; }   // people this stage's calcs left unchanged
        public bool Skipped { get; set; }    // stage skipped because nobody reached it
        public bool Failed { get; set; }     // stage failed; held at its last stored state
    }

    /// <summary>
    /// Result of a preview/dry-run evaluation.
    /// </summary>
    public class PreviewResult
    {
        public int TotalPopulation { get; set; }
        public int MatchedCount { get; set; }
        public string ErrorMessage { get; set; }
        public List<PreviewRow> Rows { get; set; } = new List<PreviewRow>();
    }

    /// <summary>
    /// A single row in a preview result.
    /// </summary>
    public class PreviewRow
    {
        public int PersonId { get; set; }
        public string PersonName { get; set; }
        public string CurrentValue { get; set; }
        public string NewValue { get; set; }
        public string Action { get; set; }
    }

    /// <summary>
    /// Read-only progress of one person through one Journey Program.
    /// Consumed by the Person Profile progress block (WP9).
    /// </summary>
    public class ProgramProgressResult
    {
        public int ProgramId { get; set; }
        public string ProgramName { get; set; }
        public int PersonId { get; set; }
        public bool NotFound { get; set; }
        public bool AllPassed { get; set; }
        /// <summary>True when served from persisted enrollment stage status; false = live engine evaluation.</summary>
        public bool FromStoredState { get; set; }
        public List<StageProgressEntry> Stages { get; set; } = new List<StageProgressEntry>();

        /// <summary>
        /// Live per-calculation truth for this person, keyed by calc Id — populated only
        /// on the live path (<c>forceLive</c>), left empty when served from stored state.
        ///
        /// Key present = that calc was actually evaluated this pass; the value is whether
        /// the person matched. A calc is ABSENT when it was never evaluated — the stage
        /// short-circuited on an empty working population, its DataView blew up, or the
        /// calc itself threw. Absent is "unknown", NOT "did not match": callers must fall
        /// back to sink-value display rather than reporting a step as lapsed on the
        /// strength of a calc that never ran.
        /// </summary>
        public Dictionary<int, bool> CalcMatched { get; set; } = new Dictionary<int, bool>();
    }

    public class StageProgressEntry
    {
        public int StageId { get; set; }
        public string StageName { get; set; }
        public int Order { get; set; }
        public bool Passed { get; set; }
        public bool IsCurrent { get; set; }
        public string ErrorMessage { get; set; }
    }

    #endregion
}
