using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

using Colossal.IO.AssetDatabase;

using Game.Modding;
using Game.SceneFlow;
using Game.UI;
using Game.UI.Localization;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// The options' "Report a problem" and "Send a request" buttons (1.21.0), after World Engine's "Report a problem":
    /// a zip of the logs is made on the player's PC and shown in File Explorer, and the GitHub form opens in the browser
    /// with the versions filled in. Nothing is sent by the mod; the player checks the zip and attaches it.
    /// </summary>
    public static class BugReport
    {
        public const string Repository = "https://github.com/nekonekoinu/ReplaceAnyRoadStretch";
        public const string IssuesUrl = Repository + "/issues";

        /// <summary>The game's logs can be long: only their end goes into the zip.</summary>
        private const int TailBytes = 4 * 1024 * 1024;

        /// <summary>Older zips in the Reports folder are removed.</summary>
        private const int KeepReports = 10;

        public static string ReportFolder => Path.Combine(ModLog.DataFolder, "Reports");

        /// <summary>"Report a problem": the zip, File Explorer, the bug report form, and a message saying what happened.</summary>
        public static void ReportProblem()
        {
            string zipPath;
            try
            {
                zipPath = MakeZip();
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"Problem report: the zip could not be made ({e.GetType().Name}: {e.Message}).");
                OpenForm("bug_report.yml");
                ShowMessage(Ja()
                    ? $"報告用の zip を作れませんでした（{e.Message}）。\n\nブラウザーで GitHub の報告ページを開きました。代わりに、Logs フォルダーの SmoothRoadLaneTransitions.log を添付してください（AppData/LocalLow/Colossal Order/Cities Skylines II の中）。"
                    : $"The zip for the report could not be made ({e.Message}).\n\nThe report form opened in your browser. Please attach Logs/SmoothRoadLaneTransitions.log instead (in AppData/LocalLow/Colossal Order/Cities Skylines II).");
                return;
            }
            Mod.Log.Info($"Problem report: {Path.GetFileName(zipPath)} made in ModsData/SmoothRoadLaneTransitions/Reports; opening the report form.");
            ShowInExplorer(zipPath);
            OpenForm("bug_report.yml");
            string shown = "ModsData/SmoothRoadLaneTransitions/Reports/" + Path.GetFileName(zipPath);
            ShowMessage(Ja()
                ? $"報告用の zip を保存しました。\n{shown}\n（AppData/LocalLow/Colossal Order/Cities Skylines II の中。エクスプローラーで表示しています）\n\nブラウザーで GitHub の報告ページを開きました。何が起きたかを書き、この zip を添付してください。自動では何も送っていません。"
                : $"The zip for the report was saved:\n{shown}\n(in AppData/LocalLow/Colossal Order/Cities Skylines II; File Explorer shows it)\n\nThe report form opened in your browser. Describe what happened and attach the zip. Nothing has been sent.");
        }

        /// <summary>"Send a request": the request form.</summary>
        public static void SendRequest()
        {
            Mod.Log.Info("Request: opening the request form.");
            OpenForm("feature_request.yml");
        }

        /// <summary>The GitHub issue form, with the versions filled in (issue forms take a field's id as a query parameter).</summary>
        private static void OpenForm(string template)
        {
            string url = $"{IssuesUrl}/new?template={template}"
                + "&mod-version=" + Uri.EscapeDataString(ModVersionText())
                + "&game-version=" + Uri.EscapeDataString(GameVersionText());
            try
            {
                UnityEngine.Application.OpenURL(url);
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"The form could not be opened in the browser ({e.Message}): {url}");
            }
        }

        private static string MakeZip()
        {
            Directory.CreateDirectory(ReportFolder);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string zipPath = Path.Combine(ReportFolder, $"ReplaceAnyRoadStretch-report-{stamp}.zip");
            var notes = new List<string>();
            var cleaner = new Cleaner();
            string root = UnityEngine.Application.persistentDataPath;

            using (var file = new FileStream(zipPath, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
            {
                for (int age = 0; age < ModLog.Sessions; age++)
                {
                    string name = age == 0 ? "mod-log-this-session.log" : age == 1 ? "mod-log-previous-session.log" : "mod-log-session-before.log";
                    AddLog(zip, cleaner, ModLog.SessionPath(age), name, whole: true, notes);
                }
                AddLog(zip, cleaner, Path.Combine(root, "Logs", "Modding.log"), "game-Modding.log", whole: false, notes);
                AddLog(zip, cleaner, Path.Combine(root, "Player.log"), "game-Player.log", whole: false, notes);
                AddLog(zip, cleaner, Path.Combine(root, "Player-prev.log"), "game-Player-prev.log", whole: false, notes);
                AddText(zip, "report.txt", cleaner.Clean(Summary(notes)));
            }
            RemoveOldReports();
            return zipPath;
        }

        /// <summary>The versions, the PC, the settings and the code mods, and what each file of the zip is.</summary>
        private static string Summary(List<string> notes)
        {
            var text = new StringBuilder();
            text.AppendLine("Replace Any Road Stretch: problem report");
            text.AppendLine($"Made: {DateTime.Now:yyyy-MM-dd HH:mm:ss} (local time)");
            text.AppendLine($"Mod version: {ModVersionText()}");
            text.AppendLine($"Game version: {GameVersionText()}");
            Try(text, () => $"System: {UnityEngine.SystemInfo.operatingSystem}; {UnityEngine.SystemInfo.processorType}; {UnityEngine.SystemInfo.systemMemorySize} MB; {UnityEngine.SystemInfo.graphicsDeviceName}");
            Try(text, () => $"Language: {GameManager.instance?.localizationManager?.activeLocaleId}");
            Try(text, () => $"Junctions tapered: {RoadTaperSystem.AppliedCount}, with their own length: {(RoadTaperSystem.Instance != null ? RoadTaperSystem.Instance.OverrideCount : 0)}");
            text.AppendLine();
            text.AppendLine("Settings:");
            Try(text, SettingsText);
            text.AppendLine();
            text.AppendLine("Code mods (libraries shipped with them left out):");
            Try(text, ModsText);
            text.AppendLine();
            text.AppendLine("Files:");
            foreach (string note in notes)
            {
                text.AppendLine("  " + note);
            }
            text.AppendLine();
            text.AppendLine("Your Windows user name, Steam ID, e-mail addresses and computer name were replaced with <user>, <steam-id>, <e-mail> and <computer> in every file.");
            return text.ToString();
        }

        private static string SettingsText()
        {
            var text = new StringBuilder();
            Setting setting = Mod.Setting;
            if (setting == null)
            {
                return "  (not loaded)";
            }
            foreach (PropertyInfo property in typeof(Setting).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                // Settings only: a public getter and a setter (AppliedSummary is a read-out, the buttons have no getter).
                if (property.GetMethod == null || !property.GetMethod.IsPublic || property.SetMethod == null)
                {
                    continue;
                }
                Type type = property.PropertyType;
                if (type != typeof(bool) && type != typeof(int) && type != typeof(float) && type != typeof(string) && !type.IsEnum)
                {
                    continue;
                }
                object value;
                try
                {
                    value = property.GetValue(setting);
                }
                catch (Exception e)
                {
                    value = "(" + e.GetType().Name + ")";
                }
                text.AppendLine($"  {property.Name} = {value}");
            }
            return text.ToString().TrimEnd();
        }

        private static string ModsText()
        {
            var text = new StringBuilder();
            ModManager mods = GameManager.instance?.modManager;
            if (mods == null)
            {
                return "  (no list)";
            }
            foreach (ModManager.ModInfo info in mods)
            {
                string line;
                try
                {
                    ExecutableAsset asset = info.asset;
                    if (!asset.isMod)
                    {
                        continue;   // libraries shipped with mods (0Harmony and the like)
                    }
                    string where = asset.isLocal ? "local" : "Paradox Mods";
                    string title = null;
                    string id = null;
                    try
                    {
                        var meta = asset.GetMeta();
                        title = meta.displayName;
                        id = meta.platformID;
                    }
                    catch
                    {
                    }
                    line = $"  {asset.name} {asset.version}"
                        + (string.IsNullOrEmpty(title) || title == asset.name ? "" : $" \"{title}\"")
                        + (string.IsNullOrEmpty(id) ? $" ({where})" : $" ({where} {id})")
                        + $" {info.state}";
                }
                catch (Exception e)
                {
                    line = "  (" + e.GetType().Name + ")";
                }
                text.AppendLine(line);
            }
            return text.ToString().TrimEnd();
        }

        private static void Try(StringBuilder text, Func<string> line)
        {
            try
            {
                text.AppendLine(line());
            }
            catch (Exception e)
            {
                text.AppendLine("  (" + e.GetType().Name + ": " + e.Message + ")");
            }
        }

        public static string ModVersionText()
        {
            string where = "";
            try
            {
                if (Mod.Instance != null && GameManager.instance?.modManager != null
                    && GameManager.instance.modManager.TryGetExecutableAsset(Mod.Instance, out ExecutableAsset asset))
                {
                    where = asset.isLocal ? " (local build)" : " (Paradox Mods)";
                }
            }
            catch
            {
            }
            return Mod.Version + where;
        }

        public static string GameVersionText()
        {
            try
            {
                return Game.Version.current.shortVersion;
            }
            catch
            {
                return UnityEngine.Application.version;
            }
        }

        /// <summary>A log into the zip: whole (our copies) or its last TailBytes (the game's), cleaned of personal details.</summary>
        private static void AddLog(ZipArchive zip, Cleaner cleaner, string path, string name, bool whole, List<string> notes)
        {
            if (!File.Exists(path))
            {
                notes.Add($"{name}: (no file)");
                return;
            }
            var info = new FileInfo(path);
            string text = Read(path, whole ? long.MaxValue : TailBytes, out bool cut);
            AddText(zip, name, cleaner.Clean(text));
            notes.Add($"{name}: written {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}, {info.Length / 1024} KB" + (cut ? $" (only the last {TailBytes / (1024 * 1024)} MB)" : ""));
        }

        /// <summary>Reads a file the game may still be writing; with a limit, only its end (from the start of a line).</summary>
        private static string Read(string path, long limit, out bool cut)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                cut = stream.Length > limit;
                if (cut)
                {
                    stream.Seek(-limit, SeekOrigin.End);
                }
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    string text = reader.ReadToEnd();
                    if (cut)
                    {
                        int line = text.IndexOf('\n');
                        text = line >= 0 ? text.Substring(line + 1) : text;
                    }
                    return text;
                }
            }
        }

        private static void AddText(ZipArchive zip, string name, string text)
        {
            ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using (var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
            {
                writer.Write(text);
            }
        }

        private static void RemoveOldReports()
        {
            try
            {
                var zips = new List<FileInfo>(new DirectoryInfo(ReportFolder).GetFiles("ReplaceAnyRoadStretch-report-*.zip"));
                zips.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                for (int i = KeepReports; i < zips.Count; i++)
                {
                    zips[i].Delete();
                }
            }
            catch
            {
            }
        }

        private static void ShowInExplorer(string path)
        {
            try
            {
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path.Replace('/', '\\') + "\"");
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"File Explorer could not be opened ({e.Message}).");
                try
                {
                    UnityEngine.Application.OpenURL("file:///" + ReportFolder.Replace('\\', '/'));
                }
                catch
                {
                }
            }
        }

        private static void ShowMessage(string message)
        {
            try
            {
                var dialog = new MessageDialog(LocalizedString.Value("Replace Any Road Stretch"), LocalizedString.Value(message), LocalizedString.Id("Common.OK"));
                GameManager.instance.userInterface.appBindings.ShowMessageDialog(dialog, _ => { });
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"The message could not be shown ({e.Message}).");
            }
        }

        private static bool Ja()
        {
            string locale = GameManager.instance?.localizationManager?.activeLocaleId;
            return locale != null && locale.StartsWith("ja");
        }

        /// <summary>Takes the Windows user name, Steam ID, e-mail addresses and computer name out of a text.</summary>
        private sealed class Cleaner
        {
            private static readonly Regex s_SteamId = new Regex(@"7656119\d{10}", RegexOptions.Compiled);
            private static readonly Regex s_Email = new Regex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}", RegexOptions.Compiled);

            private readonly List<KeyValuePair<Regex, string>> m_Rules = new List<KeyValuePair<Regex, string>>();

            public Cleaner()
            {
                string user = Environment.UserName;
                if (!string.IsNullOrEmpty(user))
                {
                    // The user name as a folder: C:\Users\name\..., C:/Users/name/..., and its URL-escaped form in asset paths.
                    foreach (string form in new[] { user, Uri.EscapeDataString(user) })
                    {
                        m_Rules.Add(new KeyValuePair<Regex, string>(
                            new Regex(@"(?<=[\\/])" + Regex.Escape(form) + @"(?=[\\/]|$)", RegexOptions.IgnoreCase | RegexOptions.Multiline), "<user>"));
                    }
                    // ...and anywhere else as a whole word, when it is long enough not to be an ordinary word.
                    if (user.Length >= 5)
                    {
                        m_Rules.Add(new KeyValuePair<Regex, string>(new Regex(@"\b" + Regex.Escape(user) + @"\b", RegexOptions.IgnoreCase), "<user>"));
                    }
                }
                string computer = Environment.MachineName;
                if (!string.IsNullOrEmpty(computer) && computer.Length >= 3)
                {
                    m_Rules.Add(new KeyValuePair<Regex, string>(new Regex(@"\b" + Regex.Escape(computer) + @"\b", RegexOptions.IgnoreCase), "<computer>"));
                }
            }

            public string Clean(string text)
            {
                if (string.IsNullOrEmpty(text))
                {
                    return text;
                }
                foreach (KeyValuePair<Regex, string> rule in m_Rules)
                {
                    text = rule.Key.Replace(text, rule.Value);
                }
                text = s_SteamId.Replace(text, "<steam-id>");
                return s_Email.Replace(text, "<e-mail>");
            }
        }
    }
}
