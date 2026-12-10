// HB2AutoCollect — 归家异途2 探索资源点自动收集 v0.1.0
// Unity 2017.4.30f1 / Mono x64 / BepInEx 5.4.x / HarmonyX
//
// ==================================================================
// 做什么
//   室外横版探索：走到附近自动收取地图上的资源点（陷阱不点）
//   室内房间  ：自动收取家具容器，上锁的自动完美开锁
//   效果与手点完全一致 —— 因为不是重写发放逻辑，而是替玩家调用游戏自己的
//   PickUp.OnMouseDown() / Furniture.OnMouseDown() / LittleLockController.LockButtonClicked()，
//   所以物品飞入动画、音效、角色台词、成就计数、装备生成全部走原生代码。
//
// ========================= 机制依据（IL 实证） =========================
// 【室外 PickUp.OnMouseDown】
//   1. UICamera.Raycast(Input.mousePosition) 命中 UI → 直接返回  ← 自动点击要放行
//   2. FightController.fightState != 0 → 返回
//   3. |pickup.x − PlayerArmy.x| >= 1 → "太远了"
//   4. room != null && !OneRoomController.doorOpened → "得先进入房间才行"
//   5. pickupData.clickTime > 1 → clickTime-- 后返回（需要连点）
//   6. clickExplodeDamage != 0 → 爆炸 + BigFailPunishment(1,1)
//        → FormationTakeDamage(Random(5+1.5*dangerLv, 15+1.5*dangerLv))
//   7. 按 itemLimit / resource.sourceID 发放
//
// 【室内 Furniture.OnMouseDown】
//   1. UICamera.Raycast 命中 UI → 返回
//   2. fightState == 2 → 返回
//   3. clickItemGet == true（已取过）→ 返回
//   4. clickGetItem.Length <= 0 → 返回            ← 装饰性家具，不可点
//   5. roomBelong 的 doorOpened == false → "得先进入房间才行"
//   6. |家具.x − player.x| >= 1 → "太远了"
//   7. locked → LittleLockController.StartOpenLock(this)；否则 → FurnitureGetItem()
//
// 【开锁 LittleLockController.LockButtonClicked】
//   绿区中心 = lockSuccessBar.localEulerAngles.z + fillAmount × 0.5 × 360
//   圆周距离(指针, 绿区中心) / 360 <= fillAmount × 0.5  →  成功拿东西
//   失败 → Furniture.DisalbeFurniture()  容器作废（东西永久拿不到）
//
// 【预制体池实测（AreaGameController.pickupPrefabs，23 种）】
//   只有 bombbox 一个陷阱（clickExplode=10）；ironbox 需要点 4 次（clickTime=4）
//
// 热键 F11 开关面板（F12 留给 Steam 截图）。默认「干跑模式」，只记录不动作。

