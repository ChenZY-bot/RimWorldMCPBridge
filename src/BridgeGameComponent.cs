using System;
using UnityEngine;
using Verse;

namespace RimWorldMCPBridge
{
    /// <summary>
    /// P0/P2 组件：
    ///  - FillComponents 可能创建多个实例；服务只启动一次，队列消费允许多实例（ConcurrentQueue 不会重复执行）。
    ///  - Update 每帧跑（暂停也跑），在主线程消费请求队列。
    ///  - 关键：RimWorld 用 Prefs.RunInBackground 控制 Unity 的 runInBackground，
    ///    默认 false 时窗口失焦就会停 Update → 主线程泵停摆。这里强制打开并在每帧兜底。
    /// </summary>
    public class BridgeGameComponent : GameComponent
    {
        private static bool serverStarted;
        private static int framesSeen;

        public BridgeGameComponent()
        {
            EnsureServer();
        }

        public BridgeGameComponent(Game game)
        {
            // Game.FillComponents() 用 Activator.CreateInstance(type, game) 实例化。
            EnsureServer();
        }

        private static void EnsureServer()
        {
            if (serverStarted) return;
            serverStarted = true;
            BridgeFileLog.Write("component created; starting server");
            BridgeServer.Start();
        }

        public override void GameComponentUpdate()
        {
            // Prefs 在加载偏好时会覆盖 Unity 标志，所以每帧兜底一次（开销只是一个 bool 比较）。
            if (!Application.runInBackground)
            {
                try { Application.runInBackground = true; } catch { }
            }

            // 每帧最多消费 8 条；多个实例同时泵也不会重复执行同一条请求。
            BridgeHub.Pump(8);

            // 独立于泵的健康指示：即使没有请求，也能从文件日志确认 Update 在跑。
            if (++framesSeen % 600 == 0)
                BridgeFileLog.Write("update alive state=" + Current.ProgramState
                                    + " tick=" + (Find.TickManager != null ? Find.TickManager.TicksGame : -1));
        }

        public override void ExposeData()
        {
            // 不持久化任何字段；组件存在与否只影响"本存档是否用过桥"。
        }
    }

    [StaticConstructorOnStartup]
    public static class BridgeBootstrap
    {
        static BridgeBootstrap()
        {
            // RimWorld 的 Prefs.RunInBackground 默认 false：UI 里对应"后台运行"。
            // 不打开它，切到别的窗口就会停 Update，主线程泵随之停摆（P2 实测踩到）。
            try
            {
                Prefs.RunInBackground = true;
                Application.runInBackground = true;
            }
            catch { }
            Log.Message("[RWMCP] bootstrap ok, Prefs.RunInBackground=" + Prefs.RunInBackground);
            BridgeFileLog.Write("bootstrap ok; prefs.runInBackground=" + Prefs.RunInBackground
                                + " unity.runInBackground=" + Application.runInBackground);
        }
    }
}
