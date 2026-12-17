using System.Collections.Generic;

using Colossal;
using Colossal.IO.AssetDatabase;

using Game.Modding;
using Game.SceneFlow;
using Game.Settings;
using Game.UI;

namespace SmoothRoadLaneTransitions
{
    public enum TaperPlacement
    {
        Centered,
        WiderRoad,
        NarrowerRoad,
    }

    /// <summary>One-way roads: on which side lanes are added or dropped.</summary>
    public enum LaneSide
    {
        Auto,       // the kerb side: left in left-hand traffic, right in right-hand traffic
        Left,
        Right,
        Even,       // both sides widen evenly
    }

    [FileLocation("ModsSettings/SmoothRoadLaneTransitions/SmoothRoadLaneTransitions")]
    public class Setting : ModSetting
    {
        public const int DefaultTaperLength = 15;   // 60 until 1.13.12; 15 m suits ordinary roads (the user, 2026-12-14)
        public const int DefaultHighwayTaperLength = 100;

        private bool m_Enabled = true;
        private int m_TaperLength = DefaultTaperLength;
        private int m_HighwayTaperLength = DefaultHighwayTaperLength;
        private TaperPlacement m_Placement = TaperPlacement.Centered;
        private bool m_IncludeLaneShifts = true;
        private bool m_ForbidUTurns = true;
        private bool m_ApplyToPreview = true;
        private LaneSide m_OneWayLaneSide = LaneSide.Auto;
        private bool m_ReplaceByDrag;
        private bool m_RoadBuilderMirror = true;
        private bool m_ShowReplaceLength = true;
        private bool m_DetailedLog;
        private bool m_TaperOutsideReplaced = true;

        public Setting(IMod mod) : base(mod)
        {
        }

        public bool Enabled
        {
            get => m_Enabled;
            set { if (m_Enabled != value) { m_Enabled = value; RoadTaperSystem.RequestRebuild(); } }
        }

        /// <summary>Length of the taper for a change of one lane on ordinary roads, in metres.</summary>
        [SettingsUISlider(min = 10, max = RoadTaperSystem.MaxLength, step = 5, unit = Unit.kLength)]
        public int TaperLength
        {
            get => m_TaperLength;
            set { if (m_TaperLength != value) { m_TaperLength = value; RoadTaperSystem.RequestRebuild(); } }
        }

        /// <summary>Length of the taper for a change of one lane between two highways, in metres.</summary>
        [SettingsUISlider(min = 10, max = RoadTaperSystem.MaxLength, step = 5, unit = Unit.kLength)]
        public int HighwayTaperLength
        {
            get => m_HighwayTaperLength;
            set { if (m_HighwayTaperLength != value) { m_HighwayTaperLength = value; RoadTaperSystem.RequestRebuild(); } }
        }

        public TaperPlacement Placement
        {
            get => m_Placement;
            set { if (m_Placement != value) { m_Placement = value; RoadTaperSystem.RequestRebuild(); } }
        }

        public LaneSide OneWayLaneSide
        {
            get => m_OneWayLaneSide;
            set { if (m_OneWayLaneSide != value) { m_OneWayLaneSide = value; RoadTaperSystem.RequestRebuild(); } }
        }

        /// <summary>Also taper where the lane count stays the same but the lanes jump sideways.</summary>
        public bool IncludeLaneShifts
        {
            get => m_IncludeLaneShifts;
            set { if (m_IncludeLaneShifts != value) { m_IncludeLaneShifts = value; RoadTaperSystem.RequestRebuild(); } }
        }

        /// <summary>No U-turn connections at nodes joining just two road segments, of any types (UTurnBlockSystem removes them; the wording matches that since 1.22.1).</summary>
        public bool ForbidUTurns
        {
            get => m_ForbidUTurns;
            set { if (m_ForbidUTurns != value) { m_ForbidUTurns = value; RoadTaperSystem.RequestRebuild(); } }
        }

        /// <summary>Also taper the tool preview, so it shows what will be built.</summary>
        public bool ApplyToPreview
        {
            get => m_ApplyToPreview;
            set { if (m_ApplyToPreview != value) { m_ApplyToPreview = value; RoadTaperSystem.RequestRebuild(); } }
        }

        /// <summary>
        /// Partial replace: the stretch is chosen by dragging (from where the mouse is pressed to where it is let go)
        /// instead of by the length in the tool row. Switched from the road tool's row; not shown in the options.
        /// </summary>
        [SettingsUIHidden]
        public bool ReplaceByDrag
        {
            get => m_ReplaceByDrag;
            set => m_ReplaceByDrag = value;
        }

        /// <summary>Road Builder's roads get the road tool's mirror placement (the "Placement" row), as asymmetric roads of the game have it.</summary>
        public bool RoadBuilderMirror
        {
            get => m_RoadBuilderMirror;
            set { if (m_RoadBuilderMirror != value) { m_RoadBuilderMirror = value; RoadBuilderMirrorSystem.RequestSweep(); } }
        }

