using System.Reflection;
using Colossal.Serialization.Entities;
using Game.Agents;
using Game.Common;
using Game.Companies;
using Game.Objects;
using Game.Pathfind;
using Game.Simulation;
using RealisticJobSearch;
using RealisticJobSearch.Patches;
using RealisticJobSearch.Systems;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;

int checks = 0;
void Check(bool value, string scenario) { if (!value) throw new Exception(scenario); checks++; }
var world = new World(); World.DefaultGameObjectInjectionWorld = world;
var em = world.EntityManager;
var sim = world.GetOrCreateSystemManaged<SimulationSystem>(); sim.frameIndex = 100;
var gate = new GravityAcceptanceGateSystem(); gate.Initialize(world);
var retry = new RetryThrottleSystem(); retry.Initialize(world);
var paramsQuery = new EntityQuery(em, new[] { ComponentType.ReadOnly<GravityAcceptParams>() });
var retryQuery = new EntityQuery(em, new[] { ComponentType.ReadOnly<SpatialSamplerParams>() });
Entity NewResult(float duration, PathFlags flags = 0, bool jobSeeker = true, bool deleted = false)
{
    var destination = em.CreateEntity(); em.SetComponentData(destination, new FreeWorkplaces { Count = 1 });
    var entity = em.CreateEntity();
    if (jobSeeker) em.SetComponentData(entity, new JobSeeker());
    em.SetComponentData(entity, new Owner());
    em.SetComponentData(entity, new PathInformation { m_Duration = duration, m_Destination = destination, m_State = flags, m_TargetAvailability = 42 });
    if (deleted) em.SetComponentData(entity, new Deleted());
    return entity;
}
bool ReadyForVanilla(Entity e) => em.HasComponent<PathInformation>(e) && (em.GetComponentData<PathInformation>(e).m_State & PathFlags.Pending) == 0;
var rejected = NewResult(3600);
gate.RunUpdate();
Check(!ReadyForVanilla(rejected), "Rejection blocks vanilla immediately, before the next frame barrier");
Check(em.HasComponent<PathInformation>(rejected), "Held result cannot enter vanilla's no-path requeue query");
var refusal = em.GetComponentData<RefusedLongCommute>(rejected);
Check(refusal.WaitingForRetry && refusal.Count == 1, "First refusal creates one active hold");
Check(em.GetComponentData<PathInformation>(rejected).m_TargetAvailability == 42, "Path metadata preserved");
gate.RunUpdate();
Check(em.GetComponentData<RefusedLongCommute>(rejected).Count == 1, "Held result not counted repeatedly");

uint cooldown = (uint)(2f * (TimeSystem.kTicksPerDay / 24f));
sim.frameIndex = 100 + cooldown - 1; retry.RunUpdate();
Check(!ReadyForVanilla(rejected) && em.HasComponent<PathInformation>(rejected), "Hold remains just before deadline");
sim.frameIndex++;
retry.RunUpdate();
Check(!em.HasComponent<PathInformation>(rejected), "Expired hold releases path before FindJob queues retry");
Check(!em.GetComponentData<RefusedLongCommute>(rejected).WaitingForRetry, "Release is recorded once");
var replacement = new PathInformation { m_Destination = em.CreateEntity(), m_Duration = 3600, m_State = PathFlags.Pending };
em.SetComponentData(rejected, replacement);
retry.RunUpdate(); gate.RunUpdate();
Check((em.GetComponentData<PathInformation>(rejected).m_State & PathFlags.Pending) != 0, "Normal retry path is not stripped while in flight");
replacement.m_State = 0; em.SetComponentData(rejected, replacement); gate.RunUpdate();
Check(ReadyForVanilla(rejected), "Daily refusal cap allows fallback instead of endless rejection");
sim.frameIndex = TimeSystem.kTicksPerDay + 100; gate.RunUpdate();
Check(!ReadyForVanilla(rejected) && em.GetComponentData<RefusedLongCommute>(rejected).Count == 1, "Refusal budget resets on next simulation day");

var archive = new MemoryArchive();
refusal = em.GetComponentData<RefusedLongCommute>(rejected); refusal.Serialize(archive);
var loaded = new RefusedLongCommute(); loaded.Deserialize(archive);
Check(loaded.Count == refusal.Count && loaded.LastRefusalFrame == refusal.LastRefusalFrame && loaded.WaitingForRetry, "Retry hold serialization round trip");
var loadedPath = em.GetComponentData<PathInformation>(rejected); loadedPath.m_State = PathFlags.Obsolete;
em.SetComponentData(rejected, loaded); em.SetComponentData(rejected, loadedPath);
sim.frameIndex = loaded.LastRefusalFrame + 1; retry.RunUpdate(); gate.RunUpdate();
Check(!ReadyForVanilla(rejected), "Load-cleared Pending flag is restored during cooldown");
em.RemoveComponent<PathInformation>(rejected); retry.RunUpdate();
Check(em.HasComponent<PathInformation>(rejected) && !ReadyForVanilla(rejected), "Missing held path cannot bypass cooldown");

var accepted = NewResult(1);
var ordinaryPending = NewResult(3600, PathFlags.Pending);
var failed = NewResult(3600, PathFlags.Failed);
var obsolete = NewResult(3600, PathFlags.Obsolete);
var foreign = NewResult(3600, jobSeeker: false);
var dead = NewResult(3600, deleted: true);
var noDestination = NewResult(3600);
var invalidPath = em.GetComponentData<PathInformation>(noDestination); invalidPath.m_Destination = Entity.Null; em.SetComponentData(noDestination, invalidPath);
gate.RunUpdate();
Check(ReadyForVanilla(accepted), "Short successful commute reaches vanilla");
Check(!em.HasComponent<RefusedLongCommute>(ordinaryPending), "In-flight native path ignored");
Check(!em.HasComponent<RefusedLongCommute>(failed) && !em.HasComponent<RefusedLongCommute>(obsolete), "Failed and obsolete native results left to vanilla");
Check(!em.HasComponent<RefusedLongCommute>(foreign) && !em.HasComponent<RefusedLongCommute>(dead), "Non-job and deleted results ignored");
Check(!em.HasComponent<RefusedLongCommute>(noDestination), "Missing destination left to native cleanup");

