#nullable enable
using Game;
using Game.Agents;
using Game.Common;
using Game.Pathfind;
using Game.Simulation;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace RealisticJobSearch.Systems
{
    public sealed partial class RetryThrottleSystem : GameSystemBase
    {
        private EntityQuery _paramsQ;
        private EntityQuery _seekersQ;

        protected override void OnCreate()
        {
            base.OnCreate();
            _paramsQ = GetEntityQuery(ComponentType.ReadOnly<SpatialSamplerParams>());
            _seekersQ = GetEntityQuery(ComponentType.ReadOnly<RefusedLongCommute>(),
                ComponentType.ReadOnly<JobSeeker>(), ComponentType.Exclude<Deleted>());

            if (_paramsQ.IsEmptyIgnoreFilter)
            {
                var entity = EntityManager.CreateEntity(typeof(SpatialSamplerParams));
                EntityManager.SetComponentData(entity, new SpatialSamplerParams
                {
                    CellSizeMeters = 192f,
                    RadiusKm = 6f,
                    AlphaJobs = Mod.m_Setting.alpha_jobs,
                    BetaMinute = Mod.m_Setting.beta_minute,
                    TauMinutes = 5f,
                    MaxCandidates = 12,
                    Wildcards = 1,
                    MaxDailyRetries = 1,
                    RetryCooldownHours = 2f
                });
            }
            RequireForUpdate(_seekersQ);
        }

        protected override void OnUpdate()
        {
            if (Mod.m_Setting == null)
            {
                ReleaseAllHolds();
                return;
            }
            uint frame = World.GetExistingSystemManaged<SimulationSystem>().frameIndex;
            var parameters = EntityManager.GetComponentData<SpatialSamplerParams>(_paramsQ.GetSingletonEntity());
            uint cooldown = (uint)math.max(1f, parameters.RetryCooldownHours * (TimeSystem.kTicksPerDay / 24f));

            using (var commands = new EntityCommandBuffer(Allocator.TempJob))
            {
                var job = new ThrottleJob
                {
                    Entities = GetEntityTypeHandle(),
                    Refusals = GetComponentTypeHandle<RefusedLongCommute>(true),
                    Paths = GetComponentLookup<PathInformation>(true),
                    Frame = frame,
                    Cooldown = cooldown,
                    MaxDailyRetries = parameters.MaxDailyRetries,
                    Ecb = commands.AsParallelWriter()
                };
                Dependency = job.ScheduleParallel(_seekersQ, Dependency);
                Dependency.Complete();
                commands.Playback(EntityManager);
            }
        }

        public void ReleaseAllHolds()
        {
            Dependency.Complete();
            using (var seekers = _seekersQ.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity seeker in seekers)
                {
                    var refusal = EntityManager.GetComponentData<RefusedLongCommute>(seeker);
                    if (refusal.WaitingForRetry && EntityManager.HasComponent<PathInformation>(seeker))
                        EntityManager.RemoveComponent<PathInformation>(seeker);
                    EntityManager.RemoveComponent<RefusedLongCommute>(seeker);
                }
            }
        }

        [BurstCompile]
        private struct ThrottleJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<RefusedLongCommute> Refusals;
            [ReadOnly] public ComponentLookup<PathInformation> Paths;
            public uint Frame;
            public uint Cooldown;
            public int MaxDailyRetries;
            public EntityCommandBuffer.ParallelWriter Ecb;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var entities = chunk.GetNativeArray(Entities);
                var refusals = chunk.GetNativeArray(ref Refusals);
                for (int i = 0; i < entities.Length; i++)
                {
                    var refusal = refusals[i];
                    if (!refusal.WaitingForRetry)
                        continue;

                    Entity seeker = entities[i];
                    if (MaxDailyRetries > 0 && Frame - refusal.LastRefusalFrame < Cooldown)
                    {
                        // Keep our hold through save/load (vanilla clears Pending)
                        // or another system removing the old path information.
                        var path = Paths.HasComponent(seeker) ? Paths[seeker] : default;
                        if (!Paths.HasComponent(seeker) || (path.m_State & PathFlags.Pending) == 0)
                        {
                            path.m_State |= PathFlags.Pending;
                            if (Paths.HasComponent(seeker)) Ecb.SetComponent(unfilteredChunkIndex, seeker, path);
                            else Ecb.AddComponent(unfilteredChunkIndex, seeker, path);
                        }
                        continue;
                    }

                    // Release once. Vanilla FindJob will build the replacement
                    // request with its current routing and priority parameters.
                    if (Paths.HasComponent(seeker))
                        Ecb.RemoveComponent<PathInformation>(unfilteredChunkIndex, seeker);
                    refusal.WaitingForRetry = false;
                    Ecb.SetComponent(unfilteredChunkIndex, seeker, refusal);
                }
            }
        }
    }
}
