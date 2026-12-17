using Game;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// Runs right before GeometrySystem (Modification4): tapered junctions round anything about to be rebuilt get the
    /// game's own shape back first, so the game never computes new pieces from a tapered segment (1.13.20; see
    /// RoadTaperSystem.UnwindBeforeGeometry). RoadTaperSystem, right after GeometrySystem, tapers them again.
    /// </summary>
    public class TaperUnwindSystem : GameSystemBase
    {
        private RoadTaperSystem m_TaperSystem;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_TaperSystem = World.GetOrCreateSystemManaged<RoadTaperSystem>();
        }

        protected override void OnUpdate()
        {
            if (Mod.Setting != null && !Mod.Setting.Enabled)
            {
                return;
            }
            m_TaperSystem.UnwindBeforeGeometry();
        }
    }
}
