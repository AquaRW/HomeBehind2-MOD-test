// HB2CraftEditor — 归家异途2 制作（锻造）编辑器 v1.0.0
// Unity 2017.4.30f1 / Mono x64 / BepInEx 5.4.x
//
// 三个开关（默认全关，行为与原生一致）：
//   ① 自选词条：制作护甲/饰品时，用面板里的词条方案替换随机词条
//   ② 制作必成功：把成功率拉满，成功区间铺满时机条
//   ③ 材料减免：缩放锻造材料消耗（0 = 免费）
//
// 机制依据（IL 实证）:
//   WorkShopUIController.CraftButtonClicked()
//     RePlayer.CostItem(GetRealCraftResource(recipe.craftResource))   // 消耗 = num × ForceData.forgeCostRate
//     LocalEventController.StartDoingStuff("制造: xxx", 3f, "CraftEquipFinished",
//         Random.Range(0,100), GetCraftSuccessRate(id), this.gameObject)
//   → DoingStuff 是时机小游戏：SuccessBar 宽度 = Min(2, successRate/50)，
//     BigSuccessBar = Min(1或2, successRate/50) → 成功率为 100 时区间铺满，必中
//   CraftEquipFinished(result): 成功 → ArmorSpeGenerator / DecorationGenerator
//                                     → RePlayer.GetArmor / GetDecoration
//                               失败 → GetCraftFailReturnResource（返还 25% × forgeCostRate）
//   ArmorSpeGenerator(rareLv, baseData, identified):
//     points = Random.Range(rareData[rareLv].pointMin, pointMax+1)
//     ManageSpeBuffByValue(points, speAddData, rareData[rareLv].maxSpeNum)   ← 随机词条
//     speName = GenerateEquiSpeName(speAddData)                              ← 词条文本
//     GenerateDef()                                                          ← 重算派生
//
// 词条显示换算（与游戏一致）：
//   HeroSpeAddDataBase.showPercent = true  → 显示 = 存储 × 100（带 %）
//   showPercent = false                    → 显示 = 存储
//
// 备注：武器在本作里没有制作途径（武器生成器只被掉落/商店/敌人使用），所以只处理护甲与饰品。

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace HB2CraftEditor
{
    [Serializable]
    public class AffixPick
    {
        public int type;         // HeroSpeAddDataType 索引 0~25
        public float display;    // 显示值（百分比类 = 百分数，如 6 表示 +6%）
    }

    [Serializable]
    public class AffixPreset
    {
        public string name = "default";
        public List<AffixPick> picks = new List<AffixPick>();       // 装备（护甲）方案
        public List<AffixPick> decoPicks = new List<AffixPick>();   // 饰品专属方案
    }

    [BepInPlugin(GUID, NAME, VERSION)]
    public class CraftEditorPlugin : BaseUnityPlugin
    {
        public const string GUID = "com.aquaregia.hb2.crafteditor";
        public const string NAME = "HB2 Craft Editor";
        public const string VERSION = "1.1.0";

        internal static ManualLogSource Log;

        internal static ConfigEntry<KeyCode> CfgHotkey;
        internal static ConfigEntry<bool> CfgCustomAffix;
        internal static ConfigEntry<bool> CfgForceSuccess;
        internal static ConfigEntry<bool> CfgFreeMaterial;
        internal static ConfigEntry<float> CfgCostRate;
        internal static ConfigEntry<bool> CfgVerbose;
        // 品质强制（-1 = 随机，与游戏原生一致）
        internal static ConfigEntry<int> CfgArmorRareLv;
        internal static ConfigEntry<int> CfgDecoRareLv;
        // 饰品产出类型（-1 = 随机）
        internal static ConfigEntry<int> CfgDecoType;

        // ---------------- 方案 ----------------
        internal static readonly List<AffixPick> Picks = new List<AffixPick>();      // 装备（护甲）
        internal static readonly List<AffixPick> DecoPicks = new List<AffixPick>();  // 饰品专属
        static string PresetPath;

        // ---------------- 制作上下文 ----------------
        internal static bool InCraft;

        // 材料倍率原始值（用于关掉开关时还原）
        static float _origCostRate = -1f;

        private Harmony _harmony;

        // ---------------- UI ----------------
        bool _show;
        Rect _win = new Rect(150, 60, 660, 640);
        int _page;                       // 0 = 装备制作, 1 = 饰品制作
        int _sel = -1;
        bool _typePickerOpen;
        Vector2 _typeScroll, _pickScroll;
        string _input = "";
        int _appliedCount;

        private void Awake()
        {
            Log = Logger;

            CfgHotkey = Config.Bind("UI", "Hotkey", KeyCode.F9, "打开/关闭制作编辑器");
            CfgCustomAffix = Config.Bind("Craft", "CustomAffix", false,
                "自选词条：制作护甲/饰品时使用下方方案替换随机词条（只影响制作，掉落/商店保持随机）");
            CfgForceSuccess = Config.Bind("Craft", "ForceSuccess", false,
                "制作必成功：把成功率拉满，时机条的成功区间铺满");
            CfgFreeMaterial = Config.Bind("Craft", "ReduceMaterial", false,
                "材料减免：开启后材料消耗按 MaterialCostRate 缩放");
            CfgCostRate = Config.Bind("Craft", "MaterialCostRate", 0f,
                "材料消耗倍率：0 = 免费，0.5 = 半价，1 = 原生");
            CfgVerbose = Config.Bind("Debug", "Verbose", false, "打印每次词条覆盖的细节");

            // ---- 品质 / 类型强制（-1 表示随机 = 原生行为）----
            CfgArmorRareLv = Config.Bind("Quality", "ArmorForceRareLv", -1,
                "护甲品质强制：-1 = 随机（原生）；0~6 = 强制该品质");
            CfgDecoRareLv = Config.Bind("Quality", "DecorationForceRareLv", -1,
                "饰品品质强制：-1 = 随机（原生）；2~6 = 强制该品质（原版本身钳在 2~6）");
            CfgDecoType = Config.Bind("Quality", "DecorationForceType", -1,
                "饰品产出类型：-1 = 随机（原生，只会出前 4 种）；0=挂坠 1=手表 2=水壶 3=书籍");

            string root = Path.Combine(Paths.PluginPath, "HB2CraftEditor");
            Directory.CreateDirectory(root);
            PresetPath = Path.Combine(root, "affix_preset.json");
            LoadPreset();

            _harmony = new Harmony(GUID);
            try
            {
                _harmony.PatchAll(typeof(CraftEditorPlugin).Assembly);
                Log.LogInfo("[Harmony] 补丁已应用");
            }
            catch (Exception e) { Log.LogError("[Harmony] 失败: " + e); }

            Log.LogInfo($"=== {NAME} v{VERSION} ===  热键 {CfgHotkey.Value}");
            Log.LogInfo($"自选词条={CfgCustomAffix.Value} 必成功={CfgForceSuccess.Value} 材料减免={CfgFreeMaterial.Value}({CfgCostRate.Value})");
        }

        private void OnDestroy() { try { _harmony?.UnpatchSelf(); } catch { } RestoreCostRate(); }

        private void Update()
        {
            if (Input.GetKeyDown(CfgHotkey.Value)) _show = !_show;
            ApplyCostRate();
            TryDumpRarity();
        }

        // ====================================================== 品质 → 词条条数
        static bool _rarityDumped;

        /// 启动后把 品质表（RareData）打到日志里：品质索引 / 名称 / 词条点数范围 / 词条条数上限
        private void TryDumpRarity()
        {
            if (_rarityDumped) return;
            try
            {
                var gd = ReGameController.Instance;
                var list = gd?.rareData;
                if (list == null || list.Count == 0) return;
                _rarityDumped = true;
                Log.LogInfo($"[Rarity] rareData 共 {list.Count} 条（索引 = rareLv）");
                for (int i = 0; i < list.Count; i++)
                {
                    var r = list[i];
                    if (r == null) continue;
                    Log.LogInfo($"[Rarity] rareLv={i}  {r.rareName}  pointMin={r.pointMin} pointMax={r.pointMax} maxSpeNum={r.maxSpeNum}");
                }
            }
            catch { }
        }

        // ====================================================== 材料倍率
        private void ApplyCostRate()
        {
            try
            {
                var rp = RePlayer.Instance;
                if (rp == null || rp.PlayerData == null) return;
                if (_origCostRate < 0f) _origCostRate = rp.PlayerData.forgeCostRate;

                float want = CfgFreeMaterial.Value ? Mathf.Clamp(CfgCostRate.Value, 0f, 5f) : _origCostRate;
                if (Math.Abs(rp.PlayerData.forgeCostRate - want) > 0.0001f)
                    rp.PlayerData.forgeCostRate = want;
            }
            catch { }
        }

        private static void RestoreCostRate()
        {
            try
            {
                var rp = RePlayer.Instance;
                if (rp != null && rp.PlayerData != null && _origCostRate >= 0f)
                    rp.PlayerData.forgeCostRate = _origCostRate;
            }
            catch { }
        }

        // ====================================================== 词条应用
        /// 装备与饰品各用一套独立方案
        internal static List<AffixPick> ActivePicks(bool isDecoration)
            => isDecoration ? DecoPicks : Picks;

        /// 把当前方案写进装备（由 ArmorSpeGenerator / DecorationGenerator 的 Postfix 调用）
        internal static void ApplyAffix(ReItemData item)
        {
            if (item == null || !CfgCustomAffix.Value) return;
            if (!InCraft) return;                      // 只影响制作

            try
            {
                var armor = item as ReArmorData;
                var deco = item as ReDecorationData;
                if (armor == null && deco == null) return;

                var picks = ActivePicks(deco != null);
                if (picks.Count == 0) return;          // 方案为空 → 保持原随机

                int rareLv = armor != null ? armor.rareLv : deco.rareLv;
                int cap = MaxAffixCount(rareLv);

                var neu = new HeroSpeAddData();
                int applied = 0;
                foreach (var p in picks)
                {
                    if (applied >= cap) break;         // 条数上限按原版品质限制
                    if (p == null || p.type < 0) continue;
                    float raw = DisplayToRaw(p.type, p.display);
                    SetRaw(neu, p.type, raw);
                    applied++;
                }
                if (applied == 0) return;

                if (armor != null) armor.speAddData = neu;
                else deco.speAddData = neu;

                // 词条文本必须重建，否则装备提示里是旧的
                try
                {
                    var gd = ReGameController.Instance;
                if (gd != null) item.speName = gd.GenerateEquiSpeName(neu);
                }
                catch (Exception e) { Log?.LogWarning("[Affix] 重建词条文本失败: " + e.Message); }

                // 护甲要重算派生（def/evade/speed）
                try { if (armor != null) armor.GenerateDef(); }
                catch (Exception e) { Log?.LogWarning("[Affix] GenerateDef 失败: " + e.Message); }

                if (CfgVerbose.Value)
                    Log?.LogInfo($"[Affix] {item.name} rareLv={rareLv} 应用 {applied}/{Picks.Count} 条（上限 {cap}）");
            }
            catch (Exception e) { Log?.LogError("[Affix] " + e.Message); }
        }

        internal static int MaxAffixCount(int rareLv)
        {
            int cap = 6;
            try
            {
                var gd = ReGameController.Instance;
                var list = gd?.rareData;
                if (list != null && rareLv >= 0 && rareLv < list.Count && list[rareLv] != null)
                    cap = Mathf.Max(1, list[rareLv].maxSpeNum);
            }
            catch { }
            return cap;
        }

        /// "白色 1 条 ｜ 绿色 2 条 ｜ 蓝色 3 条 …"（直接取自游戏 RareData 表）
        internal static string RarityAffixSummary()
        {
            try
            {
                var gd = ReGameController.Instance;
                var list = gd?.rareData;
                if (list == null || list.Count == 0) return "（进游戏读档后显示）";
                var parts = new List<string>();
                for (int i = 0; i < list.Count; i++)
                {
                    var r = list[i];
                    if (r == null) continue;
                    string nm = string.IsNullOrEmpty(r.rareName) ? ("品质" + i) : r.rareName;
                    parts.Add($"{nm} {Mathf.Max(1, r.maxSpeNum)} 条");
                }
                return parts.Count == 0 ? "（表为空）" : string.Join(" ｜ ", parts.ToArray());
            }
            catch { return "（读取失败）"; }
        }

        // ---------------- 26 项加成的显示换算 ----------------
        internal static bool IsPercent(int type)
        {
            try
            {
                var gd = ReGameDataController.Instance;
                var b = gd?.heroSpeDataBase;
                if (b != null && type >= 0 && type < b.Count && b[type] != null) return b[type].showPercent;
            }
            catch { }
            return false;
        }

        internal static string TypeName(int type)
        {
            try
            {
                var gd = ReGameDataController.Instance;
                var b = gd?.heroSpeDataBase;
                if (b != null && type >= 0 && type < b.Count && b[type] != null && !string.IsNullOrEmpty(b[type].name))
                    return b[type].name.Replace("百分比", "");
            }
            catch { }
            return "idx" + type;
        }

        internal static int TypeCount()
        {
            try
            {
                var gd = ReGameDataController.Instance;
                var b = gd?.heroSpeDataBase;
                if (b != null && b.Count > 0) return b.Count;
            }
            catch { }
            return 26;
        }

        internal static float DisplayToRaw(int type, float display)
            => IsPercent(type) ? display / 100f : display;

        internal static string DisplayText(int type, float display)
        {
            bool pct = IsPercent(type);
            if (Math.Abs(display) < 1e-9f) return pct ? "0%" : "0";
            return display.ToString(pct ? "+0.##;-0.##;0" : "+0.###;-0.###;0") + (pct ? "%" : "");
        }

        static void SetRaw(HeroSpeAddData data, int type, float raw)
        {
            if (data.heroSpeAddData == null) return;
            while (data.heroSpeAddData.Count <= type) data.heroSpeAddData.Add(0f);
            data.heroSpeAddData[type] = raw;
        }

        // ====================================================== 方案存取
        private static void LoadPreset()
        {
            Picks.Clear();
            DecoPicks.Clear();
            try
            {
                if (!File.Exists(PresetPath)) return;
                var p = JsonUtility.FromJson<AffixPreset>(File.ReadAllText(PresetPath));
                if (p?.picks != null) Picks.AddRange(p.picks);
                if (p?.decoPicks != null) DecoPicks.AddRange(p.decoPicks);
                Log.LogInfo($"[Preset] 载入词条方案：装备 {Picks.Count} 条 / 饰品 {DecoPicks.Count} 条");
            }
            catch (Exception e) { Log?.LogWarning("[Preset] 载入失败: " + e.Message); }
        }

        private static void SavePreset()
        {
            try
            {
                var p = new AffixPreset
                {
                    picks = new List<AffixPick>(Picks),
                    decoPicks = new List<AffixPick>(DecoPicks)
                };
                File.WriteAllText(PresetPath, JsonUtility.ToJson(p, true));
            }
            catch (Exception e) { Log?.LogWarning("[Preset] 保存失败: " + e.Message); }
        }

        // ====================================================== UI
        private void OnGUI()
        {
            if (!_show) return;
            _win = GUILayout.Window(0x48433241, _win, DrawWindow, $"{NAME} v{VERSION}   [{CfgHotkey.Value}] 开关");
        }

        private void DrawWindow(int id)
        {
            GUILayout.Label("—— 通用开关（默认全关 = 游戏原生行为）——");

            bool ca = CfgCustomAffix.Value;
            if (GUILayout.Toggle(ca, " 自选词条（只影响制作，掉落/商店保持随机）", GUILayout.Width(430)) != ca)
                CfgCustomAffix.Value = !ca;

            bool fs = CfgForceSuccess.Value;
            if (GUILayout.Toggle(fs, " 制作 / 强化 必成功（成功区间铺满时机条）", GUILayout.Width(430)) != fs)
                CfgForceSuccess.Value = !fs;

            bool fm = CfgFreeMaterial.Value;
            if (GUILayout.Toggle(fm, " 材料减免（制作 + 强化 通用）", GUILayout.Width(430)) != fm)
                CfgFreeMaterial.Value = !fm;

            GUILayout.BeginHorizontal();
            GUILayout.Space(24);
            GUILayout.Label("材料消耗倍率", GUILayout.Width(90));
            if (GUILayout.Button("-0.1", GUILayout.Width(48))) CfgCostRate.Value = Mathf.Max(0f, CfgCostRate.Value - 0.1f);
            GUILayout.Label(CfgCostRate.Value.ToString("0.##"), GUILayout.Width(50));
            if (GUILayout.Button("+0.1", GUILayout.Width(48))) CfgCostRate.Value = Mathf.Min(5f, CfgCostRate.Value + 0.1f);
            if (GUILayout.Button("免费", GUILayout.Width(52))) CfgCostRate.Value = 0f;
            GUILayout.Label("（0 = 免费；不想减免就关掉上面的开关）", GUILayout.Width(230));
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            int newPage = GUILayout.Toolbar(_page, new[] { "装备制作", "饰品制作" });
            if (newPage != _page) { _page = newPage; _sel = -1; _input = ""; _typePickerOpen = false; }
            GUILayout.Space(2);

            if (_page == 0) DrawEquipPage();
            else DrawDecoPage();

            GUILayout.Space(6);
            GUILayout.Label($"本次会话已按方案制作 {_appliedCount} 件    方案文件：{PresetPath}");
            GUILayout.Space(2);
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            if (GUILayout.Button($"关闭面板 ({CfgHotkey.Value})", GUILayout.Width(150), GUILayout.Height(24))) _show = false;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUI.DragWindow(new Rect(0, 0, 10000, 22));
        }

        // ---------------------------------------------------------- 第 1 页：装备（护甲）
        private void DrawEquipPage()
        {
            GUILayout.Label("—— 护甲品质强制（原生：0~6 由时机条决定）——");
            DrawRareLvRow(CfgArmorRareLv, 0, 6);

            GUILayout.Space(4);
            DrawAffixEditor(Picks, "装备词条方案（按游戏内显示值填，百分比类 6 = +6%）");
            DrawRarityTable();
        }

        // ---------------------------------------------------------- 第 2 页：饰品
        private void DrawDecoPage()
        {
            GUILayout.Label("—— 饰品品质强制（原生：钳在 2~6，且受据点加成影响）——");
            DrawRareLvRow(CfgDecoRareLv, 2, 6);

            GUILayout.Space(4);
            GUILayout.Label("—— 饰品产出类型（原生只会随机出前 4 种）——");
            GUILayout.BeginHorizontal();
            GUILayout.Label("类型", GUILayout.Width(40));
            bool rnd = CfgDecoType.Value < 0;
            if (GUILayout.Toggle(rnd, "随机", "Button", GUILayout.Width(60)) && !rnd) CfgDecoType.Value = -1;
            for (int i = 0; i < 4; i++)
            {
                bool sel = CfgDecoType.Value == i;
                string nm = DecoTypeName(i);
                if (GUILayout.Toggle(sel, nm, "Button", GUILayout.Width(80)) && !sel) CfgDecoType.Value = i;
            }
            GUILayout.EndHorizontal();
            GUILayout.Label("注：4 种饰品只在名字/图标上不同，词条池与数值完全一致（游戏本身没有按类型区分的词条表）。");

            GUILayout.Space(4);
            DrawAffixEditor(DecoPicks, "饰品专属词条方案（按游戏内显示值填，独立于装备）");

            DrawRarityTable();
        }

        // ---------------------------------------------------------- 公共部件
        private void DrawRareLvRow(ConfigEntry<int> cfg, int min, int max)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("品质", GUILayout.Width(40));
            bool rnd = cfg.Value < 0;
            if (GUILayout.Toggle(rnd, "随机", "Button", GUILayout.Width(60)) && !rnd) cfg.Value = -1;
            for (int v = min; v <= max; v++)
            {
                bool sel = cfg.Value == v;
                string nm = RareNameOf(v);
                if (GUILayout.Toggle(sel, $"{v}·{nm}", "Button", GUILayout.Width(76)) && !sel) cfg.Value = v;
            }
            GUILayout.EndHorizontal();
        }

        private void DrawAffixEditor(List<AffixPick> picks, string title)
        {
            GUILayout.Label("—— " + title + " ——");

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(_typePickerOpen ? "关闭类型列表 ▲" : "添加词条 ▼", GUILayout.Width(120)))
                _typePickerOpen = !_typePickerOpen;
            if (GUILayout.Button("清空方案", GUILayout.Width(90))) { picks.Clear(); _sel = -1; SavePreset(); }
            GUILayout.Label($"已选 {picks.Count} 条", GUILayout.Width(90));
            GUILayout.EndHorizontal();

            GUILayout.Label("条数上限（按品质）：" + RarityAffixSummary());

            if (_typePickerOpen)
            {
                int tc = TypeCount();
                _typeScroll = GUILayout.BeginScrollView(_typeScroll, GUILayout.Height(110));
                for (int i = 0; i < tc; i++)
                {
                    if (GUILayout.Button($"{i}. {TypeName(i)}{(IsPercent(i) ? "（百分比）" : "")}", "Button"))
                    {
                        picks.Add(new AffixPick { type = i, display = 0f });
                        _sel = picks.Count - 1;
                        _typePickerOpen = false;
                        SavePreset();
                    }
                }
                GUILayout.EndScrollView();
            }

            _pickScroll = GUILayout.BeginScrollView(_pickScroll, GUILayout.Height(130));
            for (int i = 0; i < picks.Count; i++)
            {
                var p = picks[i];
                GUILayout.BeginHorizontal();
                GUILayout.Label($"{i + 1}. {TypeName(p.type)}", GUILayout.Width(170));
                GUILayout.Label(DisplayText(p.type, p.display), GUILayout.Width(90));
                bool isSel = _sel == i;
                if (GUILayout.Toggle(isSel, isSel ? "● 选中" : "选中", "Button", GUILayout.Width(64)) && !isSel)
                {
                    _sel = i;
                    _input = "";
                }
                if (GUILayout.Button("删除", GUILayout.Width(56)))
                {
                    picks.RemoveAt(i);
                    if (_sel >= picks.Count) _sel = picks.Count - 1;
                    SavePreset();
                    break;
                }
                GUILayout.EndHorizontal();
            }
            GUILayout.EndScrollView();

            GUILayout.Space(4);
            if (_sel < 0 || _sel >= picks.Count)
            {
                GUILayout.Label("点某一行右侧「选中」后，用下面的键盘输入数值。");
                return;
            }

            var cur = picks[_sel];
            bool pct = IsPercent(cur.type);
            GUILayout.Label($"目标：{TypeName(cur.type)}   当前 {DisplayText(cur.type, cur.display)}   "
                          + (pct ? "（输入 6 = +6%）" : "（输入 5 = +5）"));

            GUILayout.BeginHorizontal();
            GUILayout.Label("输入", GUILayout.Width(36));
            GUILayout.Label(string.IsNullOrEmpty(_input) ? "—" : _input, GUILayout.Width(120));
            if (GUILayout.Button("应用", GUILayout.Width(66))) ApplyInput(picks, pct);
            if (GUILayout.Button("清空输入", GUILayout.Width(80))) _input = "";
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            for (int d = 1; d <= 7; d++) { int dd = d; if (GUILayout.Button(dd.ToString(), GUILayout.Width(36))) Append(dd.ToString()); }
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("8", GUILayout.Width(36))) Append("8");
            if (GUILayout.Button("9", GUILayout.Width(36))) Append("9");
            if (GUILayout.Button("0", GUILayout.Width(36))) Append("0");
            if (GUILayout.Button(".", GUILayout.Width(36))) Append(".");
            if (GUILayout.Button("±", GUILayout.Width(36))) { if (_input.StartsWith("-")) _input = _input.Substring(1); else _input = "-" + _input; }
            if (GUILayout.Button("←", GUILayout.Width(36))) { if (_input.Length > 0) _input = _input.Substring(0, _input.Length - 1); }
            GUILayout.Label("支持小数与负数", GUILayout.Width(140));
            GUILayout.EndHorizontal();
        }

        private void DrawRarityTable()
        {
            GUILayout.Space(4);
            GUILayout.Label("—— 品质 → 词条（只读，来自游戏 RareData 表）——");
            try
            {
                var list = ReGameController.Instance != null ? ReGameController.Instance.rareData : null;
                if (list == null) { GUILayout.Label("（未读到 RareData，进一次游戏后就会显示）"); return; }
                for (int i = 0; i < list.Count; i++)
                {
                    var r = list[i];
                    if (r == null) continue;
                    GUILayout.Label($"rareLv {i}  {r.rareName}    词条总点数 {r.pointMin}~{r.pointMax}    条数上限 {r.maxSpeNum}");
                }
            }
            catch (Exception e) { GUILayout.Label("读取品质表失败: " + e.Message); }
        }

        internal static string RareNameOf(int rareLv)
        {
            try
            {
                var list = ReGameController.Instance != null ? ReGameController.Instance.rareData : null;
                if (list != null && rareLv >= 0 && rareLv < list.Count && list[rareLv] != null
                    && !string.IsNullOrEmpty(list[rareLv].rareName))
                    return list[rareLv].rareName;
            }
            catch { }
            return "";
        }

        internal static string DecoTypeName(int type)
        {
            try
            {
                var names = GlobalData.DecorationTypeName;
                if (names != null && type >= 0 && type < names.Length && !string.IsNullOrEmpty(names[type])) return names[type];
            }
            catch { }
            return "类型" + type;
        }

        private void Append(string s)
        {
            if (s == "." && _input.Contains(".")) return;
            if (s == "." && (_input.Length == 0 || _input == "-")) _input += "0";
            if (_input.Replace("-", "").Replace(".", "").Length >= 7) return;
            _input += s;
        }

        private void ApplyInput(List<AffixPick> picks, bool pct)
        {
            float v;
            if (!float.TryParse(_input, System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out v))
            {
                Log.LogWarning($"[Affix] 输入无效：\"{_input}\"");
                return;
            }
            if (_sel < 0 || _sel >= picks.Count) return;
            picks[_sel].display = v;
            SavePreset();
            _input = "";
        }
    }

    // ================================================================= 补丁
    /// 制作上下文标记：只在 CraftEquipFinished 执行期间认为是"制作"
    [HarmonyPatch(typeof(WorkShopUIController), "CraftEquipFinished")]
    internal static class Patch_CraftFinished
    {
        static void Prefix() { CraftEditorPlugin.InCraft = true; }
        static void Postfix() { CraftEditorPlugin.InCraft = false; CraftEditorPlugin.Log?.LogInfo("[Craft] 制作回调结束"); }
    }

    /// 护甲词条生成 → 品质强制（改参数）+ 词条方案覆盖（改结果）
    [HarmonyPatch(typeof(ReGameController), "ArmorSpeGenerator")]
    internal static class Patch_ArmorSpe
    {
        /// 品质强制：改参数而不是改结果，这样点数/条数/价值都按新品质重算
        static void Prefix(ref int rareLv)
        {
            try
            {
                int force = CraftEditorPlugin.CfgArmorRareLv.Value;
                if (force >= 0) rareLv = Mathf.Clamp(force, 0, 6);
            }
            catch { }
        }

        static void Postfix(ReArmorData __result)
        {
            try { CraftEditorPlugin.ApplyAffix(__result); }
            catch (Exception e) { CraftEditorPlugin.Log?.LogError("[Affix] armor: " + e.Message); }
        }
    }

    /// 饰品生成 → 品质强制 + 类型强制 + 词条覆盖（1 参重载会调用 2 参，所以只补 2 参）
    [HarmonyPatch(typeof(ReGameController), "DecorationGenerator",
        new[] { typeof(int), typeof(bool) })]
    internal static class Patch_DecoGen
    {
        /// 品质强制（原版内部还会 Clamp 到 2~6）
        static void Prefix(ref int rareLv)
        {
            try
            {
                int force = CraftEditorPlugin.CfgDecoRareLv.Value;
                if (force >= 0) rareLv = Mathf.Clamp(force, 2, 6);
            }
            catch { }
        }

        static void Postfix(ReDecorationData __result)
        {
            try
            {
                // 产出类型强制（原版 Random.Range(0,4) 只会出前 4 种）
                int type = CraftEditorPlugin.CfgDecoType.Value;
                if (__result != null && type >= 0)
                {
                    __result.decorationType = type;
                    __result.name = CraftEditorPlugin.DecoTypeName(type);
                }
                CraftEditorPlugin.ApplyAffix(__result);
            }
            catch (Exception e) { CraftEditorPlugin.Log?.LogError("[Affix] deco: " + e.Message); }
        }
    }

    /// 制作成功率：返回 100 → SuccessBar 宽度 = Min(2, 100/50) = 2，区间铺满
    [HarmonyPatch(typeof(WorkShopUIController), "GetCraftSuccessRate")]
    internal static class Patch_CraftRate
    {
        static void Postfix(ref float __result)
        {
            try
            {
                if (CraftEditorPlugin.CfgForceSuccess.Value) __result = 100f;
            }
            catch { }
        }
    }

    /// 强化必成功：强化的成功率是内联算的
    ///   (0.9f − 0.1f × 当前强化等级 + enhanceSuccessRateAdd) × 100
    /// 制作与强化最终都汇聚到这个 7 参 StartDoingStuff
    [HarmonyPatch(typeof(LocalEventController), "StartDoingStuff",
        new[] { typeof(string), typeof(float), typeof(string), typeof(bool), typeof(float), typeof(float), typeof(GameObject) })]
    internal static class Patch_StartDoingStuff
    {
        static void Prefix(string __2, ref float __5)
        {
            try
            {
                if (!CraftEditorPlugin.CfgForceSuccess.Value) return;
                if (__2 == "EnhanceFinished" || __2 == "CraftEquipFinished")
                    __5 = 100f;      // successRate 拉满
            }
            catch (Exception e) { CraftEditorPlugin.Log?.LogError("[Force] " + e.Message); }
        }
    }

    /// 强化材料减免：材料 = 4 种资源 × GetEnhanceCost(强化等级, 品质, 装备等级)
    [HarmonyPatch(typeof(WorkShopUIController), "GetEnhanceCost")]
    internal static class Patch_EnhanceCost
    {
        static void Postfix(ref int __result)
        {
            try
            {
                if (!CraftEditorPlugin.CfgFreeMaterial.Value) return;
                float rate = Mathf.Clamp(CraftEditorPlugin.CfgCostRate.Value, 0f, 5f);
                __result = Mathf.Max(0, Mathf.RoundToInt(__result * rate));
            }
            catch (Exception e) { CraftEditorPlugin.Log?.LogError("[Enhance] cost: " + e.Message); }
        }
    }
}