        /// <summary>Replace mode: the length of the stretch replaced and of each taper in the preview, as tooltips on the road.</summary>
        public bool ShowReplaceLength
        {
            get => m_ShowReplaceLength;
            set => m_ShowReplaceLength = value;
        }

        /// <summary>Troubleshooting: also log what happens all the time (dragging, every taper, U-turn lanes removed, terrain redraws). Off by default (1.13.21).</summary>
        public bool DetailedLog
        {
            get => m_DetailedLog;
            set => m_DetailedLog = value;
        }

        /// <summary>The taper row's switch: junctions replaced in Replace mode take the taper out of the road not replaced (RoadTaperSystem.ToolOutside). Not shown in the options.</summary>
        [SettingsUIHidden]
        public bool TaperOutsideReplaced
        {
            get => m_TaperOutsideReplaced;
            set => m_TaperOutsideReplaced = value;
        }

        public string AppliedSummary
        {
            get
            {
                int lengths = RoadTaperSystem.Instance != null ? RoadTaperSystem.Instance.OverrideCount : 0;
                return IsJapanese()
                    ? $"{RoadTaperSystem.AppliedCount} か所（うち接続区間の長さを個別に決めた所 {lengths}）"
                    : $"{RoadTaperSystem.AppliedCount} ({lengths} with their own length)";
            }
        }

        [SettingsUIButton]
        [SettingsUIConfirmation]
        public bool ResetSettings
        {
            set
            {
                SetDefaults();
                RoadTaperSystem.RequestRebuild();
                ApplyAndSave();
            }
        }

        [SettingsUIButton]
        [SettingsUIConfirmation]
        public bool ClearJunctionLengths
        {
            set
            {
                RoadTaperSystem.Instance?.ClearOverrides();
            }
        }

        /// <summary>A zip of the logs for a bug report, shown in File Explorer, and the GitHub report form (BugReport, 1.21.0).</summary>
        [SettingsUIButton]
        [SettingsUIConfirmation]
        public bool ReportProblem
        {
            set
            {
                BugReport.ReportProblem();
            }
        }

        /// <summary>The GitHub request form (1.21.0).</summary>
        [SettingsUIButton]
        [SettingsUIConfirmation]
        public bool SendRequest
        {
            set
            {
                BugReport.SendRequest();
            }
        }

        public override void SetDefaults()
        {
            m_Enabled = true;
            m_TaperLength = DefaultTaperLength;
            m_HighwayTaperLength = DefaultHighwayTaperLength;
            m_Placement = TaperPlacement.Centered;
            m_IncludeLaneShifts = true;
            m_ForbidUTurns = true;
            m_ApplyToPreview = true;
            m_OneWayLaneSide = LaneSide.Auto;
            m_ReplaceByDrag = false;
            m_RoadBuilderMirror = true;
            m_ShowReplaceLength = true;
            m_DetailedLog = false;
            m_TaperOutsideReplaced = true;
        }

        private static bool IsJapanese()
        {
            string locale = GameManager.instance?.localizationManager?.activeLocaleId;
            return locale != null && locale.StartsWith("ja");
        }
    }

    public abstract class LocaleBase : IDictionarySource
    {
        /// <summary>Keys of the road tool row (read by SmoothRoadLaneTransitions.mjs).</summary>
        public const string ToolKey = "SmoothRoadLaneTransitions.Tool.";

        protected readonly Setting m_Setting;

        protected LocaleBase(Setting setting)
        {
            m_Setting = setting;
        }

        protected abstract string Title { get; }

        protected abstract (string Label, string Description) Text(string option);

        protected abstract string Warning(string option);

        protected abstract IEnumerable<KeyValuePair<string, string>> EnumNames();

        protected abstract IEnumerable<KeyValuePair<string, string>> ToolTexts();

        private static readonly string[] s_Options =
        {
            nameof(Setting.Enabled),
            nameof(Setting.TaperLength),
            nameof(Setting.HighwayTaperLength),
            nameof(Setting.Placement),
            nameof(Setting.OneWayLaneSide),
            nameof(Setting.IncludeLaneShifts),
            nameof(Setting.ForbidUTurns),
            nameof(Setting.ApplyToPreview),
            nameof(Setting.RoadBuilderMirror),
            nameof(Setting.ShowReplaceLength),
            nameof(Setting.AppliedSummary),
            nameof(Setting.DetailedLog),
            nameof(Setting.ResetSettings),
            nameof(Setting.ClearJunctionLengths),
            nameof(Setting.ReportProblem),
            nameof(Setting.SendRequest),
        };

