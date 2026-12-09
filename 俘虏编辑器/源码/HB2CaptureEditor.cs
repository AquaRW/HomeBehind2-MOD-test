// HB2CaptureEditor — 归家异途2 俘虏编辑器 (v1.0.0)
// Unity 2017.4.30f1 / Mono x64 / BepInEx 5.4.x
//
// 功能一：修改战斗中捕获敌人的基础概率（0~100%，按钮 + 数字直输）
// 功能二：开关——"打包俘虏"：一次判定决定全队，成功则敌方全体入队，失败则一个都不入队
//
// 机制依据（IL 实证）:
//   CountMaxCaptureRate() = 0.3 + bossLv*0.05 + 战术上限加成 + 队伍加成
//                           （政府军精锐 maxEnemyStrength 生效时直接 0 = 不可俘虏）
//   CountCaptureRate()    = Min(上限, 0.01 + bossLv*0.01 + totalCaptureTime*0.003
//                                     + 战术加成 + 队伍加成)；剧情 mustCapture 时 = 1
//   PlayerWin：final = CountCaptureRate() + extraFailCaptureRate + 伤势加成
//              success = Random.value <= final
//              成功分支 RemoveAt 掉除被俘者外的所有敌人，然后弹「幸存者」事件
//   事件链：幸存者(急救/解脱/不管) → 急救成功 → ManageCaptureEvent(招募/押送/处决/给武器换自由)
//           「招募」= LocalEventController.RecruitDipTarget → RePlayer.GetHero(hd, true)
//           GetHero 会：isNPC=false, heros.Add, backup.Add, 把装备收进背包, ForceAlive
//           （注意：不占 formation 的 4 个出战位，这才是正确的入队通道）
//   事件结束的公共出口：LocalEventController.EventEnd()（游戏内 70+ 流程都调它）

