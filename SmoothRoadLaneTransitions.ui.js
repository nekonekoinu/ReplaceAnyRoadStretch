/*!
 * Cities: Skylines II UI Module
 *
 * Id: SmoothRoadLaneTransitions
 * Author: nekonekoinu
 * Version: 1.22.1
 * Dependencies:
 *
 * (The game reads the lines above up to the first one without a colon. Without "Dependencies:" it fails with a
 * NullReferenceException in UIModuleAsset.PostCreate (AddTags of a null list), shown as an error dialog at the
 * start; an empty list adds no tag. 1.19.1)
 *
 * Adds rows to the road tool's options panel:
 *  - "Lane taper": [-] [length] [+] [reset], and a slider for single metres; applies to the junctions
 *    the road tool builds or replaces.
 *  - "Replace length" (Replace mode only): the stretch starts at the cursor (or at a node within 8 m) and runs
 *    that far; nodes are added at its ends and just that piece is replaced. "Whole" sits above 200 m; a slider
 *    for single metres from 10 m. A switch chooses the stretch by dragging instead (from press to release).
 *  - "Right-turn lane" ("Left-turn lane" in right-hand traffic), roads only: a switch; where a two-way road
 *    gains lanes in one direction, the new lane opens on the centre side.
 *    The same row has a "No U-turns" button: the same switch as the option of that name (the whole city).
 *  - "Lane alignment" (one-way roads): [left] [centre] [right]; which road edge stays in line where lanes are
 *    added or dropped. The selected button again goes back to the option's. Saved for each junction (1.14.0).
 * Backed by TaperUISystem.cs (group "SmoothRoadLaneTransitions").
 */

const { bindValue, useValue, trigger } = window["cs2/api"];
const { useLocalization } = window["cs2/l10n"];
const React = window.React;
const h = React.createElement;

const GROUP = "SmoothRoadLaneTransitions";
const TOOL_DEFAULT = -1;
const TOOL_OFF = 0;
const MAX_LENGTH = 300;
// Shortest junction length and replaced piece (RoadTaperSystem.MinLength, PartialReplaceSystem.MinLength).
// On the junction length slider, one less (its left end) is "none".
const MIN_LENGTH = 10;

const visible$ = bindValue(GROUP, "visible", false);
const value$ = bindValue(GROUP, "value", TOOL_DEFAULT);
const defaultLength$ = bindValue(GROUP, "defaultLength", 15);
const replaceVisible$ = bindValue(GROUP, "replaceVisible", false);
const replaceLength$ = bindValue(GROUP, "replaceLength", 0);
const replaceDrag$ = bindValue(GROUP, "replaceDrag", false);
const turnLaneVisible$ = bindValue(GROUP, "turnLaneVisible", false);
const turnLane$ = bindValue(GROUP, "turnLane", false);
const leftHandTraffic$ = bindValue(GROUP, "leftHandTraffic", false);
const forbidUTurns$ = bindValue(GROUP, "forbidUTurns", true);
const taperOutside$ = bindValue(GROUP, "taperOutside", true);
const laneSideVisible$ = bindValue(GROUP, "laneSideVisible", false);
const laneSide$ = bindValue(GROUP, "laneSide", -1);
const optionLaneSide$ = bindValue(GROUP, "optionLaneSide", 0);
// RoadTaperSystem.ToolSideOption and the LaneSide values (Setting.cs): Left adds lanes on the left, so the right
// edge stays in line ("right-aligned"), and the other way round.
const SIDE_OPTION = -1;
const SIDE = { auto: 0, left: 1, right: 2, even: 3 };
const REPLACE_MAX = 200;   // PartialReplaceSystem.MaxLength; one more on the slider is "Whole"

