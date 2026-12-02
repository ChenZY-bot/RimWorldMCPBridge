using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Verse;
using Verse.AI;
using RimWorld;

namespace RimWorldMCPBridge
{
    /// <summary>File-based logging that does not depend on the main thread.</summary>
    public static class BridgeFileLog
    {
        private static readonly object gate = new object();
        private static readonly string dir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RimWorldMCPBridge");
        private static readonly string path = Path.Combine(dir, "bridge.log");

        public static string LogPath { get { return path; } }

        public static void Write(string msg)
        {
            try
            {
                lock (gate)
                {
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + "\n");
                }
            }
            catch { }
        }
    }

    /// <summary>Append-only audit log for write operations.</summary>
    public static class AuditLog
    {
        private static readonly object gate = new object();
        private static readonly string dir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RimWorldMCPBridge");
        private static readonly string path = Path.Combine(dir, "audit.jsonl");

        public static string LogPath { get { return path; } }

        public static void Write(string line)
        {
            try
            {
                lock (gate)
                {
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(path, line + "\n");
                }
            }
            catch { }
        }
    }

    /// <summary>Minimal JSON output (no System.Text.Json in Mono BCL).</summary>
    public static class Json
    {
        public static string Esc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        public static string Num(float f)
        {
            if (float.IsNaN(f) || float.IsInfinity(f)) return "null";
            return f.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        }

        public static string Str(string s) { return "\"" + Esc(s) + "\""; }
    }

    public sealed class BridgeRequest
    {
        public int Id;
        public string Op;
        public readonly Dictionary<string, string> Parameters = new Dictionary<string, string>();
        public BridgeConnection Conn;
    }

    public sealed class BridgeConnection
    {
        private readonly TcpClient client;
        private readonly BlockingCollection<string> outbox = new BlockingCollection<string>(256);
        private volatile bool closed;

        public BridgeConnection(TcpClient c) { client = c; }

        public void Start()
        {
            new Thread(ReadLoop) { IsBackground = true, Name = "rwmcp-read" }.Start();
            new Thread(WriteLoop) { IsBackground = true, Name = "rwmcp-write" }.Start();
        }

        public void Send(string line)
        {
            if (closed) return;
            try { if (!outbox.TryAdd(line)) Close(); } catch (InvalidOperationException) { /* Already closed. */ }
        }

        public void Close()
        {
            closed = true;
            try { outbox.CompleteAdding(); } catch { }
            try { client.Close(); } catch { }
        }

        private void ReadLoop()
        {
            BridgeFileLog.Write("conn read loop start");
            try
            {
                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    string line;
                    while (!closed && (line = reader.ReadLine()) != null)
                    {
                        line = line.Trim();
                        if (line.Length == 0) continue;
                        var req = Parse(line);
                        if (req == null) { Send(Err(null, "BadRequest", "malformed json")); continue; }
                        req.Conn = this;
                        BridgeHub.Enqueue(req);
                    }
                }
            }
            catch (Exception e) { BridgeFileLog.Write("read loop error: " + e.Message); }
            finally { Close(); BridgeFileLog.Write("conn closed"); }
        }

        private void WriteLoop()
        {
            try
            {
                using (var stream = client.GetStream())
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
                {
                    foreach (var line in outbox.GetConsumingEnumerable())
                        writer.WriteLine(line);
                }
            }
            catch (Exception e) { BridgeFileLog.Write("write loop error: " + e.Message); }
        }

        private static BridgeRequest Parse(string line)
        {
            try
            {
                var req = new BridgeRequest();
                using (var reader = System.Runtime.Serialization.Json.JsonReaderWriterFactory.CreateJsonReader(
                    Encoding.UTF8.GetBytes(line), new System.Xml.XmlDictionaryReaderQuotas()))
                {
                    var doc = new System.Xml.XmlDocument();
                    doc.Load(reader);
                    var root = doc.DocumentElement;
                    var id = root["id"];
                    var op = root["op"];
                    if (root.GetAttribute("type") != "object" || id == null || id.GetAttribute("type") != "number"
                        || !int.TryParse(id.InnerText, out req.Id) || op == null || op.GetAttribute("type") != "string") return null;
                    req.Op = op.InnerText;
                    var args = root["params"];
                    if (args != null)
                    {
                        if (args.GetAttribute("type") != "object") return null;
                        foreach (System.Xml.XmlElement arg in args.ChildNodes)
                        {
                            string type = arg.GetAttribute("type");
                            if (type == "string" || type == "boolean" || type == "number")
                                req.Parameters.Add(arg.LocalName, arg.InnerText);
                        }
                    }
                }
                return req;
            }
            catch { return null; }
        }

        public static string Err(int? id, string code, string message)
        {
            var sb = new StringBuilder(160);
            sb.Append("{\"id\":").Append(id.HasValue ? id.Value.ToString() : "null");
            sb.Append(",\"ok\":false,\"code\":").Append(Json.Str(code));
            sb.Append(",\"message\":").Append(Json.Str(message)).Append('}');
            return sb.ToString();
        }
    }

    public static class BridgeHub
    {
        private static readonly ConcurrentQueue<BridgeRequest> pending = new ConcurrentQueue<BridgeRequest>();
        private static readonly ConcurrentQueue<string> logs = new ConcurrentQueue<string>();
        private static long lastPumpTicks = Environment.TickCount;
        private static int pumpCount;
        private static bool halted;

        private static readonly object idemGate = new object();
        private static readonly List<string> idemOrder = new List<string>();
        private static readonly Dictionary<string, string> idemCache = new Dictionary<string, string>();

        public static void Enqueue(BridgeRequest r)
        {
            if (Environment.TickCount - Interlocked.Read(ref lastPumpTicks) > 3000)
            {
                BridgeFileLog.Write("reject(stale) op=" + r.Op);
                if (r.Conn != null)
                    r.Conn.Send(BridgeConnection.Err(r.Id, "GameNotReady", "game not in Playing state or main thread stalled"));
                return;
            }
            pending.Enqueue(r);
        }

        public static void LogFromThread(string msg)
        {
            BridgeFileLog.Write(msg);
            if (logs.Count < 200) logs.Enqueue(msg);
        }

        public static void Pump(int budget)
        {
            Interlocked.Exchange(ref lastPumpTicks, Environment.TickCount);
            if (++pumpCount % 120 == 0)
                BridgeFileLog.Write("pump alive count=" + pumpCount + " state=" + Current.ProgramState
                                    + " tick=" + (Find.TickManager != null ? Find.TickManager.TicksGame : -1));

            string logLine;
            int drained = 0;
            while (drained++ < 16 && logs.TryDequeue(out logLine)) Log.Message(logLine);

            for (int i = 0; i < budget; i++)
            {
                BridgeRequest req;
                if (!pending.TryDequeue(out req)) break;
                string response;
                try { response = Handle(req); }
                catch (Exception e) { response = BridgeConnection.Err(req.Id, "InternalError", e.Message); }
                if (req.Conn != null) req.Conn.Send(response);
            }

            // Colony event log runs on the same main-thread pump.
            EventLog.Tick();
        }

        private static string Handle(BridgeRequest req)
        {
            string idem = Param(req.Parameters, "idem");
            bool isWrite = req.Op == "setspeed" || req.Op == "halt" || req.Op == "resume"
                           || req.Op == "draft" || req.Op == "move" || req.Op == "focus"
                           || req.Op == "hunt" || req.Op == "growzone" || req.Op == "blueprint"
                           || req.Op == "workpriority" || req.Op == "designate" || req.Op == "invoke"
                           || req.Op == "undesignate" || req.Op == "stockpile"
                           || req.Op == "addbill" || req.Op == "delbill" || req.Op == "forbid"
                           || req.Op == "equip" || req.Op == "setresearch" || req.Op == "stopresearch"
                           || req.Op == "workmode"
                           || req.Op == "timetableset" || req.Op == "tend" || req.Op == "savegame"
                           || req.Op == "delzone" || req.Op == "cancelblueprint"
                           || req.Op == "loadgame" || req.Op == "delsave";

            if (isWrite)
            {
                if (!string.IsNullOrEmpty(idem))
                {
                    string cached = IdemGet(idem);
                    if (cached != null) return ReId(cached, req.Id);
                }
                if (halted && req.Op != "resume")
                    return BridgeConnection.Err(req.Id, "Halted", "writes disabled by halt; call resume first");
            }

            string response;
            switch (req.Op)
            {
                case "health":
                    response = "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"bridge\":\"up\",\"game\":\"RimWorld\",\"programState\":" + Json.Str(Current.ProgramState.ToString()) + ",\"hasMap\":" + (Find.CurrentMap != null ? "true" : "false") + ",\"halted\":" + (halted ? "true" : "false") + ",\"tick\":" + (Find.TickManager != null ? Find.TickManager.TicksGame : -1) + "}}";
                    break;
                case "snapshot":
                    {
                        string snap = Snapshot.Build();
                        response = snap == null
                            ? BridgeConnection.Err(req.Id, "GameNotLoaded", "no active map")
                            : "{\"id\":" + req.Id + ",\"ok\":true,\"data\":" + snap + "}";
                        break;
                    }
                case "setspeed": response = HandleSetSpeed(req); break;
                case "halt":
                    halted = true; TrySpeed(TimeSpeed.Normal);
                    response = "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"halted\":true,\"speed\":\"Normal\"}}";
                    break;
                case "resume":
                    halted = false;
                    response = "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"halted\":false}}";
                    break;
                case "mapcells": response = HandleMapCells(req); break;
                case "animals": response = HandleAnimals(req); break;
                case "draft": response = HandleDraft(req); break;
                case "move": response = HandleMove(req); break;
                case "focus": response = HandleFocus(req); break;
                case "hunt": response = HandleHunt(req); break;
                case "growzone": response = HandleGrowZone(req); break;
                case "blueprint": response = HandleBlueprint(req); break;
                case "workpriority": response = HandleWorkPriority(req); break;
                case "designations": response = HandleDesignationDefs(req); break;
                case "designate": response = HandleDesignate(req); break;
                case "undesignate": response = HandleUndesignate(req); break;
                case "designated": response = HandleDesignated(req); break;
                case "gizmos": response = HandleGizmos(req); break;
                case "invoke": response = HandleInvoke(req); break;
                case "defs": response = HandleDefs(req); break;
                case "zones": response = HandleZones(req); break;
                case "stockpile": response = HandleStockpile(req); break;
                case "buildings": response = HandleBuildings(req); break;
                case "bills": response = HandleBills(req); break;
                case "addbill": response = HandleAddBill(req); break;
                case "delbill": response = HandleDelBill(req); break;
                case "forbid": response = HandleForbid(req); break;
                case "letters": response = HandleLetters(req); break;
                case "items": response = HandleItems(req); break;
                case "things": response = HandleThings(req); break;
                case "cellinfo": response = HandleCellInfo(req); break;
                case "pawndetail": response = HandlePawnDetail(req); break;
                case "threats": response = HandleThreats(req); break;
                case "equip": response = HandleEquip(req); break;
                case "inventory": response = HandleInventory(req); break;
                case "brief": response = HandleBrief(req); break;
                case "events": response = HandleEvents(req); break;
                case "research": response = HandleResearch(req); break;
                case "setresearch": response = HandleSetResearch(req); break;
                case "stopresearch": response = HandleStopResearch(req); break;
                case "workmode": response = HandleWorkMode(req); break;
                case "worksettings": response = HandleWorkSettings(req); break;
                case "power": response = HandlePower(req); break;
                case "jobs": response = HandleJobs(req); break;
                case "timetableget": response = HandleTimetableGet(req); break;
                case "timetableset": response = HandleTimetableSet(req); break;
                case "tend": response = HandleTend(req); break;
                case "prisoners": response = HandlePrisoners(req); break;
                case "savegame": response = HandleSaveGame(req); break;
                case "loadgame": response = HandleLoadGame(req); break;
                case "delsave": response = HandleDelSave(req); break;
                case "listsaves": response = HandleListSaves(req); break;
                case "delzone": response = HandleDelZone(req); break;
                case "cancelblueprint": response = HandleCancelBlueprint(req); break;
                default: return BridgeConnection.Err(req.Id, "UnknownOp", "unknown op: " + req.Op);
            }

            if (isWrite)
            {
                if (!string.IsNullOrEmpty(idem)) IdemPut(idem, response);
                AuditLog.Write("{\"ts\":" + NowMs() + ",\"op\":" + Json.Str(req.Op) + ",\"idem\":" + Json.Str(idem ?? "")
                               + ",\"ok\":" + (response.IndexOf("\"ok\":true", StringComparison.Ordinal) >= 0 ? "true" : "false")
                               + ",\"tick\":" + (Find.TickManager != null ? Find.TickManager.TicksGame : -1)
                               + ",\"halted\":" + (halted ? "true" : "false") + "}");
            }
            return response;
        }

        private static string HandleSetSpeed(BridgeRequest req)
        {
            string raw = Param(req.Parameters, "speed");
            TimeSpeed speed;
            if (string.IsNullOrEmpty(raw) || !Enum.TryParse(raw, true, out speed) || !Enum.IsDefined(typeof(TimeSpeed), speed))
                return BridgeConnection.Err(req.Id, "BadParam", "speed must be Paused/Normal/Fast/Superfast/Ultrafast");
            if (!TrySpeed(speed)) return BridgeConnection.Err(req.Id, "GameNotReady", "no controllable game");
            return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"speed\":" + Json.Str(speed.ToString())
                   + ",\"paused\":" + (Find.TickManager != null && Find.TickManager.Paused ? "true" : "false")
                   + ",\"appliedAtTick\":" + (Find.TickManager != null ? Find.TickManager.TicksGame : -1) + "}}";
        }

        private static bool TrySpeed(TimeSpeed speed)
        {
            try
            {
                if (Find.TickManager == null) return false;
                Find.TickManager.CurTimeSpeed = speed;
                return true;
            }
            catch (Exception e) { BridgeFileLog.Write("set speed failed: " + e.Message); return false; }
        }

        private static string HandleMapCells(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            IntVec3 a = new IntVec3(IntParam(req.Parameters, "x1"), 0, IntParam(req.Parameters, "z1"));
            IntVec3 b = new IntVec3(IntParam(req.Parameters, "x2"), 0, IntParam(req.Parameters, "z2"));
            if (!a.InBounds(map) || !b.InBounds(map)) return BridgeConnection.Err(req.Id, "OutOfBounds", "cell outside map");
            bool los = false;
            try { los = GenSight.LineOfSight(a, b, map); } catch { }
            return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"distance\":" + Json.Num(Dist(a, b))
                   + ",\"lineOfSight\":" + (los ? "true" : "false") + ",\"from\":{\"x\":" + a.x + ",\"z\":" + a.z
                   + "},\"to\":{\"x\":" + b.x + ",\"z\":" + b.z + "}}}";
        }

        private static string HandleAnimals(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            int limit = IntParam(req.Parameters, "limit");
            if (limit <= 0) limit = 200;
            if (limit > 400) limit = 400;
            int offset = IntParam(req.Parameters, "offset");
            var sb = new StringBuilder(2048);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"animals\":[");
            int n = 0, seen = 0;
            foreach (Pawn p in map.mapPawns.AllPawns)
            {
                if (p == null || p.Dead || !p.Spawned || p.RaceProps == null || !p.RaceProps.Animal) continue;
                if (seen++ < offset) continue;
                if (n >= limit) break;
                if (n++ > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(Json.Str(p.ThingID))
                  .Append(",\"def\":").Append(Json.Str(p.def != null ? p.def.defName : ""))
                  .Append(",\"name\":").Append(Json.Str(p.LabelShort))
                  .Append(",\"pet\":").Append(p.Faction != null && p.Faction == Faction.OfPlayer ? "true" : "false")
                  .Append(",\"x\":").Append(p.Position.x).Append(",\"z\":").Append(p.Position.z)
                  .Append(",\"downed\":").Append(p.Downed ? "true" : "false").Append('}');
            }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static string HandleDraft(BridgeRequest req)
        {
            Pawn p = FindPawn(Param(req.Parameters, "id"));
            if (p == null) return BridgeConnection.Err(req.Id, "UnknownPawn", "pawn not found");
            string want = Param(req.Parameters, "drafted");
            bool drafted = want == null || want == "true" || want == "1";
            try
            {
                if (p.drafter == null) return BridgeConnection.Err(req.Id, "Rejected", "not draftable");
                p.drafter.Drafted = drafted;
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"id\":" + Json.Str(p.ThingID)
                       + ",\"drafted\":" + (p.drafter.Drafted ? "true" : "false") + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleMove(BridgeRequest req)
        {
            Pawn p = FindPawn(Param(req.Parameters, "id"));
            if (p == null) return BridgeConnection.Err(req.Id, "UnknownPawn", "pawn not found");
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            IntVec3 cell = new IntVec3(IntParam(req.Parameters, "x"), 0, IntParam(req.Parameters, "z"));
            if (!cell.InBounds(map)) return BridgeConnection.Err(req.Id, "OutOfBounds", "cell outside map");
            try
            {
                if (p.drafter != null) p.drafter.Drafted = true;
                var job = JobMaker.MakeJob(JobDefOf.Goto, new LocalTargetInfo(cell));
                bool ok = p.jobs != null && p.jobs.TryTakeOrderedJob(job, JobTag.Misc, false);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"id\":" + Json.Str(p.ThingID)
                       + ",\"accepted\":" + (ok ? "true" : "false") + ",\"x\":" + cell.x + ",\"z\":" + cell.z + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleFocus(BridgeRequest req)
        {
            Pawn p = FindPawn(Param(req.Parameters, "id"));
            if (p == null) return BridgeConnection.Err(req.Id, "UnknownPawn", "pawn not found");
            Thing target = FindThing(Param(req.Parameters, "target"));
            if (target == null) return BridgeConnection.Err(req.Id, "UnknownTarget", "target not found");
            try
            {
                if (p.drafter != null) p.drafter.Drafted = true;
                bool ok = p.TryStartAttack(new LocalTargetInfo(target));
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"id\":" + Json.Str(p.ThingID)
                       + ",\"target\":" + Json.Str(target.ThingID) + ",\"accepted\":" + (ok ? "true" : "false") + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleHunt(BridgeRequest req)
        {
            Pawn p = FindPawn(Param(req.Parameters, "id"));
            if (p == null) return BridgeConnection.Err(req.Id, "UnknownPawn", "pawn not found");
            Thing prey = FindThing(Param(req.Parameters, "target"));
            if (prey == null || !(prey is Pawn)) return BridgeConnection.Err(req.Id, "UnknownTarget", "animal not found");
            try
            {
                var job = JobMaker.MakeJob(JobDefOf.Hunt, new LocalTargetInfo(prey));
                bool ok = p.jobs != null && p.jobs.TryTakeOrderedJob(job, JobTag.Misc, false);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"id\":" + Json.Str(p.ThingID)
                       + ",\"target\":" + Json.Str(prey.ThingID) + ",\"accepted\":" + (ok ? "true" : "false") + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleGrowZone(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            int x1 = IntParam(req.Parameters, "x1"), z1 = IntParam(req.Parameters, "z1");
            int x2 = IntParam(req.Parameters, "x2"), z2 = IntParam(req.Parameters, "z2");
            string plantName = Param(req.Parameters, "plant");
            if (string.IsNullOrEmpty(plantName)) plantName = "Plant_Rice";
            ThingDef plant = DefDatabase<ThingDef>.GetNamedSilentFail(plantName);
            if (plant == null) return BridgeConnection.Err(req.Id, "BadParam", "unknown plant def: " + plantName);
            try
            {
                int xa = Math.Min(x1, x2), xb = Math.Max(x1, x2);
                int za = Math.Min(z1, z2), zb = Math.Max(z1, z2);
                var zone = new Zone_Growing(map.zoneManager);
                int added = 0;
                for (int x = xa; x <= xb; x++)
                    for (int z = za; z <= zb; z++)
                    {
                        var cell = new IntVec3(x, 0, z);
                        if (!cell.InBounds(map)) continue;
                        zone.AddCell(cell);
                        added++;
                    }
                if (added == 0) return BridgeConnection.Err(req.Id, "OutOfBounds", "no valid cells");
                map.zoneManager.RegisterZone(zone);
                zone.SetPlantDefToGrow(plant);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"cells\":" + added
                       + ",\"plant\":" + Json.Str(plant.defName) + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleBlueprint(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            string defName = Param(req.Parameters, "def");
            ThingDef def = string.IsNullOrEmpty(defName) ? null : DefDatabase<ThingDef>.GetNamedSilentFail(defName);
            if (def == null) return BridgeConnection.Err(req.Id, "BadParam", "unknown building def: " + defName);
            IntVec3 cell = new IntVec3(IntParam(req.Parameters, "x"), 0, IntParam(req.Parameters, "z"));
            if (!cell.InBounds(map)) return BridgeConnection.Err(req.Id, "OutOfBounds", "cell outside map");
            try
            {
                var bp = GenConstruct.PlaceBlueprintForBuild(def, cell, map, Rot4.North, Faction.OfPlayer,
                                                             null, null, null, false);
                // Report whether it can actually be built now; a blueprint is not a finished building.
                var missing = new StringBuilder();
                int missCount = 0;
                try
                {
                    if (def.costList != null && map.resourceCounter != null)
                    {
                        foreach (ThingDefCountClass c in def.costList)
                        {
                            if (c == null || c.thingDef == null) continue;
                            int have = map.resourceCounter.GetCount(c.thingDef);
                            if (have >= c.count) continue;
                            if (missCount++ > 0) missing.Append(',');
                            missing.Append("{\"def\":").Append(Json.Str(c.thingDef.defName))
                                   .Append(",\"need\":").Append(c.count)
                                   .Append(",\"have\":").Append(have).Append('}');
                        }
                    }
                }
                catch { }
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"def\":" + Json.Str(def.defName)
                       + ",\"x\":" + cell.x + ",\"z\":" + cell.z + ",\"placed\":" + (bp != null ? "true" : "false")
                       + ",\"state\":\"blueprint\",\"built\":false"
                       + ",\"canBuild\":" + (missCount == 0 ? "true" : "false")
                       + ",\"missing\":[" + missing + "]}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleWorkPriority(BridgeRequest req)
        {
            Pawn p = FindPawn(Param(req.Parameters, "id"));
            if (p == null) return BridgeConnection.Err(req.Id, "UnknownPawn", "pawn not found");
            string workName = Param(req.Parameters, "work");
            WorkTypeDef wt = string.IsNullOrEmpty(workName) ? null : DefDatabase<WorkTypeDef>.GetNamedSilentFail(workName);
            if (wt == null) return BridgeConnection.Err(req.Id, "BadParam", "unknown work type: " + workName);
            int prio = IntParam(req.Parameters, "priority");
            if (prio < 0 || prio > 4) return BridgeConnection.Err(req.Id, "BadParam", "priority must be 0..4");
            try
            {
                if (p.workSettings == null) return BridgeConnection.Err(req.Id, "Rejected", "no work settings");
                // Numeric priorities only take effect in manual mode.
                if (Current.Game != null && Current.Game.playSettings != null)
                    Current.Game.playSettings.useWorkPriorities = true;
                p.workSettings.EnableAndInitializeIfNotAlreadyInitialized();
                p.workSettings.SetPriority(wt, prio);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"id\":" + Json.Str(p.ThingID)
                       + ",\"work\":" + Json.Str(wt.defName) + ",\"priority\":" + prio
                       + ",\"manualWorkPriorities\":true}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        // ---- 数据化操作面：指令（designation）与按钮（gizmo）----

        private static string HandleDesignationDefs(BridgeRequest req)
        {
            var sb = new StringBuilder(1024);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"designations\":[");
            int n = 0;
            foreach (DesignationDef def in DefDatabase<DesignationDef>.AllDefs)
            {
                if (def == null) continue;
                if (n++ > 0) sb.Append(',');
                sb.Append("{\"def\":").Append(Json.Str(def.defName))
                  .Append(",\"label\":").Append(Json.Str(def.label)).Append('}');
            }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static string HandleDesignate(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            string defName = Param(req.Parameters, "def");
            DesignationDef def = string.IsNullOrEmpty(defName) ? null : DefDatabase<DesignationDef>.GetNamedSilentFail(defName);
            if (def == null) return BridgeConnection.Err(req.Id, "BadParam", "unknown designation def: " + defName);
            try
            {
                string thingId = Param(req.Parameters, "target");
                LocalTargetInfo lti;
                if (!string.IsNullOrEmpty(thingId))
                {
                    Thing t = FindThing(thingId);
                    if (t == null) return BridgeConnection.Err(req.Id, "UnknownTarget", "target not found");
                    lti = new LocalTargetInfo(t);
                }
                else
                {
                    IntVec3 cell = new IntVec3(IntParam(req.Parameters, "x"), 0, IntParam(req.Parameters, "z"));
                    if (!cell.InBounds(map)) return BridgeConnection.Err(req.Id, "OutOfBounds", "cell outside map");
                    if (def.targetType == TargetType.Thing)
                    {
                        // 例如 CutPlant / HarvestPlant：指令必须指向格子上的“物”（植物），
                        // 传 Cell 会让内部字典拿到 null key。
                        Thing at = FirstThingAt(cell, map, true);
                        if (at == null) return BridgeConnection.Err(req.Id, "NoTargetAtCell",
                                                                    "该格没有可用于此指令的目标物（如植物）");
                        lti = new LocalTargetInfo(at);
                    }
                    else
                    {
                        lti = new LocalTargetInfo(cell);
                    }
                }
                map.designationManager.AddDesignation(new Designation(lti, def, DesignationColor()));
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"def\":" + Json.Str(def.defName)
                       + ",\"target\":" + Json.Str(lti.Thing != null ? lti.Thing.ThingID : (lti.Cell.x + "," + lti.Cell.z)) + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleDefs(BridgeRequest req)
        {
            string kind = Param(req.Parameters, "kind");
            if (string.IsNullOrEmpty(kind)) kind = "thing";
            string q = Param(req.Parameters, "query") ?? "";
            bool buildableOnly = Param(req.Parameters, "buildable") == "true";
            int limit = IntParam(req.Parameters, "limit");
            if (limit <= 0) limit = 30;

            var sb = new StringBuilder(2048);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"kind\":").Append(Json.Str(kind))
              .Append(",\"defs\":[");
            int n = 0;
            try
            {
                if (kind == "thing")
                {
                    foreach (ThingDef d in DefDatabase<ThingDef>.AllDefs)
                    {
                        if (d == null) continue;
                        if (buildableOnly && !d.BuildableByPlayer) continue;
                        if (!Matches(q, d.defName, d.label)) continue;
                        if (n >= limit) break;
                        if (n++ > 0) sb.Append(',');
                        sb.Append("{\"def\":").Append(Json.Str(d.defName))
                          .Append(",\"label\":").Append(Json.Str(d.label))
                          .Append(",\"buildable\":").Append(d.BuildableByPlayer ? "true" : "false")
                          .Append(",\"w\":").Append(d.size.x).Append(",\"h\":").Append(d.size.z)
                          .Append(",\"cost\":[");
                        int ci = 0;
                        if (d.costList != null)
                        {
                            foreach (ThingDefCountClass c in d.costList)
                            {
                                if (c == null || c.thingDef == null) continue;
                                if (ci++ > 0) sb.Append(',');
                                sb.Append("{\"def\":").Append(Json.Str(c.thingDef.defName))
                                  .Append(",\"count\":").Append(c.count).Append('}');
                            }
                        }
                        sb.Append("],\"research\":[");
                        int ri = 0;
                        try
                        {
                            if (d.researchPrerequisites != null)
                            {
                                foreach (ResearchProjectDef rp in d.researchPrerequisites)
                                {
                                    if (rp == null) continue;
                                    if (ri++ > 0) sb.Append(',');
                                    sb.Append(Json.Str(rp.defName));
                                }
                            }
                        }
                        catch { }
                        sb.Append("]}");
                    }
                }
                else if (kind == "worktype")
                {
                    foreach (WorkTypeDef d in DefDatabase<WorkTypeDef>.AllDefs)
                    {
                        if (d == null || !Matches(q, d.defName, d.label)) continue;
                        if (n >= limit) break;
                        if (n++ > 0) sb.Append(',');
                        sb.Append("{\"def\":").Append(Json.Str(d.defName))
                          .Append(",\"label\":").Append(Json.Str(d.label)).Append('}');
                    }
                }
                else if (kind == "recipe")
                {
                    foreach (RecipeDef d in DefDatabase<RecipeDef>.AllDefs)
                    {
                        if (d == null || !Matches(q, d.defName, d.label)) continue;
                        if (n >= limit) break;
                        if (n++ > 0) sb.Append(',');
                        sb.Append("{\"def\":").Append(Json.Str(d.defName))
                          .Append(",\"label\":").Append(Json.Str(d.label)).Append('}');
                    }
                }
                else if (kind == "designation")
                {
                    foreach (DesignationDef d in DefDatabase<DesignationDef>.AllDefs)
                    {
                        if (d == null || !Matches(q, d.defName, d.label)) continue;
                        if (n >= limit) break;
                        if (n++ > 0) sb.Append(',');
                        sb.Append("{\"def\":").Append(Json.Str(d.defName))
                          .Append(",\"label\":").Append(Json.Str(d.label)).Append('}');
                    }
                }
                else return BridgeConnection.Err(req.Id, "BadParam", "kind must be thing/worktype/recipe/designation");
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "InternalError", e.Message); }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static string HandleZones(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            var sb = new StringBuilder(1024);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"zones\":[");
            int n = 0;
            foreach (Zone z in map.zoneManager.AllZones)
            {
                if (z == null) continue;
                if (n++ > 0) sb.Append(',');
                sb.Append("{\"type\":").Append(Json.Str(z.GetType().Name))
                  .Append(",\"label\":").Append(Json.Str(z.label))
                  .Append(",\"cells\":").Append(z.CellCount).Append('}');
            }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static string HandleStockpile(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            int x1 = IntParam(req.Parameters, "x1"), z1 = IntParam(req.Parameters, "z1");
            int x2 = IntParam(req.Parameters, "x2"), z2 = IntParam(req.Parameters, "z2");
            try
            {
                int xa = Math.Min(x1, x2), xb = Math.Max(x1, x2);
                int za = Math.Min(z1, z2), zb = Math.Max(z1, z2);
                var zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
                int added = 0;
                for (int x = xa; x <= xb; x++)
                    for (int z = za; z <= zb; z++)
                    {
                        var cell = new IntVec3(x, 0, z);
                        if (!cell.InBounds(map)) continue;
                        zone.AddCell(cell);
                        added++;
                    }
                if (added == 0) return BridgeConnection.Err(req.Id, "OutOfBounds", "no valid cells");
                map.zoneManager.RegisterZone(zone);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"cells\":" + added + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleBuildings(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            var sb = new StringBuilder(2048);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"buildings\":[");
            int n = 0;
            foreach (Building b in map.listerBuildings.allBuildingsColonist)
            {
                if (b == null) continue;
                if (n >= 200) break;
                if (n++ > 0) sb.Append(',');
                var wt = b as Building_WorkTable;
                sb.Append("{\"id\":").Append(Json.Str(b.ThingID))
                  .Append(",\"def\":").Append(Json.Str(b.def != null ? b.def.defName : ""))
                  .Append(",\"x\":").Append(b.Position.x).Append(",\"z\":").Append(b.Position.z)
                  .Append(",\"bills\":").Append(wt != null && wt.BillStack != null ? wt.BillStack.Bills.Count : 0)
                  .Append(",\"state\":\"built\"")
                  .Append('}');
            }
            // Unfinished construction (blueprints and frames) so the AI knows what is pending.
            foreach (Thing t in map.listerThings.AllThings)
            {
                if (t == null) continue;
                bool isBp = t is Blueprint, isFrame = t is Frame;
                if (!isBp && !isFrame) continue;
                if (n >= 200) break;
                if (n++ > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(Json.Str(t.ThingID))
                  .Append(",\"def\":").Append(Json.Str(t.def != null ? t.def.defName : ""))
                  .Append(",\"x\":").Append(t.Position.x).Append(",\"z\":").Append(t.Position.z)
                  .Append(",\"bills\":0,\"state\":").Append(Json.Str(isBp ? "blueprint" : "frame")).Append('}');
            }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static IBillGiver FindBillGiver(string id)
        {
            Thing t = FindThing(id);
            if (t == null) return null;
            return t as IBillGiver;
        }

        /// <summary>Explains why a bill target is unusable (blueprint/frame vs not billable).</summary>
        private static string BillTargetError(int id, string thingId)
        {
            Thing t = FindThing(thingId);
            if (t == null) return BridgeConnection.Err(id, "UnknownTarget", "object not found: " + thingId);
            if (t is Blueprint || t is Frame)
                return BridgeConnection.Err(id, "NotBuilt",
                    "target is still " + (t is Blueprint ? "a blueprint" : "a frame") + "; finish construction first");
            if (t as IBillGiver == null)
                return BridgeConnection.Err(id, "NotBillGiver", "object cannot take bills: " + (t.def != null ? t.def.defName : "?"));
            return null;
        }

        private static string HandleBills(BridgeRequest req)
        {
            string targetId = Param(req.Parameters, "id");
            string why = BillTargetError(req.Id, targetId);
            if (why != null) return why;
            IBillGiver bg = FindBillGiver(targetId);
            if (bg == null || bg.BillStack == null) return BridgeConnection.Err(req.Id, "UnknownTarget", "not a bill giver");
            var sb = new StringBuilder(1024);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"building\":")
              .Append(Json.Str(bg.LabelShort)).Append(",\"bills\":[");
            int n = 0;
            foreach (Bill bill in bg.BillStack.Bills)
            {
                if (bill == null) continue;
                if (n++ > 0) sb.Append(',');
                var prod = bill as Bill_Production;
                sb.Append("{\"index\":").Append(n - 1)
                  .Append(",\"recipe\":").Append(Json.Str(bill.recipe != null ? bill.recipe.defName : ""))
                  .Append(",\"label\":").Append(Json.Str(bill.Label))
                  .Append(",\"suspended\":").Append(bill.suspended ? "true" : "false")
                  .Append(",\"repeat\":").Append(prod != null ? prod.repeatCount : 0)
                  .Append('}');
            }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static string HandleAddBill(BridgeRequest req)
        {
            string targetId = Param(req.Parameters, "id");
            string why = BillTargetError(req.Id, targetId);
            if (why != null) return why;
            IBillGiver bg = FindBillGiver(targetId);
            if (bg == null || bg.BillStack == null) return BridgeConnection.Err(req.Id, "UnknownTarget", "not a bill giver");
            string recipeName = Param(req.Parameters, "recipe");
            RecipeDef recipe = string.IsNullOrEmpty(recipeName) ? null : DefDatabase<RecipeDef>.GetNamedSilentFail(recipeName);
            if (recipe == null) return BridgeConnection.Err(req.Id, "BadParam", "unknown recipe: " + recipeName);
            try
            {
                var bill = new Bill_Production(recipe, null);
                int repeat = IntParam(req.Parameters, "repeat");
                if (repeat > 0) bill.repeatCount = repeat;
                bg.BillStack.AddBill(bill);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"building\":" + Json.Str(bg.LabelShort)
                       + ",\"recipe\":" + Json.Str(recipe.defName) + ",\"bills\":" + bg.BillStack.Bills.Count + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleDelBill(BridgeRequest req)
        {
            string targetId = Param(req.Parameters, "id");
            string why = BillTargetError(req.Id, targetId);
            if (why != null) return why;
            IBillGiver bg = FindBillGiver(targetId);
            if (bg == null || bg.BillStack == null) return BridgeConnection.Err(req.Id, "UnknownTarget", "not a bill giver");
            int idx = IntParam(req.Parameters, "index");
            if (idx < 0 || idx >= bg.BillStack.Bills.Count) return BridgeConnection.Err(req.Id, "BadParam", "bill index out of range");
            try
            {
                var bill = bg.BillStack.Bills[idx];
                bg.BillStack.Delete(bill);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"deleted\":" + idx
                       + ",\"bills\":" + bg.BillStack.Bills.Count + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleForbid(BridgeRequest req)
        {
            Thing t = FindThing(Param(req.Parameters, "id"));
            if (t == null) return BridgeConnection.Err(req.Id, "UnknownTarget", "object not found");
            var comp = t.TryGetComp<CompForbiddable>();
            if (comp == null) return BridgeConnection.Err(req.Id, "Rejected", "object is not forbiddable");
            bool forbid = Param(req.Parameters, "forbidden") != "false";
            try
            {
                comp.Forbidden = forbid;
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"id\":" + Json.Str(t.ThingID)
                       + ",\"forbidden\":" + (comp.Forbidden ? "true" : "false") + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleLetters(BridgeRequest req)
        {
            var sb = new StringBuilder(1024);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"letters\":[");
            int n = 0;
            try
            {
                if (Find.LetterStack != null)
                {
                    foreach (Letter l in Find.LetterStack.LettersListForReading)
                    {
                        if (l == null) continue;
                        if (n >= 20) break;
                        if (n++ > 0) sb.Append(',');
                        sb.Append("{\"label\":").Append(Json.Str(l.Label))
                          .Append(",\"def\":").Append(Json.Str(l.def != null ? l.def.defName : "")).Append('}');
                    }
                }
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "InternalError", e.Message); }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static string HandleThings(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            string cat = Param(req.Parameters, "category");
            if (string.IsNullOrEmpty(cat)) cat = "all";
            string q = Param(req.Parameters, "query");
            int limit = IntParam(req.Parameters, "limit");
            if (limit <= 0) limit = 80;
            if (limit > 300) limit = 300;
            int offset = IntParam(req.Parameters, "offset");

            var sb = new StringBuilder(4096);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"category\":")
              .Append(Json.Str(cat)).Append(",\"things\":[");
            int n = 0, seen = 0;
            foreach (Thing t in map.listerThings.AllThings)
            {
                if (t == null || t.def == null) continue;
                bool hit = true;
                switch (cat)
                {
                    case "plant": hit = t is Plant; break;
                    case "corpse": hit = t is Corpse; break;
                    case "building": hit = t is Building; break;
                    case "pawn": hit = t is Pawn; break;
                    case "item": hit = !(t is Plant) && !(t is Building) && !(t is Pawn); break;
                }
                if (!hit) continue;
                if (!Matches(q, t.def.defName, t.def.label)) continue;
                if (seen++ < offset) continue;
                if (n >= limit) break;
                if (n++ > 0) sb.Append(',');
                var forb = t.TryGetComp<CompForbiddable>();
                sb.Append("{\"id\":").Append(Json.Str(t.ThingID))
                  .Append(",\"def\":").Append(Json.Str(t.def.defName))
                  .Append(",\"label\":").Append(Json.Str(t.def.label))
                  .Append(",\"x\":").Append(t.Position.x).Append(",\"z\":").Append(t.Position.z)
                  .Append(",\"stack\":").Append(t.stackCount);
                if (t is Plant)
                {
                    var pl = t as Plant;
                    sb.Append(",\"growth\":").Append(Json.Num(pl.Growth));
                }
                if (forb != null) sb.Append(",\"forbidden\":").Append(forb.Forbidden ? "true" : "false");
                string st = t is Blueprint ? "blueprint" : (t is Frame ? "frame" : (t is Building ? "built" : ""));
                if (st.Length > 0) sb.Append(",\"state\":").Append(Json.Str(st));
                sb.Append('}');
            }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static string HandleCellInfo(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            IntVec3 cell = new IntVec3(IntParam(req.Parameters, "x"), 0, IntParam(req.Parameters, "z"));
            if (!cell.InBounds(map)) return BridgeConnection.Err(req.Id, "OutOfBounds", "cell outside map");
            float fert = 0f;
            try { fert = map.fertilityGrid.FertilityAt(cell); } catch { }
            string roof = "";
            try { var rd = map.roofGrid.RoofAt(cell); roof = rd != null ? rd.defName : ""; } catch { }
            bool walk = false, stand = false;
            try { walk = cell.Walkable(map); } catch { }
            try { stand = cell.Standable(map); } catch { }
            int things = 0;
            try { foreach (Thing t in map.thingGrid.ThingsAt(cell)) things++; } catch { }
            return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"x\":" + cell.x + ",\"z\":" + cell.z
                   + ",\"terrain\":" + Json.Str(map.terrainGrid.TerrainAt(cell) != null ? map.terrainGrid.TerrainAt(cell).defName : "")
                   + ",\"fertility\":" + Json.Num(fert)
                   + ",\"roof\":" + Json.Str(roof)
                   + ",\"walkable\":" + (walk ? "true" : "false")
                   + ",\"standable\":" + (stand ? "true" : "false")
                   + ",\"thingCount\":" + things + "}}";
        }

        private static string HandleItems(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            string q = Param(req.Parameters, "query");
            var sb = new StringBuilder(2048);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"items\":[");
            int n = 0;
            foreach (Thing t in map.listerThings.AllThings)
            {
                if (t == null || t.def == null) continue;
                if (q != null && q.Length > 0
                    && t.def.defName.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0
                    && (t.def.label == null || t.def.label.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)) continue;
                var comp = t.TryGetComp<CompForbiddable>();
                if (comp == null) continue;
                if (n >= 100) break;
                if (n++ > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(Json.Str(t.ThingID))
                  .Append(",\"def\":").Append(Json.Str(t.def.defName))
                  .Append(",\"x\":").Append(t.Position.x).Append(",\"z\":").Append(t.Position.z)
                  .Append(",\"forbidden\":").Append(comp.Forbidden ? "true" : "false")
                  .Append(",\"stack\":").Append(t.stackCount).Append('}');
            }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private sealed class ThreatRow
        {
            public Pawn P;
            public float D;
        }

        private static string HandleThreats(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            int cx = IntParam(req.Parameters, "x"), cz = IntParam(req.Parameters, "z");
            if (cx == 0 && cz == 0) { cx = map.Center.x; cz = map.Center.z; }
            var center = new IntVec3(cx, 0, cz);
            var rows = new List<ThreatRow>();
            try
            {
                foreach (Pawn p in map.mapPawns.AllPawns)
                {
                    if (p == null || p.Dead || !p.Spawned) continue;
                    bool hostile = false, manhunter = false;
                    try { hostile = p.HostileTo(Faction.OfPlayer); } catch { }
                    try
                    {
                        if (p.InMentalState && p.MentalStateDef != null)
                            manhunter = p.MentalStateDef.defName.ToLower().Contains("manhunt");
                    }
                    catch { }
                    if (!hostile && !manhunter) continue;
                    rows.Add(new ThreatRow { P = p, D = Dist(p.Position, center) });
                }
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "InternalError", e.Message); }
            rows.Sort(delegate (ThreatRow a, ThreatRow b) { return a.D.CompareTo(b.D); });
            var sb = new StringBuilder(1024);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"center\":{\"x\":")
              .Append(cx).Append(",\"z\":").Append(cz).Append("},\"threats\":[");
            int n = 0;
            foreach (ThreatRow r in rows)
            {
                if (n >= 20) break;
                if (n++ > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(Json.Str(r.P.ThingID))
                  .Append(",\"def\":").Append(Json.Str(r.P.def != null ? r.P.def.defName : ""))
                  .Append(",\"name\":").Append(Json.Str(r.P.LabelShort))
                  .Append(",\"x\":").Append(r.P.Position.x).Append(",\"z\":").Append(r.P.Position.z)
                  .Append(",\"dist\":").Append(Json.Num(r.D)).Append('}');
            }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static string HandlePawnDetail(BridgeRequest req)
        {
            Pawn p = FindPawn(Param(req.Parameters, "id"));
            if (p == null) return BridgeConnection.Err(req.Id, "UnknownPawn", "pawn not found");
            var sb = new StringBuilder(2048);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{")
              .Append("\"id\":").Append(Json.Str(p.ThingID))
              .Append(",\"name\":").Append(Json.Str(p.LabelShort))
              .Append(",\"x\":").Append(p.Position.x).Append(",\"z\":").Append(p.Position.z)
              .Append(",\"downed\":").Append(p.Downed ? "true" : "false")
              .Append(",\"mentalState\":").Append(Json.Str(p.MentalStateDef != null ? p.MentalStateDef.defName : ""))
              .Append(",\"skills\":[");
            int n = 0;
            try
            {
                foreach (SkillDef sd in DefDatabase<SkillDef>.AllDefs)
                {
                    if (sd == null || p.skills == null) continue;
                    var rec = p.skills.GetSkill(sd);
                    if (rec == null || rec.Level <= 0) continue;
                    if (n++ > 0) sb.Append(',');
                    sb.Append("{\"def\":").Append(Json.Str(sd.defName))
                      .Append(",\"level\":").Append(rec.Level).Append('}');
                }
            }
            catch { }
            sb.Append("],\"work\":[");
            n = 0;
            try
            {
                foreach (WorkTypeDef wt in DefDatabase<WorkTypeDef>.AllDefs)
                {
                    if (wt == null || p.workSettings == null || !p.workSettings.WorkIsActive(wt)) continue;
                    if (n++ > 0) sb.Append(',');
                    sb.Append("{\"def\":").Append(Json.Str(wt.defName))
                      .Append(",\"priority\":").Append(p.workSettings.GetPriority(wt)).Append('}');
                }
            }
            catch { }
            sb.Append("],\"hediffs\":[");
            n = 0;
            try
            {
                foreach (Hediff h in p.health.hediffSet.hediffs)
                {
                    if (h == null || n >= 15) break;
                    if (n++ > 0) sb.Append(',');
                    sb.Append("{\"def\":").Append(Json.Str(h.def != null ? h.def.defName : ""))
                      .Append(",\"label\":").Append(Json.Str(h.Label))
                      .Append(",\"severity\":").Append(Json.Num(h.Severity))
                      .Append(",\"bleeding\":").Append(h.Bleeding ? "true" : "false").Append('}');
                }
            }
            catch { }
            sb.Append("],\"thoughts\":[");
            n = 0;
            try
            {
                if (p.needs.mood != null && p.needs.mood.thoughts != null)
                {
                    foreach (Thought_Memory t in p.needs.mood.thoughts.memories.Memories)
                    {
                        if (t == null || n >= 8) break;
                        if (n++ > 0) sb.Append(',');
                        sb.Append("{\"label\":").Append(Json.Str(t.def != null ? t.def.label : ""))
                          .Append(",\"mood\":").Append(Json.Num(t.MoodOffset())).Append('}');
                    }
                }
            }
            catch { }
            sb.Append("],\"equipped\":");
            string eq = "";
            try { if (p.equipment != null && p.equipment.Primary != null) eq = p.equipment.Primary.def.defName; } catch { }
            sb.Append(Json.Str(eq)).Append("}}");
            return sb.ToString();
        }

        private static string HandleEquip(BridgeRequest req)
        {
            Pawn p = FindPawn(Param(req.Parameters, "id"));
            if (p == null) return BridgeConnection.Err(req.Id, "UnknownPawn", "pawn not found");
            Thing w = FindThing(Param(req.Parameters, "target"));
            if (w == null) return BridgeConnection.Err(req.Id, "UnknownTarget", "weapon not found");
            try
            {
                var job = JobMaker.MakeJob(JobDefOf.Equip, new LocalTargetInfo(w));
                bool ok = p.jobs != null && p.jobs.TryTakeOrderedJob(job, JobTag.Misc, false);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"id\":" + Json.Str(p.ThingID)
                       + ",\"weapon\":" + Json.Str(w.ThingID) + ",\"accepted\":" + (ok ? "true" : "false") + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private sealed class InvRow
        {
            public string Def;
            public string Label;
            public int Count;
            public int Forbidden;
            public bool Weapon;
        }

        private static List<InvRow> CollectInventory(Map map)
        {
            var map2 = new Dictionary<string, InvRow>();
            var order = new List<string>();
            foreach (Thing t in map.listerThings.AllThings)
            {
                if (t == null || t.def == null) continue;
                if (t.def.category != ThingCategory.Item) continue;
                InvRow row;
                if (!map2.TryGetValue(t.def.defName, out row))
                {
                    row = new InvRow { Def = t.def.defName, Label = t.def.label, Weapon = t.def.IsWeapon };
                    map2[t.def.defName] = row;
                    order.Add(t.def.defName);
                }
                row.Count += t.stackCount;
                var f = t.TryGetComp<CompForbiddable>();
                if (f != null && f.Forbidden) row.Forbidden += t.stackCount;
            }
            var rows = new List<InvRow>();
            foreach (var k in order) rows.Add(map2[k]);
            rows.Sort(delegate (InvRow a, InvRow b) { return b.Count.CompareTo(a.Count); });
            return rows;
        }

        private static string HandleEvents(BridgeRequest req)
        {
            int limit = IntParam(req.Parameters, "limit");
            if (limit <= 0) limit = 50;
            int since = IntParam(req.Parameters, "since_tick");
            if (since <= 0) since = int.MinValue;
            return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"events\":" + EventLog.Json(limit, since) + "}}";
        }

        private static string HandlePower(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            var sb = new StringBuilder(2048);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"nets\":")
              .Append(map.powerNetManager != null ? map.powerNetManager.AllNetsListForReading.Count : 0)
              .Append(",\"batteries\":[");
            int n = 0;
            var gens = new StringBuilder(1024);
            int genCount = 0, consumers = 0;
            try
            {
                foreach (Thing t in map.listerThings.AllThings)
                {
                    if (t == null) continue;
                    var bat = t.TryGetComp<CompPowerBattery>();
                    if (bat != null)
                    {
                        if (n++ > 0) sb.Append(',');
                        sb.Append("{\"id\":").Append(Json.Str(t.ThingID))
                          .Append(",\"stored\":").Append(Json.Num(bat.StoredEnergy))
                          .Append(",\"max\":").Append(Json.Num(bat.Props != null ? bat.Props.storedEnergyMax : 0f)).Append('}');
                    }
                    var tr = t.TryGetComp<CompPowerTrader>();
                    if (tr != null)
                    {
                        if (tr.PowerOutput > 0f)
                        {
                            if (genCount++ > 0) gens.Append(',');
                            gens.Append("{\"id\":").Append(Json.Str(t.ThingID))
                                .Append(",\"def\":").Append(Json.Str(t.def != null ? t.def.defName : ""))
                                .Append(",\"output\":").Append(Json.Num(tr.PowerOutput)).Append('}');
                        }
                        else if (tr.PowerOutput < 0f) consumers++;
                    }
                }
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "InternalError", e.Message); }
            sb.Append("],\"generators\":[").Append(gens).Append("],\"generatorCount\":").Append(genCount)
              .Append(",\"consumers\":").Append(consumers).Append("}}");
            return sb.ToString();
        }

        private static string HandleJobs(BridgeRequest req)
        {
            Pawn p = FindPawn(Param(req.Parameters, "id"));
            if (p == null) return BridgeConnection.Err(req.Id, "UnknownPawn", "pawn not found");
            var sb = new StringBuilder(1024);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"id\":").Append(Json.Str(p.ThingID))
              .Append(",\"current\":").Append(Json.Str(p.CurJobDef != null ? p.CurJobDef.defName : ""))
              .Append(",\"mentalState\":").Append(Json.Str(p.MentalStateDef != null ? p.MentalStateDef.defName : ""));
            int queued = 0;
            try { if (p.jobs != null && p.jobs.jobQueue != null) queued = p.jobs.jobQueue.Count; } catch { }
            sb.Append(",\"queued\":").Append(queued).Append("}}");
            return sb.ToString();
        }

        private static string HandleTimetableGet(BridgeRequest req)
        {
            Pawn p = FindPawn(Param(req.Parameters, "id"));
            if (p == null) return BridgeConnection.Err(req.Id, "UnknownPawn", "pawn not found");
            var sb = new StringBuilder(1024);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"id\":").Append(Json.Str(p.ThingID))
              .Append(",\"hours\":[");
            try
            {
                for (int h = 0; h < 24; h++)
                {
                    var ta = p.timetable.GetAssignment(h);
                    if (h > 0) sb.Append(',');
                    sb.Append(Json.Str(ta != null ? ta.defName : ""));
                }
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "InternalError", e.Message); }
            sb.Append("]}}");
            return sb.ToString();
        }

        private static string HandleTimetableSet(BridgeRequest req)
        {
            Pawn p = FindPawn(Param(req.Parameters, "id"));
            if (p == null) return BridgeConnection.Err(req.Id, "UnknownPawn", "pawn not found");
            int hour = IntParam(req.Parameters, "hour");
            if (hour < 0 || hour > 23) return BridgeConnection.Err(req.Id, "BadParam", "hour must be 0..23");
            string name = Param(req.Parameters, "assignment");
            TimeAssignmentDef ta = string.IsNullOrEmpty(name) ? null : DefDatabase<TimeAssignmentDef>.GetNamedSilentFail(name);
            if (ta == null) return BridgeConnection.Err(req.Id, "BadParam", "unknown assignment: " + name);
            try
            {
                p.timetable.SetAssignment(hour, ta);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"id\":" + Json.Str(p.ThingID)
                       + ",\"hour\":" + hour + ",\"assignment\":" + Json.Str(ta.defName) + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleTend(BridgeRequest req)
        {
            Pawn doctor = FindPawn(Param(req.Parameters, "id"));
            if (doctor == null) return BridgeConnection.Err(req.Id, "UnknownPawn", "doctor not found");
            Pawn patient = FindPawn(Param(req.Parameters, "target")) as Pawn;
            if (patient == null) return BridgeConnection.Err(req.Id, "UnknownTarget", "patient not found");
            try
            {
                var job = JobMaker.MakeJob(JobDefOf.TendPatient, new LocalTargetInfo(patient));
                bool ok = doctor.jobs != null && doctor.jobs.TryTakeOrderedJob(job, JobTag.Misc, false);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"doctor\":" + Json.Str(doctor.ThingID)
                       + ",\"patient\":" + Json.Str(patient.ThingID) + ",\"accepted\":" + (ok ? "true" : "false") + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandlePrisoners(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            var sb = new StringBuilder(1024);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"prisoners\":[");
            int n = 0;
            try
            {
                foreach (Pawn p in map.mapPawns.PrisonersOfColonySpawned)
                {
                    if (p == null) continue;
                    if (n++ > 0) sb.Append(',');
                    sb.Append("{\"id\":").Append(Json.Str(p.ThingID))
                      .Append(",\"name\":").Append(Json.Str(p.LabelShort))
                      .Append(",\"x\":").Append(p.Position.x).Append(",\"z\":").Append(p.Position.z)
                      .Append(",\"health\":").Append(Json.Num(p.health != null ? p.health.summaryHealth.SummaryHealthPercent : 0f))
                      .Append('}');
                }
            }
            catch { }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static string HandleSaveGame(BridgeRequest req)
        {
            string name = Param(req.Parameters, "name");
            if (string.IsNullOrEmpty(name)) name = "rwmcp-checkpoint";
            if (name == "." || name == ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(new char[] { (char)92, (char)47, (char)58 }) >= 0) return BridgeConnection.Err(req.Id, "BadParam", "invalid save name");
            try
            {
                GameDataSaveLoader.SaveGame(name);
                EventLog.Add(Find.TickManager != null ? Find.TickManager.TicksGame : -1, "save", name);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"saved\":" + Json.Str(name) + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleLoadGame(BridgeRequest req)
        {
            string name = Param(req.Parameters, "name");
            if (string.IsNullOrEmpty(name)) return BridgeConnection.Err(req.Id, "BadParam", "name required");
            if (name == "." || name == ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(new char[] { (char)92, (char)47, (char)58 }) >= 0) return BridgeConnection.Err(req.Id, "BadParam", "invalid save name");
            string saveFirst = Param(req.Parameters, "savefirst");
            bool doSave = saveFirst == null || saveFirst == "true" || saveFirst == "1";
            try
            {
                string pre = "";
                if (doSave)
                {
                    int tick = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
                    pre = "ai-before-load-" + tick;
                    GameDataSaveLoader.SaveGame(pre);
                    EventLog.Add(tick, "save", pre);
                }
                EventLog.Add(Find.TickManager != null ? Find.TickManager.TicksGame : -1, "load", name);
                GameDataSaveLoader.CheckVersionAndLoadGame(name);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"loading\":" + Json.Str(name)
                       + ",\"checkpoint\":" + Json.Str(pre) + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleDelSave(BridgeRequest req)
        {
            string name = Param(req.Parameters, "name");
            if (string.IsNullOrEmpty(name)) return BridgeConnection.Err(req.Id, "BadParam", "name required");
            if (name == "." || name == ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(new char[] { (char)92, (char)47, (char)58 }) >= 0) return BridgeConnection.Err(req.Id, "BadParam", "invalid save name");
            string confirm = Param(req.Parameters, "confirm");
            if (confirm != "true") return BridgeConnection.Err(req.Id, "Rejected", "delete requires confirm=true");
            try
            {
                string wanted = name;
                if (wanted.EndsWith(".rws", StringComparison.OrdinalIgnoreCase))
                    wanted = wanted.Substring(0, wanted.Length - 4);

                // Resolve through the game's own file list instead of rebuilding a path.
                foreach (FileInfo f in GenFilePaths.AllSavedGameFiles)
                {
                    if (f == null) continue;
                    string bare = f.Name.EndsWith(".rws", StringComparison.OrdinalIgnoreCase)
                        ? f.Name.Substring(0, f.Name.Length - 4) : f.Name;
                    if (!string.Equals(bare, wanted, StringComparison.OrdinalIgnoreCase)) continue;
                    f.Delete();
                    EventLog.Add(Find.TickManager != null ? Find.TickManager.TicksGame : -1, "delsave", bare);
                    return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"deleted\":" + Json.Str(bare) + "}}";
                }

                return BridgeConnection.Err(req.Id, "UnknownTarget", "save not found");
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleListSaves(BridgeRequest req)
        {
            var sb = new StringBuilder(2048);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"saves\":[");
            int n = 0;
            try
            {
                foreach (FileInfo f in GenFilePaths.AllSavedGameFiles)
                {
                    if (f == null) continue;
                    if (n++ > 0) sb.Append(',');
                    string bare = f.Name.EndsWith(".rws", StringComparison.OrdinalIgnoreCase)
                        ? f.Name.Substring(0, f.Name.Length - 4) : f.Name;
                    sb.Append("{\"name\":").Append(Json.Str(bare))
                      .Append(",\"size\":").Append(f.Length)
                      .Append(",\"modified\":").Append(Json.Str(f.LastWriteTime.ToString("yyyy-MM-dd HH:mm")))
                      .Append('}');
                }
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "InternalError", e.Message); }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static string HandleDelZone(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            int idx = IntParam(req.Parameters, "index");
            string label = Param(req.Parameters, "label");
            try
            {
                var zones = map.zoneManager.AllZones;
                Zone target = null;
                for (int i = 0; i < zones.Count; i++)
                {
                    if (!string.IsNullOrEmpty(label))
                    {
                        if (zones[i].label != null
                            && zones[i].label.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0)
                        { target = zones[i]; break; }
                    }
                    else if (i == idx) { target = zones[i]; break; }
                }
                if (target == null) return BridgeConnection.Err(req.Id, "UnknownTarget", "zone not found");
                string name = target.label;
                map.zoneManager.DeregisterZone(target);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"deleted\":" + Json.Str(name) + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleCancelBlueprint(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            IntVec3 cell = new IntVec3(IntParam(req.Parameters, "x"), 0, IntParam(req.Parameters, "z"));
            if (!cell.InBounds(map)) return BridgeConnection.Err(req.Id, "OutOfBounds", "cell outside map");
            try
            {
                foreach (Thing t in map.thingGrid.ThingsAt(cell))
                {
                    if (t is Blueprint || t is Frame)
                    {
                        string def = t.def != null ? t.def.defName : "";
                        t.Destroy(DestroyMode.Cancel);
                        return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"cancelled\":" + Json.Str(def)
                               + ",\"x\":" + cell.x + ",\"z\":" + cell.z + "}}";
                    }
                }
                return BridgeConnection.Err(req.Id, "UnknownTarget", "no blueprint at cell");
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleResearch(BridgeRequest req)
        {
            var sb = new StringBuilder(4096);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"manualWorkPriorities\":")
              .Append(ManualWorkPriorities() ? "true" : "false").Append(",\"projects\":[");
            int n = 0;
            try
            {
                foreach (ResearchProjectDef rp in DefDatabase<ResearchProjectDef>.AllDefs)
                {
                    if (rp == null) continue;
                    if (n++ > 200) break;
                    if (n > 1) sb.Append(',');
                    bool current = false;
                    float progress = 0f;
                    try
                    {
                        current = Find.ResearchManager.IsCurrentProject(rp);
                        progress = Find.ResearchManager.GetProgress(rp);
                    }
                    catch { }
                    bool prereqOk = true;
                    var prereqs = new StringBuilder();
                    try
                    {
                        if (rp.prerequisites != null)
                        {
                            foreach (ResearchProjectDef pre in rp.prerequisites)
                            {
                                if (pre == null) continue;
                                if (prereqs.Length > 0) prereqs.Append(',');
                                prereqs.Append(Json.Str(pre.defName));
                                if (pre.ProgressReal < 1f) prereqOk = false;
                            }
                        }
                    }
                    catch { }
                    sb.Append("{\"def\":").Append(Json.Str(rp.defName))
                      .Append(",\"label\":").Append(Json.Str(rp.label))
                      .Append(",\"cost\":").Append(Json.Num(rp.baseCost))
                      .Append(",\"progress\":").Append(Json.Num(progress))
                      .Append(",\"current\":").Append(current ? "true" : "false")
                      .Append(",\"canStart\":").Append(prereqOk ? "true" : "false")
                      .Append(",\"prereqs\":[").Append(prereqs).Append("]}");
                }
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "InternalError", e.Message); }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static bool ManualWorkPriorities()
        {
            try { return Current.Game != null && Current.Game.playSettings != null
                         && Current.Game.playSettings.useWorkPriorities; }
            catch { return false; }
        }

        private static string HandleSetResearch(BridgeRequest req)
        {
            string name = Param(req.Parameters, "def");
            ResearchProjectDef rp = string.IsNullOrEmpty(name) ? null : DefDatabase<ResearchProjectDef>.GetNamedSilentFail(name);
            if (rp == null) return BridgeConnection.Err(req.Id, "BadParam", "unknown research: " + name);
            try
            {
                Find.ResearchManager.SetCurrentProject(rp);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"current\":" + Json.Str(rp.defName) + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleStopResearch(BridgeRequest req)
        {
            string name = Param(req.Parameters, "def");
            ResearchProjectDef rp = string.IsNullOrEmpty(name) ? null : DefDatabase<ResearchProjectDef>.GetNamedSilentFail(name);
            if (rp == null) return BridgeConnection.Err(req.Id, "BadParam", "unknown research: " + name);
            try
            {
                Find.ResearchManager.StopProject(rp);
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"stopped\":" + Json.Str(rp.defName) + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleWorkMode(BridgeRequest req)
        {
            // Global switch that makes the work tab numeric (manual priorities).
            string want = Param(req.Parameters, "manual");
            bool manual = want == null || want == "true" || want == "1";
            try
            {
                if (Current.Game == null || Current.Game.playSettings == null)
                    return BridgeConnection.Err(req.Id, "GameNotLoaded", "no game");
                Current.Game.playSettings.useWorkPriorities = manual;
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"manualWorkPriorities\":" + (manual ? "true" : "false") + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleWorkSettings(BridgeRequest req)
        {
            Pawn p = FindPawn(Param(req.Parameters, "id"));
            if (p == null) return BridgeConnection.Err(req.Id, "UnknownPawn", "pawn not found");
            var sb = new StringBuilder(1024);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"id\":").Append(Json.Str(p.ThingID))
              .Append(",\"manualWorkPriorities\":").Append(ManualWorkPriorities() ? "true" : "false")
              .Append(",\"work\":[");
            int n = 0;
            try
            {
                foreach (WorkTypeDef wt in DefDatabase<WorkTypeDef>.AllDefs)
                {
                    if (wt == null || p.workSettings == null) continue;
                    if (n++ > 0) sb.Append(',');
                    sb.Append("{\"def\":").Append(Json.Str(wt.defName))
                      .Append(",\"active\":").Append(p.workSettings.WorkIsActive(wt) ? "true" : "false")
                      .Append(",\"priority\":").Append(p.workSettings.GetPriority(wt)).Append('}');
                }
            }
            catch { }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static string HandleInventory(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            string q = Param(req.Parameters, "query");
            int limit = IntParam(req.Parameters, "limit");
            if (limit <= 0) limit = 40;
            var rows = CollectInventory(map);
            var sb = new StringBuilder(2048);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"inventory\":[");
            int n = 0;
            foreach (InvRow r in rows)
            {
                if (!Matches(q, r.Def, r.Label)) continue;
                if (n >= limit) break;
                if (n++ > 0) sb.Append(',');
                sb.Append("{\"def\":").Append(Json.Str(r.Def))
                  .Append(",\"label\":").Append(Json.Str(r.Label))
                  .Append(",\"count\":").Append(r.Count)
                  .Append(",\"forbidden\":").Append(r.Forbidden)
                  .Append(",\"weapon\":").Append(r.Weapon ? "true" : "false").Append('}');
            }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private sealed class BriefPawnUnused { }

        private static string HandleBrief(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            var sb = new StringBuilder(4096);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{");

            // 1) 殖民者（最多 8）
            sb.Append("\"colonists\":[");
            int n = 0;
            try
            {
                foreach (Pawn p in map.mapPawns.FreeColonistsSpawned)
                {
                    if (p == null || p.Dead) continue;
                    if (n >= 8) break;
                    if (n++ > 0) sb.Append(',');
                    sb.Append("{\"id\":").Append(Json.Str(p.ThingID))
                      .Append(",\"name\":").Append(Json.Str(p.LabelShort))
                      .Append(",\"x\":").Append(p.Position.x).Append(",\"z\":").Append(p.Position.z)
                      .Append(",\"downed\":").Append(p.Downed ? "true" : "false")
                      .Append(",\"health\":").Append(Json.Num(p.health.summaryHealth.SummaryHealthPercent))
                      .Append(",\"mood\":").Append(Json.Num(p.needs.mood != null ? p.needs.mood.CurLevelPercentage : 0f))
                      .Append(",\"job\":").Append(Json.Str(p.CurJobDef != null ? p.CurJobDef.defName : ""))
                      .Append('}');
                }
            }
            catch { }
            sb.Append("],\"counts\":{");

            // 2) 库存前 10（聚合）
            sb.Append("\"colonists\":").Append(n);
            sb.Append(",\"itemStacks\":").Append(map.listerThings.AllThings.Count);
            sb.Append("},\"inventoryTop\":[");
            var inv = CollectInventory(map);
            int m = 0;
            foreach (InvRow r in inv)
            {
                if (m >= 10) break;
                if (m++ > 0) sb.Append(',');
                sb.Append("{\"def\":").Append(Json.Str(r.Def))
                  .Append(",\"count\":").Append(r.Count)
                  .Append(",\"forbidden\":").Append(r.Forbidden)
                  .Append(",\"weapon\":").Append(r.Weapon ? "true" : "false").Append('}');
            }
            sb.Append("],\"weapons\":[");
            int wi = 0, forbiddenTotal = 0;
            foreach (InvRow r in inv)
            {
                forbiddenTotal += r.Forbidden;
                if (!r.Weapon) continue;
                if (wi++ > 0) sb.Append(',');
                sb.Append("{\"def\":").Append(Json.Str(r.Def))
                  .Append(",\"count\":").Append(r.Count)
                  .Append(",\"forbidden\":").Append(r.Forbidden).Append('}');
            }
            sb.Append("],\"medicine\":[");
            int mi = 0;
            foreach (InvRow r in inv)
            {
                bool isMed = r.Def.IndexOf("Medicine", StringComparison.OrdinalIgnoreCase) >= 0
                             || r.Def.IndexOf("Drug", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!isMed) continue;
                if (mi++ > 0) sb.Append(',');
                sb.Append("{\"def\":").Append(Json.Str(r.Def))
                  .Append(",\"count\":").Append(r.Count)
                  .Append(",\"forbidden\":").Append(r.Forbidden).Append('}');
            }
            sb.Append("],\"forbiddenTotal\":").Append(forbiddenTotal);
            sb.Append(",\"threats\":[");

            // 3) 最近的 3 个敌对目标
            var center = map.Center;            var rows = new List<ThreatRow>();
            try
            {
                foreach (Pawn p in map.mapPawns.AllPawns)
                {
                    if (p == null || p.Dead || !p.Spawned) continue;
                    bool hostile = false, manhunter = false;
                    try { hostile = p.HostileTo(Faction.OfPlayer); } catch { }
                    try
                    {
                        if (p.InMentalState && p.MentalStateDef != null)
                            manhunter = p.MentalStateDef.defName.ToLower().Contains("manhunt");
                    }
                    catch { }
                    if (!hostile && !manhunter) continue;
                    rows.Add(new ThreatRow { P = p, D = Dist(p.Position, center) });
                }
            }
            catch { }
            rows.Sort(delegate (ThreatRow a, ThreatRow b) { return a.D.CompareTo(b.D); });
            int t3 = 0;
            foreach (ThreatRow r in rows)
            {
                if (t3 >= 3) break;
                if (t3++ > 0) sb.Append(',');
                sb.Append("{\"name\":").Append(Json.Str(r.P.LabelShort))
                  .Append(",\"def\":").Append(Json.Str(r.P.def != null ? r.P.def.defName : ""))
                  .Append(",\"dist\":").Append(Json.Num(r.D)).Append('}');
            }
            sb.Append("],\"threatCount\":").Append(rows.Count);

            // 4) 建筑/区域/指令/信件
            int bcount = 0, zcount = 0, dcount = 0;
            try { foreach (Building b in map.listerBuildings.allBuildingsColonist) bcount++; } catch { }
            try { foreach (Zone z in map.zoneManager.AllZones) zcount++; } catch { }
            try { foreach (Designation d in map.designationManager.AllDesignations) dcount++; } catch { }
            sb.Append(",\"buildings\":").Append(bcount)
              .Append(",\"zones\":").Append(zcount)
              .Append(",\"designations\":").Append(dcount);
            sb.Append(",\"letters\":[");
            int l3 = 0;
            try
            {
                foreach (Letter l in Find.LetterStack.LettersListForReading)
                {
                    if (l == null || l3 >= 3) break;
                    if (l3++ > 0) sb.Append(',');
                    sb.Append(Json.Str(l.Label));
                }
            }
            catch { }
            sb.Append("]}}");
            return sb.ToString();
        }

        private static Thing FirstThingAt(IntVec3 cell, Map map, bool preferPlant)
        {
            Thing fallback = null;
            try
            {
                foreach (Thing t in map.thingGrid.ThingsAt(cell))
                {
                    if (t == null) continue;
                    if (preferPlant && t is Plant) return t;
                    if (fallback == null) fallback = t;
                }
            }
            catch { }
            return fallback;
        }

        private static ColorDef DesignationColor()
        {
            // Designation 的第三个参数不能为 null（内部会拿它当字典 key），
            // 原版指令不依赖颜色，这里固定给一个存在的 ColorDef。
            ColorDef c = DefDatabase<ColorDef>.GetNamedSilentFail("Red");
            if (c != null) return c;
            foreach (ColorDef d in DefDatabase<ColorDef>.AllDefs) return d;
            return null;
        }

        private static bool Matches(string q, string defName, string label)
        {
            if (string.IsNullOrEmpty(q)) return true;
            if (!string.IsNullOrEmpty(defName) && defName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (!string.IsNullOrEmpty(label) && label.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static string HandleUndesignate(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            string defName = Param(req.Parameters, "def");
            DesignationDef def = string.IsNullOrEmpty(defName) ? null : DefDatabase<DesignationDef>.GetNamedSilentFail(defName);
            if (def == null) return BridgeConnection.Err(req.Id, "BadParam", "unknown designation def: " + defName);
            try
            {
                string thingId = Param(req.Parameters, "target");
                IntVec3 cell = new IntVec3(IntParam(req.Parameters, "x"), 0, IntParam(req.Parameters, "z"));
                int removed = 0;
                var toRemove = new List<Designation>();
                foreach (Designation d in map.designationManager.AllDesignations)
                {
                    if (d == null || d.def != def) continue;
                    bool hit;
                    if (!string.IsNullOrEmpty(thingId))
                        hit = d.target.Thing != null && d.target.Thing.ThingID == thingId;
                    else if (def.targetType == TargetType.Thing)
                        hit = d.target.Thing != null && d.target.Thing.Position == cell;
                    else
                        hit = d.target.Thing == null && d.target.Cell == cell;
                    if (hit) toRemove.Add(d);
                }
                foreach (Designation d in toRemove) { map.designationManager.RemoveDesignation(d); removed++; }
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"def\":" + Json.Str(def.defName)
                       + ",\"removed\":" + removed + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static string HandleDesignated(BridgeRequest req)
        {
            Map map = Find.CurrentMap;
            if (map == null) return BridgeConnection.Err(req.Id, "GameNotLoaded", "no map");
            var sb = new StringBuilder(2048);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"designations\":[");
            int n = 0;
            foreach (Designation d in map.designationManager.AllDesignations)
            {
                if (d == null || d.def == null) continue;
                if (n >= 200) break;
                if (n++ > 0) sb.Append(',');
                sb.Append("{\"def\":").Append(Json.Str(d.def.defName))
                  .Append(",\"target\":").Append(Json.Str(d.target.Thing != null ? d.target.Thing.ThingID
                                                            : (d.target.Cell.x + "," + d.target.Cell.z)))
                  .Append('}');
            }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static List<Gizmo> GizmosOf(Thing t)
        {
            var list = new List<Gizmo>();
            if (t == null) return list;
            try
            {
                Pawn p = t as Pawn;
                if (p != null) { list.AddRange(p.GetGizmos()); return list; }
                Building b = t as Building;
                if (b != null) { list.AddRange(b.GetGizmos()); return list; }
                var twc = t as ThingWithComps;
                if (twc != null) { list.AddRange(twc.GetGizmos()); return list; }
            }
            catch (Exception e) { BridgeFileLog.Write("gizmos failed: " + e.Message); }
            return list;
        }

        private static string HandleGizmos(BridgeRequest req)
        {
            Thing t = FindThing(Param(req.Parameters, "id"));
            if (t == null) return BridgeConnection.Err(req.Id, "UnknownTarget", "object not found");
            var sb = new StringBuilder(1024);
            sb.Append("{\"id\":").Append(req.Id).Append(",\"ok\":true,\"data\":{\"object\":")
              .Append(Json.Str(t.ThingID)).Append(",\"commands\":[");
            int n = 0;
            foreach (Gizmo g in GizmosOf(t))
            {
                if (g == null || !g.Visible) continue;
                if (n >= 60) break;
                if (n++ > 0) sb.Append(',');
                var cmd = g as Command;
                sb.Append("{\"key\":").Append(n - 1)
                  .Append(",\"label\":").Append(Json.Str(cmd != null ? cmd.Label : g.GetType().Name))
                  .Append(",\"disabled\":").Append(g.Disabled ? "true" : "false")
                  .Append(",\"kind\":").Append(Json.Str(g is Command_Toggle ? "toggle" : (g is Command_Action ? "action" : "other")))
                  .Append('}');
            }
            sb.Append("],\"count\":").Append(n).Append("}}");
            return sb.ToString();
        }

        private static string HandleInvoke(BridgeRequest req)
        {
            Thing t = FindThing(Param(req.Parameters, "id"));
            if (t == null) return BridgeConnection.Err(req.Id, "UnknownTarget", "object not found");
            int key = IntParam(req.Parameters, "key");
            var list = new List<Gizmo>();
            foreach (Gizmo g in GizmosOf(t)) if (g != null && g.Visible) list.Add(g);
            if (key < 0 || key >= list.Count) return BridgeConnection.Err(req.Id, "BadParam", "key out of range");
            Gizmo gizmo = list[key];
            var cmd = gizmo as Command;
            string label = cmd != null ? cmd.Label : gizmo.GetType().Name;
            if (gizmo.Disabled) return BridgeConnection.Err(req.Id, "Disabled", "command disabled: " + label);
            try
            {
                var act = gizmo as Command_Action;
                if (act != null) { if (act.action != null) act.action(); }
                else
                {
                    var tog = gizmo as Command_Toggle;
                    if (tog != null) { if (tog.toggleAction != null) tog.toggleAction(); }
                    else return BridgeConnection.Err(req.Id, "Unsupported", "not an action/toggle gizmo");
                }
                return "{\"id\":" + req.Id + ",\"ok\":true,\"data\":{\"invoked\":" + Json.Str(label) + "}}";
            }
            catch (Exception e) { return BridgeConnection.Err(req.Id, "Rejected", e.Message); }
        }

        private static Pawn FindPawn(string id)        {
            Map map = Find.CurrentMap;
            if (map == null || string.IsNullOrEmpty(id)) return null;
            foreach (Pawn p in map.mapPawns.AllPawns)
                if (p != null && p.ThingID == id) return p;
            return null;
        }

        private static Thing FindThing(string id)
        {
            Map map = Find.CurrentMap;
            if (map == null || string.IsNullOrEmpty(id)) return null;
            foreach (Pawn p in map.mapPawns.AllPawns)
                if (p != null && p.ThingID == id) return p;
            foreach (Thing t in map.listerThings.AllThings)
                if (t != null && t.ThingID == id) return t;
            return null;
        }

        private static string Param(Dictionary<string, string> args, string name)
        {
            string value;
            return args.TryGetValue(name, out value) ? value : null;
        }

        private static int IntParam(Dictionary<string, string> args, string name)
        {
            int value;
            return int.TryParse(Param(args, name), out value) ? value : 0;
        }

        private static string IdemGet(string key)
        {
            lock (idemGate) { string v; return idemCache.TryGetValue(key, out v) ? v : null; }
        }

        private static void IdemPut(string key, string response)
        {
            lock (idemGate)
            {
                if (idemCache.ContainsKey(key)) return;
                idemCache[key] = response;
                idemOrder.Add(key);
                while (idemOrder.Count > 256)
                {
                    idemCache.Remove(idemOrder[0]);
                    idemOrder.RemoveAt(0);
                }
            }
        }

        private static string ReId(string cached, int newId)
        {
            int colon = cached.IndexOf(':');
            int comma = cached.IndexOf(',');
            if (colon < 0 || comma < colon) return cached;
            return "{\"id\":" + newId + cached.Substring(comma);
        }

        private static long NowMs()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalMilliseconds;
        }

        private static float Dist(IntVec3 a, IntVec3 b)
        {
            float dx = a.x - b.x, dz = a.z - b.z;
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }
    }

    public static class BridgeServer
    {
        public const int Port = 8791;
        private static TcpListener listener;
        private static volatile bool running;

        public static bool IsRunning { get { return running; } }

        public static void Start()
        {
            if (running) return;
            running = true;
            Log.Message("[RWMCP] starting loopback server on 127.0.0.1:" + Port);
            BridgeFileLog.Write("start() requested; log=" + BridgeFileLog.LogPath);
            new Thread(AcceptLoop) { IsBackground = true, Name = "rwmcp-accept" }.Start();
        }

        private static void AcceptLoop()
        {
            try
            {
                listener = new TcpListener(IPAddress.Loopback, Port);
                listener.Start();
                BridgeFileLog.Write("listening ok on 127.0.0.1:" + Port);
                while (running)
                {
                    var client = listener.AcceptTcpClient();
                    client.NoDelay = true;
                    BridgeFileLog.Write("accepted client");
                    new BridgeConnection(client).Start();
                }
            }
            catch (Exception e)
            {
                running = false;
                BridgeFileLog.Write("accept loop error: " + e.Message);
            }
        }
    }
}