        /// <summary>The buttons that ask before they act.</summary>
        private static readonly string[] s_Confirmed =
        {
            nameof(Setting.ResetSettings),
            nameof(Setting.ClearJunctionLengths),
            nameof(Setting.ReportProblem),
            nameof(Setting.SendRequest),
        };

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
        {
            var entries = new Dictionary<string, string>
            {
                { m_Setting.GetSettingsLocaleID(), Title },
            };
            foreach (string option in s_Options)
            {
                (string label, string description) = Text(option);
                entries[m_Setting.GetOptionLabelLocaleID(option)] = label;
                entries[m_Setting.GetOptionDescLocaleID(option)] = description;
            }
            foreach (string option in s_Confirmed)
            {
                entries[m_Setting.GetOptionWarningLocaleID(option)] = Warning(option);
            }
            foreach (KeyValuePair<string, string> pair in EnumNames())
            {
                entries[pair.Key] = pair.Value;
            }
            foreach (KeyValuePair<string, string> pair in ToolTexts())
            {
                entries[ToolKey + pair.Key] = pair.Value;
            }
            return entries;
        }

        protected KeyValuePair<string, string> Name<T>(T value, string text) where T : System.Enum
        {
            return new KeyValuePair<string, string>(m_Setting.GetEnumValueLocaleID(value), text);
        }

        protected static KeyValuePair<string, string> Tool(string key, string text)
        {
            return new KeyValuePair<string, string>(key, text);
        }

        public void Unload()
        {
        }
    }

    // Wording reviewed for the beta (1.19.0): US spelling, the current behavior (SHLT 1.0.1 and later cannot be paused,
    // the per-junction settings cleared, 1.18's room made outside), and plainer Japanese.
    public class LocaleEN : LocaleBase
    {
        public LocaleEN(Setting setting) : base(setting)
        {
        }

        protected override string Title => "Replace Any Road Stretch";   // 1.19.2: was "Smooth Road Lane Transitions" (too close to another mod's name)

        protected override (string Label, string Description) Text(string option)
        {
            switch (option)
            {
                case nameof(Setting.Enabled):
                    return ("Enabled", "Where two road segments meet and the number of lanes changes, the short node between them is stretched into a gradual taper, so the road edges and lane markings shift smoothly instead of jumping. Nodes with crosswalks or traffic lights, and nodes joining three or more segments, are left alone. The tapered shapes are not stored in the save: turning this off restores the original shapes.");
                case nameof(Setting.TaperLength):
                    return ("Taper length (roads)", "Taper length where a road gains or loses lanes (10 to 300 m), however many lanes are added or dropped. Where the lanes only shift sideways, 0.4 to 2 times this length is used, depending on how far they shift. Short segments use the room they have; where the game's own transition is already longer, it is left as it is. Junctions given their own length with the road tool keep it.");
                case nameof(Setting.HighwayTaperLength):
                    return ("Taper length (highways)", "The same, for junctions between two highways. While a mod with the same function for highways is installed, those junctions are left to it; to have this mod taper them, disable that mod.");
                case nameof(Setting.Placement):
                    return ("Where the taper goes", "Centered: half on each road. Inside the wider road: the narrower road keeps its full width up to the junction, so its sidewalks never cut into the buildings beside it; the wider road starts narrower instead, leaving a small gap to its buildings. Inside the narrower road: the opposite. In Replace mode, while the road tool's \"Taper outside the stretch replaced\" button is on, that button decides for the junctions you replace.");
                case nameof(Setting.OneWayLaneSide):
                    return ("One-way roads: where lanes are added or dropped", "On one-way roads such as highways, one road edge stays in line across the junction and the lane is added or dropped on the other side. Automatic: on the curb side (left in left-hand traffic, right in right-hand traffic), unless the other edge already lines up. Right-aligned: the right edge (in the direction of travel) stays straight and lanes change on the left. Left-aligned: the opposite. Centered: both edges move evenly. Not used for the junctions you replace with the road tool: there, as in the base game, the new road shifts toward the side of the road the cursor is on (with snapping on, to the center or so that one edge stays in line) and stays where it is placed.");
                case nameof(Setting.IncludeLaneShifts):
                    return ("Also where lanes only shift sideways", "Also taper where the number of lanes stays the same but the lanes shift sideways by 0.5 m or more, for example where a median or a parking lane begins or ends.");
                case nameof(Setting.ForbidUTurns):
                    return ("No U-turns in the middle of roads", "At a node joining just two road segments (where two road types meet, or a node in the middle of a road), the game also connects each direction back into the other: a U-turn in the middle of the road. These U-turn connections are removed entirely, so Traffic's lane connector shows none there either. Intersections of three or more roads and dead ends keep theirs. At nodes edited with Traffic's lane connector, the connections Traffic makes (including U-turns you connected by hand) are kept; only the game's own U-turns are removed.");
                case nameof(Setting.ApplyToPreview):
                    return ("Show in the tool preview", "Also taper the preview while building, replacing or upgrading roads, so that it looks like the finished road. Turn this off if the preview misbehaves; the built road is tapered either way.");
                case nameof(Setting.DetailedLog):
                    return ("Detailed log (troubleshooting)", "Also write routine events to the mod's log: the stretch while dragging in Replace mode, every taper and turn lane applied, U-turn connections removed, scheduled rebuilds, terrain redraws and checks that found nothing, and changes at each tapered junction. When off, only edits, problems and how they were handled are logged. Turn this on only when investigating a problem; the log grows quickly.");
                case nameof(Setting.ShowReplaceLength):
                    return ("Show lengths when replacing", "In the road tool's Replace mode, show on the road how long the stretch to be replaced is (\"Replace length\", at its middle) and how long each taper in the preview turned out (\"Lane taper\", at each junction), in meters. The base game shows the length of a road being drawn, but not when replacing.");
                case nameof(Setting.RoadBuilderMirror):
                    return ("Mirror placement for Road Builder roads", "Show the road tool's \"Placement\" row (place the road mirrored) for roads made with Road Builder, as for the game's own asymmetric roads. Road Builder does not mark its roads as mirrorable, so otherwise the row never appears for them and the road is always placed its own way. Mirroring a road gives the same result as drawing it in the opposite direction. If you change this during a game, select the road again.");
                case nameof(Setting.AppliedSummary):
                    return ("Junctions tapered", "Junctions tapered now, and how many of them have their own length set with the road tool. The breakdown of the last full scan, including why junctions were skipped, is in Logs/SmoothRoadLaneTransitions.log.");
                case nameof(Setting.ResetSettings):
                    return ("Reset settings", "Set every option above back to its default. Settings made for individual junctions with the road tool are kept.");
                case nameof(Setting.ReportProblem):
                    return ("Report a problem", "Makes a zip of the logs for a bug report and opens the report form on GitHub in your browser, with the mod and game versions filled in (a free GitHub account is needed). The zip holds this mod's log of this game session and the two before it, the end of the game's logs (Player.log, Player-prev.log and Modding.log), this mod's settings, the list of your code mods and your PC's specs (Windows version, processor, memory, graphics card). Your Windows user name, Steam ID, e-mail addresses and computer name are taken out. The zip is saved in ModsData/SmoothRoadLaneTransitions/Reports and shown in File Explorer; nothing is sent automatically, so you can check it before you attach it. If the game crashed, start it again and click this: the log of the session that crashed is included. For problems that are hard to reproduce, first turn on \"Detailed log (troubleshooting)\" and make the problem happen again.");
                case nameof(Setting.SendRequest):
                    return ("Send a request", "Opens the request form on GitHub in your browser (a free GitHub account is needed). Ideas, requests and questions are welcome.");
                default:
                    return ("Clear per-junction settings in this city", "Remove everything set for individual junctions with the road tool in the city loaded now (taper lengths, turn lanes and taper placement), so that every junction follows the options above. Stored in the city the next time you save.");
            }
        }

