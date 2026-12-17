using System;

using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;

using Unity.Collections;
using Unity.Entities;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// Gives Road Builder's roads the game's mirror placement (the "Placement" row of the road tool), as the
    /// game's own asymmetric roads have it (1.13.2, at the user's request, 2026-12-14).
    ///
    /// The row shows when the selected prefab's PlaceableNetData has PlacementFlags.AllowMirror
    /// (NetToolSystem.prefab -> allowMirror), which NetInitializeSystem copies from the prefab author's
    /// PlaceableNet.m_AllowMirror; it does not look at whether the road is asymmetric. Road Builder (87190 v44,
    /// NetworkPrefabGenerationUtil.GenerateComponents) never sets it, so none of its roads have the row: a click
    /// always places the road its own way, and only a drag the other way turns it round.
    ///
    /// Runs in PrefabUpdate right before NetInitializeSystem, on prefabs being initialized (Created): Road Builder
    /// adds its roads with PrefabSystem.AddPrefab and rebuilds them after an edit with PrefabSystem.UpdatePrefab,
    /// which makes a new entity with Created (and a new PlaceableNet), so the flag is set again every time.
    /// Prefabs already initialized (the option switched in a running game) get the flag on PlaceableNetData too.
    /// Mirroring only does what drawing the road the other way does.
    /// </summary>
    public class RoadBuilderMirrorSystem : GameSystemBase
    {
        private const string RoadBuilderAssembly = "RoadBuilder";

        private static bool s_SweepRequested = true;

        private PrefabSystem m_PrefabSystem;
        private EntityQuery m_NewPrefabs;
        private EntityQuery m_AllPrefabs;
        private bool m_Warned;

        /// <summary>The option changed: go over the prefabs already initialized.</summary>
        public static void RequestSweep()
        {
            s_SweepRequested = true;
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            m_PrefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_NewPrefabs = GetEntityQuery(ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<Created>(), ComponentType.ReadWrite<PlaceableNetData>(), ComponentType.ReadOnly<RoadData>());
            m_AllPrefabs = GetEntityQuery(ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadWrite<PlaceableNetData>(), ComponentType.ReadOnly<RoadData>(), ComponentType.Exclude<Deleted>());
        }

        private static bool Wanted => Mod.Setting == null || Mod.Setting.RoadBuilderMirror;

        protected override void OnUpdate()
        {
            bool sweep = s_SweepRequested;
            s_SweepRequested = false;
            if (!sweep && m_NewPrefabs.IsEmptyIgnoreFilter)
            {
                return;
            }
            bool wanted = Wanted;
            if (!sweep && !wanted)
            {
                return;   // new prefabs keep what their author gave them
            }
            int changed = 0;
            try
            {
                using (NativeArray<Entity> prefabs = (sweep ? m_AllPrefabs : m_NewPrefabs).ToEntityArray(Allocator.Temp))
                {
                    foreach (Entity entity in prefabs)
                    {
                        if (!m_PrefabSystem.TryGetPrefab(entity, out PrefabBase prefab) || !(prefab is RoadPrefab) || prefab.GetType().Assembly.GetName().Name != RoadBuilderAssembly)
                        {
                            continue;
                        }
                        PlaceableNet placeable = prefab.GetComponent<PlaceableNet>();
                        if (placeable == null || placeable.m_AllowMirror == wanted)
                        {
                            continue;
                        }
                        // NetInitializeSystem reads this for prefabs being initialized; set the data as well for
                        // those already done (the road tool reads the data when a road is selected).
                        placeable.m_AllowMirror = wanted;
                        PlaceableNetData data = EntityManager.GetComponentData<PlaceableNetData>(entity);
                        data.m_PlacementFlags = wanted ? data.m_PlacementFlags | PlacementFlags.AllowMirror : data.m_PlacementFlags & ~PlacementFlags.AllowMirror;
                        EntityManager.SetComponentData(entity, data);
                        changed++;
                    }
                }
            }
            catch (Exception e)
            {
                if (!m_Warned)
                {
                    m_Warned = true;
                    Mod.Log.Warn($"Mirror placement for Road Builder roads failed: {e.Message}");
                }
            }
            if (changed > 0)
            {
                Mod.Log.Info($"Mirror placement {(wanted ? "given to" : "taken from")} {changed} Road Builder road(s){(sweep ? " (all roads looked at)" : string.Empty)}.");
            }
        }
    }
}
