// HB2GambleHack — 归家异途2 老虎机破解 v0.1.0
// Unity 2017.4.30f1 / Mono x64 / BepInEx 5.4.x / HarmonyX
//
// ==================================================================
// 做什么
//   自动售货机的赌博（老虎机）里，把前两列滚出来的图案强制锁成同一个数字。
//   这样「三连」的概率从 1/12³ = 1/1728（约 0.06%）变成 1/12（约 8.3%），提高 12 倍；
//   同时所有「出现 2 个相同图案」的奖励也一起变容易（因为它们不再需要第三列配合）。
//
// ========================= 机制依据（IL 实证） =========================
//   GambleController.Init():
//       for (i = 0; i < m_ScrollArr.Length; i++)              // 3 列
//           m_ScrollArr[i].GetComponent<GambleScrollColumn>()
//                        .scrollIndex = Random.Range(0, 12);   // 每列 12 种图案，均匀随机
//
//   GambleScrollColumn.FixedUpdate():
//       滚轮一直转，m_CurrSprIndex = (m_MoveNum + 1) % 12
//       直到 m_CurrSprIndex == scrollIndex 才停下
//
//   GambleController.ReturnToStop()（协程，收集三列最终 index 后查表）：
//       result[0..2] 三列图案编号
//       三列相同        → 按图案赔 ×20 / ×40 / ×60 / ×80 / ×125 / ×20 / ×250（图案 0~6）
//                         图案 7~11 三连只点大奖框，赔率 ×1
//       不三列相同时    → 图案 5 出现 1 个 ×2.5、2 个 ×5
//       图案 7 ≥2 个    → 给装备（Random(0,3)：武器 / 护甲 / 饰品）
//       图案 8/9/10/11 ≥2 个 → ×5 或 ×25，分别给 材料 / 石油 / 补给 / 药品
//
//   所以只要在 Init() 之后改 scrollIndex，滚轮会老老实实停在指定图案上，
//   赔率表、判定逻辑一个字都不用碰。
//
// UI：只在赌博界面打开时，显示在面板标题栏右侧的位置（比例可配）。
// ==================================================================

