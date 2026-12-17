# Replace Any Road Stretch

A code mod for Cities: Skylines II. The road tool's Replace mode can replace any stretch of a road, not only whole segments: a set length from the cursor, or exactly the stretch you drag along. Where the number of lanes changes, the node between the two road types is stretched into a gradual lane taper, so road edges, lane markings and lanes shift smoothly instead of jumping.

**Status: public beta** (game version 1.7). Paradox Mods: [Replace Any Road Stretch](https://mods.paradoxplaza.com/mods/172537/Windows)

日本語の説明は[下](#日本語)にあります。

## AI disclosure

This mod was developed with the help of AI (Claude by Anthropic). The English texts, including this README and the English in-game texts, were written with AI.

## Features

- **Partial replace** in the road tool's Replace mode: a set length from the cursor (10 to 200 m), or the stretch you drag (also across several segments). Nodes are added at the ends, and the game's own replace is applied to the stretch, so costs and upgrades work as usual. The preview shows the result.
- **Lane tapers** on ordinary roads and highways, also in the tool preview and for roads built in the other modes. Default length: 15 m on roads, 100 m on highways, however many lanes are added or dropped (options).
- **Per-junction taper length** from the road tool in Replace mode (10 to 300 m, or none), saved with the city.
- **Taper outside the stretch replaced**: the replaced road keeps its full width and the taper goes into the neighboring road. If that road is too short, room is made on confirming: the next node is removed where the road simply runs on, or moved along the road.
- **Turn lanes**: where a two-way road gains a lane in one direction, the curb side stays straight and the new lane opens on the center side.
- **No U-turns in the middle of roads** (option): at nodes joining just two roads, where two road types meet or in the middle of a road.
- Lengths shown on the road in Replace mode, and the "Placement" (mirror) row for Road Builder roads.

The tapered shapes are not stored in the save; only the per-junction settings are. Turning off "Enabled" in the options restores the original shapes.

## Removing the mod

A city saved with the mod loads without it. Road surfaces return to the base game's shape at once, but lanes and lane markings are stored in the save and keep the tapered course until those roads are rebuilt. To remove the mod cleanly: turn off "Enabled" in the options (the roads are rebuilt in the base game's shape, lanes and markings included), save the city, then remove the mod. Saving a city without the mod drops the per-junction settings.

## Bug reports and requests

Bug reports, requests and questions are welcome in [Issues](https://github.com/nekonekoinu/ReplaceAnyRoadStretch/issues) (English or Japanese).

To report a problem:
1. If the problem is hard to reproduce, first turn on "Detailed log (troubleshooting)" in the options and make it happen again. If the game crashed, just start it again.
2. In the options (Options > Replace Any Road Stretch), click "Report a problem". The mod makes a zip of the logs, shows it in File Explorer and opens the bug report form with the mod and game versions filled in.
3. Describe what happened and how to make it happen, and attach the zip (and screenshots if you have them).

The zip holds this mod's log of the last three game sessions (so after a crash and a restart, the session that crashed is included), the end of the game's logs, this mod's settings, the list of your code mods and your PC's specs (Windows version, processor, memory, graphics card). Your Windows user name, Steam ID, e-mail addresses and computer name are taken out. Nothing is sent automatically: the zip stays in `ModsData/SmoothRoadLaneTransitions/Reports` (in `AppData/LocalLow/Colossal Order/Cities Skylines II`) until you attach it.

To send a request or a question, click "Send a request" in the options, or choose "Request" under [New issue](https://github.com/nekonekoinu/ReplaceAnyRoadStretch/issues/new/choose).

## Building

Requirements: Cities: Skylines II and the .NET SDK (8 or later; the project targets netstandard2.1). The project references the game's own assemblies; it does not use the official modding toolchain or Burst.

```
dotnet build -c Release
```

- The mod's internal name is `SmoothRoadLaneTransitions` (its first working title). It is kept for the DLL, the mod folder, the settings and log files and the data saved in cities.
- If the game is not in the default Steam folder, pass its `Managed` folder:
  `dotnet build -c Release -p:ManagedPath="<game folder>\Cities2_Data\Managed"`
- Output: `%LOCALAPPDATA%\CS2ModsBuild\SmoothRoadLaneTransitions\bin\Release\netstandard2.1\`. `Directory.Build.props` keeps it out of the game's LocalLow folder, which the game scans for mods (a second copy there is reported as another version of the mod).
- Install: copy `SmoothRoadLaneTransitions.dll` and `SmoothRoadLaneTransitions.mjs` to `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods\SmoothRoadLaneTransitions\`.
- The UI module's source is `SmoothRoadLaneTransitions.ui.js` (copied to the output as `.mjs`; the game loads every `.mjs` under its LocalLow folder, the source folder included).

## Source layout

| File | What it does |
|---|---|
| `PartialReplaceSystem.cs`, `PartialReplacePath.cs`, `PartialReplaceMerge.cs` | Partial replace in Replace mode: the preview of the result, then the game's own node placement and replace applied step by step; room made outside the stretch. |
| `RoadTaperSystem.cs` | Runs right after the game's GeometrySystem: finds plain nodes where the lanes change and stretches them into tapers; per-junction settings saved with the city; highways left to a mod with the same function when one is installed. |
| `TaperGeometry.cs` | The taper geometry (cutting the segments back and stretching the node pieces). |
| `UTurnBlockSystem.cs` | Removes the game's U-turn connections at nodes joining just two roads; lane links for turn lanes. |
| `TaperUnwindSystem.cs`, `TaperSettleSystem.cs`, `TerrainRefreshSystem.cs` | Restore the game's shapes before it rebuilds, rebuild once an edit is over, and redraw the terrain detail. |
| `TaperUISystem.cs`, `SmoothRoadLaneTransitions.ui.js` | The rows added to the road tool's options. |
| `ReplaceLengthTooltipSystem.cs`, `TaperMarkSystem.cs`, `OverlayHeight.cs` | Lengths and taper marks shown in Replace mode. |
| `RoadBuilderMirrorSystem.cs` | Mirror placement for Road Builder roads. |
| `Setting.cs` | Options and all texts (English and Japanese). |
| `JunctionProbeSystem.cs` | Diagnostics for the detailed log. |
| `ModLog.cs`, `BugReport.cs` | The mod's log (also kept in ModsData for the last three sessions) and the options' "Report a problem" and "Send a request" buttons. |
| `LaneJoinRepairSystem.cs` | After loading, rebuilds nodes where two segments' lanes no longer meet (left by versions before 1.22.0). |
| `DeadEndProbeSystem.cs` | Diagnostics for the detailed log: the game's "Dead end" warnings. |
| `.github/ISSUE_TEMPLATE/` | The bug report and request forms on GitHub. |
| `Properties/` | Paradox Mods publishing configuration and thumbnail. |

## License

MIT License (see `LICENSE`).

## Credits

The lane taper is inspired by [Smooth Highway Lane Transitions](https://mods.paradoxplaza.com/mods/171273/Windows) by DEKESKUI. This mod is a separate implementation that adds ordinary roads, per-junction lengths and turn lanes.

---

## 日本語

Cities: Skylines II のコード MOD です。道路ツールの置換モードで、道路 1 本まるごとではなく、好きな範囲だけを置き換えられるようにします。範囲は、カーソルから決めた長さか、ドラッグした区間です。車線の数が変わる所では、2 種類の道路の間の接続部分を長く引き伸ばし、車道の端・車線の線・車線が急に折れずに少しずつ寄るようにします（この引き伸ばした部分を「接続区間」と呼びます）。

**公開β版です**（ゲームの版 1.7）。Paradox Mods: [Replace Any Road Stretch](https://mods.paradoxplaza.com/mods/172537/Windows)

### AI の利用について

この MOD は AI（Anthropic の Claude）の支援を受けて作成しました。英語の文章（この README の英語部分と、ゲーム内の英語の表示）は AI で作成しています。

### できること

- 置換モードでの部分置換: カーソルから決めた長さ（10〜200m）か、ドラッグした区間（複数の道路にまたがってもかまいません）だけを置き換えます。両端にノードを追加し、その区間に本体の置換をかけるので、費用やアップグレードは本体と同じように扱われます。プレビューに置き換えた後の形を表示します。
- 一般道と高速道路の接続区間（ツールのプレビューと、置換以外のモードで引いた道路にも反映）。既定の長さは、増える・減る車線の数にかかわらず、一般道 15m、高速道路 100m（オプション）。
- 置換モードの道路ツールで、接続区間ごとの長さ（10〜300m、または、なし）。都市に保存されます。
- 置き換えた区間の外側に接続区間を作る: 置き換える道路は指定した道路の幅で固定し、接続区間は隣の道路に作ります。隣の道路が短いときは、確定時に先のノードを取り除くか、道路に沿ってずらして場所を作ります。
- 右折レーン: 両方向の道路で片方向だけ車線が増えるとき、歩道側の端をまっすぐにそろえ、増えた車線を中央側に作ります（右側通行では左折レーン）。
- 道路の途中での U ターン禁止（オプション）: 道路 2 本だけがつながる所（種類の違う道路どうしの境目や、道路の途中のノード）が対象です。
- 置換モードでの長さの表示と、Road Builder の道路での「配置」（反転）の行。

引き伸ばした形はセーブに保存せず、接続区間ごとの設定だけを保存します。オプションの「有効」をオフにすると元の形に戻ります。

### MOD を外すとき

この MOD を使って保存した都市は、MOD を外しても読み込めます。道路の面はすぐ本体の形に戻りますが、車線と白線はセーブに保存されているため、その道路が作り直されるまで接続区間の形のまま残ります。きれいに外すには、オプションの「有効」をオフにして（車線と白線も含めて、道路が本体の形に作り直されます）、都市をセーブしてから MOD を外してください。MOD なしで都市をセーブすると、接続区間ごとの設定は消えます。

### 不具合の報告と要望

不具合の報告、要望、質問は [Issues](https://github.com/nekonekoinu/ReplaceAnyRoadStretch/issues) で受け付けています（日本語で書いて大丈夫です）。

不具合を報告する手順:
1. 再現しにくい不具合は、先にオプションの「詳しい記録を出す（不具合調査用）」をオンにして、もう一度起こしてください。ゲームが落ちたときは、起動し直すだけで大丈夫です。
2. オプション（オプション > Replace Any Road Stretch）の「不具合を報告する」を押します。記録（ログ）をまとめた zip を作ってエクスプローラーで表示し、MOD とゲームの版を記入した報告ページを開きます。
3. 何が起きたか、どうすると起きるかを書き、zip（あれば画面写真も）を添付します。

zip には、この MOD の直近 3 回の起動の記録（落ちた後に起動し直しても、落ちたときの記録が入ります）、ゲームの記録の終わりの部分、この MOD の設定、コード MOD の一覧、PC の構成（Windows の版、CPU、メモリー、グラフィックカード）が入ります。Windows のユーザー名、Steam ID、メールアドレス、コンピューター名は取り除きます。自動では何も送らず、zip は添付するまで `ModsData/SmoothRoadLaneTransitions/Reports`（`AppData/LocalLow/Colossal Order/Cities Skylines II` の中）に残ります。

要望や質問を送るには、オプションの「要望を送る」を押すか、[New issue](https://github.com/nekonekoinu/ReplaceAnyRoadStretch/issues/new/choose) から「Request / 要望」を選んでください。

### ビルド

Cities: Skylines II と .NET SDK（8 以降。プロジェクトは netstandard2.1）が必要です。ゲーム本体のアセンブリを直接参照し、公式の MOD 開発ツールや Burst は使いません。

```
dotnet build -c Release
```

- MOD の内部の名前は `SmoothRoadLaneTransitions`（作り始めたときの仮の名前）です。DLL、MOD のフォルダー、設定とログのファイル、都市に保存するデータの名前に使っているため、そのままにしています。
- ゲームが Steam の既定のフォルダーにないときは、`-p:ManagedPath="<ゲームのフォルダー>\Cities2_Data\Managed"` を付けます。
- 出力先は `%LOCALAPPDATA%\CS2ModsBuild\SmoothRoadLaneTransitions\bin\Release\netstandard2.1\` です。ゲームは LocalLow フォルダーの中の MOD をすべて読み込むので、`Directory.Build.props` で出力をその外に出しています（中に 2 つ目の DLL があると、別の版の MOD として扱われます）。
- `SmoothRoadLaneTransitions.dll` と `SmoothRoadLaneTransitions.mjs` を `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods\SmoothRoadLaneTransitions\` にコピーします。

### ライセンス

MIT ライセンスです（`LICENSE` を参照）。

### クレジット

接続区間の考え方は、DEKESKUI さんの [Smooth Highway Lane Transitions](https://mods.paradoxplaza.com/mods/171273/Windows) を参考にしました。この MOD はそれとは別に作ったもので、一般道への対応、接続区間ごとの長さ、右折レーンなどを加えています。