        protected override string Warning(string option)
        {
            switch (option)
            {
                case nameof(Setting.ResetSettings):
                    return "Set every option back to its default?";
                case nameof(Setting.ReportProblem):
                    return "Make a zip of the logs for a bug report and open the report form on GitHub in your browser? Nothing is sent automatically.";
                case nameof(Setting.SendRequest):
                    return "Open the request form on GitHub in your browser?";
                default:
                    return "Remove every per-junction setting made with the road tool in this city?";
            }
        }

        protected override IEnumerable<KeyValuePair<string, string>> EnumNames()
        {
            yield return Name(TaperPlacement.Centered, "Centered");
            yield return Name(TaperPlacement.WiderRoad, "Inside the wider road");
            yield return Name(TaperPlacement.NarrowerRoad, "Inside the narrower road");
            yield return Name(LaneSide.Auto, "Automatic (curb side)");
            yield return Name(LaneSide.Left, "Right-aligned (lanes change on the left)");
            yield return Name(LaneSide.Right, "Left-aligned (lanes change on the right)");
            yield return Name(LaneSide.Even, "Centered (both sides evenly)");
        }

        protected override IEnumerable<KeyValuePair<string, string>> ToolTexts()
        {
            yield return Tool("Title", "Lane taper");
            yield return Tool("TitleDefault", "Lane taper (default)");
            yield return Tool("Off", "None");
            yield return Tool("Decrease", "Shorter taper for the junctions you replace: 5 m steps up to 30 m, 10 m steps above. The taper is this long however many lanes are added or dropped (shorter only where the roads have no room; where the game's own transition is already longer, it is kept and shown as \"Lane taper (game's shape)\"). Below 10 m there is no taper. The slider below sets any length from 10 m in 1 m steps; at its left end there is no taper.");
            yield return Tool("Increase", "Longer taper for the junctions you replace: 5 m steps up to 30 m, 10 m steps above. The taper is this long however many lanes are added or dropped (shorter only where the roads have no room; where the game's own transition is already longer, it is kept and shown as \"Lane taper (game's shape)\"). The slider below sets any length from 10 m in 1 m steps.");
            yield return Tool("Reset", "Back to the default length: junctions you replace then have no length of their own and use the default. This row appears only in Replace mode; roads built in the other modes always use the default. Highways and other roads each keep their own value here.");
            yield return Tool("ReplaceTitle", "Replace length");
            yield return Tool("ReplaceWhole", "Whole");
            yield return Tool("ReplaceDecrease", "Shorter: 5 m steps up to 30 m, 10 m steps above. From \"Whole\", it starts at 200 m, the longest segment the game builds. The slider below sets any length from 10 m in 1 m steps.");
            yield return Tool("ReplaceIncrease", "Longer: 5 m steps up to 30 m, 10 m steps above. The stretch starts at the cursor and runs this far: in the direction you drag, or toward the farther end on a click. If it starts within 8 m of a node (at an intersection, about the stop line), it starts at that node. A node is added at each end that is not a node already, and only the stretch is replaced. The preview shows the result. Above 200 m: whole segments again.");
            yield return Tool("ReplaceDrag", "Drag");
            yield return Tool("ReplaceLengthLabel", "Replace length");
            yield return Tool("TaperLengthLabel", "Lane taper");
            yield return Tool("TaperInsideLabel", "Inside (no room outside)");
            yield return Tool("TaperGameLabel", "Lane taper (game's shape)");
            yield return Tool("TaperOutsideTooltip", "Taper outside the stretch replaced: the road you replace keeps its full width from end to end, and the whole taper goes into the road next to it. If that road is too short, the mod makes room when you confirm, where it can: it removes the next node if that node only joins two segments of the same type running straight on (as the game itself does), or else moves the node farther along the road. Off: as the option \"Where the taper goes\" says (centered by default: half on each side). Stored for each junction; at a turn-lane junction, the turn-lane setting decides.");
            yield return Tool("ReplaceDragTooltip", "Choose the stretch by dragging along a road, from where you press to where you release (10 m or more). An end within 8 m of a node snaps to that node; a node is added at any other end. A click without dragging replaces the whole segment. As in the base game, the new road shifts toward the side of the road the cursor is on when you release (with snapping on, to the center or so that that edge stays in line). Off: the length set to the left is used, starting at the cursor.");
            yield return Tool("ReplaceReset", "Replace whole segments again, as in the base game.");
            yield return Tool("UTurnTooltip", "No U-turns: removes the U-turn connections the game makes at nodes joining just two roads (where two road types meet, or in the middle of a road), so none remain (Traffic's lane connector shows none there either). Intersections of three or more roads and dead ends keep theirs. Applies to the whole city; the same setting as the option \"No U-turns in the middle of roads\".");
            yield return Tool("TurnLaneRight", "Right-turn lane");
            yield return Tool("TurnLaneLeft", "Left-turn lane");
            yield return Tool("TurnLaneTooltip", "On: where a two-way road you replace gains lanes in one direction, that side's curb stays in line. The new lane opens on the center side, the approaching lane continues into the through lane (the game connects lanes that line up), and the taper goes into the narrower road, so the turn lane has its full width along its whole length. Saved for each junction.");
            // The lane alignment row is hidden since 1.15.2 (the user, 2026-12-16); its texts are kept for when it returns.
            yield return Tool("LaneSideTitle", "Lane alignment");
            yield return Tool("LaneSideTitleOption", "Lane alignment (option: {0})");
            yield return Tool("LaneSideAlignLeft", "Left-aligned: on one-way roads such as highways, the left road edge (in the direction of travel) stays straight and lanes are added or dropped on the right. Saved for each junction. Click again to unselect: the road tool then works as in the base game.");
            yield return Tool("LaneSideAlignCentre", "Centered: both road edges move evenly where lanes are added or dropped. Saved for each junction. Click again to unselect: the road tool then works as in the base game.");
            yield return Tool("LaneSideAlignRight", "Right-aligned: on one-way roads such as highways, the right road edge (in the direction of travel) stays straight and lanes are added or dropped on the left. Saved for each junction. Click again to unselect: the road tool then works as in the base game.");
            yield return Tool("SideAuto", "automatic");
            yield return Tool("SideLeft", "right-aligned");
            yield return Tool("SideRight", "left-aligned");
            yield return Tool("SideEven", "centered");
        }
    }