using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace HB2GambleHack
{
    [BepInPlugin(GUID, NAME, VERSION)]
    public class GambleHackPlugin : BaseUnityPlugin
    {
        public const string GUID = "com.aquaregia.hb2.gamblehack";
        public const string NAME = "HB2 Gamble Hack";
        public const string VERSION = "0.1.0";

        internal static ManualLogSource Log;

        internal static ConfigEntry<bool> CfgEnabled;
        internal static ConfigEntry<bool> CfgVerbose;
        internal static ConfigEntry<float> CfgAnchorX;
        internal static ConfigEntry<float> CfgAnchorY;
        internal static ConfigEntry<float> CfgWidthRatio;
        internal static ConfigEntry<float> CfgHeightRatio;

        internal static int HackCount;

        private Harmony _harmony;

        private void Awake()
        {
            Log = Logger;

            CfgEnabled = Config.Bind("Hack", "Enabled", false,
                "老虎机破解开关（屏幕上的按钮，与面板双向同步）。开启后前两列图案强制相同，三连概率 ×12");
            CfgVerbose = Config.Bind("Debug", "Verbose", false, "每次开局打印锁定的图案编号");

            CfgAnchorX = Config.Bind("UI", "AnchorXRatio", 0.538f,
                "按钮左边缘位置（屏幕宽度的比例）。默认 0.538 落在赌博面板标题栏右侧");
            CfgAnchorY = Config.Bind("UI", "AnchorYRatio", 0.170f,
                "按钮上边缘位置（屏幕高度的比例）");
            CfgWidthRatio = Config.Bind("UI", "WidthRatio", 0.155f, "按钮宽度（屏幕宽度比例）");
            CfgHeightRatio = Config.Bind("UI", "HeightRatio", 0.045f, "按钮高度（屏幕高度比例）");

            LogRngInfo();

            _harmony = new Harmony(GUID);
            try
            {
                var init = AccessTools.Method(typeof(GambleController), "Init", Type.EmptyTypes);
                if (init != null)
                {
                    _harmony.Patch(init, postfix: new HarmonyMethod(typeof(Patches), nameof(Patches.InitPostfix)));
                    Log.LogInfo("[Hook] GambleController.Init -> 前两列锁定");
                }
                else Log.LogError("[Hook] 找不到 GambleController.Init");
            }
            catch (Exception e) { Log.LogError("[Hook] 补丁失败: " + e); }

            Log.LogInfo($"=== {NAME} v{VERSION} 就绪（赌博界面打开时显示按钮）===");
        }

        private void OnDestroy() => _harmony?.UnpatchSelf();

        static void LogRngInfo()
        {
            try
            {
                Log.LogInfo("[Info] 每列 12 种图案（scrollIndex 0~11），原版三连概率 1/1728 ≈ 0.058%，" +
                            "破解后 1/12 ≈ 8.3%");
            }
            catch { }
        }

        // ============================================================ 界面状态
        /// 赌博面板是否打开（GambleController 挂在赌博面板上）
        internal static bool GambleOpen()
        {
            try
            {
                var gc = GambleController.Instance;
                return gc != null && gc.gameObject.activeInHierarchy;
            }
            catch { return false; }
        }

        // ============================================================ UI
        private void OnGUI()
        {
            if (!GambleOpen()) return;

            float w = Screen.width * CfgWidthRatio.Value;
            float h = Screen.height * CfgHeightRatio.Value;
            float x = Mathf.Clamp(Screen.width * CfgAnchorX.Value, 0f, Screen.width - w);
            float y = Mathf.Clamp(Screen.height * CfgAnchorY.Value, 0f, Screen.height - h);
            var area = new Rect(x, y, w, h);

            int fs = Mathf.Clamp(Mathf.RoundToInt(h * 0.46f), 9, 40);
            GUI.skin.button.fontSize = fs;
            GUI.skin.button.alignment = TextAnchor.MiddleCenter;

            var oc = GUI.backgroundColor;
            GUI.backgroundColor = CfgEnabled.Value
                ? new Color(0.45f, 0.95f, 0.45f)
                : new Color(0.72f, 0.72f, 0.72f);

            GUILayout.BeginArea(area);
            bool cur = CfgEnabled.Value;
            bool nv = GUILayout.Toggle(cur,
                cur ? "老虎机已破解" : "老虎机未破解",
                "Button", GUILayout.Width(w), GUILayout.Height(h));
            if (nv != cur) CfgEnabled.Value = nv;
            GUILayout.EndArea();

            GUI.backgroundColor = oc;
        }

        // ============================================================ 补丁
        internal static class Patches
        {
            /// Init() 里给三列各掷一次 Random.Range(0,12)，
            /// 这里在它执行完之后把第 2 列改成和第 1 列相同。
            public static void InitPostfix(UIScrollView[] ___m_ScrollArr)
            {
                try
                {
                    if (!CfgEnabled.Value) return;
                    if (___m_ScrollArr == null || ___m_ScrollArr.Length < 2) return;

                    var c0 = ___m_ScrollArr[0] != null ? ___m_ScrollArr[0].GetComponent<GambleScrollColumn>() : null;
                    var c1 = ___m_ScrollArr[1] != null ? ___m_ScrollArr[1].GetComponent<GambleScrollColumn>() : null;
                    if (c0 == null || c1 == null) return;

                    c1.scrollIndex = c0.scrollIndex;
                    HackCount++;
                    if (CfgVerbose.Value)
                        Log?.LogInfo($"[Hack] 前两列锁定为 pattern={c0.scrollIndex}（第三列 {GetThird(___m_ScrollArr)} 随机）");
                }
                catch (Exception e) { Log?.LogWarning("[Hack] " + e.Message); }
            }

            static string GetThird(UIScrollView[] arr)
            {
                try
                {
                    if (arr.Length < 3 || arr[2] == null) return "?";
                    var c2 = arr[2].GetComponent<GambleScrollColumn>();
                    return c2 != null ? c2.scrollIndex.ToString() : "?";
                }
                catch { return "?"; }
            }
        }
    }
}
