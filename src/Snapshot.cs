using System;
using System.Collections.Generic;
using System.Text;
using RimWorld;
using Verse;

namespace RimWorldMCPBridge
{
    /// <summary>
    /// 只读快照。约束：
    ///  - 只在主线程调用（由 BridgeHub.Pump 保证）；
    ///  - 只做 O(殖民者) 级别的读取，禁止全图扫描/寻路；
    ///  - 任何字段失败都不能让整次请求失败（逐字段兜底）。
    /// </summary>
    public static class Snapshot
    {
        public static string Build()
        {
            Map map = Find.CurrentMap;
            if (map == null || Current.ProgramState != ProgramState.Playing) return null;

            var sb = new StringBuilder(2048);
            sb.Append('{');
            sb.Append("\"schema\":\"rw.snapshot/1\"");
            sb.Append(",\"tick\":").Append(Find.TickManager != null ? Find.TickManager.TicksGame : -1);
            sb.Append(",\"speed\":").Append(Json.Str(SpeedName()));
            sb.Append(",\"paused\":").Append(IsPaused() ? "true" : "false");

            sb.Append(",\"map\":{");
            sb.Append("\"tile\":").Append(map.Tile);
            sb.Append(",\"weather\":").Append(Json.Str(Safe(() => map.weatherManager.CurWeatherPerceived.defName)));
            sb.Append(",\"tempC\":").Append(Json.Num(SafeF(() => map.mapTemperature.OutdoorTemp)));
            sb.Append(",\"danger\":").Append(Json.Str(Safe(() => map.dangerWatcher.DangerRating.ToString())));
            sb.Append('}');

            sb.Append(",\"colonists\":[");
            List<Pawn> pawns = map.mapPawns != null ? map.mapPawns.FreeColonistsSpawned : null;
            int n = 0;
            if (pawns != null)
            {
                foreach (Pawn p in pawns)
                {
                    if (p == null || p.Dead) continue;
                    if (n++ > 0) sb.Append(',');
                    AppendPawn(sb, p);
                }
            }
            sb.Append(']');

            sb.Append(",\"resources\":[");
            AppendRes(sb, map, "Steel", 0);
            AppendRes(sb, map, "WoodLog", 1);
            AppendRes(sb, map, "Silver", 2);
            AppendRes(sb, map, "MedicineIndustrial", 3);
            AppendRes(sb, map, "MedicineHerbal", 4);
            AppendRes(sb, map, "MealSimple", 5);
            AppendRes(sb, map, "MealNutrientPaste", 6);
            sb.Append(']');

            sb.Append(",\"counts\":{\"colonists\":").Append(pawns != null ? pawns.Count : 0).Append('}');
            sb.Append('}');
            return sb.ToString();
        }

        private static void AppendPawn(StringBuilder sb, Pawn p)
        {
            sb.Append('{');
            sb.Append("\"id\":").Append(Json.Str(Safe(() => p.ThingID)));
            sb.Append(",\"name\":").Append(Json.Str(Safe(() => p.LabelShort)));
            sb.Append(",\"drafted\":").Append(p.drafter != null && p.drafter.Drafted ? "true" : "false");
            sb.Append(",\"downed\":").Append(p.Downed ? "true" : "false");
            sb.Append(",\"x\":").Append(p.Position.x);
            sb.Append(",\"z\":").Append(p.Position.z);
            sb.Append(",\"health\":").Append(Json.Num(SafeF(() => p.health.summaryHealth.SummaryHealthPercent)));
            sb.Append(",\"mood\":").Append(Json.Num(SafeF(() => p.needs.mood.CurLevelPercentage)));
            sb.Append(",\"food\":").Append(Json.Num(SafeF(() => p.needs.food.CurLevelPercentage)));
            sb.Append(",\"job\":").Append(Json.Str(Safe(() => p.CurJobDef != null ? p.CurJobDef.defName : "")));
            sb.Append('}');
        }

        private static void AppendRes(StringBuilder sb, Map map, string defName, int index)
        {
            int count = -1;
            try
            {
                ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
                if (def != null && map.resourceCounter != null) count = map.resourceCounter.GetCount(def);
            }
            catch { }
            if (index > 0) sb.Append(',');
            sb.Append("{\"def\":").Append(Json.Str(defName)).Append(",\"count\":").Append(count).Append('}');
        }

        private static string SpeedName()
        {
            try { return Find.TickManager.CurTimeSpeed.ToString(); } catch { return "Unknown"; }
        }

        private static bool IsPaused()
        {
            try { return Find.TickManager.Paused; } catch { return false; }
        }

        // ------- 逐字段兜底（任何 API 变动都不至于让请求整体失败）-------
        private static string Safe(Func<string> f)
        {
            try { return f() ?? ""; } catch { return ""; }
        }

        private static float SafeF(Func<float> f)
        {
            try { return f(); } catch { return 0f; }
        }
    }
}