    public class LocaleJA : LocaleBase
    {
        public LocaleJA(Setting setting) : base(setting)
        {
        }

        protected override string Title => "Replace Any Road Stretch";   // 1.20.7: the English name in Japanese too (the user)

        protected override (string Label, string Description) Text(string option)
        {
            switch (option)
            {
                case nameof(Setting.Enabled):
                    return ("有効", "2 本の道路がつながる所で車線の数が変わる場合に、間の短い接続部分を長く引き伸ばして（接続区間）、車道の端や車線の線が急に折れ曲がらず、少しずつ寄るようにします。横断歩道や信号のある所と、3 本以上の道路が集まる所は変えません。引き伸ばした形はセーブに保存しないので、オフにすると元の形に戻ります。");
                case nameof(Setting.TaperLength):
                    return ("接続区間の長さ（一般道）", "車線が増える・減る所の接続区間の長さです（10〜300m）。増える・減る車線の数にかかわらず、この長さにします。車線が横にずれるだけの所は、ずれの大きさに応じてこの値の 0.4〜2 倍にします。道路が短いときは、取れる長さまでにします。本体の形がもっと長い所は、本体の形のままにします。道路ツールで接続区間の長さを決めた所は、その値のままです。");
                case nameof(Setting.HighwayTaperLength):
                    return ("接続区間の長さ（高速道路）", "高速道路どうしの接続区間について、上と同じように決めます。高速道路で同じ機能を持つ MOD が入っているときは、高速道路どうしの接続区間はそちらに任せます。この MOD で作るには、その MOD を無効にしてください。");
                case nameof(Setting.Placement):
                    return ("接続区間を取る側", "中央: 両方の道路から半分ずつ取ります。広い道路の中で: 狭い道路は接続区間まで本来の幅のままなので、歩道が沿道の建物に食い込みません。代わりに広い道路の始まりが細くなり、建物との間に少しすき間ができます。狭い道路の中で: その逆です。置換モードで道路ツールの「置き換えた区間の外側に接続区間を作る」ボタンがオンのときは、置き換える所ではそちらが優先されます。");
                case nameof(Setting.OneWayLaneSide):
                    return ("一方通行で車線を足す・減らす側", "高速道路などの一方通行では、片側の車道の端を接続区間の前後でまっすぐに保ち、もう片側で車線を足す・減らします。自動: 路肩側（左側通行なら左、右側通行なら右）で足す・減らします。ただし反対側の端がすでにそろっていれば、そちらの端を保ちます。右揃え: 進行方向の右の端をまっすぐ保ち、左で足す・減らします。左揃え: その逆です。中揃え: 両側の端を均等に動かします。道路ツールで置き換える所には使いません。置き換えるときは本体と同じく、カーソルを置いた側へ新しい道路を横にずらし（スナップを入れていれば、中央か、片側の端がそろう位置）、置いた位置のままにします。");
                case nameof(Setting.IncludeLaneShifts):
                    return ("車線が横にずれるだけの所にも使う", "車線の数は同じでも、中央分離帯や駐車帯が始まる・終わる所などで車線が横に 0.5m 以上ずれる場合にも、接続区間を作ります。");
                case nameof(Setting.ForbidUTurns):
                    return ("道路の途中での U ターンを禁止する", "道路 2 本だけがつながる所（種類の違う道路どうしの境目や、道路の途中のノード）では、ゲームが各方向から反対方向へ折り返す U ターンの接続も作ります。道路の途中での U ターンになるため、この接続を取り除いてなくします（Traffic の車線接続にも表示されません）。3 本以上の道路が集まる交差点と行き止まりの U ターンはそのままです。Traffic の車線接続で手を加えた所では、Traffic が作る接続（手で引いた U ターンを含む）は残し、ゲームが作る U ターンだけを取り除きます。");
                case nameof(Setting.ApplyToPreview):
                    return ("プレビューにも反映する", "道路を引く・置き換える・アップグレードするときのプレビューにも接続区間を反映して、出来上がりと同じ見た目にします。プレビューの表示がおかしいときはオフにしてください。出来上がった道路には、どちらでも反映されます。");
                case nameof(Setting.DetailedLog):
                    return ("詳しい記録を出す（不具合調査用）", "いつも起きていることも MOD の記録（ログ）に書きます。置換モードでドラッグ中の区間、接続区間や右折レーンをかけるたびの結果、取り除いた U ターンの接続、作り直しの予約、地形の描き直しと問題のなかった点検、接続区間ごとの状態の変化です。オフのときは、編集の手順と、問題とその対処だけを書きます。記録がすぐ大きくなるので、不具合を調べるときだけオンにしてください。");
                case nameof(Setting.ShowReplaceLength):
                    return ("置換するときに長さを表示する", "道路ツールの置換モードで、置き換える区間の長さ（「置換する長さ」、区間の真ん中）と、プレビューでの接続区間の長さ（「接続区間の長さ」、接続区間ごと）を、道路の上にメートルで表示します。ゲーム本体は、道路を引くときは長さを表示しますが、置き換えるときは表示しません。");
                case nameof(Setting.RoadBuilderMirror):
                    return ("Road Builder の道路にも「配置」（反転）を出す", "Road Builder で作った道路でも、道路ツールの「配置」の行（反転して置く）を表示します。ゲーム本体の左右非対称の道路と同じ扱いです。Road Builder は道路に「反転できる」という印を付けないため、そのままではこの行が出ず、常に元の向きで置かれます。反転すると、道路を逆方向に引いたのと同じ結果になります。ゲーム中に切り替えたときは、道路を選び直してください。");
                case nameof(Setting.AppliedSummary):
                    return ("作っている接続区間", "いま作っている接続区間の数と、そのうち道路ツールで接続区間の長さを決めた所の数です。最後に全体を調べたときの内訳（対象外にした理由ごとの数を含む）は Logs/SmoothRoadLaneTransitions.log にあります。");
                case nameof(Setting.ResetSettings):
                    return ("設定を既定に戻す", "上の設定をすべて既定値に戻します。道路ツールで接続区間ごとに決めた設定はそのままです。");
                case nameof(Setting.ReportProblem):
                    return ("不具合を報告する", "不具合の報告用に記録（ログ）をまとめた zip を作り、ブラウザーで GitHub の報告ページを開きます。MOD とゲームの版は記入済みになります（GitHub の無料アカウントが必要です）。zip には、この MOD の記録（今回と、その前の 2 回の起動の分）、ゲームの記録の終わりの部分（Player.log、Player-prev.log、Modding.log）、この MOD の設定、コード MOD の一覧、PC の構成（Windows の版、CPU、メモリー、グラフィックカード）が入ります。Windows のユーザー名、Steam ID、メールアドレス、コンピューター名は取り除きます。zip は ModsData/SmoothRoadLaneTransitions/Reports に保存してエクスプローラーで表示します。自動では何も送らないので、中身を確かめてから報告に添付してください。ゲームが落ちたときは、起動し直してからこのボタンを押すと、落ちたときの記録も入ります。再現しにくい不具合は、先に「詳しい記録を出す（不具合調査用）」をオンにして、もう一度起こしてから押してください。");
                case nameof(Setting.SendRequest):
                    return ("要望を送る", "ブラウザーで GitHub の要望のページを開きます（GitHub の無料アカウントが必要です）。アイデアや要望、質問を日本語で書いて大丈夫です。");
                default:
                    return ("この都市の接続区間ごとの設定をすべて消す", "いま読み込んでいる都市で、道路ツールで接続区間ごとに決めた設定（接続区間の長さ、右折・左折レーン、外側に付けるかどうか）をすべて消し、どの接続区間も上の設定に従うようにします。次にセーブしたときに都市に保存されます。");
            }
        }