Mod.m_Setting.alpha_jobs = 2.5f; Mod.m_Setting.beta_minute = 0.01f;
Mod.m_Setting.min_accept = 0.2f; Mod.m_Setting.max_accept = 0.95f;
gate.RefreshSettings();
var parameters = em.GetComponentData<GravityAcceptParams>(paramsQuery.GetSingletonEntity());
Check(parameters.AlphaJobs == 2.5f && parameters.BetaMinute == 0.01f && parameters.MinAccept == 0.2f && parameters.MaxAccept == 0.95f, "Applied settings refresh all gate parameters");
var next = NewResult(60); gate.RunUpdate();
Check(ReadyForVanilla(next), "Updated scoring changes acceptance in the current world");
Mod.m_Setting.min_accept = 0.9f; Mod.m_Setting.max_accept = 0.1f; gate.RefreshSettings();
parameters = em.GetComponentData<GravityAcceptParams>(paramsQuery.GetSingletonEntity());
Check(parameters.MinAccept == 0.9f && parameters.MaxAccept == 0.9f, "Reversed acceptance bounds normalized");

// Exercise the real Harmony prefix with deterministic softmax draws.
var origin = em.CreateEntity(); em.SetComponentData(origin, new Transform { m_Position = new(0, 0, 0) });
var large = em.CreateEntity(); em.SetComponentData(large, new Transform { m_Position = new(10000, 0, 0) });
em.SetComponentData(large, new WorkProvider { m_MaxWorkers = 100 }); em.SetComponentData(large, new FreeWorkplaces { Count = 0 });
var small = em.CreateEntity(); em.SetComponentData(small, new Transform { m_Position = new(10, 0, 0) });
em.SetComponentData(small, new WorkProvider { m_MaxWorkers = 2 }); em.SetComponentData(small, new FreeWorkplaces { Count = 2 });
var prefix = typeof(Patch_CompleteSetup_FilterJobSeekerTargets).GetMethod("Prefix", BindingFlags.Static | BindingFlags.NonPublic);
PathfindSetupSystem Setup(SetupTargetType target = SetupTargetType.JobSeekerTo)
{
    var setup = new PathfindSetupSystem(); setup.Initialize(world);
    setup.m_SetupList.Add(new() { m_ActionStart = true, m_ActionIndex = 1, m_Target = new() { m_Type = SetupTargetType.CurrentLocation, m_Entity = origin } });
    setup.m_SetupList.Add(new() { m_ActionIndex = 1, m_Target = new() { m_Type = target }, m_Buffer = new UnsafeList<PathTarget>(new() { m_Entity = large }, new() { m_Entity = small }) });
    return setup;
}
Entity First(PathfindSetupSystem setup) => setup.m_SetupList.ElementAt(1).m_Buffer[0].m_Entity;
Mod.m_Setting.alpha_jobs = 1; Mod.m_Setting.beta_minute = 0; Mod.m_Setting.weight_total_jobs = 1; Mod.m_Setting.weight_free_jobs = 0;
var batch = Setup(); prefix.Invoke(null, [batch]);
Check(First(batch) == large, "Total workplace weighting favors larger employer");
Mod.m_Setting.weight_total_jobs = 0; Mod.m_Setting.weight_free_jobs = 1;
batch = Setup(); prefix.Invoke(null, [batch]);
Check(First(batch) == small, "Changed free/total weights apply to next setup batch");
Mod.m_Setting.weight_total_jobs = 1; Mod.m_Setting.weight_free_jobs = 0; Mod.m_Setting.beta_minute = 1;
batch = Setup(); prefix.Invoke(null, [batch]);
Check(First(batch) == small, "Changed commute sensitivity applies live");
Mod.m_Setting.beta_minute = 0.1f; Mod.m_Setting.alpha_jobs = 0;
batch = Setup(); prefix.Invoke(null, [batch]);
Check(First(batch) == small, "Low availability boost favors near target");
Mod.m_Setting.alpha_jobs = 3;
batch = Setup(); prefix.Invoke(null, [batch]);
Check(First(batch) == large, "Changed availability boost applies live");
Check(batch.m_SetupList.ElementAt(1).m_Buffer.Length == 2, "Filtering stays within original buffer capacity");
batch = Setup(SetupTargetType.Leisure); prefix.Invoke(null, [batch]);
Check(First(batch) == large && batch.m_SetupList.ElementAt(1).m_Buffer.Length == 2, "Leisure setup left untouched");
batch = Setup(SetupTargetType.BuildingActivity); prefix.Invoke(null, [batch]);
Check(First(batch) == large, "New building activity setup left untouched");

Mod.m_Setting = null;
retry.ReleaseAllHolds();
Check(!em.HasComponent<RefusedLongCommute>(rejected) && !em.HasComponent<PathInformation>(rejected), "Disposal releases held path");
Check(em.HasComponent<PathInformation>(ordinaryPending), "Disposal preserves unrelated native pending path");
batch = Setup(); prefix.Invoke(null, [batch]);
Check(First(batch) == large, "Unloaded mod prefix is harmless");

Console.WriteLine($"PASS: {checks} job-search regression checks (production systems/prefix with engine contract doubles).");
