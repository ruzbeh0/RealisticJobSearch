// Contract doubles run the production jobs and Harmony prefix outside Unity.
// Jobs execute only on Complete, and ECB changes only on Playback: removing either
// synchronization step in production therefore breaks the timing checks.
using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Unity.Entities
{
    public interface IComponentData { }
    public readonly record struct Entity(int Index) { public static Entity Null => default; }
    public readonly record struct ComponentType(Type Type, bool Excluded = false)
    {
        public static ComponentType ReadOnly<T>() => new(typeof(T));
        public static ComponentType ReadWrite<T>() => new(typeof(T));
        public static ComponentType Exclude<T>() => new(typeof(T), true);
    }
    public class EntityManager
    {
        private int next = 1;
        private readonly Dictionary<Entity, Dictionary<Type, object>> data = new();
        public Entity CreateEntity(params Type[] types)
        { var e = new Entity(next++); data.Add(e, types.ToDictionary(t => t, Activator.CreateInstance)); return e; }
        public bool HasComponent<T>(Entity e) => data.TryGetValue(e, out var values) && values.ContainsKey(typeof(T));
        public T GetComponentData<T>(Entity e) => (T)data[e][typeof(T)];
        public void SetComponentData<T>(Entity e, T value) => data[e][typeof(T)] = value;
        public void AddComponentData<T>(Entity e, T value) => data[e].Add(typeof(T), value);
        public void RemoveComponent<T>(Entity e) => data[e].Remove(typeof(T));
        public List<Entity> Matching(ComponentType[] types) => data.Where(row => types.All(t => row.Value.ContainsKey(t.Type) != t.Excluded)).Select(row => row.Key).ToList();
    }
    public class EntityQuery(EntityManager manager, ComponentType[] types)
    {
        public bool IsEmptyIgnoreFilter => manager.Matching(types).Count == 0;
        public Entity GetSingletonEntity() => manager.Matching(types).Single();
        public Unity.Collections.NativeArray<Entity> ToEntityArray(Unity.Collections.Allocator allocator) => new(manager.Matching(types));
        public ArchetypeChunk Snapshot() => new(manager, manager.Matching(types));
    }
    public class World
    {
        public static World DefaultGameObjectInjectionWorld;
        public bool IsCreated => true;
        public EntityManager EntityManager { get; } = new();
        private readonly Dictionary<Type, object> systems = new();
        public T GetOrCreateSystemManaged<T>() where T : new()
        { if (!systems.TryGetValue(typeof(T), out var system)) systems.Add(typeof(T), system = new T()); return (T)system; }
        public T GetExistingSystemManaged<T>() => systems.TryGetValue(typeof(T), out var system) ? (T)system : default;
    }
    public struct EntityTypeHandle { }
    public struct ComponentTypeHandle<T> { }
    public readonly struct ComponentLookup<T>(EntityManager manager)
    {
        public bool HasComponent(Entity e) => manager.HasComponent<T>(e);
        public T this[Entity e] => manager.GetComponentData<T>(e);
    }
    public readonly struct ArchetypeChunk(EntityManager manager, List<Entity> entities)
    {
        public Unity.Collections.NativeArray<Entity> GetNativeArray(EntityTypeHandle type) => new(entities);
        public Unity.Collections.NativeArray<T> GetNativeArray<T>(ref ComponentTypeHandle<T> type) => new(entities.Select(manager.GetComponentData<T>).ToList());
    }
    public interface IJobChunk
    { void Execute(in ArchetypeChunk chunk, int index, bool useMask, in Unity.Burst.Intrinsics.v128 mask); }
    public static class JobChunkExtensions
    {
        public static Unity.Jobs.JobHandle ScheduleParallel<T>(this T job, EntityQuery query, Unity.Jobs.JobHandle dependency) where T : IJobChunk
        {
            var chunk = query.Snapshot();
            return new(() => { dependency.Complete(); job.Execute(in chunk, 0, false, default); });
        }
    }
    public struct EntityCommandBuffer : IDisposable
    {
        private readonly List<Action<EntityManager>> commands;
        public EntityCommandBuffer(Unity.Collections.Allocator allocator) => commands = new();
        public ParallelWriter AsParallelWriter() => new(commands);
        public void Playback(EntityManager manager) { foreach (var command in commands) command(manager); commands.Clear(); }
        public void Dispose() { }
        public readonly struct ParallelWriter(List<Action<EntityManager>> commands)
        {
            public void SetComponent<T>(int index, Entity e, T value) => commands.Add(manager => manager.SetComponentData(e, value));
            public void AddComponent<T>(int index, Entity e, T value) => commands.Add(manager => manager.AddComponentData(e, value));
            public void RemoveComponent<T>(int index, Entity e) => commands.Add(manager => manager.RemoveComponent<T>(e));
        }
    }
}
namespace Unity.Jobs
{
    public struct JobHandle(Action work)
    {
        private sealed class State(Action action) { public Action Work = action; public bool Done; }
        private readonly State state = new(work);
        public void Complete() { if (state != null && !state.Done) { state.Done = true; state.Work(); } }
    }
}
namespace Unity.Burst { public class BurstCompileAttribute : Attribute { } }
namespace Unity.Burst.Intrinsics { public struct v128 { } }
namespace Unity.Collections
{
    public class ReadOnlyAttribute : Attribute { }
    public enum Allocator { Temp, TempJob }
    public struct NativeArray<T>(List<T> values) : IDisposable, IEnumerable<T>
    {
        public int Length => values.Count;
        public T this[int i] => values[i];
        public void Dispose() { }
        public IEnumerator<T> GetEnumerator() => values.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
    public struct NativeList<T>
    {
        private List<T> values;
        public NativeList() => values = new();
        public int Length => values.Count;
        public void Add(T value) => values.Add(value);
        public ref T ElementAt(int i) => ref CollectionsMarshal.AsSpan(values)[i];
    }
}
namespace Unity.Collections.LowLevel.Unsafe
{
    public struct UnsafeList<T>
    {
        private sealed class Storage(T[] items) { public T[] Items = items; public int Length = items.Length; }
        private Storage storage;
        public UnsafeList(params T[] values) => storage = new(values.ToArray());
        public int Length { get => storage.Length; set { if (value > storage.Items.Length) throw new Exception("Out of bounds"); storage.Length = value; } }
        public T this[int i] => storage.Items[i];
        public ref T ElementAt(int i) { if (i >= Length) throw new Exception("Out of bounds"); return ref storage.Items[i]; }
    }
}
namespace Unity.Mathematics
{
    public struct float2(float x, float y) { public float x = x, y = y; }
    public struct float3(float x, float y, float z) { public float x = x, y = y, z = z; }
    public struct Random
    { public static Random CreateFromIndex(uint seed) => new(); public double NextDouble() => 0d; }
    public static class math
    {
        public static int max(int a, int b) => Math.Max(a, b);
        public static float max(float a, float b) => Math.Max(a, b);
        public static int min(int a, int b) => Math.Min(a, b);
        public static int clamp(int a, int lo, int hi) => Math.Clamp(a, lo, hi);
        public static float clamp(float a, float lo, float hi) => Math.Clamp(a, lo, hi);
        public static float exp(float x) => MathF.Exp(x);
        public static float log(float x) => MathF.Log(x);
        public static float pow(float x, float y) => MathF.Pow(x, y);
        public static float distance(float2 a, float2 b) => MathF.Sqrt((a.x-b.x)*(a.x-b.x)+(a.y-b.y)*(a.y-b.y));
    }
}
namespace Colossal.Serialization.Entities
{
    public interface IWriter { void Write(int value); void Write(uint value); void Write(bool value); }
    public interface IReader { void Read(out int value); void Read(out uint value); void Read(out bool value); }
    public interface ISerializable
    { void Serialize<T>(T writer) where T : IWriter; void Deserialize<T>(T reader) where T : IReader; }
    public class MemoryArchive : IWriter, IReader
    {
        private readonly Queue<object> values = new();
        public void Write(int value) => values.Enqueue(value);
        public void Write(uint value) => values.Enqueue(value);
        public void Write(bool value) => values.Enqueue(value);
        public void Read(out int value) => value = (int)values.Dequeue();
        public void Read(out uint value) => value = (uint)values.Dequeue();
        public void Read(out bool value) => value = (bool)values.Dequeue();
    }
}
namespace Game
{
    public class GameSystemBase
    {
        public Unity.Entities.World World;
        public Unity.Entities.EntityManager EntityManager => World.EntityManager;
        public Unity.Jobs.JobHandle Dependency;
        private readonly List<Unity.Entities.EntityQuery> required = new();
        public void Initialize(Unity.Entities.World world) { World = world; OnCreate(); }
        public void RunUpdate() { if (!required.Any(q => q.IsEmptyIgnoreFilter)) OnUpdate(); }
        protected virtual void OnCreate() { }
        protected virtual void OnUpdate() { }
        protected Unity.Entities.EntityQuery GetEntityQuery(params Unity.Entities.ComponentType[] types) => new(EntityManager, types);
        protected void RequireForUpdate(Unity.Entities.EntityQuery query) => required.Add(query);
        protected Unity.Entities.EntityTypeHandle GetEntityTypeHandle() => new();
        protected Unity.Entities.ComponentTypeHandle<T> GetComponentTypeHandle<T>(bool readOnly) => new();
        public Unity.Entities.ComponentLookup<T> GetComponentLookup<T>(bool isReadOnly) => new(EntityManager);
    }
}
namespace Game.Common
{
    public struct Owner : Unity.Entities.IComponentData { public Unity.Entities.Entity m_Owner; }
    public struct Deleted : Unity.Entities.IComponentData { }
}
namespace Game.Agents { public struct JobSeeker : Unity.Entities.IComponentData { } }
namespace Game.Companies
{
    public struct FreeWorkplaces : Unity.Entities.IComponentData { public int Count; }
    public struct WorkProvider : Unity.Entities.IComponentData { public int m_MaxWorkers; }
}
namespace Game.Objects { public struct Transform : Unity.Entities.IComponentData { public Unity.Mathematics.float3 m_Position; } }
namespace Game.Pathfind
{
    [Flags] public enum PathFlags { Pending = 1, Failed = 2, Obsolete = 4 }
    public struct PathInformation : Unity.Entities.IComponentData
    {
        public Unity.Entities.Entity m_Origin, m_Destination;
        public float m_Duration;
        public int m_TargetAvailability;
        public PathFlags m_State;
    }
    public enum SetupTargetType { CurrentLocation, JobSeekerTo, Leisure, BuildingActivity }
    public struct SetupQueueTarget { public SetupTargetType m_Type; public Unity.Entities.Entity m_Entity; }
    public struct PathTarget { public Unity.Entities.Entity m_Entity; }
}
namespace Game.Simulation
{
    public class SimulationSystem { public uint frameIndex; }
    public class TimeSystem
    { public const int kTicksPerDay = 262144; public DateTime GetCurrentDateTime() => new(2026, 11, 26, 12, 30, 0); }
    public class PathfindSetupSystem : Game.GameSystemBase
    {
        public struct SetupListItem
        {
            public bool m_ActionStart;
            public int m_ActionIndex;
            public Game.Pathfind.SetupQueueTarget m_Target;
            public Unity.Entities.Entity m_Owner;
            public Unity.Collections.LowLevel.Unsafe.UnsafeList<Game.Pathfind.PathTarget> m_Buffer;
        }
        public Unity.Collections.NativeList<SetupListItem> m_SetupList = new();
        public Unity.Jobs.JobHandle m_SetupDependencies;
    }
}
namespace HarmonyLib
{
    public class HarmonyPatch : Attribute { public HarmonyPatch(Type type, string method) { } }
    public static class AccessTools
    {
        public delegate ref F FieldRef<T, F>(T instance);
        public static FieldRef<T, F> FieldRefAccess<T, F>(string name)
        {
            if (name == "m_SetupList") return (T instance) => ref Unsafe.As<Unity.Collections.NativeList<Game.Simulation.PathfindSetupSystem.SetupListItem>, F>(ref ((Game.Simulation.PathfindSetupSystem)(object)instance).m_SetupList);
            if (name == "m_SetupDependencies") return (T instance) => ref Unsafe.As<Unity.Jobs.JobHandle, F>(ref ((Game.Simulation.PathfindSetupSystem)(object)instance).m_SetupDependencies);
            throw new Exception(name);
        }
    }
}
namespace RealisticJobSearch
{
    public class Setting
    {
        public float alpha_jobs = 1.2f, beta_minute = 0.9f, min_accept = 0.15f, max_accept = 0.98f;
        public float weight_total_jobs = 0.72f, weight_free_jobs = 0.28f;
    }
    public static class Mod { public static Setting m_Setting = new(); }
}