// Localised in Setting.cs (LocaleBase.ToolTexts); the second item is the fallback.
const KEY = "SmoothRoadLaneTransitions.Tool.";
const L = {
    title: [KEY + "Title", "Lane taper"],
    titleDefault: [KEY + "TitleDefault", "Lane taper (default)"],
    off: [KEY + "Off", "None"],
    decrease: [KEY + "Decrease", "Shorter taper"],
    increase: [KEY + "Increase", "Longer taper"],
    reset: [KEY + "Reset", "Back to the default length"],
    taperOutside: [KEY + "TaperOutsideTooltip", "Taper outside the stretch replaced"],
    replaceTitle: [KEY + "ReplaceTitle", "Replace length"],
    replaceWhole: [KEY + "ReplaceWhole", "Whole"],
    replaceDecrease: [KEY + "ReplaceDecrease", "Replace less"],
    replaceIncrease: [KEY + "ReplaceIncrease", "Replace more"],
    replaceReset: [KEY + "ReplaceReset", "Replace whole segments"],
    replaceDrag: [KEY + "ReplaceDrag", "Drag"],
    replaceDragTooltip: [KEY + "ReplaceDragTooltip", "Choose the stretch by dragging along a road."],
    uTurnTooltip: [KEY + "UTurnTooltip", "No U-turns at nodes joining just two roads (the whole city)."],
    turnLaneRight: [KEY + "TurnLaneRight", "Right-turn lane"],
    turnLaneLeft: [KEY + "TurnLaneLeft", "Left-turn lane"],
    turnLaneTooltip: [KEY + "TurnLaneTooltip", "Where a two-way road gains lanes in one direction, keep that side's curb in line: the new lane opens on the center side and the approaching lane runs on into the through lane."],
    laneSideTitle: [KEY + "LaneSideTitle", "Lane alignment (one-way)"],
    laneSideTitleOption: [KEY + "LaneSideTitleOption", "Lane alignment (option: {0})"],
    laneSideAlignLeft: [KEY + "LaneSideAlignLeft", "Left-aligned: the left edge (as you drive) stays straight; lanes are added or dropped on the right."],
    laneSideAlignCentre: [KEY + "LaneSideAlignCentre", "Centered: both edges move evenly."],
    laneSideAlignRight: [KEY + "LaneSideAlignRight", "Right-aligned: the right edge (as you drive) stays straight; lanes are added or dropped on the left."],
    sideAuto: [KEY + "SideAuto", "automatic"],
    sideLeft: [KEY + "SideLeft", "right-aligned"],
    sideRight: [KEY + "SideRight", "left-aligned"],
    sideEven: [KEY + "SideEven", "centered"],
};

// The game's own icons (Cities2_Data/Content/Game/UI/Media), as its tool options use them.
const ICONS = {
    decrease: "Media/Glyphs/ThickStrokeArrowDown.svg",
    increase: "Media/Glyphs/ThickStrokeArrowUp.svg",
    reset: "Media/Glyphs/ArrowCircular.svg",
    turnLane: "Media/Tools/Snap Options/NetSide.svg",
    replaceDrag: "Media/Tools/Snap Options/Distance.svg",
    taperOutside: "Media/Game/Resources/Production/ExportArrow.svg",
    alignLeft: "Media/Glyphs/ThickStrokeArrowLeft.svg",
    alignCentre: "Media/Tools/Snap Options/NetMiddle.svg",
    alignRight: "Media/Glyphs/ThickStrokeArrowRight.svg",
    // A U-turn goes across the opposite traffic: to the right in left-hand traffic, to the left otherwise.
    noUTurnLeftHand: "Media/Game/Icons/ForbidRightTurn.svg",
    noUTurnRightHand: "Media/Game/Icons/ForbidLeftTurn.svg",
};

// Game components, looked up in the module registry when the module is registered.
const VANILLA = {
    Section: ["game-ui/game/components/tool-options/mouse-tool-options/mouse-tool-options.tsx", "Section"],
    ToolButton: ["game-ui/game/components/tool-options/tool-button/tool-button.tsx", "ToolButton"],
    toolButtonTheme: ["game-ui/game/components/tool-options/tool-button/tool-button.module.scss", "classes"],
    mouseToolOptionsTheme: ["game-ui/game/components/tool-options/mouse-tool-options/mouse-tool-options.module.scss", "classes"],
    FOCUS_DISABLED: ["game-ui/common/focus/focus-key.ts", "FOCUS_DISABLED"],
    Slider: ["game-ui/common/input/slider/slider.tsx", "Slider"],
    intTransformer: ["game-ui/common/input/slider/slider.tsx", "intTransformer"],
};
const vanilla = {};

const resolveVanilla = (registry) => {
    for (const [key, [path, name]] of Object.entries(VANILLA)) {
        try {
            vanilla[key] = registry.registry.get(path)[name];
        } catch (e) {
            console.error(`[SmoothRoadLaneTransitions] game UI export not found: ${path} -> ${name}`, e);
        }
    }
};

// A slider for single metres, laid out as the game's own tool option sliders (classes.slider). It moves
// freely while dragged and hands its value over when let go, or after a short pause (keys, gamepad).
const LengthSlider = ({ value, start, end, onCommit }) => {
    const [local, setLocal] = React.useState(value);
    const latest = React.useRef(value);
    const timer = React.useRef(0);
    React.useEffect(() => { setLocal(value); latest.current = value; }, [value]);
    React.useEffect(() => () => clearTimeout(timer.current), []);

    const { Slider, intTransformer, mouseToolOptionsTheme, FOCUS_DISABLED } = vanilla;
    if (!Slider) return null;   // a forwardRef component: an object, not a function

    const commit = () => {
        clearTimeout(timer.current);
        timer.current = 0;
        onCommit(latest.current);
    };
    return h(Slider, {
        start,
        end,
        value: local,
        valueTransformer: typeof intTransformer === "function" ? intTransformer : undefined,
        gamepadStep: 1,
        focusKey: FOCUS_DISABLED,
        className: mouseToolOptionsTheme?.slider,
        onChange: (value) => {
            const v = Math.round(value);
            latest.current = v;
            setLocal(v);
            clearTimeout(timer.current);
            timer.current = setTimeout(commit, 200);
        },
        onDragEnd: commit,
    });
};

