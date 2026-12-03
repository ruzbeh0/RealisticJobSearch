#nullable enable
using Game;
using Game.Agents;
using Game.Common;
using Game.Companies;
using Game.Pathfind;
using Game.Simulation;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace RealisticJobSearch.Systems
{
    /// <summary>
    /// Gates finished job-seeker path results using a gravity-style acceptance model.
    /// IMPORTANT: Uses the same PathInformation fields as the base game (m_Destination, m_Duration, m_State).
    /// </summary>
    public sealed partial class GravityAcceptanceGateSystem : GameSystemBase
    {
        private EntityQuery m_ParamsQ;
        private EntityQuery m_RetryParamsQ;
        private EntityQuery m_ResultsQ;

        protected override void OnCreate()
        {
            base.OnCreate();

            // Singleton params (created by Mod bootstrap or defaulted here)
            m_ParamsQ = GetEntityQuery(ComponentType.ReadOnly<GravityAcceptParams>());
            RefreshSettings();
            m_RetryParamsQ = GetEntityQuery(ComponentType.ReadOnly<SpatialSamplerParams>());

            // Finished path results for job seekers (same shape as vanilla StartWorkingJob’s query).
            m_ResultsQ = GetEntityQuery(
                ComponentType.ReadOnly<JobSeeker>(),
                ComponentType.ReadOnly<Owner>(),
                ComponentType.ReadOnly<PathInformation>(),
                ComponentType.Exclude<Deleted>());

            RequireForUpdate(m_ResultsQ);
        }

        protected override void OnUpdate()
        {
            if (Mod.m_Setting == null)
                return;
            RefreshSettings();
            if (m_ParamsQ.IsEmptyIgnoreFilter)
                return;
            var p = EntityManager.GetComponentData<GravityAcceptParams>(m_ParamsQ.GetSingletonEntity());
            uint frame = World.GetExistingSystemManaged<SimulationSystem>().frameIndex;
            int maxRetries = m_RetryParamsQ.IsEmptyIgnoreFilter ? 1 :
                EntityManager.GetComponentData<SpatialSamplerParams>(m_RetryParamsQ.GetSingletonEntity()).MaxDailyRetries;

            using (var commands = new EntityCommandBuffer(Allocator.TempJob))
            {
                var job = new GateJob
                {
                    m_EntityType = GetEntityTypeHandle(),
                    m_PathInfoType = GetComponentTypeHandle<PathInformation>(true),
                    m_FreeWorkplaces = GetComponentLookup<FreeWorkplaces>(true),
                    m_Refusals = GetComponentLookup<RefusedLongCommute>(true),
                    m_Params = p,
                    m_SimulationFrame = frame,
                    m_MaxRetries = maxRetries,
                    m_ECB = commands.AsParallelWriter()
                };

                Dependency = job.ScheduleParallel(m_ResultsQ, Dependency);
                // FindJob builds its result query after this system returns. Playback
                // must happen here, not at the next frame's EndFrameBarrier.
                Dependency.Complete();
                commands.Playback(EntityManager);
            }
        }

        public void RefreshSettings()
        {
            var settings = Mod.m_Setting;
            if (settings == null)
                return;
            if (m_ParamsQ.IsEmptyIgnoreFilter)
                EntityManager.CreateEntity(typeof(GravityAcceptParams));
            float minimum = math.clamp(settings.min_accept, 0f, 1f);
            EntityManager.SetComponentData(m_ParamsQ.GetSingletonEntity(), new GravityAcceptParams
            {
                AlphaJobs = settings.alpha_jobs,
                BetaMinute = settings.beta_minute,
                MinAccept = minimum,
                MaxAccept = math.clamp(settings.max_accept, minimum, 1f)
            });
        }

        [BurstCompile]
        private struct GateJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<PathInformation> m_PathInfoType;

            // Lookups (read-only for data checks)
            [ReadOnly] public ComponentLookup<FreeWorkplaces> m_FreeWorkplaces;
            // Lookup for presence check of the marker we update; writes go via ECB.
            [ReadOnly] public ComponentLookup<RefusedLongCommute> m_Refusals;

            public GravityAcceptParams m_Params;
            public uint m_SimulationFrame;
            public int m_MaxRetries;

            public EntityCommandBuffer.ParallelWriter m_ECB;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var ents = chunk.GetNativeArray(m_EntityType);
                var infos = chunk.GetNativeArray(ref m_PathInfoType);

                for (int i = 0; i < ents.Length; i++)
                {
                    var info = infos[i];
                    Entity seeker = ents[i];
                    bool hasRefusal = m_Refusals.HasComponent(seeker);
                    var refusal = hasRefusal ? m_Refusals[seeker] : default;

                    if (refusal.WaitingForRetry)
                    {
                        // Vanilla clears Pending on deserialization. Reinstate our
                        // saved hold until RetryThrottle releases it.
                        if ((info.m_State & PathFlags.Pending) == 0)
                        {
                            info.m_State |= PathFlags.Pending;
                            m_ECB.SetComponent(unfilteredChunkIndex, seeker, info);
                        }
                        continue;
                    }

                    // still pending? leave it for later
                    if ((info.m_State & PathFlags.Pending) != 0)
                        continue;

                    Entity dest = info.m_Destination;
                    if (dest == Entity.Null || (info.m_State & (PathFlags.Failed | PathFlags.Obsolete)) != 0)
                        continue;

                    bool sameDay = refusal.LastRefusalFrame / TimeSystem.kTicksPerDay ==
                                   m_SimulationFrame / TimeSystem.kTicksPerDay;
                    int refusalsToday = hasRefusal && sameDay ? refusal.Count : 0;
                    if (m_MaxRetries <= 0 || refusalsToday >= m_MaxRetries)
                        continue;

                    // crude "mass" term: available workplaces at the destination (>=1)
                    int jobs = 1;
                    if (dest != Entity.Null && m_FreeWorkplaces.HasComponent(dest))
                        jobs = math.max(1, m_FreeWorkplaces[dest].Count);

                    float minutes = math.max(0.01f, info.m_Duration / 60f);         // duration is in seconds
                    float mass = math.pow(jobs, m_Params.AlphaJobs);
                    float accept = mass * math.exp(-m_Params.BetaMinute * minutes);
                    accept = math.clamp(accept, m_Params.MinAccept, m_Params.MaxAccept);

                    // Preserve the existing acceptance threshold. A held result is
                    // neither consumed as employment nor immediately re-enqueued.
                    if (accept <= m_Params.MinAccept + 1e-4f)
                    {
                        info.m_State |= PathFlags.Pending;
                        m_ECB.SetComponent(unfilteredChunkIndex, seeker, info);

                        var rc = new RefusedLongCommute
                        {
                            Count = refusalsToday + 1,
                            LastRefusalFrame = m_SimulationFrame,
                            WaitingForRetry = true
                        };
                        if (hasRefusal)
                        {
                            m_ECB.SetComponent(unfilteredChunkIndex, seeker, rc);
                        }
                        else
                        {
                            m_ECB.AddComponent(unfilteredChunkIndex, seeker, rc);
                        }
                    }
                    // else accepted — do nothing; FindJobSystem.StartWorkingJob will handle it
                }
            }
        }
    }
}