        protected override string Warning(string option)
        {
            switch (option)
            {
                case nameof(Setting.ResetSettings):
                    return "すべての設定を既定値に戻しますか？";
                case nameof(Setting.ReportProblem):
                    return "不具合の報告用に記録をまとめた zip を作り、ブラウザーで GitHub の報告ページを開きますか？自動では何も送りません。";
                case nameof(Setting.SendRequest):
                    return "ブラウザーで GitHub の要望のページを開きますか？";
                default:
                    return "この都市で、道路ツールで接続区間ごとに決めた設定をすべて消しますか？";
            }
        }

        protected override IEnumerable<KeyValuePair<string, string>> EnumNames()
        {
            yield return Name(TaperPlacement.Centered, "中央");
            yield return Name(TaperPlacement.WiderRoad, "広い道路の中で");
            yield return Name(TaperPlacement.NarrowerRoad, "狭い道路の中で");
            yield return Name(LaneSide.Auto, "自動（路肩側で足す・減らす）");
            yield return Name(LaneSide.Left, "右揃え（左で足す・減らす）");
            yield return Name(LaneSide.Right, "左揃え（右で足す・減らす）");
            yield return Name(LaneSide.Even, "中揃え（両側均等）");
        }

        protected override IEnumerable<KeyValuePair<string, string>> ToolTexts()
        {
            yield return Tool("Title", "接続区間の長さ");
            yield return Tool("TitleDefault", "接続区間の長さ");   // 1.20.4: no "（既定）", which pushed the buttons onto a second line
            yield return Tool("Off", "なし");
            yield return Tool("Decrease", "置き換える所の接続区間の長さを短くします。30m までは 5m 刻み、それより上は 10m 刻みです。増える・減る車線の数にかかわらず、この長さになります（道路が短くて取れないときだけ短くなります。本体の形がもっと長いときは本体の形のままにし、「接続区間の長さ（本体の形）」と表示します）。10m 未満は「なし」（引き伸ばさない）です。下のバーでは 10m 以上を 1m 刻みで決められ、左端は「なし」です。");
            yield return Tool("Increase", "置き換える所の接続区間の長さを長くします。30m までは 5m 刻み、それより上は 10m 刻みです。増える・減る車線の数にかかわらず、この長さになります（道路が短くて取れないときだけ短くなります。本体の形がもっと長いときは本体の形のままにし、「接続区間の長さ（本体の形）」と表示します）。下のバーでは 10m 以上を 1m 刻みで決められます。");
            yield return Tool("Reset", "既定の接続区間の長さに戻します。この状態で置き換えた所は、場所ごとの接続区間の長さがなくなり、既定の値になります。この行は置換モードのときだけ表示します。ほかのモードで引いた道路は、いつも既定の値です。高速道路とそれ以外の道路は、それぞれの値を覚えています。");
            yield return Tool("ReplaceTitle", "置換する長さ");
            yield return Tool("ReplaceWhole", "ノード全体");
            yield return Tool("ReplaceDecrease", "短くします。30m までは 5m 刻み、それより上は 10m 刻みです。「ノード全体」から押すと、ゲームの道路 1 本の上限の 200m から始まります。下のバーでは 10m 以上を 1m 刻みで決められます。");
            yield return Tool("ReplaceIncrease", "長くします（30m までは 5m 刻み、それより上は 10m 刻み）。カーソルの位置から、この長さだけを置き換えます。向きはドラッグした方向で、クリックだけなら遠い方の端へ向かいます。ノード（交差点では停止線のあたり）から 8m 以内で始まるときは、そのノードから始めます。区間の端がノードでなければそこにノードを追加し、その間だけを置き換えます。プレビューに置き換えた後の形を表示します。200m の次は「ノード全体」です。");
            yield return Tool("ReplaceDrag", "ドラッグ");
            yield return Tool("ReplaceLengthLabel", "置換する長さ");
            yield return Tool("TaperLengthLabel", "接続区間の長さ");
            yield return Tool("TaperInsideLabel", "外側に入りきらず内側に");
            yield return Tool("TaperGameLabel", "接続区間の長さ（本体の形）");
            yield return Tool("TaperOutsideTooltip", "置き換えた区間の外側に接続区間を作ります。置き換える道路は指定した道路の幅で端まで固定し、接続区間はすべて隣の道路の側に作ります。隣の道路が短くて入りきらないときは、確定したときに、できる範囲でその先のノードを調整して場所を作ります。同じ種類の道路がまっすぐ続くだけのノードなら、本体と同じように取り除いて 2 本をまとめます。まとめられないときは、ノードを道路に沿って外側へずらします。オフのときは、オプションの「接続区間を取る側」に従います（既定は中央で、両側に半分ずつ）。接続区間ごとに記録します。右折レーンの接続区間では、右折レーンの決め方が優先されます。");
            yield return Tool("ReplaceDragTooltip", "道路の上をドラッグして、押した所から離した所までを置き換えます（10m 以上）。ノードから 8m 以内の端はそのノードにそろえ、それ以外の端にはノードを追加します。ドラッグせずにクリックすると、道路 1 本をまるごと置き換えます。本体と同じく、離したときのカーソルが道路のどちら側にあるかで、新しい道路を横にずらします（スナップを入れていれば、中央か、その側の端がそろう位置）。オフのときは、左の長さでカーソルの位置から置き換えます。");
            yield return Tool("ReplaceReset", "既定値（ノード全体）に戻します。ノードからノードまでの道路 1 本をまるごと置き換えます。");
            yield return Tool("UTurnTooltip", "U ターン禁止: 道路 2 本だけがつながる所（種類の違う道路どうしの境目や、道路の途中のノード）で、ゲームが作る U ターンの接続を取り除きます（接続がなくなり、Traffic の車線接続にも表示されません）。3 本以上の道路が集まる交差点と行き止まりの U ターンはそのままです。都市全体に効きます。オプション画面の「道路の途中での U ターンを禁止する」と同じ設定です。");
            yield return Tool("TurnLaneRight", "右折レーン");
            yield return Tool("TurnLaneLeft", "左折レーン");
            yield return Tool("TurnLaneTooltip", "オンにすると、道路ツールで置き換える所で、両方向の道路の片方向だけ車線が増えるとき、その方向の歩道側の車道の端をまっすぐにそろえます。増えた車線は中央側にでき、手前の車線は直進車線につながります（本体は位置のそろった車線どうしをつなぎます）。接続区間は狭い道路の中に取るので、曲がる車線は全長にわたって本来の幅になります。接続区間ごとに保存されます。");
            // 「車線のそろえ方」の行は 1.15.2 から隠している（ユーザーの判断、2026-12-16）。戻すときのために文言は残す。
            yield return Tool("LaneSideTitle", "車線のそろえ方");
            yield return Tool("LaneSideTitleOption", "車線のそろえ方（オプション: {0}）");
            yield return Tool("LaneSideAlignLeft", "左揃え: 高速道路などの一方通行で車線が増える・減る所で、進行方向の左の車道の端をまっすぐ保ち、右側で車線を足す・減らします。接続区間ごとに保存されます。もう一度押すと選択を外し、本体と同じ動きになります。");
            yield return Tool("LaneSideAlignCentre", "中揃え: 車線が増える・減る所で、両側の車道の端を均等に動かします。接続区間ごとに保存されます。もう一度押すと選択を外し、本体と同じ動きになります。");
            yield return Tool("LaneSideAlignRight", "右揃え: 高速道路などの一方通行で車線が増える・減る所で、進行方向の右の車道の端をまっすぐ保ち、左側で車線を足す・減らします。接続区間ごとに保存されます。もう一度押すと選択を外し、本体と同じ動きになります。");
            yield return Tool("SideAuto", "自動");
            yield return Tool("SideLeft", "右揃え");
            yield return Tool("SideRight", "左揃え");
            yield return Tool("SideEven", "中揃え");
        }
    }
}