const SliderSection = ({ children }) => {
    const { Section } = vanilla;
    if (typeof Section !== "function") return null;
    return h(Section, { title: null }, children);
};

const TaperSection = () => {
    const value = useValue(value$);
    const outside = useValue(taperOutside$);
    const defaultLength = useValue(defaultLength$);
    const { translate } = useLocalization();
    const t = ([key, fallback]) => translate(key, fallback) ?? fallback;

    const { Section, ToolButton, toolButtonTheme, mouseToolOptionsTheme, FOCUS_DISABLED } = vanilla;
    if (typeof Section !== "function" || typeof ToolButton !== "function") return null;

    const isDefault = value === TOOL_DEFAULT;
    const shown = isDefault ? `${defaultLength} m` : value === TOOL_OFF ? t(L.off) : `${value} m`;

    return h(React.Fragment, null, h(Section, { title: t(isDefault ? L.titleDefault : L.title) },
        h(ToolButton, {
            className: mouseToolOptionsTheme?.startButton,
            tooltip: t(L.decrease),
            onSelect: () => trigger(GROUP, "step", -1),
            src: ICONS.decrease,
            focusKey: FOCUS_DISABLED,
            disabled: value === TOOL_OFF,
        }),
        h("div", { className: mouseToolOptionsTheme?.numberField }, shown),
        h(ToolButton, {
            className: mouseToolOptionsTheme?.endButton,
            tooltip: t(L.increase),
            onSelect: () => trigger(GROUP, "step", 1),
            src: ICONS.increase,
            focusKey: FOCUS_DISABLED,
            disabled: value >= MAX_LENGTH,
        }),
        h(ToolButton, {
            className: toolButtonTheme?.button,
            tooltip: t(L.reset),
            onSelect: () => trigger(GROUP, "reset"),
            src: ICONS.reset,
            focusKey: FOCUS_DISABLED,
            disabled: isDefault,
        }),
        h(ToolButton, {
            className: toolButtonTheme?.button,
            tooltip: t(L.taperOutside),
            onSelect: () => trigger(GROUP, "toggleTaperOutside"),
            src: ICONS.taperOutside,
            selected: outside,
            multiSelect: true,
            focusKey: FOCUS_DISABLED,
        })),
        h(SliderSection, null, h(LengthSlider, {
            value: isDefault ? Math.round(defaultLength) : value === TOOL_OFF ? MIN_LENGTH - 1 : value,
            start: MIN_LENGTH - 1,
            end: MAX_LENGTH,
            onCommit: (v) => trigger(GROUP, "set", v),
        })));
};

// "Replace length" row: [-] [length] [+] [reset] [drag], and the slider. With the drag switch on, the
// stretch is chosen by dragging: the length buttons and the slider have nothing to do then.
const ReplaceSection = () => {
    const length = useValue(replaceLength$);
    const drag = useValue(replaceDrag$);
    const { translate } = useLocalization();
    const t = ([key, fallback]) => translate(key, fallback) ?? fallback;

    const { Section, ToolButton, toolButtonTheme, mouseToolOptionsTheme, FOCUS_DISABLED } = vanilla;
    if (typeof Section !== "function" || typeof ToolButton !== "function") return null;

    const whole = length <= 0;
    const shown = drag ? t(L.replaceDrag) : whole ? t(L.replaceWhole) : `${length} m`;
    return h(React.Fragment, null, h(Section, { title: t(L.replaceTitle) },
        h(ToolButton, {
            className: mouseToolOptionsTheme?.startButton,
            tooltip: t(L.replaceDecrease),
            onSelect: () => trigger(GROUP, "replaceStep", -1),
            src: ICONS.decrease,
            focusKey: FOCUS_DISABLED,
            disabled: drag || (!whole && length <= MIN_LENGTH),
        }),
        h("div", { className: mouseToolOptionsTheme?.numberField }, shown),
        h(ToolButton, {
            className: mouseToolOptionsTheme?.endButton,
            tooltip: t(L.replaceIncrease),
            onSelect: () => trigger(GROUP, "replaceStep", 1),
            src: ICONS.increase,
            focusKey: FOCUS_DISABLED,
            disabled: drag || whole,
        }),
        h(ToolButton, {
            className: toolButtonTheme?.button,
            tooltip: t(L.replaceReset),
            onSelect: () => trigger(GROUP, "replaceReset"),
            src: ICONS.reset,
            focusKey: FOCUS_DISABLED,
            disabled: drag || whole,
        }),
        h(ToolButton, {
            className: toolButtonTheme?.button,
            tooltip: t(L.replaceDragTooltip),
            onSelect: () => trigger(GROUP, "toggleReplaceDrag"),
            src: ICONS.replaceDrag,
            selected: drag,
            multiSelect: true,
            focusKey: FOCUS_DISABLED,
        })),
        drag ? null : h(SliderSection, null, h(LengthSlider, {
            value: whole ? REPLACE_MAX + 1 : length,
            start: MIN_LENGTH,
            end: REPLACE_MAX + 1,
            onCommit: (v) => trigger(GROUP, "replaceSet", v),
        })));
};

