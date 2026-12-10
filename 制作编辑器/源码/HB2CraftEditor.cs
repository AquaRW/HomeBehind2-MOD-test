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
// 词条编辑模型（v1.2.0 起统一为「点数」）：
//   实际存储值 = 点数 × heroSpeDataBase[类型].speValue
//   原版每条词条恰好 5 点（ManageSpeBuffByValue 把每条压到 5 点），
//   所以用 5 点造出来的就是游戏里本来可能滚出的数值，不会造出超模装备。
//   两道上限：条数 ≤ RareData.maxSpeNum；总点数 ≤ RareData.pointMax（StrictPoints 开关，默认开）。
//
// 备注：武器在本作里没有制作途径（武器生成器只被掉落/商店/敌人使用），所以只处理护甲与饰品。
//       武器词条编辑在另一个 mod：HB2WeaponEditor。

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
        public int points = 5;   // 点数：实际存储值 = 点数 × heroSpeDataBase[type].speValue
                                 // 原版每条词条恰好 5 点，所以默认 5 造出来的就是原版可能存在的数值
        public float display;    // 【旧格式】v1.1.0 及以前按显示值保存，载入时自动换算成点数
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
        public const string VERSION = "1.3.1";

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
        // 掉落品质下限（只影响掉落/商店/敌人，不影响制作；-1 = 不改）
        internal static ConfigEntry<int> CfgArmorDropMin;
        internal static ConfigEntry<int> CfgDecoDropMin;
        // 严格点数（总点数不得超过品质的原版上限）
        internal static ConfigEntry<bool> CfgStrictPoints;

        // ---------------- 方案 ----------------
        internal static readonly List<AffixPick> Picks = new List<AffixPick>();      // 装备（护甲）
        internal static readonly List<AffixPick> DecoPicks = new List<AffixPick>();  // 饰品专属
        static string PresetPath;

        // ---------------- 制作上下文 ----------------
        internal static bool InCraft;

        // 最近一次词条应用结果（面板显示用）
        internal static string LastNote = "";

        // 材料倍率原始值（用于关掉开关时还原）
        static float _origCostRate = -1f;

        private Harmony _harmony;

        // ---------------- UI ----------------
        bool _show;
        Rect _win = new Rect(150, 60, 660, 520);
        int _page;                       // 0 = 装备制作, 1 = 饰品制作
        int _pickerRow = -1;             // 正在选类型的那一行
        bool _typePickerOpen;
        Vector2 _typeScroll, _pickScroll;
        int _step = 1;                   // 点数步进
        internal static int AppliedCount;   // 本次会话成功应用方案的次数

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
            CfgStrictPoints = Config.Bind("Craft", "StrictPoints", true,
                "严格点数：每条词条 ≤5 点、总点数 ≤ 该品质的 pointMax、条数 ≤ maxSpeNum —— 保证造出来的数值在游戏原版可滚动范围内；关掉可自由设置（会造出原版不存在的装备）");
            CfgArmorDropMin = Config.Bind("Drop", "ArmorMinRareLv", -1,
                "掉落护甲品质下限：【会影响掉落/商店/敌人掉落】-1 = 不改；0~6 = 低于该品级的提升上来，本来更高的不动。不影响制作");
            CfgDecoDropMin = Config.Bind("Drop", "DecoMinRareLv", -1,
                "掉落饰品品质下限：【会影响掉落/商店/敌人掉落】-1 = 不改；2~6 = 低于该品级的提升上来（原版钳 2~6）。不影响制作");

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
                int limit = PointBudget(rareLv);      // 严格模式下的「净额」预算（绝对值上限）
                int wantTotal = TotalPoints(picks);

                // 原版硬约束（严格模式）：
                //   ① 每条词条 |点数| ≤ 5   —— ManageSpeBuffByValue 把每条压到恰好 5 点
                //   ② 条数 ≤ RareData.maxSpeNum
                //   ③ 净额 |Σ点数| ≤ PointBudget —— 正向品质 = pointMax，负向品质 = |pointMin|
                // 注意 ③ 校验的是「代数和」，所以可以用负词条去换预算：
                //   +5 +5 +5 +5 −5 −5 = 10，净额仍等于完美品质的 10 点，但拿到了 4 条想要的属性。
                if (CfgStrictPoints.Value && limit <= 0)
                {
                    LastNote = $"[跳过]「{RareNameOf(rareLv)}」品质的词条预算为 {MinPoints(rareLv)}~{MaxPoints(rareLv)}，没有可用预算，本次用游戏随机词条";
                    Log?.LogInfo("[Affix] " + LastNote);
                    return;
                }

                var neu = new HeroSpeAddData();
                int applied = 0;
                int acc = 0;              // 已写入的净点数（可正可负）
                int clampNote = 0;
                int skipNote = 0;

                foreach (var p in picks)
                {
                    if (applied >= cap) break;             // 条数上限
                    if (p == null || p.type < 0) continue;

                    int pts = p.points;
                    if (pts == 0) { skipNote++; continue; }  // 0 点不占位置

                    if (CfgStrictPoints.Value)
                    {
                        // 单条绝对值上限 5
                        int abs = Math.Abs(pts);
                        if (abs > 5) { abs = 5; clampNote++; }
                        int sign = pts > 0 ? 1 : -1;

                        // 按方向裁剪到剩余净额
                        if (Math.Abs(acc + sign * abs) > limit)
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

                string capPart = CfgStrictPoints.Value
                    ? $"（严格：单条|点数|≤5、净额|{acc}|≤{limit}、条数 {applied}≤{cap}）"
                    : "（非严格：未限制）";
                if (clampNote > 0 || skipNote > 0)
                    LastNote = $"已应用 {applied} 条 / 净点数 {acc}（方案想写 {wantTotal}；裁剪 {clampNote} 处、跳过 {skipNote} 处）到「{item.name}」{capPart}";
                else
                    LastNote = $"已应用 {applied} 条 / 净点数 {acc} 到「{item.name}」{capPart}";
                AppliedCount++;
                if (CfgVerbose.Value)
                    Log?.LogInfo($"[Affix] {item.name} rareLv={rareLv} 应用 {applied}/{picks.Count} 条，净点数 {acc}（原方案 {wantTotal}），净额上限 {limit}，条数上限 {cap}");
            }
            catch (Exception e) { Log?.LogError("[Affix] " + e.Message); }
        }

        /// 严格模式下的净额预算（绝对值上限）：
        ///   正向品质（pointMax ≥ 0）→ pointMax，例如 完美 = 10
        ///   负向品质（pointMax &lt; 0）→ |pointMin|，例如 损坏 = 8
        internal static int PointBudget(int rareLv)
        {
            int pmax = MaxPoints(rareLv);
            if (pmax >= 0) return pmax;
            return Math.Abs(MinPoints(rareLv));
        }

        /// 该品质的原版词条总点数上限（RareData.pointMax；低品质是负数，因为词条本身是负面效果）
        internal static int MaxPoints(int rareLv)
        {
            try
            {
                var list = ReGameController.Instance?.rareData;
                if (list != null && rareLv >= 0 && rareLv < list.Count && list[rareLv] != null)
                    return list[rareLv].pointMax;
            }
            catch { }
            return 10;
        }

        /// 该品质的原版词条总点数下限
        internal static int MinPoints(int rareLv)
        {
            try
            {
                var list = ReGameController.Instance?.rareData;
                if (list != null && rareLv >= 0 && rareLv < list.Count && list[rareLv] != null)
                    return list[rareLv].pointMin;
            }
            catch { }
            return 0;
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

        /// "损坏 3 条 ｜ 粗劣 2 条 ｜ …"（直接取自游戏 RareData 表）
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

        /// "损坏 -8~-6 ｜ 粗劣 -5~-3 ｜ …"（词条总点数范围，同样来自 RareData）
        internal static string RarityPointSummary()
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
                    parts.Add(r.pointMin == r.pointMax ? $"{nm} {r.pointMin}" : $"{nm} {r.pointMin}~{r.pointMax}");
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

        /// 每点对应的存储值（原版词条每条恰好 5 点，所以 5 × 此值 = 一条的标准数值）
        internal static float SpeValue(int type)
        {
            try
            {
                var gd = ReGameDataController.Instance;
                var b = gd?.heroSpeDataBase;
                if (b != null && type >= 0 && type < b.Count && b[type] != null) return b[type].speValue;
            }
            catch { }
            return 0f;
        }

        /// 点数 → 实际存储值
        internal static float PointsToRaw(int type, int points) => points * SpeValue(type);

        /// 实际存储值 → 显示文本（百分比类 ×100 并带 %）
        internal static string RawToDisplayText(int type, float raw)
        {
            bool pct = IsPercent(type);
            float v = pct ? raw * 100f : raw;
            if (Math.Abs(v) < 1e-6f) return pct ? "0%" : "0";
            return v.ToString(pct ? "+0.##;-0.##;0" : "+0.###;-0.###;0") + (pct ? "%" : "");
        }

        internal static string PickText(AffixPick p)
        {
            if (p == null) return "（空）";
            return $"{TypeName(p.type)} 点数{p.points} = {RawToDisplayText(p.type, PointsToRaw(p.type, p.points))}";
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

        /// 旧格式（显示值）→ 点数。字典没加载完时返回 0 表示无法换算。保留正负号。
        internal static int DisplayToPoints(int type, float display)
        {
            float sv = SpeValue(type);
            if (Math.Abs(sv) < 1e-9f) return 0;
            float raw = DisplayToRaw(type, display);
            int pts = Mathf.RoundToInt(raw / sv);
            if (pts == 0) pts = raw > 0f ? 1 : -1;      // 0 不是合法点数
            return Mathf.Clamp(pts, -99, 99);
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
                MigrateLegacy(Picks);
                MigrateLegacy(DecoPicks);
                Log.LogInfo($"[Preset] 载入词条方案：装备 {Picks.Count} 条 / 饰品 {DecoPicks.Count} 条（点数模式）");
            }
            catch (Exception e) { Log?.LogWarning("[Preset] 载入失败: " + e.Message); }
        }

        /// v1.1.0 及以前的方案按「显示值」保存，这里换算成点数（保留正负号）。
        private static void MigrateLegacy(List<AffixPick> picks)
        {
            foreach (var p in picks)
            {
                if (p == null) continue;
                if (Math.Abs(p.display) > 1e-9f)
                {
                    int pts = DisplayToPoints(p.type, p.display);
                    p.points = pts != 0 ? pts : 5;
                    p.display = 0f;
                }
                else if (p.points == 0)
                {
                    p.points = 5;                       // 异常兜底（0 不是合法点数）
                }
            }
        }

        private static void SavePreset()
        {
            try
            {
                foreach (var p in Picks) if (p != null) p.display = 0f;
                foreach (var p in DecoPicks) if (p != null) p.display = 0f;
                var p2 = new AffixPreset
                {
                    picks = new List<AffixPick>(Picks),
                    decoPicks = new List<AffixPick>(DecoPicks)
                };
                File.WriteAllText(PresetPath, JsonUtility.ToJson(p2, true));
            }
            catch (Exception e) { Log?.LogWarning("[Preset] 保存失败: " + e.Message); }
        }

        /// 方案总点数
        internal static int TotalPoints(List<AffixPick> picks)
        {
            int sum = 0;
            foreach (var p in picks) if (p != null && p.type >= 0) sum += p.points;
            return sum;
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
            if (newPage != _page) { _page = newPage; _pickerRow = -1; _typePickerOpen = false; }
            GUILayout.Space(2);

            if (_page == 0) DrawEquipPage();
            else DrawDecoPage();

            GUILayout.Space(6);
            GUILayout.Label($"本次会话已按方案制作 {AppliedCount} 件    方案文件：{PresetPath}");
            if (!string.IsNullOrEmpty(LastNote)) GUILayout.Label(LastNote);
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
            GUILayout.Label("—— 护甲品质（制作时强制；原生由时机条决定 0~6）——");
            DrawRareLvRow(CfgArmorRareLv, 0, 6);

            GUILayout.Space(2);
            GUILayout.Label("—— 护甲掉落品质下限（只影响掉落/商店/敌人，不影响制作）——");
            DrawFloorRow(CfgArmorDropMin, 0, 6);
            GUILayout.Label(CfgArmorDropMin.Value < 0
                ? "不修改：掉落的护甲品质完全按游戏原生随机。"
                : "[注意] 开启后所有来源（战利品 / 商店 / 事件 / 敌人装备）掉落的护甲都会至少是「"
                  + RareNameOf(CfgArmorDropMin.Value) + "」。");

            GUILayout.Space(4);
            DrawAffixEditor(Picks, "装备词条方案（点数 × 每点数值 = 实际加成）");
        }

        // ---------------------------------------------------------- 第 2 页：饰品
        private void DrawDecoPage()
        {
            GUILayout.Label("—— 饰品品质（制作时强制；原生钳在 2~6）——");
            DrawRareLvRow(CfgDecoRareLv, 2, 6);

            GUILayout.Space(2);
            GUILayout.Label("—— 饰品掉落品质下限（只影响掉落/商店/敌人，不影响制作）——");
            DrawFloorRow(CfgDecoDropMin, 2, 6);
            GUILayout.Label(CfgDecoDropMin.Value < 0
                ? "不修改：掉落的饰品品质完全按游戏原生随机（原版钳 2~6）。"
                : "[注意] 开启后所有来源（战利品 / 商店 / 事件 / 敌人装备）掉落的饰品都会至少是「"
                  + RareNameOf(CfgDecoDropMin.Value) + "」。");

            GUILayout.Space(4);
            GUILayout.Label("—— 饰品产出类型（只影响制作，原生只会随机出前 4 种）——");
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
            DrawAffixEditor(DecoPicks, "饰品专属词条方案（点数模式，独立于装备）");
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

        /// 掉落下限：-1 = 不改，其余 = 至少该品级
        private void DrawFloorRow(ConfigEntry<int> cfg, int min, int max)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("下限", GUILayout.Width(40));
            bool off = cfg.Value < 0;
            if (GUILayout.Toggle(off, "不修改", "Button", GUILayout.Width(60)) && !off) cfg.Value = -1;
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
            if (GUILayout.Button("添加词条 ▼", GUILayout.Width(110))) AddPickDialog(picks);
            if (GUILayout.Button("清空方案", GUILayout.Width(90))) { picks.Clear(); _pickerRow = -1; _typePickerOpen = false; SavePreset(); }
            GUILayout.Label($"已选 {picks.Count} 条  总点数 {TotalPoints(picks)}", GUILayout.Width(170));
            GUILayout.Label("步进", GUILayout.Width(32));
            if (GUILayout.Button("-", GUILayout.Width(22))) _step = Mathf.Max(1, _step - 1);
            GUILayout.Label(_step.ToString(), GUILayout.Width(24));
            if (GUILayout.Button("+", GUILayout.Width(22))) _step = Mathf.Min(20, _step + 1);
            GUILayout.EndHorizontal();

            GUILayout.Label("条数上限（按品质）：" + RarityAffixSummary());
            GUILayout.Label("点数范围（按品质）：" + RarityPointSummary());
            bool strict = CfgStrictPoints.Value;
            if (GUILayout.Toggle(strict, " 严格点数（单条 |点数|≤5、净额 |Σ点数| ≤ 品质预算、条数 ≤ maxSpeNum）", GUILayout.Width(490)) != strict)
                CfgStrictPoints.Value = !strict;
            GUILayout.Label(CfgStrictPoints.Value
                ? "校验「代数和」：可用负词条换预算，如 +5+5+5+5−5−5 = 净额 10（完美上限），却拿到 4 条正属性。负词条 = 减益，1 点按 − 直接跳 −1。"
                : "严格点数已关闭：点数不限（含负数），会造出原版不可能存在的装备。");

            // ---- 类型选择器 ----
            if (_typePickerOpen && _pickerRow >= 0 && _pickerRow < picks.Count)
            {
                GUILayout.Label($"为第 {_pickerRow + 1} 条选择类型：");
                int tc = TypeCount();
                _typeScroll = GUILayout.BeginScrollView(_typeScroll, GUILayout.Height(96));
                for (int i = 0; i < tc; i++)
                {
                    if (GUILayout.Button($"{i}. {TypeName(i)}{(IsPercent(i) ? "（百分比）" : "")}  每点 {SpeValue(i):0.####}", "Button"))
                    {
                        picks[_pickerRow].type = i;
                        _typePickerOpen = false;
                        _pickerRow = -1;
                        SavePreset();
                    }
                }
                GUILayout.EndScrollView();
            }

            // ---- 词条行 ----
            _pickScroll = GUILayout.BeginScrollView(_pickScroll, GUILayout.Height(120));
            for (int i = 0; i < picks.Count; i++)
            {
                var p = picks[i];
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
                    SavePreset();
                }
                GUILayout.Label($"点数 {p.points}", GUILayout.Width(64));
                if (GUILayout.Button("+", GUILayout.Width(26)))
                {
                    int np = p.points + _step;
                    if (np == 0) np = _step;                        // 跳过 0：−1 → 1
                    p.points = Mathf.Min(CfgStrictPoints.Value ? 5 : 99, np);
                    SavePreset();
                }
                GUILayout.Label("= " + RawToDisplayText(p.type, PointsToRaw(p.type, p.points)), GUILayout.Width(110));
                if (GUILayout.Button("×", GUILayout.Width(26)))
                {
                    picks.RemoveAt(i);
                    if (_pickerRow == i) { _pickerRow = -1; _typePickerOpen = false; }
                    SavePreset();
                    break;
                }
                GUILayout.EndHorizontal();
            }
            if (picks.Count == 0) GUILayout.Label("（空方案 —— 制作时保持游戏随机词条）");
            GUILayout.EndScrollView();

            GUILayout.Label("点数 × 每点数值 = 实际加成；正数增益、负数减益。原版每条恰好 5 点，");
            GUILayout.Label("严格模式下用负词条腾预算，可以让想要的属性条数变多而净额不变。");
        }

        private void AddPickDialog(List<AffixPick> picks)
        {
            picks.Add(new AffixPick { type = 0, points = 5 });
            _pickerRow = picks.Count - 1;
            _typePickerOpen = true;
            SavePreset();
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
    /// 注意：ArmorSpeGenerator 是「制作」和「掉落/商店/敌人」共用的，
    ///      用 InCraft 分流：制作时按锁定值，掉落时按下限值（默认不改）
    [HarmonyPatch(typeof(ReGameController), "ArmorSpeGenerator")]
    internal static class Patch_ArmorSpe
    {
        /// 品质：改参数而不是改结果，这样点数/条数/价值都按新品质重算
        static void Prefix(ref int rareLv)
        {
            try
            {
                if (CraftEditorPlugin.InCraft)
                {
                    int force = CraftEditorPlugin.CfgArmorRareLv.Value;
                    if (force >= 0) rareLv = Mathf.Clamp(force, 0, 6);
                }
                else
                {
                    int floor = CraftEditorPlugin.CfgArmorDropMin.Value;
                    if (floor >= 0 && rareLv < floor) rareLv = Mathf.Clamp(floor, 0, 6);
                }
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
    /// 同样被制作和掉落共用，用 InCraft 分流
    [HarmonyPatch(typeof(ReGameController), "DecorationGenerator",
        new[] { typeof(int), typeof(bool) })]
    internal static class Patch_DecoGen
    {
        /// 品质（原版内部还会 Clamp 到 2~6）
        static void Prefix(ref int rareLv)
        {
            try
            {
                if (CraftEditorPlugin.InCraft)
                {
                    int force = CraftEditorPlugin.CfgDecoRareLv.Value;
                    if (force >= 0) rareLv = Mathf.Clamp(force, 2, 6);
                }
                else
                {
                    int floor = CraftEditorPlugin.CfgDecoDropMin.Value;
                    if (floor >= 0 && rareLv < floor) rareLv = Mathf.Clamp(floor, 2, 6);
                }
            }
            catch { }
        }

        static void Postfix(ReDecorationData __result)
        {
            try
            {
                // 产出类型强制：原版 Random.Range(0,4) 只会出前 4 种 —— 只影响制作
                int type = CraftEditorPlugin.CfgDecoType.Value;
                if (__result != null && type >= 0 && CraftEditorPlugin.InCraft)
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
