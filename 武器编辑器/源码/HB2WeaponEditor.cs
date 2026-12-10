// HB2WeaponEditor — 归家异途2 武器编辑器 v1.0.0
// Unity 2017.4.30f1 / Mono x64 / BepInEx 5.4.x / HarmonyX
//
// ============================ 两个功能 ============================
//
// ① 掉落品质下限（低于下限的提升上来，本来更高的不动）
//    所有武器来源都经过同一个生成器 ReGameController.WeaponGenerator：
//      敌人掉落 FightController.WinTrophies
//      搜索/事件 LocalEventController.SearchForWeapon / GetRandomItem / SearchAmbushCar / BuyWeapon
//      商店     ReGameController.RegenerateShopitem / TempShopUIController.GenerateShopItem
//      赌博     GambleController.ReturnToStop
//      报纸     NewspaperController.EventButtonClicked
//      其它     MissionBagClicked / NormalBuildPlayerArmy / RePlayer.Update
//    所以一个 Postfix 就能全锁。可单独排除「敌人自己装备的武器」（NpcArmy.GenerateNpcData）。
//
// ② 武器词条编辑
//    目标 = 背包里点选的一把武器，或游戏里点开查看详情的那把武器
//    （Postfix QuickDetail.ShowWeaponQuickDetail 自动捕获）。
//    词条按「类型 + 点数」编辑，点数 × heroSpeDataBase[类型].speValue = 实际数值，
//    与原版「每条固定 5 点」完全同构；条数受当前品质的 RareData.maxSpeNum 限制，不允许超。
//
// ========================= 机制依据（IL 实证） =========================
//   WeaponGenerator(treasureLv, bossLv, weaponTypeLimit, identified):
//     rareLv  = 从 6 往下掷（保底 2，可掉 1/0）
//     k       = 0.04 * Random.Range(rareLv-2, rareLv-1)      → 0 品质是负的！
//     伤害/命中/速度/穿透 各 ×(1+k) ×(战利品等级等修正) ×(枪种专属 1.1)
//     points  = Random.Range(rareData[rareLv].pointMin, pointMax+1)
//     ManageSpeBuffByValue(points, speAddData, rareData[rareLv].maxSpeNum)
//     GenerateDam()  →  minDam = baseMinDam, maxDam = baseMaxDam, 各 ×1.05^enhanceLv
//     GenerateEquiSpeName(speAddData)  → speName
//   注意：暴击率/暴击伤害/射击次数/单射发数/使用手数/枪口 都是蓝图固定值，不随机。
//
//   词条分配 ManageSpeBuffByValue：条数 n = Random.Range(Ceil(点数/5), 上限+1)，
//   每条恰好 5 点，类型 = Random.Range(0,26) 等概率且**不去重**（同类型可叠加）。

