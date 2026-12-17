using System;
using System.IO;
using System.Text;

using Colossal.Logging;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// The mod's log (1.21.0): each line goes to the game's Logs/SmoothRoadLaneTransitions.log and to a copy of our own in
    /// ModsData/SmoothRoadLaneTransitions/Logs. The game clears its Logs folder when it starts, before mods load, so after
    /// a crash the log of the session that crashed is gone from there; the copies keep this session and the two before it
    /// (session.log, session-1.log, session-2.log) for the problem report (BugReport).
    /// </summary>
    public sealed class ModLog
    {
        public const int Sessions = 3;

        private readonly ILog m_Log;
        private readonly object m_Lock = new object();
        private StreamWriter m_Copy;
        private bool m_CopyFailed;
        private bool m_Closed;   // after Close nothing reopens the copy: that would move this session's copy back as if a new session began

        public ModLog(ILog log)
        {
            m_Log = log;
        }

        /// <summary>ModsData/SmoothRoadLaneTransitions (the game's user data folder: AppData/LocalLow/Colossal Order/Cities Skylines II).</summary>
        public static string DataFolder => Path.Combine(UnityEngine.Application.persistentDataPath, "ModsData", nameof(SmoothRoadLaneTransitions));

        public static string SessionFolder => Path.Combine(DataFolder, "Logs");

        /// <summary>The copy of the log of this session (0) or of the sessions before it (1, 2).</summary>
        public static string SessionPath(int age)
        {
            return Path.Combine(SessionFolder, age == 0 ? "session.log" : $"session-{age}.log");
        }

        public void Info(string message)
        {
            m_Log.Info(message);
            Copy("INFO", message);
        }

        public void Warn(string message)
        {
            m_Log.Warn(message);
            Copy("WARN", message);
        }

        /// <summary>Closes the copy (the mod is unloaded).</summary>
        public void Close()
        {
            lock (m_Lock)
            {
                m_Closed = true;
                try
                {
                    m_Copy?.Dispose();
                }
                catch
                {
                }
                m_Copy = null;
            }
        }

        private void Copy(string level, string message)
        {
            lock (m_Lock)
            {
                if (m_CopyFailed || m_Closed)
                {
                    return;
                }
                try
                {
                    if (m_Copy == null)
                    {
                        Open();
                    }
                    // The same layout as the game's log: "[2026-12-17 15:27:37,273] [INFO]  message".
                    m_Copy.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss,fff}] [{level}]  {message}");
                }
                catch (Exception e)
                {
                    m_CopyFailed = true;   // the game's log still has everything; say once why the copy stopped
                    m_Log.Warn($"The copy of this log in ModsData could not be written ({e.GetType().Name}: {e.Message}); the problem report will lack it.");
                }
            }
        }

        /// <summary>Starts this session's copy, after moving the copies of the sessions before it one step back.</summary>
        private void Open()
        {
            Directory.CreateDirectory(SessionFolder);
            for (int age = Sessions - 1; age >= 1; age--)
            {
                string older = SessionPath(age);
                string newer = SessionPath(age - 1);
                if (File.Exists(newer))
                {
                    if (File.Exists(older))
                    {
                        File.Delete(older);
                    }
                    File.Move(newer, older);
                }
            }
            var stream = new FileStream(SessionPath(0), FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            // Flushed on every line, so what was written before a crash is in the file.
            m_Copy = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        }
    }
}