using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace HB2AutoCollect
{
    [BepInPlugin(GUID, NAME, VERSION)]
    public class AutoCollectPlugin : BaseUnityPlugin
    {
        public const string GUID = "com.aquaregia.hb2.autocollect";
        public const string NAME = "HB2 Auto Collect";
        public const string VERSION = "0.2.1";

        internal static ManualLogSource Log;

        internal static ConfigEntry<bool> CfgEnabled;
        internal static ConfigEntry<bool> CfgDryRun;
        internal static ConfigEntry<bool> CfgAutoUnlock;
        internal static ConfigEntry<bool> CfgVerbose;
        internal static ConfigEntry<float> CfgReach;
        internal static ConfigEntry<int> CfgScanMs;
        internal static ConfigEntry<int> CfgClickMs;
        internal static ConfigEntry<float> CfgAnchorX;
        internal static ConfigEntry<float> CfgAnchorY;

        /// 为真时 UICamera.Raycast 一律返回 false（自动点击瞬间放行）
        internal static bool ForceRaycastPass;

        static MethodInfo MI_PickupDown, MI_FurnDown, MI_LockClick;

        // ---------------- 运行状态 ----------------
        float _nextScan;
        float _nextClick;
        readonly List<PickUp> _pickups = new List<PickUp>();
        readonly List<Furniture> _furns = new List<Furniture>();

        internal static int StatClicked, StatTrap, StatDoor, StatFight, StatLockOk;
        string _lastAction = "";

        private void Awake()
        {
            Log = Logger;

            CfgEnabled = Config.Bind("General", "Enabled", false,
                "自动收集开关（屏幕上常驻的两个按钮之一，与面板双向同步）");
            CfgAutoUnlock = Config.Bind("Lock", "AutoUnlock", true,
                "自动开锁开关：指针进绿区的那一帧替你点击（原版判定失败会让容器作废，自动比手点更保险）");
            CfgDryRun = Config.Bind("General", "DryRun", false,
                "干跑模式：只把「本来会点哪个点」写进日志，不真的点击。排查用，界面上不显示");
            CfgVerbose = Config.Bind("Debug", "Verbose", false, "每次点击都写一条日志（默认只在开锁/异常时写）");
            CfgReach = Config.Bind("General", "Reach", 0.99f,
                "收集距离：|点的X − 玩家X| 小于该值才动手（原版点击要求 < 1.0，不要超过 1）");
            CfgScanMs = Config.Bind("General", "ScanIntervalMs", 200, "扫描场景的间隔（毫秒）");
            CfgClickMs = Config.Bind("General", "ClickIntervalMs", 80,
                "同一个点的连点间隔（毫秒）。需要多次点击的资源点会按 clickTime 连续点到收取为止");
            CfgAnchorX = Config.Bind("UI", "AnchorXRatio", 0.647f,
                "常驻按钮组的左边缘位置（屏幕宽度的比例，0~1）。默认 0.647 落在右上角靠内的位置");
            CfgAnchorY = Config.Bind("UI", "AnchorYRatio", 0.0f,
                "常驻按钮组的上边缘位置（屏幕高度的比例，0~1）。默认 0 = 贴屏幕最上沿");

            ResolveMethods();

            var h = new Harmony(GUID);
            try
            {
                var raycast = AccessTools.Method(typeof(UICamera), "Raycast", new[] { typeof(Vector3) });
                if (raycast != null)
                {
                    h.Patch(raycast, postfix: new HarmonyMethod(typeof(Patch_Raycast), nameof(Patch_Raycast.Postfix)));
                    Log.LogInfo("[Hook] UICamera.Raycast 放行补丁完成");
                }
                else Log.LogWarning("[Hook] 找不到 UICamera.Raycast");
            }
            catch (Exception e) { Log.LogError("[Hook] " + e); }

            Log.LogInfo($"=== {NAME} v{VERSION} 就绪（按钮常驻屏幕右上角，无需热键）===");
            Log.LogInfo($"启用={CfgEnabled.Value}  干跑={CfgDryRun.Value}  自动开锁={CfgAutoUnlock.Value}  距离<{CfgReach.Value}  连点{CfgClickMs.Value}ms");
        }

        static void ResolveMethods()
        {
            MI_PickupDown = AccessTools.Method(typeof(PickUp), "OnMouseDown");
            MI_FurnDown = AccessTools.Method(typeof(Furniture), "OnMouseDown");
            MI_LockClick = AccessTools.Method(typeof(LittleLockController), "LockButtonClicked");
            Log.LogInfo($"[Hook] 方法解析: PickUp.OnMouseDown={(MI_PickupDown != null)} " +
                        $"Furniture.OnMouseDown={(MI_FurnDown != null)} LockButtonClicked={(MI_LockClick != null)}");
        }

        private void Update()
        {
            // 自动开锁不依赖 Enabled（它是响应式的：你已经把开锁界面打开了才动手）
            if (CfgAutoUnlock.Value && !CfgDryRun.Value) TryAutoUnlock();

            if (!CfgEnabled.Value) return;
            if (Time.unscaledTime < _nextScan) return;
            _nextScan = Time.unscaledTime + Mathf.Max(50, CfgScanMs.Value) / 1000f;

            Scan();
            if (!CfgDryRun.Value) Act();
            else DryRunLog();
        }

        /// 干跑：把「本来会点哪个」写进日志（同一个点只记一次）
        readonly HashSet<int> _dryLogged = new HashSet<int>();
        void DryRunLog()
        {
            try
            {
                var lc = LittleLockController.Instance;
                if (lc != null && lc.targetFurniture != null) return;

                float px = PlayerX();
                float reach = Mathf.Clamp(CfgReach.Value, 0.1f, 0.99f);

                foreach (var p in _pickups)
                {
                    if (p == null || p.clicked) continue;
                    if (IsTrap(p)) continue;
                    if (!DoorOpenPickup(p)) continue;
                    if (Mathf.Abs(p.transform.position.x - px) >= reach) continue;
                    if (!_dryLogged.Add(p.GetInstanceID())) continue;
                    Log.LogInfo($"[DryRun] 会收集 PickUp {SpriteOf(p)} 需点{ClickTimesOf(p)}次 得到 {RewardOf(p)}");
                }
                foreach (var f in _furns)
                {
                    if (f == null || f.clickItemGet || !PayloadOk(f)) continue;
                    if (!DoorOpenFurn(f)) continue;
                    if (Mathf.Abs(f.transform.position.x - px) >= reach) continue;
                    if (!_dryLogged.Add(f.GetInstanceID())) continue;
                    Log.LogInfo($"[DryRun] 会收集 Furniture id={f.furnitureID} locked={f.locked} lockHard={f.lockHard:0.##}");
                }
            }
            catch (Exception e) { Log.LogWarning("[DryRun] " + e.Message); }
        }

        // ============================================================ 扫描
        void Scan()
        {
            _pickups.Clear();
            _furns.Clear();
            try
            {
                var ps = UnityEngine.Object.FindObjectsOfType<PickUp>();
                if (ps != null) foreach (var p in ps) if (p != null) _pickups.Add(p);
                var fs = UnityEngine.Object.FindObjectsOfType<Furniture>();
                if (fs != null) foreach (var f in fs) if (f != null) _furns.Add(f);
            }
            catch (Exception e) { Log.LogWarning("[Scan] " + e.Message); }
        }

        static float PlayerX()
        {
            try { var a = PlayerArmy.Instance; return a != null ? a.transform.position.x : 0f; }
            catch { return 0f; }
        }

        static bool Fighting()
        {
            try { var fc = FightController.Instance; return fc != null && (int)fc.fightState != 0; }
            catch { return false; }
        }

        static bool DoorOpenPickup(PickUp p)
        {
            try
            {
                if (p.room == null) return true;
                var rc = p.room.GetComponent<OneRoomController>();
                return rc == null || rc.doorOpened;
            }
            catch { return false; }
        }

        static bool DoorOpenFurn(Furniture f)
        {
            try
            {
                if (f.roomBelong == null) return true;
                var rc = f.roomBelong.GetComponent<OneRoomController>();
                return rc == null || rc.doorOpened;
            }
            catch { return false; }
        }

        static bool IsTrap(PickUp p)
        {
            try { return p.pickupData != null && Math.Abs(p.pickupData.clickExplodeDamage) > 1e-6f; }
            catch { return false; }
        }

        /// 能不能收（不含距离判断）
        static bool PayloadOk(Furniture f)
        {
            try { return f.clickGetItem != null && f.clickGetItem.Length > 0; }
            catch { return false; }
        }

        // ============================================================ 动作
        /// 正在连点的目标（锁定它，直到收完或离开范围，避免被更近的点打断）
        PickUp _lockPick;
        Furniture _lockFurn;

        static bool PickStillOk(PickUp p, float px, float reach)
        {
            if (p == null || p.clicked) return false;
            if (IsTrap(p)) return false;
            if (!DoorOpenPickup(p)) return false;
            return Mathf.Abs(p.transform.position.x - px) < reach;
        }

        static bool FurnStillOk(Furniture f, float px, float reach)
        {
            if (f == null || f.clickItemGet) return false;
            if (!PayloadOk(f)) return false;
            if (!DoorOpenFurn(f)) return false;
            return Mathf.Abs(f.transform.position.x - px) < reach;
        }

        void Act()
        {
            float px = PlayerX();
            float reach = Mathf.Clamp(CfgReach.Value, 0.1f, 0.99f);

            // ---- 优先处理上锁家具（开锁界面会阻塞其他交互）----
            var lc = LittleLockController.Instance;
            if (lc != null && lc.targetFurniture != null) return;

            // ---- 已锁定的连点目标优先继续（多击点必须一次点完）----
            if (_lockPick != null)
            {
                if (!PickStillOk(_lockPick, px, reach)) _lockPick = null;
                else if (TryClickPick(_lockPick, px)) return;
            }
            if (_lockFurn != null)
            {
                if (!FurnStillOk(_lockFurn, px, reach)) _lockFurn = null;
                else if (TryClickFurn(_lockFurn, px)) return;
            }

            // ---- 没有锁定目标：挑最近的可收点 ----
            PickUp bestPick = null; float bestPickDx = float.MaxValue;
            foreach (var p in _pickups)
            {
                if (p == null || p.clicked) continue;
                if (IsTrap(p)) { StatTrap++; continue; }
                if (!DoorOpenPickup(p)) { StatDoor++; continue; }
                float dx = Mathf.Abs(p.transform.position.x - px);
                if (dx >= reach) continue;
                if (dx < bestPickDx) { bestPickDx = dx; bestPick = p; }
            }

            Furniture bestFurn = null; float bestFurnDx = float.MaxValue;
            foreach (var f in _furns)
            {
                if (f == null || f.clickItemGet) continue;
                if (!PayloadOk(f)) continue;                 // 装饰家具不可点
                if (!DoorOpenFurn(f)) { StatDoor++; continue; }
                float dx = Mathf.Abs(f.transform.position.x - px);
                if (dx >= reach) continue;
                if (dx < bestFurnDx) { bestFurnDx = dx; bestFurn = f; }
            }

            if (Fighting()) { if (bestPick != null || bestFurn != null) StatFight++; return; }
            if (Time.unscaledTime < _nextClick) return;

            if (bestPick != null && TryClickPick(bestPick, px)) return;
            if (bestFurn != null) TryClickFurn(bestFurn, px);
        }

        bool TryClickPick(PickUp p, float px)
        {
            if (Fighting()) return false;
            if (Time.unscaledTime < _nextClick) return false;
            if (!PickStillOk(p, px, Mathf.Clamp(CfgReach.Value, 0.1f, 0.99f))) return false;

            int times = ClickTimesOf(p);
            InvokeOn(MI_PickupDown, p);
            StatClicked++;
            _lockPick = p;                                   // 锁定，后续继续点到收完
            _lastAction = $"PickUp {SpriteOf(p)} Δx={Mathf.Abs(p.transform.position.x - px):0.00} " +
                          $"{(times > 1 ? $"连点中({ClickTimeOf(p)})" : "")}";
            _nextClick = Time.unscaledTime + Mathf.Max(30, CfgClickMs.Value) / 1000f;
            if (CfgVerbose.Value) Log.LogInfo("[Click] " + _lastAction);
            return true;
        }

        bool TryClickFurn(Furniture f, float px)
        {
            if (Fighting()) return false;
            if (Time.unscaledTime < _nextClick) return false;
            if (!FurnStillOk(f, px, Mathf.Clamp(CfgReach.Value, 0.1f, 0.99f))) return false;

            InvokeOn(MI_FurnDown, f);
            StatClicked++;
            _lockFurn = f;
            _lastAction = $"Furniture id={f.furnitureID} Δx={Mathf.Abs(f.transform.position.x - px):0.00} locked={f.locked}";
            _nextClick = Time.unscaledTime + Mathf.Max(30, CfgClickMs.Value) / 1000f;
            if (CfgVerbose.Value) Log.LogInfo("[Click] " + _lastAction);
            return true;
        }

        static void InvokeOn(MethodInfo mi, object target)
        {
            bool old = ForceRaycastPass;
            ForceRaycastPass = true;                        // 放行 UICamera.Raycast
            try { mi?.Invoke(target, null); }
            catch (Exception e) { Log.LogWarning("[Invoke] " + e.InnerException?.Message ?? e.Message); }
            finally { ForceRaycastPass = old; }
        }

        // ============================================================ 自动开锁
        void TryAutoUnlock()
        {
            try
            {
                var lc = LittleLockController.Instance;
                if (lc == null || lc.targetFurniture == null || MI_LockClick == null) return;

                float keyA = lc.keySprite.transform.localEulerAngles.z;
                float barA = lc.lockSuccessBar.transform.localEulerAngles.z;
                float fill = lc.lockSuccessBar.fillAmount;
                float succ = barA + fill * 0.5f * 360f;
                while (succ >= 360f) succ -= 360f;

                float half = fill * 0.5f * 360f;             // 绿区半宽（度）
                float dist = Mathf.Abs(Mathf.DeltaAngle(keyA, succ));
                if (dist > half) return;                     // 还没进绿区

                MI_LockClick.Invoke(lc, null);
                StatLockOk++;
                _lastAction = $"开锁成功 指针{keyA:0.0}° 绿区{succ:0.0}°±{half:0.0}°";
                Log.LogInfo("[Lock] " + _lastAction);
            }
            catch (Exception e) { Log.LogWarning("[Lock] " + (e.InnerException?.Message ?? e.Message)); }
        }

        // ============================================================ 描述
        static string SpriteOf(PickUp p)
        {
            try { return p.pickupData != null ? p.pickupData.spriteName : "?"; }
            catch { return "?"; }
        }

        static int ClickTimeOf(PickUp p)
        {
            try { return p.pickupData != null ? p.pickupData.clickTime : 0; }
            catch { return 0; }
        }

        /// 原版逻辑是 clickTime > 1 才需要多按一次，所以实际点击次数 = Max(1, clickTime)
        static int ClickTimesOf(PickUp p) => Math.Max(1, ClickTimeOf(p));

        static string RewardOf(PickUp p)
        {
            try
            {
                var d = p.pickupData;
                if (d != null && (d.itemLimit == (RewardTypeLimit)32 || d.itemLimit == (RewardTypeLimit)64
                    || d.itemLimit == (RewardTypeLimit)128 || d.itemLimit == (RewardTypeLimit)256))
                    return "装备 rareLv" + d.equipRareLv;
                var r = p.resource;
                if (r == null) return "?";
                if (r.sourceID >= 0)
                {
                    string[] nm = { "金钱","补给","石油","材料","药品","武器","防具","饰品",
                                    "装备","石块","木材","金属","电子元件","随机奖励" };
                    return (r.sourceID < nm.Length ? nm[r.sourceID] : "资源" + r.sourceID) + "×" + r.num.ToString("0.#");
                }
                switch (r.sourceID)
                {
                    case -1: return "情报纸条";
                    case -90: return "战术卡";
                    case -91: return "外交";
                    case -92: return "赌博券";
                    case -93: return "菜谱";
                    case -94: return "车辆蓝图";
                }
                return "特殊" + r.sourceID;
            }
            catch { return "?"; }
        }

        // ============================================================ 常驻按钮
        // 不占热键、没有面板：两个开关直接画在屏幕右上角，随分辨率等比缩放。
        // 位置由配置 AnchorXRatio / AnchorYRatio 控制（屏幕宽高的比例）。
        //
        // 只在正式游玩时显示：公司 logo 动画和主菜单场景里根本没有 ReGameController
        // （已用 IL 确认 StartMenu / StartAnimController 都不引用它），所以拿它当门闸。
        internal static bool InGame()
        {
            try
            {
                var gc = ReGameController.Instance;
                return gc != null && gc.worldData != null;
            }
            catch { return false; }
        }

        private void OnGUI()
        {
            if (!InGame()) return;

            float s = Mathf.Max(0.55f, Screen.height / 1080f);   // 以 1080p 为基准等比缩放
            float w = 258f * s;
            float h = 42f * s;
            float x = Mathf.Clamp(Screen.width * CfgAnchorX.Value, 0f, Screen.width - w);
            float y = Mathf.Clamp(Screen.height * CfgAnchorY.Value, 0f, Screen.height - h);
            var area = new Rect(x, y, w, h);

            int fs = Mathf.Clamp(Mathf.RoundToInt(15f * s), 9, 36);
            GUI.skin.button.fontSize = fs;
            GUI.skin.box.fontSize = fs;
            GUI.skin.box.alignment = TextAnchor.MiddleCenter;
            GUI.skin.button.alignment = TextAnchor.MiddleCenter;

            GUILayout.BeginArea(area, GUI.skin.box);
            GUILayout.BeginHorizontal();
            GUILayout.Space(2f * s);

            float bw = (w - 12f * s) * 0.5f;
            float bh = h - 8f * s;

            var oc = GUI.backgroundColor;
            GUI.backgroundColor = CfgEnabled.Value ? new Color(0.45f, 0.95f, 0.45f) : new Color(0.72f, 0.72f, 0.72f);
            bool e = CfgEnabled.Value;
            bool ne = GUILayout.Toggle(e, e ? "自动收集 ON" : "自动收集 OFF", "Button", GUILayout.Width(bw), GUILayout.Height(bh));
            if (ne != e) CfgEnabled.Value = ne;

            GUI.backgroundColor = CfgAutoUnlock.Value ? new Color(0.45f, 0.85f, 0.95f) : new Color(0.72f, 0.72f, 0.72f);
            bool u = CfgAutoUnlock.Value;
            bool nu = GUILayout.Toggle(u, u ? "自动开锁 ON" : "自动开锁 OFF", "Button", GUILayout.Width(bw), GUILayout.Height(bh));
            if (nu != u) CfgAutoUnlock.Value = nu;
            GUI.backgroundColor = oc;

            GUILayout.EndHorizontal();
            GUILayout.EndArea();
        }

        // ============================================================ 补丁
        internal static class Patch_Raycast
        {
            /// 自动点击的瞬间让 UICamera.Raycast 返回 false：
            /// 原版 OnMouseDown 开头就靠它挡「鼠标停在 UI 上」的误触，
            /// 自动点击时真实鼠标位置可能正好在 UI 上，会被误挡。
            public static void Postfix(ref bool __result)
            {
                if (ForceRaycastPass) __result = false;
            }
        }
    }
}