// "Right-turn lane" row: [no U-turns] [turn lane]. The U-turn button is the same switch as the option
// of that name (the whole city); the turn-lane button applies to the junctions the road tool builds.
const TurnLaneSection = () => {
    const turnLane = useValue(turnLane$);
    const forbidUTurns = useValue(forbidUTurns$);
    const leftHandTraffic = useValue(leftHandTraffic$);
    const { translate } = useLocalization();
    const t = ([key, fallback]) => translate(key, fallback) ?? fallback;

    const { Section, ToolButton, toolButtonTheme, FOCUS_DISABLED } = vanilla;
    if (typeof Section !== "function" || typeof ToolButton !== "function") return null;

    return h(Section, { title: t(leftHandTraffic ? L.turnLaneRight : L.turnLaneLeft) },
        h(ToolButton, {
            className: toolButtonTheme?.button,
            tooltip: t(L.uTurnTooltip),
            onSelect: () => trigger(GROUP, "toggleUTurns"),
            src: leftHandTraffic ? ICONS.noUTurnLeftHand : ICONS.noUTurnRightHand,
            selected: forbidUTurns,
            multiSelect: true,
            focusKey: FOCUS_DISABLED,
        }),
        h(ToolButton, {
            className: toolButtonTheme?.button,
            tooltip: t(L.turnLaneTooltip),
            onSelect: () => trigger(GROUP, "toggleTurnLane"),
            src: ICONS.turnLane,
            selected: turnLane,
            multiSelect: true,
            focusKey: FOCUS_DISABLED,
        }));
};

// "Lane alignment" row (one-way roads): [left-aligned] [centred] [right-aligned]. None selected: the option's.
const LaneSideSection = () => {
    const side = useValue(laneSide$);
    const { translate } = useLocalization();
    const t = ([key, fallback]) => translate(key, fallback) ?? fallback;

    const { Section, ToolButton, toolButtonTheme, FOCUS_DISABLED } = vanilla;
    if (typeof Section !== "function" || typeof ToolButton !== "function") return null;

    // Short title, so that the three buttons stay on its line (2026-12-16); none selected: the option's.
    const title = t(L.laneSideTitle);
    const button = (value, tooltip, src) => h(ToolButton, {
        className: toolButtonTheme?.button,
        tooltip: t(tooltip),
        onSelect: () => trigger(GROUP, "setLaneSide", value),
        src,
        selected: side === value,
        multiSelect: false,
        focusKey: FOCUS_DISABLED,
    });
    return h(Section, { title },
        button(SIDE.right, L.laneSideAlignLeft, ICONS.alignLeft),
        button(SIDE.even, L.laneSideAlignCentre, ICONS.alignCentre),
        button(SIDE.left, L.laneSideAlignRight, ICONS.alignRight));
};

// The options panel: add our sections after the game's.
const extendMouseToolOptions = (Original) => (props) => {
    const visible = useValue(visible$);
    const replaceVisible = useValue(replaceVisible$);
    const turnLaneVisible = useValue(turnLaneVisible$);
    const laneSideVisible = useValue(laneSideVisible$);
    const original = Original(props);
    if ((!visible && !replaceVisible) || !original || !React.isValidElement(original)) return original;
    const sections = [];
    if (replaceVisible) sections.push(h(ReplaceSection, { key: "smooth-road-lane-transitions-replace" }));
    if (visible) sections.push(h(TaperSection, { key: "smooth-road-lane-transitions" }));
    if (turnLaneVisible) sections.push(h(TurnLaneSection, { key: "smooth-road-lane-transitions-turn-lane" }));
    if (laneSideVisible) sections.push(h(LaneSideSection, { key: "smooth-road-lane-transitions-lane-side" }));
    return React.cloneElement(original, {},
        ...React.Children.toArray(original.props.children), ...sections);
};

const register = (registry) => {
    resolveVanilla(registry);
    registry.extend("game-ui/game/components/tool-options/mouse-tool-options/mouse-tool-options.tsx",
        "MouseToolOptions", extendMouseToolOptions);
    console.log("[SmoothRoadLaneTransitions] UI module registered");
};

export const hasCSS = false;
export default register;