using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace HB2CaptureEditor
{
    public enum RateMode { Off = 0, AtLeast = 1, Fixed = 2 }

    internal static class CaptureLogic
    {
        public static float Target => Mathf.Clamp(CharEditorBridge.CfgRatePercent.Value, 0, 100) / 100f;

        public static float AdjustMax(float native)
        {
            var mode = CharEditorBridge.CfgMode.Value;
            bool allowElite = CharEditorBridge.CfgAllowElite.Value;

            if (native <= 0f)                       // 0 = 不可俘虏（政府军精锐）
            {
                if (!allowElite) return 0f;
                return mode == RateMode.Off ? Mathf.Max(0.3f, Target) : Target;
            }
            if (mode == RateMode.Off) return native;
            if (mode == RateMode.Fixed) return Target;
            return Mathf.Max(native, Target);
        }

        public static float AdjustRate(float native)
        {
            var mode = CharEditorBridge.CfgMode.Value;
            bool allowElite = CharEditorBridge.CfgAllowElite.Value;

            if (native >= 1f) return native;        // mustCapture 强制俘虏，不覆盖
            if (native <= 0f)
            {
                if (!allowElite) return 0f;
                return mode == RateMode.Off ? Mathf.Max(0.01f, Target) : Target;
            }
            if (mode == RateMode.Off) return native;
            if (mode == RateMode.Fixed) return Target;
            return Mathf.Max(native, Target);
        }
    }

    [BepInPlugin(GUID, NAME, VERSION)]
    public class CharEditorBridge : BaseUnityPlugin
    {
        public const string GUID = "com.aquaregia.hb2.captureeditor";
        public const string NAME = "HB2 Capture Editor";
        public const string VERSION = "1.0.0";

        internal static ManualLogSource Log;
        internal static ConfigEntry<KeyCode> CfgHotkey;
        internal static ConfigEntry<int> CfgRatePercent;
        internal static ConfigEntry<RateMode> CfgMode;
        internal static ConfigEntry<bool> CfgAllowElite;
        internal static ConfigEntry<bool> CfgPackCapture;

        // UI
        bool _show;
        Rect _win = new Rect(140, 90, 580, 470);
        static readonly string[] ModeLabels = { "关闭", "下限", "固定" };

        static List<HeroData> _snapshot;

        private Harmony _harmony;

        private void Awake()
        {
            Log = Logger;
            CfgHotkey = Config.Bind("UI", "Hotkey", KeyCode.F8, "打开/关闭俘虏编辑器");
            CfgRatePercent = Config.Bind("Capture", "BaseRatePercent", 30,
                "基础俘虏概率（0~100）。下限模式=至少这么高；固定模式=就是这个值");
            CfgMode = Config.Bind("Capture", "RateMode", RateMode.Off,
                "概率模式：Off=不改游戏原值, AtLeast=至少为设定值, Fixed=固定为设定值");
            CfgAllowElite = Config.Bind("Capture", "AllowEliteCapture", false,
                "允许俘虏政府军精锐（原版这类部队概率恒为 0）");
            CfgPackCapture = Config.Bind("Capture", "PackCapture", false,
                "打包俘虏：一次判定决定全队——事件里成功招募则敌方全体入队，否则一个都不入队");

            _harmony = new Harmony(GUID);
            try
            {
                _harmony.PatchAll(typeof(CharEditorBridge).Assembly);
                Log.LogInfo("[Harmony] 补丁已应用");
            }
            catch (Exception e) { Log.LogError("[Harmony] 失败: " + e); }

            Log.LogInfo($"=== {NAME} v{VERSION} ===  热键 {CfgHotkey.Value}");
            Log.LogInfo($"概率模式={CfgMode.Value}  概率={CfgRatePercent.Value}%  打包俘虏={CfgPackCapture.Value}");
        }

        private void OnDestroy() { try { _harmony?.UnpatchSelf(); } catch { } }

        private void Update()
        {
            if (Input.GetKeyDown(CfgHotkey.Value)) _show = !_show;
        }

        private void OnGUI()
        {
            if (!_show) return;
            _win = GUILayout.Window(0x48433231, _win, DrawWindow, $"{NAME} v{VERSION}   [{CfgHotkey.Value}] 开关");
        }

        private void DrawWindow(int id)
        {
            GUILayout.Label("—— 当前战斗 ——");
            try
            {
                var fc = FightController.Instance;
                if (fc == null || fc.EnemyArmy == null)
                {
                    GUILayout.Label("未在战斗中。配置会保留，进入战斗后自动生效。");
                }
                else
                {
                    int count = fc.EnemyArmy.npcFormation != null ? fc.EnemyArmy.npcFormation.Count : 0;
                    float cur = 0f, max = 0f, pity = 0f;
                    try { cur = fc.CountCaptureRate(); max = fc.CountMaxCaptureRate(); } catch { }
                    try { pity = ReGameController.Instance.worldData.extraFailCaptureRate; } catch { }
                    GUILayout.Label($"敌人数量 {count}    敌人等级 {fc.EnemyArmy.bossLv}    {(fc.EnemyArmy.mustCapture ? "【剧情强制俘虏】" : "")}");
                    GUILayout.Label($"当前概率 {cur * 100f:0.#}%    概率上限 {max * 100f:0.#}%    失败保底 +{pity * 100f:0.#}%");
                }
            }
            catch (Exception e) { GUILayout.Label("读取失败: " + e.Message); }

            GUILayout.Space(6);
            GUILayout.Label("—— 概率设置 ——");

            GUILayout.BeginHorizontal();
            GUILayout.Label("模式", GUILayout.Width(46));
            for (int i = 0; i < ModeLabels.Length; i++)
            {
                bool sel = (int)CfgMode.Value == i;
                if (GUILayout.Toggle(sel, ModeLabels[i], "Button", GUILayout.Width(70)) && !sel)
                    CfgMode.Value = (RateMode)i;
            }
            GUILayout.Label(CfgMode.Value == RateMode.Off ? "（不修改游戏原值）"
                          : CfgMode.Value == RateMode.AtLeast ? "（概率不低于设定值）"
                          : "（概率固定为设定值）", GUILayout.Width(210));
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("基础概率", GUILayout.Width(60));
            if (GUILayout.Button("-10", GUILayout.Width(38))) SetRate(CfgRatePercent.Value - 10);
            if (GUILayout.Button("-1", GUILayout.Width(32))) SetRate(CfgRatePercent.Value - 1);
            GUILayout.Label($"{CfgRatePercent.Value}%", GUILayout.Width(56));
            if (GUILayout.Button("+1", GUILayout.Width(32))) SetRate(CfgRatePercent.Value + 1);
            if (GUILayout.Button("+10", GUILayout.Width(38))) SetRate(CfgRatePercent.Value + 10);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Space(64);
            for (int i = 0; i < 5; i++)
            {
                int v = i * 25;
                if (GUILayout.Button(v + "%", GUILayout.Width(48))) SetRate(v);
            }
            GUILayout.Label("点百分比快捷按钮或 ±1 / ±10 调节", GUILayout.Width(230));
            GUILayout.EndHorizontal();

            GUILayout.Space(4);
            bool elite = CfgAllowElite.Value;
            if (GUILayout.Toggle(elite, " 允许俘虏政府军精锐（原版这类部队概率恒为 0）", GUILayout.Width(420)) != elite)
                CfgAllowElite.Value = !elite;

            GUILayout.Space(8);
            GUILayout.Label("—— 打包俘虏 ——");
            bool pack = CfgPackCapture.Value;
            if (GUILayout.Toggle(pack, " 一次判定决定全队（成功则全体入队，失败则全不入队）", GUILayout.Width(420)) != pack)
                CfgPackCapture.Value = !pack;

            GUILayout.Label("规则：战斗胜利时若俘虏判定成功 → 弹出原版「幸存者」事件（只有 1 个）；");
            GUILayout.Label("      你在事件里最终【招募】了他 → 敌方全体一起入队；");
            GUILayout.Label("      急救失败 / 处决 / 押送革命军 / 让他自生自灭 → 一个都不入队。");
            GUILayout.Space(2);
            PackCapture.DrawStatus();

            GUILayout.Space(8);
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            if (GUILayout.Button($"关闭面板 ({CfgHotkey.Value})", GUILayout.Width(150), GUILayout.Height(24))) _show = false;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUI.DragWindow(new Rect(0, 0, 10000, 22));
        }

        private static void SetRate(int v)
        {
            CfgRatePercent.Value = Mathf.Clamp(v, 0, 100);
        }

        // ======================================================== 打包俘虏
        internal static void SnapshotEnemies(FightController fc)
        {
            _snapshot = null;
            if (!CfgPackCapture.Value) return;
            try
            {
                var list = fc != null && fc.EnemyArmy != null ? fc.EnemyArmy.npcFormation : null;
                if (list == null || list.Count <= 1) return;
                _snapshot = new List<HeroData>(list);
            }
            catch (Exception e) { Log?.LogError("[Pack] 快照失败: " + e.Message); }
        }

        internal static void FinishBattle(FightController fc)
        {
            var snap = _snapshot;
            _snapshot = null;
            if (snap == null || snap.Count <= 1) return;
            if (!CfgPackCapture.Value) return;

            try
            {
                var army = fc != null ? fc.EnemyArmy : null;
                var list = army != null ? army.npcFormation : null;
                if (list == null || list.Count != 1) return;      // 判定失败 → 什么都不做

                HeroData captive = list[0];
                var extras = new List<HeroData>();
                foreach (var hd in snap)
                    if (hd != null && !ReferenceEquals(hd, captive)) extras.Add(hd);
                if (extras.Count == 0) return;

                PackCapture.Arm(captive, extras);
            }
            catch (Exception e) { Log?.LogError("[Pack] arm: " + e.Message); }
        }
    }

    /// 打包判定：等「幸存者」事件真正结束，看那个俘虏有没有进队伍
    internal static class PackCapture
    {
        static HeroData _captive;
        static List<HeroData> _extras;
        static bool _armed;

        internal static string Status = "空闲";

        public static void Arm(HeroData captive, List<HeroData> extras)
        {
            _captive = captive;
            _extras = extras;
            _armed = true;
            Status = $"等待事件结果（俘虏 {captive.name}，待收编 {extras.Count} 人）";
            CharEditorBridge.Log?.LogInfo($"[Pack] 已锁定目标：{captive.name}（{captive.jobName} Lv{captive.lv}），全队共 {extras.Count + 1} 人待定");
        }

        /// LocalEventController.EventEnd() 的 Postfix 驱动
        public static void OnEventEnd()
        {
            if (!_armed) return;
            _armed = false;

            var captive = _captive;
            var extras = _extras;
            _captive = null;
            _extras = null;

            try
            {
                bool joined = InTeam(captive);
                if (!joined)
                {
                    Status = "上次判定失败：全队未入队";
                    CharEditorBridge.Log?.LogInfo("[Pack] 事件结果不是招募 → 本次全队均不入队");
                    return;
                }

                var rp = RePlayer.Instance;
                if (rp == null || rp.PlayerData == null) { Status = "失败：读不到玩家数据"; return; }

                int ok = 0;
                foreach (var hd in extras)
                {
                    if (hd == null) continue;
                    try
                    {
                        rp.GetHero(hd, false);          // 与「招募」完全同一条通道
                        try { rp.CountArmyInfo(hd, true); } catch { }
                        ok++;
                        if (ok <= 10) CharEditorBridge.Log?.LogInfo($"[Pack] 收编 {hd.name}（{hd.jobName} Lv{hd.lv} 品质{hd.star}）");
                    }
                    catch (Exception e) { CharEditorBridge.Log?.LogError($"[Pack] {hd?.name} 入队失败: {e.Message}"); }
                }

                try { var hl = HeroList.Instance; if (hl != null) hl.gridDirty = true; } catch { }
                Status = $"判定成功：本次共收编 {ok + 1} 人";
                CharEditorBridge.Log?.LogInfo($"[Pack] 招募成功 → 额外收编 {ok} 人（含原本 1 人共 {ok + 1} 人）");
            }
            catch (Exception e)
            {
                Status = "异常: " + e.Message;
                CharEditorBridge.Log?.LogError("[Pack] " + e.Message);
            }
        }

        static bool InTeam(HeroData hd)
        {
            if (hd == null) return false;
            try
            {
                var p = RePlayer.Instance != null ? RePlayer.Instance.PlayerData : null;
                if (p == null) return false;
                if (p.heros != null && p.heros.Contains(hd)) return true;
                if (p.backup != null && p.backup.Contains(hd)) return true;
            }
            catch { }
            return false;
        }

        public static void DrawStatus()
        {
            GUILayout.Label("状态：" + Status);
        }
    }

    // ================================================================= 补丁
    [HarmonyPatch(typeof(FightController), "CountMaxCaptureRate")]
    internal static class Patch_MaxRate
    {
        static void Postfix(ref float __result)
        {
            try { __result = CaptureLogic.AdjustMax(__result); }
            catch (Exception e) { CharEditorBridge.Log?.LogError("[Rate] max: " + e.Message); }
        }
    }

    [HarmonyPatch(typeof(FightController), "CountCaptureRate")]
    internal static class Patch_Rate
    {
        static void Postfix(ref float __result)
        {
            try { __result = CaptureLogic.AdjustRate(__result); }
            catch (Exception e) { CharEditorBridge.Log?.LogError("[Rate] cur: " + e.Message); }
        }
    }

    [HarmonyPatch(typeof(FightController), "PlayerWin")]
    internal static class Patch_PlayerWin
    {
        static void Prefix(FightController __instance)
        {
            try { CharEditorBridge.SnapshotEnemies(__instance); }
            catch (Exception e) { CharEditorBridge.Log?.LogError("[Pack] prefix: " + e.Message); }
        }

        static void Postfix(FightController __instance)
        {
            try { CharEditorBridge.FinishBattle(__instance); }
            catch (Exception e) { CharEditorBridge.Log?.LogError("[Pack] postfix: " + e.Message); }
        }
    }

    [HarmonyPatch(typeof(LocalEventController), "EventEnd")]
    internal static class Patch_EventEnd
    {
        static void Postfix()
        {
            try { PackCapture.OnEventEnd(); }
            catch (Exception e) { CharEditorBridge.Log?.LogError("[Pack] end: " + e.Message); }
        }
    }
}