using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace HB2WeaponEditor
{
    /// 一条词条：类型 + 点数（点数 × speValue = 实际存储值）
    /// 点数可正可负（跳过 0）：正数增益，负数减益；严格模式下按「净额」受品质预算约束
    [Serializable]
    public class AffixPick
    {
        public int type;
        public int points = 5;
    }

    [BepInPlugin(GUID, NAME, VERSION)]
    public class WeaponEditorPlugin : BaseUnityPlugin
    {
        public const string GUID = "com.aquaregia.hb2.weaponeditor";
        public const string NAME = "HB2 Weapon Editor";
        public const string VERSION = "1.2.0";

        internal static ManualLogSource Log;

        // ---------------- 配置 ----------------
        internal static ConfigEntry<KeyCode> CfgHotkey;
        internal static ConfigEntry<int> CfgDropRareLv;      // -1 = 随机（原生）
        internal static ConfigEntry<bool> CfgAffectEnemies;  // 是否也改敌人装备的武器
        internal static ConfigEntry<bool> CfgStrictPoints;   // 词条净额不超品质预算
        internal static ConfigEntry<bool> CfgVerbose;

        // ---------------- 上下文标志 ----------------
        internal static bool InNpcGenerate;
        internal static bool InSpeWeapon;

        // ---------------- 编辑目标 ----------------
        internal static ReWeaponData Target;
        internal static readonly List<AffixPick> Edit = new List<AffixPick>();
        static ReWeaponData _editSource;      // Edit 当前对应哪把武器
        internal static int ForceCount;       // 本次会话锁过几把

        // ---------------- UI ----------------
        bool _show;
        Rect _win = new Rect(170, 70, 620, 660);
        int _page;                            // 0 = 掉落品质, 1 = 武器词条
        bool _typePickerOpen;
        int _pickerRow = -1;                  // 哪一行正在选类型
        Vector2 _typeScroll, _editScroll, _bagScroll;
        internal static string _status = "";
        int _step = 5;                        // 点数步进

        private Harmony _harmony;

        private void Awake()
        {
            Log = Logger;

            CfgHotkey = Config.Bind("UI", "Hotkey", KeyCode.F10, "打开/关闭武器编辑器");
            CfgDropRareLv = Config.Bind("Drop", "MinRareLv", -1,
                "掉落武器品质下限：-1 = 不修改（原生）；0~6 = 低于该品级的武器提升到该品级（本来更高的不动）");
            CfgAffectEnemies = Config.Bind("Drop", "AffectEnemies", false,
                "是否也影响敌人自己装备的武器（开启后敌人也会拿到高于下限的武器）");
            CfgStrictPoints = Config.Bind("Affix", "StrictPoints", true,
                "严格点数：单条 |点数|≤5、净额 |Σ点数| ≤ 该武器品质的预算、条数 ≤ maxSpeNum（可按字面造出游戏原版范围内的武器）");
            CfgVerbose = Config.Bind("Debug", "Verbose", false, "打印每次品质提升的细节");

            LogRareTable();

            _harmony = new Harmony(GUID);
            try
            {
                var tWeaponGen = typeof(ReGameController).GetMethod("WeaponGenerator",
                    new[] { typeof(float), typeof(float), typeof(List<int>), typeof(bool) });
                if (tWeaponGen == null)
                {
                    // 兜底：按名字找第一个 4 参重载
                    foreach (var m in typeof(ReGameController).GetMethods())
                        if (m.Name == "WeaponGenerator" && m.GetParameters().Length == 4) { tWeaponGen = m; break; }
                }
                _harmony.Patch(tWeaponGen, postfix: new HarmonyMethod(typeof(Patches), nameof(Patches.WeaponGenPostfix)));
                Log.LogInfo("[Hook] WeaponGenerator -> 品质下限提升");

                var tNpc = typeof(NpcArmy).GetMethod("GenerateNpcData", Type.EmptyTypes);
                _harmony.Patch(tNpc,
                    prefix: new HarmonyMethod(typeof(Patches), nameof(Patches.NpcPre)),
                    postfix: new HarmonyMethod(typeof(Patches), nameof(Patches.NpcPost)));
                Log.LogInfo("[Hook] NpcArmy.GenerateNpcData -> 敌人豁免标记");

                var tSpe = typeof(MissionController).GetMethod("GetSpeWeapon", new[] { typeof(string) });
                _harmony.Patch(tSpe,
                    prefix: new HarmonyMethod(typeof(Patches), nameof(Patches.SpePre)),
                    postfix: new HarmonyMethod(typeof(Patches), nameof(Patches.SpePost)));
                Log.LogInfo("[Hook] MissionController.GetSpeWeapon -> 剧情武器豁免标记");

                var tDetail = typeof(QuickDetail).GetMethod("ShowWeaponQuickDetail",
                    new[] { typeof(GameObject), typeof(ReWeaponData) });
                _harmony.Patch(tDetail, postfix: new HarmonyMethod(typeof(Patches), nameof(Patches.DetailPostfix)));
                Log.LogInfo("[Hook] QuickDetail.ShowWeaponQuickDetail -> 捕获当前选中武器");
            }
            catch (Exception e) { Log.LogError("[Hook] 补丁失败: " + e); }

            Log.LogInfo($"=== {NAME} v{VERSION} 就绪（{CfgHotkey.Value} 打开面板）===");
        }

        private void OnDestroy() => _harmony?.UnpatchSelf();

        private void Update()
        {
            if (CfgHotkey.Value != KeyCode.None && Input.GetKeyDown(CfgHotkey.Value))
                _show = !_show;
        }

        // ============================================================ 品质表
        internal static void LogRareTable()
        {
            try
            {
                var gd = ReGameController.Instance;
                var list = gd?.rareData;
                if (list == null) { Log?.LogInfo("[Rarity] rareData 还没加载（进游戏读档后再看）"); return; }
                for (int i = 0; i < list.Count; i++)
                {
                    var r = list[i];
                    if (r == null) continue;
                    Log?.LogInfo($"[Rarity] rareLv={i}  {r.rareName}  pointMin={r.pointMin} pointMax={r.pointMax} maxSpeNum={r.maxSpeNum}");
                }
            }
            catch (Exception e) { Log?.LogWarning("[Rarity] " + e.Message); }
        }

        internal static string RareNameOf(int rareLv)
        {
            try
            {
                var list = ReGameController.Instance?.rareData;
                if (list != null && rareLv >= 0 && rareLv < list.Count && list[rareLv] != null
                    && !string.IsNullOrEmpty(list[rareLv].rareName))
                    return list[rareLv].rareName;
            }
            catch { }
            return "品质" + rareLv;
        }

        internal static int MaxAffixCount(int rareLv)
        {
            try
            {
                var list = ReGameController.Instance?.rareData;
                if (list != null && rareLv >= 0 && rareLv < list.Count && list[rareLv] != null)
                    return Mathf.Max(1, list[rareLv].maxSpeNum);
            }
            catch { }
            return 1;
        }

        internal static void RareRange(int rareLv, out int pmin, out int pmax, out int cap)
        {
            pmin = 0; pmax = 5; cap = 1;
            try
            {
                var list = ReGameController.Instance?.rareData;
                if (list != null && rareLv >= 0 && rareLv < list.Count && list[rareLv] != null)
                {
                    pmin = list[rareLv].pointMin;
                    pmax = list[rareLv].pointMax;
                    cap = Mathf.Max(1, list[rareLv].maxSpeNum);
                }
            }
            catch { }
        }

        /// 严格模式下的净额预算（绝对值上限）：
        ///   正向品质（pointMax ≥ 0）→ pointMax，例如 完美 = 10
        ///   负向品质（pointMax &lt; 0）→ |pointMin|，例如 损坏 = 8
        internal static int PointBudget(int rareLv)
        {
            int pmin, pmax, cap;
            RareRange(rareLv, out pmin, out pmax, out cap);
            return pmax >= 0 ? pmax : Math.Abs(pmin);
        }

        internal static int PointsTotal(List<AffixPick> picks)
        {
            int sum = 0;
            foreach (var p in picks) if (p != null && p.type >= 0) sum += p.points;
            return sum;
        }

        internal static string RareTableText()
        {
            try
            {
                var list = ReGameController.Instance?.rareData;
                if (list == null || list.Count == 0) return "（进游戏读档后显示）";
                var parts = new List<string>();
                for (int i = 0; i < list.Count; i++)
                {
                    var r = list[i];
                    if (r == null) continue;
                    string nm = string.IsNullOrEmpty(r.rareName) ? ("品质" + i) : r.rareName;
                    parts.Add($"{nm} {Mathf.Max(1, r.maxSpeNum)}条/{r.pointMin}~{r.pointMax}点");
                }
                return string.Join(" ｜ ", parts.ToArray());
            }
            catch { return "（读取失败）"; }
        }

        // ============================================================ 词条字典
        internal static int TypeCount()
        {
            try
            {
                var b = ReGameDataController.Instance?.heroSpeDataBase;
                if (b != null && b.Count > 0) return b.Count;
            }
            catch { }
            return 26;
        }

        internal static bool IsPercent(int type)
        {
            try
            {
                var b = ReGameDataController.Instance?.heroSpeDataBase;
                if (b != null && type >= 0 && type < b.Count && b[type] != null) return b[type].showPercent;
            }
            catch { }
            return false;
        }

        internal static string TypeName(int type)
        {
            try
            {
                var b = ReGameDataController.Instance?.heroSpeDataBase;
                if (b != null && type >= 0 && type < b.Count && b[type] != null && !string.IsNullOrEmpty(b[type].name))
                    return b[type].name.Replace("百分比", "");
            }
            catch { }
            return "idx" + type;
        }

        internal static float SpeValue(int type)
        {
            try
            {
                var b = ReGameDataController.Instance?.heroSpeDataBase;
                if (b != null && type >= 0 && type < b.Count && b[type] != null) return b[type].speValue;
            }
            catch { }
            return 0f;
        }

        /// 点数 → 实际存储值
        internal static float PointsToRaw(int type, int points) => points * SpeValue(type);

        /// 实际存储值 → 显示文本
        internal static string RawToDisplayText(int type, float raw)
        {
            bool pct = IsPercent(type);
            float v = pct ? raw * 100f : raw;
            if (Math.Abs(v) < 1e-6f) return pct ? "0%" : "0";
            return v.ToString(pct ? "+0.##;-0.##;0" : "+0.###;-0.###;0") + (pct ? "%" : "");
        }

        internal static string PickText(AffixPick p)
            => $"{TypeName(p.type)} {RawToDisplayText(p.type, PointsToRaw(p.type, p.points))}";

        // ============================================================ 功能一：掉落品质下限
        /// 低于所选品级的武器，提升到该品级；已经是更高品质的不动。
        internal static void RaiseQuality(ReWeaponData w)
        {
            if (w == null) return;
            int floor = CfgDropRareLv.Value;
            if (floor < 0) return;
            if (InSpeWeapon) return;                                  // 剧情/任务特殊武器有手写词条，不动
            if (InNpcGenerate && !CfgAffectEnemies.Value) return;      // 敌人自己装备的武器

            int old = w.rareLv;
            floor = Mathf.Clamp(floor, 0, 6);
            if (old >= floor) return;                                  // 已满足下限，原样保留

            int want = floor;
            try
            {
                // 1) 基础数值按品质期望系数补偿
                //    原版 k = 0.04*Random.Range(rareLv-2, rareLv-1)，期望 ≈ 0.04*(rareLv-1.5)
                float kOld = 0.04f * (old - 1.5f);
                float kNew = 0.04f * (want - 1.5f);
                float f = (1f + kNew) / (1f + kOld);

                // ★ 补偿之后必须按原版 WeaponGenerator 的取整规则收口，
                //    否则会留下 1.204082 这种小数（原版穿甲是整数、命中/速度是两位小数）
                float minDam = (float)Math.Round(w.baseMinDam * f, 1);
                float maxDam = (float)Math.Round(w.baseMaxDam * f, 2);
                w.baseMinDam = minDam;
                w.baseMaxDam = Mathf.Max(minDam + 1f, maxDam);
                w.acc = (float)Math.Round(w.acc * f, 2);
                w.speed = (float)Math.Round(w.speed * f, 2);
                w.antiDef = (float)Math.Round(w.antiDef * f, 0);        // 原版是整数

                // 2) 品质
                w.rareLv = want;

                // 3) 按新品质重滚词条（点数范围 + 条数上限都取自 RareData）
                int pmin, pmax, cap;
                RareRange(want, out pmin, out pmax, out cap);
                var neu = new HeroSpeAddData();
                try
                {
                    int points = UnityEngine.Random.Range(pmin, pmax + 1);
                    var gd = ReGameController.Instance;
                    if (gd != null) gd.ManageSpeBuffByValue(points, neu, cap);
                }
                catch (Exception e) { Log?.LogWarning("[Drop] 重滚词条失败: " + e.Message); }
                w.speAddData = neu;

                // 4) 词条文本 + 派生数值
                try
                {
                    var gd = ReGameController.Instance;
                    if (gd != null) w.speName = gd.GenerateEquiSpeName(neu);
                }
                catch (Exception e) { Log?.LogWarning("[Drop] 重建词条名失败: " + e.Message); }
                w.GenerateDam();

                ForceCount++;
                if (CfgVerbose.Value)
                    Log?.LogInfo($"[Drop] {w.name}  {old}->{want}({RareNameOf(want)})  数值×{f:0.###}  词条上限{cap}");
            }
            catch (Exception e) { Log?.LogError("[Drop] " + e.Message); }
        }

        // ============================================================ 功能二：词条编辑
        internal static void SetTarget(ReWeaponData w)
        {
            Target = w;
            LoadEditFromTarget();
        }

        /// 从武器现有词条反推 (类型, 点数)：点数 = round(存储值 / speValue)
        internal static void LoadEditFromTarget()
        {
            _editSource = Target;
            Edit.Clear();
            if (Target == null || Target.speAddData == null) return;
            var arr = Target.speAddData.heroSpeAddData;
            if (arr == null) return;
            for (int i = 0; i < arr.Count; i++)
            {
                if (Math.Abs(arr[i]) < 1e-6f) continue;
                float sv = SpeValue(i);
                int pts = 5;
                if (Math.Abs(sv) > 1e-6f) pts = Mathf.Clamp(Mathf.RoundToInt(arr[i] / sv), 1, 99);
                Edit.Add(new AffixPick { type = i, points = pts });
            }
        }

        internal static void ClearTargetAffix()
        {
            if (Target == null) return;
            Target.speAddData = new HeroSpeAddData();
            Edit.Clear();
            Target.GenerateDam();
            RefreshOwnerStats();
            _status = "已清空该武器的全部词条";
        }

        internal static void ApplyEdit()
        {
            if (Target == null) { _status = "还没有选中武器"; return; }

            int cap = MaxAffixCount(Target.rareLv);
            int limit = PointBudget(Target.rareLv);
            int want = PointsTotal(Edit);

            var neu = new HeroSpeAddData();
            int applied = 0;
            int acc = 0;              // 净点数（可正可负）
            int clampNote = 0, skipNote = 0;

            foreach (var p in Edit)
            {
                if (p == null || p.type < 0) continue;
                if (applied >= cap) break;                      // ★ 条数上限
                if (p.points == 0) { skipNote++; continue; }     // 0 点不占位置

                int pts = p.points;
                if (CfgStrictPoints.Value)
                {
                    int abs = Math.Abs(pts);
                    if (abs > 5) { abs = 5; clampNote++; }       // ★ 单条 |点数| ≤ 5
                    int sign = pts > 0 ? 1 : -1;
                    if (Math.Abs(acc + sign * abs) > limit)      // ★ 净额不超预算
                    {
                        int room = sign > 0 ? (limit - acc) : (limit + acc);
                        if (room <= 0) { skipNote++; continue; }
                        if (abs > room) { abs = room; clampNote++; }
                    }
                    if (abs <= 0) { skipNote++; continue; }
                    pts = sign * abs;
                }

                float raw = PointsToRaw(p.type, pts);
                if (neu.heroSpeAddData == null) neu.heroSpeAddData = new List<float>();
                while (neu.heroSpeAddData.Count <= p.type) neu.heroSpeAddData.Add(0f);
                neu.heroSpeAddData[p.type] = neu.heroSpeAddData[p.type] + raw;   // 同类型叠加，与原版一致
                acc += pts;
                applied++;
            }

            if (applied == 0) { _status = "没有任何词条被写入（检查点数是否为 0 或超预算）"; return; }

            Target.speAddData = neu;

            try
            {
                var gd = ReGameController.Instance;
                if (gd != null) Target.speName = gd.GenerateEquiSpeName(neu);
            }
            catch (Exception e) { Log?.LogWarning("[Edit] 重建词条名失败: " + e.Message); }

            Target.GenerateDam();
            RefreshOwnerStats();

            string capPart = CfgStrictPoints.Value
                ? $"（严格：单条|点数|≤5、净额|{acc}|≤{limit}、条数 {applied}≤{cap}）"
                : "（非严格：未限制）";
            _status = (clampNote > 0 || skipNote > 0)
                ? $"已应用 {applied} 条 / 净点数 {acc}（方案想写 {want}；裁剪 {clampNote} 处、跳过 {skipNote} 处）到「{Target.name}」{capPart}"
                : $"已应用 {applied} 条 / 净点数 {acc} 到「{Target.name}」{capPart}";
            Log?.LogInfo("[Edit] " + _status);
        }

        /// 改了武器 → 装备它的英雄要重算（CountArmyInfo 是唯一重算入口）
        internal static void RefreshOwnerStats()
        {
            try
            {
                var p = RePlayer.Instance;
                if (p == null || p.PlayerData == null) return;
                RefreshList(p.PlayerData.formation);
                RefreshList(p.PlayerData.heros);
                RefreshList(p.PlayerData.backup);
            }
            catch (Exception e) { Log?.LogWarning("[Edit] 刷新英雄数值失败: " + e.Message); }
        }

        static void RefreshList(List<HeroData> list)
        {
            if (list == null) return;
            foreach (var h in list)
            {
                if (h == null || h.weapon != Target) continue;
                try
                {
                    var p = RePlayer.Instance;
                    if (p != null) p.CountArmyInfo(h, !h.isNPC);
                }
                catch (Exception e) { Log?.LogWarning("[Edit] CountArmyInfo 失败: " + e.Message); }
            }
        }

        /// 背包里的所有武器（营地 weapons + 探索中 tempWeapons）
        internal static List<ReWeaponData> BagWeapons()
        {
            var res = new List<ReWeaponData>();
            try
            {
                var p = RePlayer.Instance;
                if (p?.PlayerData == null) return res;
                AddAll(res, p.PlayerData.weapons);
                AddAll(res, p.PlayerData.tempWeapons);
                // 已装备的也列出来
                AddEquipped(res, p.PlayerData.formation);
                AddEquipped(res, p.PlayerData.heros);
                AddEquipped(res, p.PlayerData.backup);
            }
            catch { }
            return res;
        }

        static void AddAll(List<ReWeaponData> res, List<ReWeaponData> src)
        {
            if (src == null) return;
            foreach (var w in src)
                if (w != null && !res.Contains(w)) res.Add(w);
        }

        static void AddEquipped(List<ReWeaponData> res, List<HeroData> src)
        {
            if (src == null) return;
            foreach (var h in src)
                if (h != null && h.weapon != null && !res.Contains(h.weapon)) res.Add(h.weapon);
        }

        internal static string WeaponInfoLine(ReWeaponData w)
        {
            if (w == null) return "（未选中）";
            string typeName = "?";
            try
            {
                int t = w.weaponType;
                if (t >= 0 && t < GlobalData.WeaponTypeName.Length) typeName = GlobalData.WeaponTypeName[t];
            }
            catch { }
            string heavy = "?";
            try
            {
                int h = w.heavyLv;
                if (h >= 0 && h < GlobalData.HeavyLevelName.Count) heavy = GlobalData.HeavyLevelName[h];
            }
            catch { }
            return $"{w.name}    [{typeName}·{heavy}]  {RareNameOf(w.rareLv)}  强化+{w.enhanceLv}  星{w.star}";
        }

        internal static string WeaponStatLine(ReWeaponData w)
        {
            if (w == null) return "";
            return $"伤害 {w.minDam:0.#}~{w.maxDam:0.#}   命中 {w.acc * 100f:0}%   速度 {w.speed:0.##}   " +
                   $"暴击 {w.critRate * 100f:0.#}%×{w.critDam:0.##}   穿透 {w.antiDef:0.#}   " +
                   $"射{w.shootRound}×{w.bulletPerShoot}   评分 {w.Score:0.##}";
        }

        // ============================================================ 面板
        private void OnGUI()
        {
            if (!_show) return;
            GUI.skin.label.wordWrap = false;
            _win = GUILayout.Window(0x48423257, _win, DrawWindow, $"武器编辑器  v{VERSION}", GUILayout.Width(600), GUILayout.Height(640));
        }

        private void DrawWindow(int id)
        {
            int np = GUILayout.Toolbar(_page, new[] { "掉落品质", "武器词条" });
            if (np != _page) { _page = np; _pickerRow = -1; _typePickerOpen = false; }
            GUILayout.Space(2);

            if (_page == 0) DrawDropPage();
            else DrawAffixPage();

            GUILayout.Space(4);
            if (!string.IsNullOrEmpty(_status)) GUILayout.Label(_status);
            GUILayout.Space(2);
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            if (GUILayout.Button($"关闭 ({CfgHotkey.Value})", GUILayout.Width(130), GUILayout.Height(24))) _show = false;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUI.DragWindow(new Rect(0, 0, 10000, 22));
        }

        // ---------------------------------------------------------- 第 1 页
        private void DrawDropPage()
        {
            GUILayout.Label("—— 掉落武器品质下限 ——");
            GUILayout.BeginHorizontal();
            GUILayout.Label("下限", GUILayout.Width(40));
            bool rnd = CfgDropRareLv.Value < 0;
            if (GUILayout.Toggle(rnd, "不修改", "Button", GUILayout.Width(64)) && !rnd) CfgDropRareLv.Value = -1;
            for (int v = 0; v <= 6; v++)
            {
                bool sel = CfgDropRareLv.Value == v;
                if (GUILayout.Toggle(sel, $"{v}·{RareNameOf(v)}", "Button", GUILayout.Width(74)) && !sel)
                    CfgDropRareLv.Value = v;
            }
            GUILayout.EndHorizontal();
            GUILayout.Label(CfgDropRareLv.Value < 0
                ? "不修改：完全按游戏原生随机。"
                : $"低于「{RareNameOf(CfgDropRareLv.Value)}」的武器会被提升到该品级；本来就更高的保持原样（不会下降）。");

            GUILayout.Space(4);
            bool ae = CfgAffectEnemies.Value;
            if (GUILayout.Toggle(ae, " 同时影响敌人自己装备的武器", "Button", GUILayout.Width(240)) != ae)
                CfgAffectEnemies.Value = !ae;
            GUILayout.Label(CfgAffectEnemies.Value
                ? "敌人也会拿到高于下限的武器 → 敌人会变强。"
                : "敌人装备的武器保持原生随机（推荐）。玩家获得的所有武器都受下限影响。");

            GUILayout.Space(6);
            GUILayout.Label("覆盖范围（都走同一个 WeaponGenerator）：");
            GUILayout.Label("  敌人掉落 / 战利品结算 / 搜索拾取 / 事件奖励");
            GUILayout.Label("  NPC 商店 / 临时商店 / 赌博 / 报纸事件 / 任务背包");
            GUILayout.Label("不覆盖：剧情·任务特殊武器（GetSpeWeapon，词条是手工写死的）" +
                            (CfgAffectEnemies.Value ? "" : "、敌人自身装备"));

            GUILayout.Space(6);
            GUILayout.Label("品质 → 词条上限 / 点数范围（游戏真实数据）：");
            GUILayout.Label(RareTableText());

            GUILayout.Space(6);
            GUILayout.Label($"本次会话已提升 {ForceCount} 把武器");
            GUILayout.Label("提示：商店库存是提前生成好的，改了要等下次刷新才看得到效果；");
            GUILayout.Label("      已经在你背包里的武器不会被追溯修改（要改请用第 2 页）。");
        }

        // ---------------------------------------------------------- 第 2 页
        private void DrawAffixPage()
        {
            // ---- 目标选择 ----
            GUILayout.Label("—— 当前武器 ——");
            GUILayout.Label(WeaponInfoLine(Target));
            if (Target != null) GUILayout.Label(WeaponStatLine(Target));

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("从背包选择 ▼", GUILayout.Width(120))) _typePickerOpen = !_typePickerOpen;
            if (GUILayout.Button("重新读取该武器", GUILayout.Width(120))) { LoadEditFromTarget(); _status = "已重新读取"; }
            if (GUILayout.Button("清空词条", GUILayout.Width(90))) ClearTargetAffix();
            GUILayout.EndHorizontal();
            GUILayout.Label("也可以在游戏里点开任意武器查看详情，会自动选中它。");

            if (_typePickerOpen)
            {
                var bag = BagWeapons();
                _bagScroll = GUILayout.BeginScrollView(_bagScroll, GUILayout.Height(120));
                if (bag.Count == 0) GUILayout.Label("（背包里没有武器，或还没读档）");
                for (int i = 0; i < bag.Count; i++)
                {
                    var w = bag[i];
                    if (GUILayout.Button($"{i + 1}. {WeaponInfoLine(w)}", "Button"))
                    {
                        SetTarget(w);
                        _typePickerOpen = false;
                        _status = "已选中：" + w.name;
                    }
                }
                GUILayout.EndScrollView();
            }

            GUILayout.Space(4);
            if (Target == null)
            {
                GUILayout.Label("还没有选中武器 —— 展开「从背包选择」或点开一件武器详情。");
                return;
            }

            // ---- 词条上限提示 ----
            int cap = MaxAffixCount(Target.rareLv);
            int limit = PointBudget(Target.rareLv);
            int netPts = PointsTotal(Edit);
            GUILayout.Label($"—— 词条（{RareNameOf(Target.rareLv)} 品质：上限 {cap} 条 / 净额预算 {limit} 点 / 当前 {Edit.Count} 条，净点数 {netPts}）——");
            if (Edit.Count > cap)
                GUILayout.Label($"[超上限] 当前 {Edit.Count} 条，应用时只会写入前 {cap} 条。");
            bool strictW = CfgStrictPoints.Value;
            if (GUILayout.Toggle(strictW, " 严格点数（单条 |点数|≤5、净额 |Σ点数| ≤ 品质预算）", GUILayout.Width(430)) != strictW)
                CfgStrictPoints.Value = !strictW;
            GUILayout.Label(CfgStrictPoints.Value
                ? "校验代数和：可以用负词条换预算，例如 +5+5+5+5−5−5 = 净额 10，仍是完美品质上限，但拿到 4 条正属性。"
                : "已关闭：点数不限，会造出原版不存在的武器。");
            GUILayout.Label("条数上限表：" + RareTableText());

            // ---- 添加行 ----
            GUILayout.BeginHorizontal();
            bool canAdd = Edit.Count < cap;
            if (!canAdd) GUI.enabled = false;
            if (GUILayout.Button("添加一条词条", GUILayout.Width(120)))
            {
                Edit.Add(new AffixPick { type = 0, points = 5 });
                _pickerRow = Edit.Count - 1;
                _typePickerOpen = true;
            }
            if (!canAdd) GUI.enabled = true;
            if (!canAdd) GUILayout.Label($"已达上限（{cap} 条），删掉一条才能加。");
            GUILayout.Label("步进", GUILayout.Width(32));
            if (GUILayout.Button("-", GUILayout.Width(22))) _step = Mathf.Max(1, _step - 1);
            GUILayout.Label(_step.ToString(), GUILayout.Width(24));
            if (GUILayout.Button("+", GUILayout.Width(22))) _step = Mathf.Min(20, _step + 1);
            GUILayout.EndHorizontal();
            GUILayout.Label("点数可为负（1 点按 − 会跳到 −1，跳过 0）：负数就是减益词条，可用来腾出净额预算。");

            // ---- 类型选择器 ----
            if (_typePickerOpen && _pickerRow >= 0 && _pickerRow < Edit.Count)
            {
                GUILayout.Label($"为第 {_pickerRow + 1} 条选择类型：");
                int tc = TypeCount();
                _typeScroll = GUILayout.BeginScrollView(_typeScroll, GUILayout.Height(110));
                for (int i = 0; i < tc; i++)
                {
                    if (GUILayout.Button($"{i}. {TypeName(i)}{(IsPercent(i) ? "（百分比）" : "")}  每点 {SpeValue(i):0.####}", "Button"))
                    {
                        Edit[_pickerRow].type = i;
                        _typePickerOpen = false;
                        _pickerRow = -1;
                    }
                }
                GUILayout.EndScrollView();
            }

            // ---- 词条列表 ----
            _editScroll = GUILayout.BeginScrollView(_editScroll, GUILayout.Height(180));
            for (int i = 0; i < Edit.Count; i++)
            {
                var p = Edit[i];
                GUILayout.BeginHorizontal();
                if (GUILayout.Button($"{i + 1}. {TypeName(p.type)} ▼", GUILayout.Width(150)))
                {
                    _pickerRow = i;
                    _typePickerOpen = true;
                }
                if (GUILayout.Button("−", GUILayout.Width(26)))
                {
                    int np = p.points - _step;
                    if (np == 0) np = -_step;                       // 跳过 0：1 → −1
                    p.points = Mathf.Max(CfgStrictPoints.Value ? -5 : -99, np);
                }
                GUILayout.Label($"点数 {p.points}", GUILayout.Width(64));
                if (GUILayout.Button("+", GUILayout.Width(26)))
                {
                    int np = p.points + _step;
                    if (np == 0) np = _step;                        // 跳过 0：−1 → 1
                    p.points = Mathf.Min(CfgStrictPoints.Value ? 5 : 99, np);
                }
                GUILayout.Label("= " + RawToDisplayText(p.type, PointsToRaw(p.type, p.points)), GUILayout.Width(110));
                if (GUILayout.Button("×", GUILayout.Width(26)))
                {
                    Edit.RemoveAt(i);
                    if (_pickerRow == i) { _pickerRow = -1; _typePickerOpen = false; }
                    break;
                }
                GUILayout.EndHorizontal();
            }
            if (Edit.Count == 0) GUILayout.Label("（这把武器没有词条，点上面「添加一条词条」）");
            GUILayout.EndScrollView();

            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("应用词条", GUILayout.Width(120), GUILayout.Height(26))) ApplyEdit();
            if (GUILayout.Button("还原为读取时的状态", GUILayout.Width(160))) { LoadEditFromTarget(); _status = "已还原编辑列表（未写回）"; }
            GUILayout.EndHorizontal();
            GUILayout.Label("说明：点数 × 每点数值 = 实际加成，与原版「每条 5 点」同构；");
            GUILayout.Label("      超过品质条数上限的部分不会写入（原版词条同样受 maxSpeNum 限制）。");
        }

        // ============================================================ 补丁
        internal static class Patches
        {
            // 掉落品质下限（WeaponGenerator 的 4 参重载是最终实现，其余重载都转发到它）
            public static void WeaponGenPostfix(ReWeaponData __result)
            {
                try { RaiseQuality(__result); }
                catch (Exception e) { Log?.LogError("[Drop] postfix " + e.Message); }
            }

            public static void NpcPre() { InNpcGenerate = true; }
            public static void NpcPost() { InNpcGenerate = false; }

            public static void SpePre() { InSpeWeapon = true; }
            public static void SpePost() { InSpeWeapon = false; }

            // 游戏里点开武器详情 → 自动成为编辑目标
            public static void DetailPostfix(ReWeaponData weapon)
            {
                try
                {
                    if (weapon == null) return;
                    if (Target == weapon) return;
                    Target = weapon;
                    _editSource = null;        // 强制下次进面板重新载入
                    LoadEditFromTargetLazy();
                }
                catch (Exception e) { Log?.LogWarning("[Sel] " + e.Message); }
            }
        }

        /// DetailPostfix 里不能直接调实例方法，这里做个静态入口
        internal static void LoadEditFromTargetLazy()
        {
            if (Target == _editSource) return;
            LoadEditFromTarget();
        }
    }
}
