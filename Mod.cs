using Colossal.IO.AssetDatabase;
using Colossal.Logging;

using Game;
using Game.Modding;
using Game.SceneFlow;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// Gradual tapers where roads and highways gain or lose lanes, or where their lanes jump sideways
    /// (a median or parking lane starting or ending), with a per-junction length set from the road tool.
    /// </summary>
    public class Mod : IMod
    {
        public const string Version = "1.22.0";

        /// <summary>The game's log, and a copy in ModsData kept for three sessions for the problem report (ModLog, 1.21.0).</summary>
        public static readonly ModLog Log = new ModLog(LogManager.GetLogger(nameof(SmoothRoadLaneTransitions)).SetShowsErrorsInUI(false));

        /// <summary>This mod as the game loaded it (BugReport tells a local build from the Paradox Mods one).</summary>
        public static Mod Instance { get; private set; }

        /// <summary>Logged only with the option "Detailed log" on (1.13.22): what happens all the time.</summary>
        public static bool Detailed => Setting != null && Setting.DetailedLog;

        public static void Detail(string message)
        {
            if (Detailed)
            {
                Log.Info(message);
            }
        }

        public static Setting Setting { get; private set; }

        public void OnLoad(UpdateSystem updateSystem)
        {
            Instance = this;
            Log.Info($"OnLoad v{Version}");

            Setting = new Setting(this);
            Setting.RegisterInOptionsUI();
            GameManager.instance.localizationManager.AddSource("en-US", new LocaleEN(Setting));
            GameManager.instance.localizationManager.AddSource("ja-JP", new LocaleJA(Setting));
            AssetDatabase.global.LoadSettings(nameof(SmoothRoadLaneTransitions), Setting, new Setting(this));

            // Right after the game computes segment and node shapes, before lanes, lane markings and
            // street furniture are built from them.
            updateSystem.UpdateAfter<RoadTaperSystem, Game.Net.GeometrySystem>(SystemUpdatePhase.Modification4);
            // ...and right before it, tapered junctions round what is about to be rebuilt get the game's shape back (1.13.22).
            updateSystem.UpdateBefore<TaperUnwindSystem, Game.Net.GeometrySystem>(SystemUpdatePhase.Modification4);
            // Once an edit is over, its tapered junctions are rebuilt by the game once more (1.12.1).
            updateSystem.UpdateAt<TaperSettleSystem>(SystemUpdatePhase.Modification1);
            // Nodes where two segments' lanes no longer meet (left by versions before 1.22.0) are rebuilt once after
            // loading, also before GeometrySystem (1.22.0).
            updateSystem.UpdateAt<LaneJoinRepairSystem>(SystemUpdatePhase.Modification1);
            // ...and the terrain detail around the camera is then redrawn in full, once (1.12.3). UpdateAt puts it
            // before TerrainSystem, which is UpdateAfter in the same phase.
            updateSystem.UpdateAt<TerrainRefreshSystem>(SystemUpdatePhase.ModificationEnd);

            // Partial replace: rewrite the road tool's Replace definitions after ToolUpdate has written them
            // (ToolOutputBarrier) and before CourseSplitSystem, the first to read them, in PostTool.
            updateSystem.UpdateBefore<PartialReplaceSystem, Game.Tools.CourseSplitSystem>(SystemUpdatePhase.PostTool);
            // ...and right after the road tool has decided this frame's apply or clear, before
            // ToolOutputSystem carries it out: sees the click that places the node, applies the piece's
            // replacement.
            updateSystem.UpdateAfter<PartialReplaceApplySystem, Game.Tools.NetToolSystem>(SystemUpdatePhase.ToolUpdate);
            // ...and for the preview of the result: give the preview piece the new road type as soon as it is
            // created (ModificationBarrier2), before anything reads its prefab, and show the replacement's cost
            // after CostSystem.
            updateSystem.UpdateBefore<PartialReplacePreviewSystem, Game.Tools.FindOwnersSystem2>(SystemUpdatePhase.Modification2B);
            updateSystem.UpdateAfter<PartialReplaceCostSystem, Game.Net.CostSystem>(SystemUpdatePhase.Modification5);

            // U-turns at tapered junctions: right after the lanes are built (LaneSystem, or Traffic's copy of it,
            // through ModificationBarrier4) and before the pathfinding graph reads them (ModificationEnd).
            updateSystem.UpdateBefore<UTurnBlockSystem, Game.Net.LaneReferencesSystem>(SystemUpdatePhase.Modification4B);

            // Road Builder's roads get the road tool's mirror placement (1.13.2): right before NetInitializeSystem
            // copies PlaceableNet into PlaceableNetData for prefabs being initialized.
            updateSystem.UpdateBefore<RoadBuilderMirrorSystem, Game.Prefabs.NetInitializeSystem>(SystemUpdatePhase.PrefabUpdate);

            // The "Lane taper" row in the road tool's options (SmoothRoadLaneTransitions.mjs).
            updateSystem.UpdateAt<TaperUISystem>(SystemUpdatePhase.UIUpdate);
            // Lengths in Replace mode, as the game shows them for a road being drawn (1.13.2).
            updateSystem.UpdateAt<ReplaceLengthTooltipSystem>(SystemUpdatePhase.UITooltip);
            // ...and lines across the road where each taper of the preview begins and ends (1.13.3).
            updateSystem.UpdateAt<TaperMarkSystem>(SystemUpdatePhase.PostTool);
            // Diagnostics: what the game holds for each tapered junction, logged when it changes (1.13.8).
            updateSystem.UpdateAt<JunctionProbeSystem>(SystemUpdatePhase.ModificationEnd);
            // ...and the game's "Dead end" warnings, each logged once with what its node holds (1.21.1).
            updateSystem.UpdateAt<DeadEndProbeSystem>(SystemUpdatePhase.UIUpdate);
        }

        public void OnDispose()
        {
            if (Setting != null)
            {
                Setting.UnregisterInOptionsUI();
                Setting = null;
            }
            Log.Close();
            Instance = null;
        }
    }
}
