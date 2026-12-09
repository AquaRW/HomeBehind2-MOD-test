// HB2EnemyLevelCap — 归家异途2 敌人等级上限锁定
// Unity 2017.4.30f1 / Mono x64 / BepInEx 5.4.x
//
// 背景（IL 实证）:
//   敌人等级由 ReGameController.HeroGenerator 内产生：
//       int lvTarget = Max(0, RoundToInt(Random.Range(dangerLv*1.35f, dangerLv*1.65f)));
//       for (i=0;i<lvTarget;i++) RePlayer.Instance.LevelUp(hd, false);
//   RePlayer.LevelUp 本身不会检查 GlobalData.MaxLv，所以区域强度涨上去之后
//   敌人等级可以远超玩家的 30 级上限（危险度 25 时约 34~41 级）。
//
// 本 MOD 只做一件事：在敌人生成完成后，把等级夹到配置的上限（默认 35）。
//   * 不改玩家上限（仍由游戏自己的 GlobalData.MaxLv = 30 控制）
//   * 不改敌人数量 / 属性 / 装备 / 血量 / 掉落，只压等级
//   * 四个 HeroGenerator 重载最终都汇聚到 (int,bool,string,float) 这一个，
//     所以只补这一个即可覆盖全部生成路径（地图敌人、车队、剧情增援等）

using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace HB2EnemyLevelCap
{
    [BepInPlugin(GUID, NAME, VERSION)]
    public class EnemyLevelCapPlugin : BaseUnityPlugin
    {
        public const string GUID = "com.aquaregia.hb2.enemylevelcap";
        public const string NAME = "HB2 Enemy Level Cap";
        public const string VERSION = "1.0.0";

        internal static ManualLogSource Log;
        internal static ConfigEntry<int> CfgCap;
        internal static ConfigEntry<bool> CfgLog;

        static int _clampedCount;

        private Harmony _harmony;

        private void Awake()
        {
            Log = Logger;

            CfgCap = Config.Bind("General", "EnemyLevelCap", 35,
                "敌人等级上限。生成时超过该值的敌人会被压到该值（默认 35）。");
            CfgLog = Config.Bind("General", "LogClamped", true,
                "前若干次压制时在日志里记录一行，方便确认生效。");

            _harmony = new Harmony(GUID);
            try
            {
                _harmony.PatchAll(typeof(EnemyLevelCapPlugin).Assembly);
                Log.LogInfo($"[Harmony] 补丁已应用");
            }
            catch (Exception e) { Log.LogError("[Harmony] 补丁失败: " + e); }

            Log.LogInfo($"=== {NAME} v{VERSION} ===  敌人等级上限 = {CfgCap.Value}");
            Log.LogInfo("只影响之后新生成的敌人；已在场上的敌人保持原等级。");
        }

        private void OnDestroy() { try { _harmony?.UnpatchSelf(); } catch { } }

        internal static void ApplyCap(HeroData hd, bool isNPC)
        {
            if (!isNPC || hd == null) return;
            int cap = Mathf.Clamp(CfgCap.Value, 1, 999);
            if (hd.lv <= cap) return;

            int old = hd.lv;
            hd.lv = cap;

            // 等级变了必须同步经验门槛，否则经验条/升级判定会错位
            try
            {
                hd.maxExp = hd.GetMaxExp();
                if (hd.exp > hd.maxExp) hd.exp = hd.maxExp;
            }
            catch { }

            if (CfgLog.Value && _clampedCount < 20)
            {
                _clampedCount++;
                Log.LogInfo($"[Cap] 敌人等级 {old} → {cap}  ({hd.name}, 职业 {hd.jobName})");
            }
        }
    }

    /// 敌人生成唯一实现：另外 3 个重载最终都会调用它
    [HarmonyPatch(typeof(ReGameController), "HeroGenerator",
        new[] { typeof(int), typeof(bool), typeof(string), typeof(float) })]
    internal static class Patch_HeroGenerator
    {
        static void Postfix(HeroData __result, bool isNPC)
        {
            try { EnemyLevelCapPlugin.ApplyCap(__result, isNPC); }
            catch (Exception e) { EnemyLevelCapPlugin.Log?.LogError("[Cap] " + e.Message); }
        }
    }
}
