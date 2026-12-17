using Colossal.UI.Binding;

using Game.City;
using Game.UI;

using Unity.Mathematics;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// Backs the "Lane taper" row that SmoothRoadLaneTransitions.mjs adds to the road tool's options:
    /// whether to show it, its value and the default it falls back to, and the buttons.
    /// </summary>
    public class TaperUISystem : UISystemBase
    {
        public const string Group = "SmoothRoadLaneTransitions";
        private const int Step = 10;
        private const int FineStep = 5;     // ...up to FineUpTo (1.13.13)
        private const int FineUpTo = 30;

        private ValueBinding<bool> m_Visible;
        private ValueBinding<int> m_Value;
        private ValueBinding<int> m_DefaultLength;
        private ValueBinding<bool> m_ReplaceVisible;
        private ValueBinding<int> m_ReplaceLength;
        private ValueBinding<bool> m_ReplaceDrag;
        private ValueBinding<bool> m_TurnLaneVisible;
        private ValueBinding<bool> m_TurnLane;
        private ValueBinding<bool> m_LeftHandTraffic;
        private ValueBinding<bool> m_ForbidUTurns;
        private ValueBinding<bool> m_TaperOutside;
        private ValueBinding<bool> m_LaneSideVisible;
        private ValueBinding<int> m_LaneSide;
        private ValueBinding<int> m_OptionLaneSide;
        private CityConfigurationSystem m_CityConfiguration;
        private RoadTaperSystem m_TaperSystem;
        private PartialReplaceSystem m_PartialReplace;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_TaperSystem = World.GetOrCreateSystemManaged<RoadTaperSystem>();
            m_PartialReplace = World.GetOrCreateSystemManaged<PartialReplaceSystem>();
            AddBinding(m_Visible = new ValueBinding<bool>(Group, "visible", false));
            AddBinding(m_Value = new ValueBinding<int>(Group, "value", RoadTaperSystem.ToolDefault));
            AddBinding(m_DefaultLength = new ValueBinding<int>(Group, "defaultLength", Setting.DefaultTaperLength));
            AddBinding(new TriggerBinding<int>(Group, "step", OnStep));
            AddBinding(new TriggerBinding(Group, "reset", OnReset));
            AddBinding(new TriggerBinding<int>(Group, "set", OnSet));
            AddBinding(m_ReplaceVisible = new ValueBinding<bool>(Group, "replaceVisible", false));
            AddBinding(m_ReplaceLength = new ValueBinding<int>(Group, "replaceLength", PartialReplaceSystem.Whole));
            AddBinding(new TriggerBinding<int>(Group, "replaceStep", OnReplaceStep));
            AddBinding(new TriggerBinding(Group, "replaceReset", OnReplaceReset));
            AddBinding(new TriggerBinding<int>(Group, "replaceSet", OnReplaceSet));
            AddBinding(m_ReplaceDrag = new ValueBinding<bool>(Group, "replaceDrag", false));
            AddBinding(new TriggerBinding(Group, "toggleReplaceDrag", OnToggleReplaceDrag));
            m_CityConfiguration = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
            AddBinding(m_TurnLaneVisible = new ValueBinding<bool>(Group, "turnLaneVisible", false));
            AddBinding(m_TurnLane = new ValueBinding<bool>(Group, "turnLane", false));
            AddBinding(m_LeftHandTraffic = new ValueBinding<bool>(Group, "leftHandTraffic", false));
            AddBinding(new TriggerBinding(Group, "toggleTurnLane", OnToggleTurnLane));
            AddBinding(m_ForbidUTurns = new ValueBinding<bool>(Group, "forbidUTurns", true));
            AddBinding(new TriggerBinding(Group, "toggleUTurns", OnToggleUTurns));
            AddBinding(m_TaperOutside = new ValueBinding<bool>(Group, "taperOutside", true));
            AddBinding(new TriggerBinding(Group, "toggleTaperOutside", OnToggleTaperOutside));
            // Lane alignment on one-way roads (1.14.0): ToolSideOption (the option's) or a LaneSide.
            AddBinding(m_LaneSideVisible = new ValueBinding<bool>(Group, "laneSideVisible", false));
            AddBinding(m_LaneSide = new ValueBinding<int>(Group, "laneSide", RoadTaperSystem.ToolSideOption));
            AddBinding(m_OptionLaneSide = new ValueBinding<int>(Group, "optionLaneSide", (int)LaneSide.Auto));
            AddBinding(new TriggerBinding<int>(Group, "setLaneSide", OnSetLaneSide));
        }

        protected override void OnUpdate()
        {
            base.OnUpdate();
            Setting setting = Mod.Setting;
            bool enabled = setting == null || setting.Enabled;
            bool active = m_TaperSystem.IsRoadToolActive(out bool highway);
            if (active)
            {
                RoadTaperSystem.SetToolHighway(highway);   // 1.20.1: the row shows the value of this road type
            }
            bool replacing = active && m_PartialReplace.IsReplaceMode();
            // The junction length and turn lane rows only matter when replacing (1.12.0, at the user's request):
            // roads built in the other modes get the option defaults (RoadTaperSystem.m_RoadToolActive).
            bool visible = enabled && replacing && (!highway || RoadTaperSystem.OwnHighways);
            m_Visible.Update(visible);
            m_Value.Update(RoadTaperSystem.ToolValue);
            m_DefaultLength.Update(CurrentDefault(highway));
            m_ReplaceVisible.Update(replacing);
            m_ReplaceLength.Update(PartialReplaceSystem.ReplaceLength);
            m_ReplaceDrag.Update(PartialReplaceSystem.DragMode);
            m_TurnLaneVisible.Update(visible && !highway);
            m_TurnLane.Update(RoadTaperSystem.ToolTurnLane);
            m_LeftHandTraffic.Update(m_CityConfiguration.leftHandTraffic);
            m_ForbidUTurns.Update(setting == null || setting.ForbidUTurns);
            m_TaperOutside.Update(RoadTaperSystem.ToolOutside);
            // The lane alignment row is gone (1.15.2, the user: the road tool's own move to the cursor's side does it,
            // for drags too): nothing chosen, as the game.
            if (RoadTaperSystem.ToolLaneSide != RoadTaperSystem.ToolSideOption)
            {
                RoadTaperSystem.SetToolLaneSide(RoadTaperSystem.ToolSideOption);
            }
            m_LaneSideVisible.Update(false);
            m_LaneSide.Update(RoadTaperSystem.ToolLaneSide);
            m_OptionLaneSide.Update(setting != null ? (int)setting.OneWayLaneSide : (int)LaneSide.Auto);
        }

        /// <summary>A button of the lane alignment row; the selected one again goes back to the option's (1.14.0).</summary>
        private void OnSetLaneSide(int value)
        {
            RoadTaperSystem.SetToolLaneSide(value == RoadTaperSystem.ToolLaneSide ? RoadTaperSystem.ToolSideOption : value);
            m_LaneSide.Update(RoadTaperSystem.ToolLaneSide);
        }

        /// <summary>The same switch as the option "No U-turns at tapered junctions" (for the whole city).</summary>
        private void OnToggleUTurns()
        {
            Setting setting = Mod.Setting;
            if (setting == null)
            {
                return;
            }
            setting.ForbidUTurns = !setting.ForbidUTurns;
            setting.ApplyAndSave();
            m_ForbidUTurns.Update(setting.ForbidUTurns);
        }

        /// <summary>Partial replace by dragging, or with the length (kept in the settings, not shown in the options).</summary>
        private void OnToggleReplaceDrag()
        {
            Setting setting = Mod.Setting;
            if (setting == null)
            {
                return;
            }
            setting.ReplaceByDrag = !setting.ReplaceByDrag;
            setting.ApplyAndSave();
            m_ReplaceDrag.Update(setting.ReplaceByDrag);
            m_PartialReplace.RefreshPreview();
        }

        /// <summary>Taper outside the stretch replaced (kept in the settings, not shown in the options).</summary>
        private void OnToggleTaperOutside()
        {
            Setting setting = Mod.Setting;
            if (setting == null)
            {
                return;
            }
            setting.TaperOutsideReplaced = !setting.TaperOutsideReplaced;
            setting.ApplyAndSave();
            m_TaperOutside.Update(setting.TaperOutsideReplaced);
            RoadTaperSystem.RefreshPreview();
        }

        private void OnToggleTurnLane()
        {
            RoadTaperSystem.SetToolTurnLane(!RoadTaperSystem.ToolTurnLane);
            m_TurnLane.Update(RoadTaperSystem.ToolTurnLane);
        }

        /// <summary>
        /// The buttons' steps (1.13.13, at the user's request): 5 m up to 30 m, where a few metres show, and
        /// 10 m beyond. The next multiple up, or down, from any value (the slider sets single metres).
        /// </summary>
        internal static int StepUp(int value)
        {
            return value < FineUpTo ? (value / FineStep + 1) * FineStep : (value / Step + 1) * Step;
        }

        internal static int StepDown(int value)
        {
            return value <= FineUpTo ? (value - 1) / FineStep * FineStep : (value - 1) / Step * Step;
        }

        /// <summary>
        /// "Whole" sits above the longest length: going down from it starts at the longest segment the game
        /// builds, then steps down (StepDown) to the shortest length.
        /// </summary>
        private void OnReplaceStep(int direction)
        {
            int value = PartialReplaceSystem.ReplaceLength;
            int next;
            if (direction < 0)
            {
                next = value == PartialReplaceSystem.Whole ? PartialReplaceSystem.MaxLength
                    : value > PartialReplaceSystem.MinLength ? math.max(StepDown(value), PartialReplaceSystem.MinLength) : value;
            }
            else
            {
                next = value == PartialReplaceSystem.Whole ? PartialReplaceSystem.Whole : StepUp(value);
                if (next > PartialReplaceSystem.MaxLength)
                {
                    next = PartialReplaceSystem.Whole;
                }
            }
            SetReplace(next);
        }

        /// <summary>From the slider: metres (10 m at least), or anything past the longest length for "Whole".</summary>
        private void OnReplaceSet(int value)
        {
            SetReplace(value > PartialReplaceSystem.MaxLength ? PartialReplaceSystem.Whole : math.max(PartialReplaceSystem.MinLength, value));
        }

        private void SetReplace(int value)
        {
            if (value == PartialReplaceSystem.ReplaceLength)
            {
                return;
            }
            PartialReplaceSystem.SetReplaceLength(value);
            m_ReplaceLength.Update(PartialReplaceSystem.ReplaceLength);
            m_PartialReplace.RefreshPreview();
        }

        private void OnReplaceReset()
        {
            PartialReplaceSystem.SetReplaceLength(PartialReplaceSystem.Whole);
            m_ReplaceLength.Update(PartialReplaceSystem.Whole);
            m_PartialReplace.RefreshPreview();
        }

        private int CurrentDefault(bool highway)
        {
            Setting setting = Mod.Setting;
            if (setting == null)
            {
                return highway ? Setting.DefaultHighwayTaperLength : Setting.DefaultTaperLength;
            }
            return highway ? setting.HighwayTaperLength : setting.TaperLength;
        }

        /// <summary>Steps as StepUp/StepDown (the slider sets single metres); below 10 m is "none".</summary>
        private void OnStep(int direction)
        {
            int value = RoadTaperSystem.ToolValue;
            if (value == RoadTaperSystem.ToolDefault)
            {
                m_TaperSystem.IsRoadToolActive(out bool highway);
                value = (int)math.round(CurrentDefault(highway));
            }
            int next;
            if (direction > 0)
            {
                next = math.min(math.max(StepUp(value), RoadTaperSystem.MinLength), RoadTaperSystem.MaxLength);
            }
            else
            {
                next = StepDown(value);
                if (next < RoadTaperSystem.MinLength)
                {
                    next = RoadTaperSystem.ToolOff;
                }
            }
            RoadTaperSystem.SetToolValue(next);
            m_Value.Update(next);
        }

        /// <summary>From the slider: metres from 10 m; its left end (9) and anything shorter is "none".</summary>
        private void OnSet(int value)
        {
            int next = value < RoadTaperSystem.MinLength ? RoadTaperSystem.ToolOff : math.min(value, RoadTaperSystem.MaxLength);
            RoadTaperSystem.SetToolValue(next);
            m_Value.Update(RoadTaperSystem.ToolValue);
        }

        private void OnReset()
        {
            RoadTaperSystem.SetToolValue(RoadTaperSystem.ToolDefault);
            m_Value.Update(RoadTaperSystem.ToolDefault);
        }
    }
}
