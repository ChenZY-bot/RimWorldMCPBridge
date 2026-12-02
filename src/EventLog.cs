using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using RimWorld;
using Verse;

namespace RimWorldMCPBridge
{
    /// <summary>
    /// Colony event log: appended by the main thread (inside the pump), so it is safe.
    /// Humans read events.jsonl; the model reads the same rows through the `events` op.
    /// ASCII-only source.
    /// </summary>
    public static class EventLog
    {
        private sealed class Row
        {
            public long Ts;
            public int Tick;
            public string Type;
            public string Text;
        }

        private sealed class PaxState
        {
            public bool Downed;
            public int HealthBucket;
            public int MoodBucket;
        }

        private const int MaxRows = 300;
        private static readonly List<Row> ring = new List<Row>();
        private static readonly Dictionary<string, PaxState> states = new Dictionary<string, PaxState>();
        private static int lastLetterCount = -1;
        private static int lastMessageCount = -1;
        private static int lastHostiles = -1;
        private static int scanTicks;
        private static bool initialized;
        private static readonly HashSet<string> manhunters = new HashSet<string>();

        public static string FilePath
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                          "RimWorldMCPBridge");
                return Path.Combine(dir, "events.jsonl");
            }
        }

        public static void Tick()
        {
            if (++scanTicks % 120 != 0) return;
            try { Scan(); } catch { }
        }

        private static int Bucket(float v)
        {
            if (v < 0.10f) return 0;
            if (v < 0.30f) return 1;
            if (v < 0.50f) return 2;
            if (v < 0.70f) return 3;
            if (v < 0.90f) return 4;
            return 5;
        }

        private static void Scan()
        {
            var map = Verse.Find.CurrentMap;
            if (map == null) return;
            var tm = Verse.Find.TickManager;
            int tick = tm != null ? tm.TicksGame : -1;

            if (!initialized)
            {
                lastLetterCount = Verse.Find.LetterStack != null
                    ? Verse.Find.LetterStack.LettersListForReading.Count : 0;
                lastMessageCount = MessageCount();
                initialized = true;
            }
            else
            {
                if (Verse.Find.LetterStack != null)
                {
                    int now = Verse.Find.LetterStack.LettersListForReading.Count;
                    if (now > lastLetterCount)
                    {
                        var list = Verse.Find.LetterStack.LettersListForReading;
                        int from = Math.Max(0, now - (now - lastLetterCount));
                        for (int i = from; i < now; i++)
                        {
                            if (i >= 0 && i < list.Count)
                                Add(tick, "letter", list[i] != null ? list[i].Label : "");
                        }
                    }
                    lastLetterCount = now;
                }
                int mc = MessageCount();
                if (mc > lastMessageCount)
                {
                    try
                    {
                        var msgs = LiveMessages();
                        if (msgs != null)
                        {
                            int start = Math.Max(0, msgs.Count - (mc - lastMessageCount));
                            for (int i = start; i < msgs.Count; i++)
                            {
                                var m = msgs[i];
                                if (m != null) Add(tick, "message", m.text);
                            }
                        }
                    }
                    catch { }
                    lastMessageCount = mc;
                }
                else if (mc < lastMessageCount)
                {
                    lastMessageCount = mc;   // messages expire by time
                }
            }

            foreach (var p in map.mapPawns.FreeColonistsSpawned)
            {
                if (p == null) continue;
                string id = p.ThingID;
                string name = p.LabelShort;
                int hb = Bucket(p.health != null ? p.health.summaryHealth.SummaryHealthPercent : 1f);
                int mb = Bucket(p.needs != null && p.needs.mood != null ? p.needs.mood.CurLevelPercentage : 1f);
                PaxState st;
                if (!states.TryGetValue(id, out st))
                {
                    states[id] = new PaxState { Downed = p.Downed, HealthBucket = hb, MoodBucket = mb };
                    continue;
                }
                if (p.Downed && !st.Downed) Add(tick, "downed", name + " is downed");
                if (!p.Downed && st.Downed) Add(tick, "recovered", name + " got up");
                if (hb < st.HealthBucket) Add(tick, "health", name + " health dropped to bucket " + hb);
                if (mb < st.MoodBucket && mb <= 1) Add(tick, "mood", name + " mood critical (bucket " + mb + ")");
                st.Downed = p.Downed;
                st.HealthBucket = hb;
                st.MoodBucket = mb;
            }

            int hostiles = 0;
            try
            {
                foreach (var p in map.mapPawns.AllPawns)
                {
                    if (p == null || p.Dead || !p.Spawned) continue;
                    if (p.RaceProps != null && p.RaceProps.Animal)
                    {
                        bool mh = false;
                        try
                        {
                            mh = p.InMentalState && p.MentalStateDef != null
                                 && p.MentalStateDef.defName.ToLower().Contains("manhunt");
                        }
                        catch { }
                        string aid = p.ThingID;
                        if (mh && !manhunters.Contains(aid))
                        {
                            manhunters.Add(aid);
                            Add(tick, "manhunter", p.LabelShort + " is manhunting");
                        }
                        else if (!mh) manhunters.Remove(aid);
                    }
                    if (p.HostileTo(RimWorld.Faction.OfPlayer)) hostiles++;
                }
            }
            catch { }
            if (lastHostiles >= 0 && hostiles > lastHostiles)
                Add(tick, "threat", "hostiles increased to " + hostiles);
            lastHostiles = hostiles;
        }

        private static int MessageCount()
        {
            var list = LiveMessages();
            return list != null ? list.Count : 0;
        }

        private static FieldInfo msgField;
        private static List<Message> LiveMessages()
        {
            try
            {
                if (msgField == null)
                    msgField = typeof(Messages).GetField("liveMessages",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                return msgField != null ? msgField.GetValue(null) as List<Message> : null;
            }
            catch { return null; }
        }

        public static void Add(int tick, string type, string text)
        {
            var row = new Row { Ts = NowMs(), Tick = tick, Type = type, Text = text };
            ring.Add(row);
            if (ring.Count > MaxRows) ring.RemoveAt(0);
            try
            {
                string dir = Path.GetDirectoryName(FilePath);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(FilePath,
                    "{\"ts\":" + row.Ts + ",\"tick\":" + row.Tick + ",\"type\":\"" + Esc(row.Type)
                    + "\",\"text\":\"" + Esc(row.Text) + "\"}\n");
            }
            catch { }
        }

        private static string Esc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') continue;
                else if (c < 0x20) sb.Append(' ');
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private static long NowMs()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalMilliseconds;
        }

        /// <summary>Last N rows as a JSON array body (no id wrapper).</summary>
        public static string Json(int limit)
        {
            return Json(limit, int.MinValue);
        }

        public static string Json(int limit, int sinceTick)
        {
            if (limit <= 0) limit = 50;
            if (limit > MaxRows) limit = MaxRows;
            var picked = new List<Row>();
            for (int i = ring.Count - 1; i >= 0 && picked.Count < limit; i--)
            {
                if (ring[i].Tick < sinceTick) break;
                picked.Add(ring[i]);
            }
            picked.Reverse();
            var sb = new StringBuilder(2048);
            sb.Append('[');
            bool first = true;
            foreach (var r in picked)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"ts\":").Append(r.Ts)
                  .Append(",\"tick\":").Append(r.Tick)
                  .Append(",\"type\":\"").Append(Esc(r.Type))
                  .Append("\",\"text\":\"").Append(Esc(r.Text)).Append("\"}");
            }
            sb.Append(']');
            return sb.ToString();
        }
    }
}
