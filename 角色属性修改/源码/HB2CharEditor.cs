// HB2CharEditor v0.2 — 归家异途2 角色编辑器（外貌 / 属性 / 天赋·职业）
// Unity 2017.4.30f1 / Mono x64 / BepInEx 5.4.23.6
//
// 机制依据（全部由 Assembly-CSharp 的 IL 实证，见 属性天赋职业_数据勘察.md）:
//   外貌   HeroData.heroFaceData.faceID[8]（GlobalData.FaceTypeName = 脸鼻眼眉嘴胡配发，-1=隐藏）
//          → Hero.RefreshHeroFace() + HeroFaceController.GenerateHeroFace()
//   服装   spine skin = "skin" + JobData.skinID + (女?"f":"")  → Skeleton.SetSkin()
//   属性   RePlayer.CountArmyInfo(hd,true) 是唯一重算入口
//          聚合 baseAttri + baseSpeAddData + 年龄/身高/体重/兴趣 + buff + 装备 + 队伍
//   天赋   JobData.talent[i].talentChoice[j] → AddTalent 累加进 baseSpeAddData
//          第 i 层需 lv >= (i+1)*5；talentAdded 记录每层选了第几项
//          ⚠ baseSpeAddData 还含读书/药水/特训等事件奖励 → 只能用差值法，禁止整体重置
//   职业   jobName + skillData 整体替换 + 技能等级按 GlobalData.UnlockSkillLv 重置
//
// UI 结构参考 Workshop 3352620249（太吾 ScriptTrainer 整合版）:
//   页签导航 / 顶部显示当前角色 / 刷新全部 / 数值实时显示 / 范围校验 / 功能层与UI层分离

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace HB2CharEditor
{
    [Serializable]
    public class PresetData
    {
        public string name = "preset";
        public int sex;
        public List<int> faceID = new List<int>();
        public int skinId = -1;
        public string note = "";
    }

    // ===================================================================== 功能层
    internal static class Scripts
    {
        public static string[] PartNames()
        {
            try { var n = GlobalData.FaceTypeName; if (n != null && n.Length >= 8) return n; } catch { }
            return new[] { "脸", "鼻", "眼", "眉", "嘴", "胡", "配", "发" };
        }

        public static string[] AttriNames()
        {
            try { var n = GlobalData.AttriName; if (n != null && n.Length >= 5) return n; } catch { }
            return new[] { "力量", "敏捷", "智力", "体质", "意志" };
        }

        public static int[] UnlockSkillLv()
        {
            try { var a = GlobalData.UnlockSkillLv; if (a != null && a.Length >= 3) return a; } catch { }
            return new[] { 0, 5, 10 };
        }

        public static int MaxLevel()
        {
            try { int m = GlobalData.MaxLv; if (m > 1) return m; } catch { }
            return 100;
        }

        /// 改等级：必须联动 ①最大经验 ②技能解锁 ③属性点补发（可选），否则会出半残角色
        public static void SetLevel(HeroData hd, int newLv, bool grantAttri)
        {
            if (hd == null) return;
            int old = hd.lv;
            newLv = Mathf.Clamp(newLv, 1, MaxLevel());
            if (newLv == old) return;
            hd.lv = newLv;

            try { hd.maxExp = hd.GetMaxExp(); } catch { }
            if (hd.exp > hd.maxExp) hd.exp = hd.maxExp;

            // 技能解锁（与 RePlayer.LevelUp 同规则：未解锁且达标 → 0 级）
            try
            {
                var unlock = UnlockSkillLv();
                if (hd.skillLevel != null)
                    for (int i = 0; i < hd.skillLevel.Count && i < unlock.Length; i++)
                        if (hd.skillLevel[i] < 0 && newLv >= unlock[i]) hd.skillLevel[i] = 0;
            }
            catch { }

            // 升级补发属性点（游戏原生每级 +2，可用 attriEveryLv 覆盖）
            if (grantAttri && newLv > old)
            {
                int per = (hd.attriEveryLv > 0) ? hd.attriEveryLv : 2;
                hd.leftAttri += per * (newLv - old);
            }

            Recalc(hd);
        }

        public static List<int> FaceList(HeroData hd)
        {
            if (hd == null) return new List<int>();
            if (hd.heroFaceData == null) hd.heroFaceData = new HeroFaceData();
            var l = hd.heroFaceData.faceID;
            if (l == null) { l = new List<int>(); hd.heroFaceData.faceID = l; }
            while (l.Count < 8) l.Add(-1);
            return l;
        }

        public static List<int> BaseAttri(HeroData hd)
        {
            var l = hd.baseAttri;
            if (l == null) { l = new List<int>(); hd.baseAttri = l; }
            while (l.Count < 5) l.Add(1);
            return l;
        }

        public static JobData Job(HeroData hd)
        {
            try
            {
                var gd = ReGameDataController.Instance;
                if (gd == null || hd == null || string.IsNullOrEmpty(hd.jobName)) return null;
                return gd.GetJobData(hd.jobName);
            }
            catch { return null; }
        }

        public static JobData JobById(int id)
        {
            try { var gd = ReGameDataController.Instance; return gd != null ? gd.GetJobData(id) : null; }
            catch { return null; }
        }

        public static string SpeText(HeroSpeAddData d)
        {
            if (d == null) return "（无）";
            try
            {
                var gd = ReGameDataController.Instance;
                if (gd != null)
                {
                    string s = gd.GetSpeDescribeText(d, false);
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            catch { }
            try
            {
                if (d.heroSpeAddData == null) return "（无）";
                var names = AttriNames();
                var parts = new List<string>();
                for (int i = 0; i < d.heroSpeAddData.Count && i < names.Length; i++)
                    if (Math.Abs(d.heroSpeAddData[i]) > 0.001f) parts.Add($"{names[i]}{d.heroSpeAddData[i]:+0.##;-0.##}");
                return parts.Count == 0 ? "（无加成）" : string.Join(" ", parts.ToArray());
            }
            catch { return "（无法解析）"; }
        }

        // 重算（唯一入口）
        public static void Recalc(HeroData hd, bool withVisual = false)
        {
            if (hd == null) return;
            try
            {
                var rp = RePlayer.Instance;
                if (rp != null) rp.CountArmyInfo(hd, true);
                hd.heroDetailDirty = true;
            }
            catch (Exception e) { CharEditorPlugin.Log?.LogError("[Recalc] " + e.Message); }
            if (withVisual) RefreshVisual(hd);
        }

        public static void RefreshVisual(HeroData hd)
        {
            try
            {
                foreach (var hero in CharEditorPlugin.LiveHeroes())
                {
                    if (hero == null || hero.heroData != hd) continue;
                    try { hero.RefreshHeroFace(); } catch { }
                    try
                    {
                        if (hero.heroIcon != null && hero.heroIcon.heroFaceController != null)
                            hero.heroIcon.heroFaceController.GenerateHeroFace(hd);
                    }
                    catch { }
                }
            }
            catch { }
        }

        // ---------------- 天赋 ----------------
        public static int TalentsChosen(HeroData hd) => hd?.talentAdded?.Count ?? 0;

        public static List<HeroSpeAddData> TierChoices(HeroData hd, int tier)
        {
            var jd = Job(hd);
            if (jd == null || jd.talent == null || tier < 0 || tier >= jd.talent.Count) return null;
            var t = jd.talent[tier];
            return t?.talentChoice;
        }

        public static bool SelectTalent(HeroData hd, int tier, int choice)
        {
            try
            {
                var choices = TierChoices(hd, tier);
                if (choices == null || choice < 0 || choice >= choices.Count) return false;
                if (hd.baseSpeAddData == null) hd.baseSpeAddData = new HeroSpeAddData();

                int chosen = TalentsChosen(hd);
                if (tier > chosen) return false;                  // 只能按层顺序选

                if (tier == chosen)
                {
                    hd.baseSpeAddData = hd.baseSpeAddData + choices[choice];
                    hd.talentAdded.Add(choice);
                }
                else
                {
                    if (hd.talentAdded[tier] == choice) return false;
                    var old = TierChoices(hd, tier);
                    int oldIdx = hd.talentAdded[tier];
                    if (old != null && oldIdx >= 0 && oldIdx < old.Count)
                        hd.baseSpeAddData = hd.baseSpeAddData - old[oldIdx];
                    hd.baseSpeAddData = hd.baseSpeAddData + choices[choice];
                    hd.talentAdded[tier] = choice;
                }
                Recalc(hd);
                return true;
            }
            catch (Exception e) { CharEditorPlugin.Log?.LogError("[Talent] " + e.Message); return false; }
        }

        public static void ClearTalents(HeroData hd)
        {
            try
            {
                if (hd?.talentAdded == null) return;
                for (int i = hd.talentAdded.Count - 1; i >= 0; i--)
                {
                    var choices = TierChoices(hd, i);
                    int idx = hd.talentAdded[i];
                    if (choices != null && idx >= 0 && idx < choices.Count)
                        hd.baseSpeAddData = hd.baseSpeAddData - choices[idx];
                }
                hd.talentAdded.Clear();
                Recalc(hd);
            }
            catch (Exception e) { CharEditorPlugin.Log?.LogError("[Talent] clear: " + e.Message); }
        }

        // ---------------- 职业 ----------------
        public static bool ChangeJob(HeroData hd, int jobId)
        {
            try
            {
                var jd = JobById(jobId);
                if (jd == null || hd == null) return false;
                if (hd.jobName == jd.name) return false;

                ClearTalents(hd);                    // 天赋树随职业变 → 先按差值回滚
                hd.jobName = jd.name;
                if (hd.skillData == null) hd.skillData = new List<SkillData>();
                hd.skillData.Clear();
                if (jd.skill != null)
                    for (int i = 0; i < jd.skill.Count; i++) hd.skillData.Add(jd.skill[i]);

                // 技能等级按解锁门槛重置
                var unlock = UnlockSkillLv();
                if (hd.skillLevel == null) hd.skillLevel = new List<int>();
                int slots = 3;
                hd.skillLevel.Clear();
                for (int i = 0; i < slots; i++)
                {
                    int need = i < unlock.Length ? unlock[i] : 0;
                    hd.skillLevel.Add(hd.lv >= need ? 0 : -1);
                }

                Recalc(hd, true);
                CharEditorPlugin.ApplySkinFor(hd);   // 服装跟着职业变（若有自定义服装则用自定义）
                return true;
            }
            catch (Exception e) { CharEditorPlugin.Log?.LogError("[Job] " + e.Message); return false; }
        }

        // ---------------- 天赋加成（含角色天赋 roll 点 / 职业天赋 / 事件奖励）----------------
        public static int SpeCount()
        {
            try
            {
                var gd = ReGameDataController.Instance;
                if (gd != null && gd.heroSpeDataBase != null && gd.heroSpeDataBase.Count > 0)
                    return gd.heroSpeDataBase.Count;
            }
            catch { }
            return 26;
        }

        public static string SpeName(int i)
        {
            try
            {
                var gd = ReGameDataController.Instance;
                var b = gd?.heroSpeDataBase;
                if (b != null && i >= 0 && i < b.Count && b[i] != null && !string.IsNullOrEmpty(b[i].name))
                    return b[i].name.Replace("百分比", "");   // 游戏显示时也去掉"百分比"字样，数值后面带 %
            }
            catch { }
            return "idx" + i;
        }

        public static float SpeGet(HeroData hd, int i)
        {
            try
            {
                var d = hd?.baseSpeAddData;
                if (d?.heroSpeAddData == null || i < 0 || i >= d.heroSpeAddData.Count) return 0f;
                return d.heroSpeAddData[i];
            }
            catch { return 0f; }
        }

        public static void SpeSet(HeroData hd, int i, float v)
        {
            try
            {
                if (hd.baseSpeAddData == null) hd.baseSpeAddData = new HeroSpeAddData();
                var l = hd.baseSpeAddData.heroSpeAddData;
                if (l == null) return;
                while (l.Count <= i) l.Add(0f);
                l[i] = v;
                Recalc(hd);
            }
            catch (Exception e) { CharEditorPlugin.Log?.LogError("[Spe] " + e.Message); }
        }

        /// 该类型是否按百分比显示（游戏内 showPercent）
        public static bool SpeIsPercent(int i)
        {
            try
            {
                var gd = ReGameDataController.Instance;
                var b = gd?.heroSpeDataBase;
                if (b != null && i >= 0 && i < b.Count && b[i] != null) return b[i].showPercent;
            }
            catch { }
            return false;
        }

        /// 存储值 → 显示值（百分比类型 ×100）
        public static float SpeRawToDisplay(int i, float raw) => SpeIsPercent(i) ? raw * 100f : raw;

        /// 显示值 → 存储值
        public static float SpeDisplayToRaw(int i, float disp) => SpeIsPercent(i) ? disp / 100f : disp;

        /// " +6%" / " +0.11" 这样的显示文本（与游戏内格式一致）
        public static string SpeValueText(float raw, bool pct)
        {
            float d = pct ? raw * 100f : raw;
            if (Math.Abs(d) < 1e-9f) return pct ? "0%" : "0";
            return d.ToString(pct ? "+0.##;-0.##;0" : "+0.###;-0.###;0") + (pct ? "%" : "");
        }

        /// 按显示值增减（保留给精确输入用）
        public static void SpeAddDisplay(HeroData hd, int i, float deltaDisplay)
        {
            float disp = SpeRawToDisplay(i, SpeGet(hd, i)) + deltaDisplay;
            SpeSet(hd, i, SpeDisplayToRaw(i, disp));
        }

        /// 该类型的「每点数值」（= heroSpeDataBase[i].speValue）
        /// 游戏里所有随机天赋/词条都是按「点数 × 这个值」分配的：
        ///   力量 1 / 生命上限 2 / 伤害 0.5 / 护甲 1 ……
        ///   生命上限% 0.02 / 护甲% 0.04 / 速度 0.02 / 战利品 0.02 ……
        public static float SpePointValue(int i)
        {
            try
            {
                var gd = ReGameDataController.Instance;
                var b = gd?.heroSpeDataBase;
                if (b != null && i >= 0 && i < b.Count && b[i] != null) return b[i].speValue;
            }
            catch { }
            return 1f;
        }

        /// 按「点数」增减：raw += points × speValue
        public static void SpeAddPoints(HeroData hd, int i, int points)
        {
            if (points == 0) return;
            SpeSet(hd, i, SpeGet(hd, i) + points * SpePointValue(i));
        }

        /// 「每点 = +2%」这样的说明文本
        public static string SpePointText(int i)
        {
            float v = SpePointValue(i);
            bool pct = SpeIsPercent(i);
            float d = pct ? v * 100f : v;
            string s = d.ToString(pct ? "0.##" : "0.###");
            return pct ? ("每点 " + s + "%") : ("每点 " + s);
        }

        /// 直接设定显示值（供精确输入用）
        public static void SpeSetDisplay(HeroData hd, int i, float displayValue)
            => SpeSet(hd, i, SpeDisplayToRaw(i, displayValue));

        /// 单项在游戏里显示成什么样（"+6 生命上限" / "+6% 伤势抗性"）
        public static string SpeLine(HeroData hd, int i)
        {
            try
            {
                var tmp = new HeroSpeAddData();
                while (tmp.heroSpeAddData.Count <= i) tmp.heroSpeAddData.Add(0f);
                tmp.heroSpeAddData[i] = SpeGet(hd, i);
                var gd = ReGameDataController.Instance;
                if (gd != null)
                {
                    string s = gd.GetSpeDescribeText(tmp, false);
                    if (!string.IsNullOrEmpty(s)) return s.Replace("\n", " ");
                }
            }
            catch { }
            return SpeGet(hd, i).ToString("+0.##;-0.##;0") + " " + SpeName(i);
        }

        public static int SpeNonZero(HeroData hd)
        {
            int n = 0;
            int c = SpeCount();
            for (int i = 0; i < c; i++) if (Math.Abs(SpeGet(hd, i)) > 0.0001f) n++;
            return n;
        }

        public static void ClearAllSpe(HeroData hd)
        {
            try
            {
                if (hd.baseSpeAddData?.heroSpeAddData == null) return;
                for (int i = 0; i < hd.baseSpeAddData.heroSpeAddData.Count; i++) hd.baseSpeAddData.heroSpeAddData[i] = 0f;
                Recalc(hd);
            }
            catch (Exception e) { CharEditorPlugin.Log?.LogError("[Spe] clear: " + e.Message); }
        }

        // ---------------- 品质（星级 star 1~5）----------------
        // 与 star 挂钩的四件事（IL 实证）:
        //   ① 开局基础属性点总数 = 5*(star-1) + Random.Range(1, 5*star)   （生成时）
        //   ② 开局角色天赋点数   = Random.Range(rareData[star+1].pointMin, pointMax+1)（生成时）
        //   ③ 图标颜色 / 品质名  = rareData[star+1].rareColor / rareName
        //   ④ 角色价值 GetFinalValue = 50 * (2^(star-1) + lv*0.75) * (1+valueAddRate) * shopPriceRate
        //      遣散返还也与 star 成正比
        public static RareData Rarity(int star)
        {
            try
            {
                var rc = ReGameController.Instance;
                var l = rc?.rareData;
                if (l == null) return null;
                int idx = Mathf.Clamp(star, 1, 5) + 1;
                if (idx >= 0 && idx < l.Count) return l[idx];
            }
            catch { }
            return null;
        }

        public static string RarityName(int star)
        {
            var r = Rarity(star);
            return (r != null && !string.IsNullOrEmpty(r.rareName)) ? r.rareName : ("品质" + star);
        }

        public static Color RarityColor(int star)
        {
            var r = Rarity(star);
            return r != null ? r.rareColor : Color.white;
        }

        public static void SetStar(HeroData hd, int star)
        {
            if (hd == null) return;
            star = Mathf.Clamp(star, 1, 5);
            if (hd.star == star) return;
            hd.star = star;
            hd.heroDetailDirty = true;
            Recalc(hd);
            // 图标颜色/详情由游戏自己的 Update 刷新
            try
            {
                var rp = RePlayer.Instance;
                if (rp != null) rp.SetAllHeroDetailDirty(true);
            }
            catch { }
        }

        // ---------------- 年龄/身高/体重 ----------------
        public static void SetAge(HeroData hd, int v)
        {
            if (hd == null) return;
            hd.age = Mathf.Clamp(v, 1, 120);
            Recalc(hd);
        }

        public static void SetHeight(HeroData hd, int v)
        {
            if (hd == null) return;
            int old = hd.height;
            hd.height = Mathf.Clamp(v, 100, 250);
            Recalc(hd);
            // 体型：按高度系数比例缩放现有骨架，营地里 ×0.85 之类的既有缩放不会被破坏
            float fOld = 1f + ((old / 170f) - 1f) * 0.5f;
            float fNew = 1f + ((hd.height / 170f) - 1f) * 0.5f;
            if (fOld <= 0.01f) fOld = 1f;
            float ratio = fNew / fOld;
            try
            {
                foreach (var hero in CharEditorPlugin.LiveHeroes())
                {
                    if (hero == null || hero.heroData != hd) continue;
                    var tr = hero.transform;
                    tr.localScale = tr.localScale * ratio;
                }
            }
            catch { }
        }

        public static void SetWeight(HeroData hd, int v)
        {
            if (hd == null) return;
            hd.weight = Mathf.Clamp(v, 20, 300);
            Recalc(hd);
        }

        public static string AgeBonusText(HeroData hd)
        {
            try { return SpeText(hd.GetAgeSpeAdd()); } catch { return "?"; }
        }

        public static string HeightBonusText(HeroData hd)
        {
            try { return SpeText(hd.GetHeightSpeAdd()); } catch { return "?"; }
        }

        public static string WeightBonusText(HeroData hd)
        {
            try { return SpeText(hd.GetWeightSpeAdd()); } catch { return "?"; }
        }
    }

    // ===================================================================== 插件 + UI
    [BepInPlugin(GUID, NAME, VERSION)]
    public class CharEditorPlugin : BaseUnityPlugin
    {
        public const string GUID = "com.aquaregia.hb2.chareditor";
        public const string NAME = "HB2 Character Editor";
        public const string VERSION = "0.8.2";

        internal static ManualLogSource Log;
        static ConfigEntry<bool> CfgVerbose;
        static ConfigEntry<bool> CfgAllowEarlyTalent;
        static ConfigEntry<bool> CfgGrantAttri;

        ConfigEntry<KeyCode> CfgHotkey;

        // UI 状态
        bool _show;
        Rect _win = new Rect(80, 40, 940, 680);
        Vector2 _rosterScroll, _bodyScroll, _presetScroll, _talentScroll;
        int _sel = -1;
        int _tab;
        string _presetName = "preset1";
        List<HeroData> _roster = new List<HeroData>();
        float _rosterTimer;
        bool _skinPickerOpen, _jobPickerOpen;
        Vector2 _skinScroll, _jobScroll;
        int _pendingSex = -1;      // 待二次确认的性别（-1 = 无）
        int _pendingJob = -1;      // 待二次确认的职业 id（-1 = 无）

        // 持久化
        static readonly Dictionary<string, int> Wardrobe = new Dictionary<string, int>(StringComparer.Ordinal);
        static string WardrobePath;
        static string PresetDir;

        static readonly Dictionary<Hero, int> AppliedSkin = new Dictionary<Hero, int>();

        static readonly string[] TabNames = { "外貌", "属性", "天赋加成", "职业·天赋树" };

        static readonly int[] MaxMale = { 28, 28, 28, 29, 29, 22, 20, 49 };
        static readonly int[] MaxFemale = { 27, 27, 29, 30, 37, 0, 20, 43 };

        // ================================================================ 生命周期
        private void Awake()
        {
            Log = Logger;
            CfgHotkey = Config.Bind("UI", "Hotkey", KeyCode.F7, "打开/关闭编辑器");
            CfgVerbose = Config.Bind("Debug", "Verbose", false, "详细日志");
            CfgAllowEarlyTalent = Config.Bind("Rules", "AllowEarlyTalent", false,
                "允许在等级不足时提前选择天赋层（默认关闭，与游戏一致）");
            CfgGrantAttri = Config.Bind("Rules", "GrantAttriOnLevelUp", true,
                "用面板提升等级时，按游戏规则补发属性点（每级 +2）");

            string root = Path.Combine(Paths.PluginPath, "HB2CharEditor");
            Directory.CreateDirectory(root);
            PresetDir = Path.Combine(root, "presets");
            Directory.CreateDirectory(PresetDir);
            WardrobePath = Path.Combine(root, "wardrobe.tsv");
            LoadWardrobe();

            Log.LogInfo($"=== {NAME} v{VERSION} ===  热键 {CfgHotkey.Value}  (左列队伍 / 三页签)");
            Log.LogInfo($"服装记录: {WardrobePath} ({Wardrobe.Count})  预设: {PresetDir}");
        }

        private void OnDestroy() { AppliedSkin.Clear(); }

        private void Update()
        {
            if (Input.GetKeyDown(CfgHotkey.Value))
            {
                _show = !_show;
                if (_show) RefreshRoster();
            }
            _rosterTimer += Time.unscaledDeltaTime;
            if (_rosterTimer >= 0.5f)
            {
                _rosterTimer = 0f;
                RefreshRoster();
                AutoApplyNewHeroes();
            }
        }

        // ================================================================ 队伍
        internal static List<Hero> LiveHeroes()
        {
            var res = new List<Hero>();
            try
            {
                var arr = UnityEngine.Object.FindObjectsOfType<Hero>();
                if (arr != null) res.AddRange(arr);
            }
            catch { }
            return res;
        }

        private void RefreshRoster()
        {
            var list = new List<HeroData>();
            var seen = new HashSet<HeroData>();
            try
            {
                var rp = RePlayer.Instance;
                if (rp != null && rp.PlayerData != null)
                {
                    AddList(rp.PlayerData.formation, list, seen);
                    AddList(rp.PlayerData.heros, list, seen);
                    AddList(rp.PlayerData.backup, list, seen);
                }
            }
            catch (Exception e) { if (CfgVerbose.Value) Log.LogWarning("队伍枚举失败: " + e.Message); }
            _roster = list;
            if (_sel >= _roster.Count) _sel = _roster.Count - 1;
            if (_sel < 0 && _roster.Count > 0) _sel = 0;
        }

        private static void AddList(List<HeroData> src, List<HeroData> dst, HashSet<HeroData> seen)
        {
            if (src == null) return;
            foreach (var h in src) if (h != null && seen.Add(h)) dst.Add(h);
        }

        private void AutoApplyNewHeroes()
        {
            if (Wardrobe.Count == 0) return;
            foreach (var hero in LiveHeroes())
            {
                if (hero == null || hero.heroData == null) continue;
                int want = WardrobeIdFor(hero.heroData);
                if (want < 0) continue;
                int have;
                if (AppliedSkin.TryGetValue(hero, out have) && have == want) continue;
                ApplyOutfit(hero, hero.heroData);
            }
        }

        // ================================================================ 服装
        private static string SkinName(int id, int sex) => "skin" + id + (sex != 0 ? "f" : "");

        private static string JobSkinName(HeroData hd)
        {
            string id = "0";
            try
            {
                var jd = Scripts.Job(hd);
                if (jd != null && !string.IsNullOrEmpty(jd.skinID)) id = jd.skinID;
            }
            catch { }
            return "skin" + id + (hd != null && hd.sex != 0 ? "f" : "");
        }

        /// 列出当前性别有素材的服装 id（一次性遍历，供下拉框用）
        private static List<int> ValidSkins(int sex)
        {
            var res = new List<int>();
            var data = SkData();
            for (int id = 0; id <= 50; id++)
            {
                if (data == null) { res.Add(id); continue; }
                if (SkinExists(SkinName(id, sex))) res.Add(id);
            }
            return res;
        }

        private static bool IsSkinValid(int id, int sex)
        {
            if (id < 0) return false;
            try
            {
                foreach (var hero in LiveHeroes())
                {
                    var sa = hero != null ? hero.heroSkeleton : null;
                    if (sa == null || sa.skeleton == null || sa.skeleton.Data == null) continue;
                    return sa.skeleton.Data.FindSkin(SkinName(id, sex)) != null;
                }
            }
            catch { }
            return true;
        }

        internal static void ApplySkinFor(HeroData hd)
        {
            if (hd == null) return;
            foreach (var hero in LiveHeroes())
            {
                if (hero == null || hero.heroData != hd) continue;
                ApplyOutfitStatic(hero, hd);
            }
        }

        /// 最后一道兜底：扫描全表找一个「确实存在」的 skin。
        /// 典型触发场景：把角色性别改成女，但该职业没有对应性别的素材
        /// → 职业装和衣柜服装都 FindSkin 不到 → 不设 skin → 整个模型隐形。
        private static string FallbackSkin(Spine.SkeletonData data, int sex)
        {
            if (data == null) return null;
            for (int id = 0; id <= 50; id++)
            {
                string s = SkinName(id, sex);
                if (data.FindSkin(s) != null) return s;
            }
            for (int id = 0; id <= 50; id++)          // 同性别一套都没有 → 退到男性素材
            {
                string s = SkinName(id, 0);
                if (data.FindSkin(s) != null) return s;
            }
            return null;
        }

        private static void ApplyOutfitStatic(Hero hero, HeroData hd)
        {
            try
            {
                var sa = hero?.heroSkeleton;
                if (sa == null) return;
                var sk = sa.skeleton;
                if (sk == null || sk.Data == null) return;
                int id = WardrobeIdFor(hd);
                string want = id < 0 ? JobSkinName(hd) : SkinName(id, hd.sex);
                if (sk.Data.FindSkin(want) == null)
                {
                    if (id >= 0) Log?.LogWarning($"[Skin] {want} 不存在，回退职业装");
                    want = JobSkinName(hd);
                }
                if (sk.Data.FindSkin(want) == null)
                {
                    // ★ 职业装也不存在：以前这里直接 return，结果是角色完全隐形。
                    //   现在强制挑一个确实存在的 skin，保证人至少是可见的。
                    string fb = FallbackSkin(sk.Data, hd.sex);
                    if (fb == null) { Log?.LogError($"[Skin] {hd.name} 找不到任何可用 skin"); return; }
                    Log?.LogWarning($"[Skin] {hd.name} 职业装 {JobSkinName(hd)} 不存在（性别={hd.sex}），强制回退到 {fb}");
                    want = fb;
                }
                sk.SetSkin(want);
                sk.SetSlotsToSetupPose();
                AppliedSkin[hero] = id;

                // ★ 换 skin 会把脸上各部位（脸/鼻/眼/眉/嘴/胡/配/发）的附件一并清空，
                //   必须紧跟一次贴脸，否则会出现「从营地出发后头消失」。
                //   顺序必须是 SetSkin → RefreshHeroFace，反过来会被 skin 覆盖掉。
                try { hero.RefreshHeroFace(); }
                catch (Exception e2) { Log?.LogWarning("[Skin] 贴脸失败: " + e2.Message); }
            }
            catch (Exception e) { Log?.LogError("[Skin] " + e.Message); }
        }

        // ================================================================ 素材查询（带缓存）
        // ★ 性能：以前 SkinExists 每次都调 FindObjectsOfType<Hero>()，
        //   职业下拉 51 行就是每帧 51 次全场景遍历，fps 直接掉到十几帧。
        //   现在 SkeletonData 只取一次，FindSkin 结果也缓存，之后全是字典命中。

        static Spine.SkeletonData _skData;
        static readonly Dictionary<string, bool> _skinCache = new Dictionary<string, bool>();

        /// 取一次 Spine 的 SkeletonData（所有角色的服装 skin 都定义在这份数据里）
        private static Spine.SkeletonData SkData()
        {
            if (_skData != null) return _skData;
            try
            {
                foreach (var hero in LiveHeroes())
                {
                    var sa = hero != null ? hero.heroSkeleton : null;
                    if (sa != null && sa.skeleton != null && sa.skeleton.Data != null)
                    {
                        _skData = sa.skeleton.Data;
                        break;
                    }
                }
            }
            catch { }
            return _skData;
        }

        /// 清缓存（切场景后重新取一份）
        internal static void InvalidateSkinCache()
        {
            _skData = null;
            _skinCache.Clear();
        }

        /// 任意 skin 名是否存在于当前 Spine 数据里（结果缓存）
        private static bool SkinExists(string skinName)
        {
            if (string.IsNullOrEmpty(skinName)) return false;
            bool v;
            if (_skinCache.TryGetValue(skinName, out v)) return v;

            var data = SkData();
            if (data == null) return true;        // 数据还没就绪：不拦人，也别写缓存
            try { v = data.FindSkin(skinName) != null; }
            catch { v = true; }
            _skinCache[skinName] = v;
            return v;
        }

        /// 某个职业在指定性别下有没有模型素材（职业装 skin 存不存在）
        private static bool JobSupportsSex(JobData jd, int sex)
        {
            if (jd == null) return true;
            string id = string.IsNullOrEmpty(jd.skinID) ? "0" : jd.skinID;
            return SkinExists("skin" + id + (sex != 0 ? "f" : ""));
        }

        /// 该角色「当前性别 + 职业」的默认服装是否存在
        private static bool JobSkinExists(HeroData hd)
        {
            try { return SkinExists(JobSkinName(hd)); }
            catch { return true; }
        }

        /// 当前性别下第一个可用的服装 id
        private static int FirstValidSkin(int sex)
        {
            foreach (int id in ValidSkins(sex)) return id;
            return -1;
        }

        private void ApplyOutfit(Hero hero, HeroData hd) => ApplyOutfitStatic(hero, hd);

        /// 执行转职，并在换完后保证「职业 × 性别」这个组合有模型素材，
        /// 否则自动换一套该性别可用的服装，最后重建渲染器。
        private void DoChangeJob(HeroData hd, int jobId)
        {
            if (!Scripts.ChangeJob(hd, jobId)) return;

            if (!JobSkinExists(hd))
            {
                int fb = FirstValidSkin(hd.sex);
                if (fb >= 0)
                {
                    SetWardrobe(hd, fb);
                    Log?.LogWarning($"[Job] {hd.name} 新职业无{(hd.sex != 0 ? "女" : "男")}性素材，服装换成 [{fb}] {JobNameById(fb)}");
                }
                else Log?.LogError($"[Job] {hd.name} 该性别没有任何可用服装");
            }
            Scripts.Recalc(hd, true);
            RebuildSkeleton(hd);

            Log?.LogInfo($"[Job] {hd.name} → {JobNameById(jobId)}");
            _jobPickerOpen = false;
            _jobScroll = Vector2.zero;
        }

        /// 请求切换性别：当前职业支持目标性别就直接切，不支持就先弹二次确认
        private void RequestSex(HeroData hd, int sex)
        {
            if (hd == null || hd.sex == sex) return;
            var jd = Scripts.Job(hd);
            if (!JobSupportsSex(jd, sex)) { _pendingSex = sex; return; }
            SwitchSex(hd, sex);
        }

        /// 切换性别 —— 带防护版。
        /// 隐形 bug 的成因是：建角色时 SkeletonRenderer.initialSkinName 被写成
        /// "skin{职业skinID}" + (sex!=0 ? "f" : "")，如果这个 skin 不存在，
        /// Spine 初始化会失败（skeleton 不 valid、mesh 为空、enabled=false）→ 模型隐形。
        /// 所以这里切完性别必须：①判断新性别有没有素材 ②重建 skeleton 并同步 initialSkinName。
        private void SwitchSex(HeroData hd, int sex)
        {
            if (hd == null || hd.sex == sex) return;
            int old = hd.sex;
            string oldJobSkin = JobSkinName(hd);          // 改之前的名字，日志用

            hd.sex = sex;

            // ① 该性别下「职业装」是否存在？不存在就找一套可用的替代服装
            bool jobOk = JobSkinExists(hd);
            int wid = ClampSkin(WardrobeIdFor(hd), sex);
            if (!jobOk)
            {
                int fb = FirstValidSkin(sex);
                if (fb < 0)
                {
                    // 该性别一套服装都没有 → 拒绝切换，回滚
                    hd.sex = old;
                    Log?.LogWarning($"[Sex] {hd.name} 没有{(sex != 0 ? "女" : "男")}性素材，已取消切换");
                    return;
                }
                wid = fb;
                Log?.LogWarning($"[Sex] {hd.name} 职业装无{(sex != 0 ? "女" : "男")}性素材，改用服装 [{fb}] 代替");
            }
            SetWardrobe(hd, wid);

            // ② 脸部件压回该性别的合法范围（女性没有胡子）
            try
            {
                var face = Scripts.FaceList(hd);
                for (int i = 0; i < 8 && i < face.Count; i++)
                {
                    int max = MaxIndex(sex, i);
                    if (face[i] > max) face[i] = max;
                    if (i == 5 && sex != 0 && face[i] > 0) face[i] = -1;
                }
            }
            catch { }
            Scripts.Recalc(hd, true);

            // ③ ★关键：重建 skeleton，否则还停在旧的 initialSkinName 上
            RebuildSkeleton(hd);

            Log?.LogInfo($"[Sex] {hd.name} 性别 {old}→{sex}（原职业装 {oldJobSkin}），服装={WardrobeIdFor(hd)}");
        }

        /// 重建某个角色的 Spine 渲染：同步 initialSkinName → enabled → Initialize(true) → 重新贴脸
        private int RebuildSkeleton(HeroData hd)
        {
            int n = 0;
            foreach (var hero in LiveHeroes())
            {
                if (hero == null || hero.heroData != hd) continue;
                var sa = hero.heroSkeleton;
                if (sa == null) continue;
                n++;
                try
                {
                    int wid = WardrobeIdFor(hd);
                    sa.initialSkinName = wid < 0 ? JobSkinName(hd) : SkinName(wid, hd.sex);
                    sa.enabled = true;
                    sa.Initialize(true);
                    ApplyOutfitStatic(hero, hd);
                }
                catch (Exception e)
                {
                    Log?.LogError($"[Sex] {hd.name} skeleton 重建失败: {e.Message}");
                    try { hero.gameObject.SetActive(false); hero.gameObject.SetActive(true); } catch { }
                }
            }
            return n;
        }


        /// 真正的成因（IL + 运行时诊断实证）：
        ///   PlayerArmy.AddNewHeroSkeleton 建角色时，把
        ///       SkeletonRenderer.initialSkinName = "skin" + 职业skinID + (sex!=0?"f":"")
        ///   写进模板再实例化。如果这个 skin 不存在（典型：把性别改成女，而该职业没有女性素材），
        ///   Spine 初始化时 SetSkin 失败 → skeleton 不 valid → MeshFilter/MeshRenderer 全是空
        ///   → 组件停在 enabled=false，整个模型不可见。
        ///   这种状态下光调 SetSkin 是救不回来的，必须 Initialize(true) 重建。
        private void FixInvisible(HeroData hd)
        {
            // ① 先把「性别 + 职业」修到有素材的组合（这才是根因）
            if (!JobSkinExists(hd))
            {
                int old = hd.sex;
                int other = old != 0 ? 0 : 1;
                hd.sex = other;
                if (JobSkinExists(hd))
                    Log?.LogWarning($"[Fix] {hd.name} 性别 {old}→{other}（原性别要求 skin{(hd.sex != 0 ? "" : "f")} 那套不存在，这才是隐形原因）");
                else
                {
                    hd.sex = old;
                    Log?.LogError($"[Fix] {hd.name} 两种性别的职业装都不存在，无法修复");
                }
            }

            // ② 服装回到「跟随职业」
            SetWardrobe(hd, -1);

            // ③ 脸部件压回合法范围
            try
            {
                var face = Scripts.FaceList(hd);
                for (int i = 0; i < 8 && i < face.Count; i++)
                {
                    int max = MaxIndex(hd.sex, i);
                    if (face[i] > max) face[i] = max;
                }
            }
            catch { }
            Scripts.Recalc(hd, true);

            // ④ 重建渲染：改 initialSkinName + enabled + Initialize(true)，再重新贴脸
            int rebuilt = RebuildSkeleton(hd);
            if (rebuilt == 0)
            {
                Log?.LogWarning($"[Fix] 场景里没找到 {hd.name} 的 Hero 实例 —— 到营地/队伍界面再试一次");
                return;
            }
            Log?.LogInfo($"[Fix] 完成（性别={hd.sex}，服装={WardrobeIdFor(hd)}，重建 {rebuilt} 个实例）");
        }

        /// 把某个角色所有和「可见性」有关的状态全部 dump 到日志，
        /// 用来定位模型隐形的真实原因（skin / scale / renderer / material / 父子层级）。
        private void DiagnoseHero(HeroData hd)
        {
            if (hd == null) return;
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("========== [Diag] 外观诊断 ==========");
            sb.AppendLine($"[Diag] HeroData: name={hd.name} job={hd.jobName} sex={hd.sex} lv={hd.lv}");
            try
            {
                var f = Scripts.FaceList(hd);
                sb.Append("[Diag] faceID = ");
                foreach (var v in f) sb.Append(v).Append(' ');
                sb.AppendLine();
            }
            catch (Exception e) { sb.AppendLine("[Diag] faceID 读取失败: " + e.Message); }
            sb.AppendLine($"[Diag] 职业装应为 = {JobSkinName(hd)}  衣柜id = {WardrobeIdFor(hd)}");

            int found = 0;
            foreach (var hero in LiveHeroes())
            {
                if (hero == null) continue;
                bool mine = (hero.heroData == hd);
                sb.AppendLine($"--- Hero 实例: match={mine} go={hero.gameObject.name} active={hero.gameObject.activeInHierarchy}");
                if (!mine) continue;
                found++;
                try
                {
                    var sa = hero.heroSkeleton;
                    sb.AppendLine($"[Diag] heroSkeleton={(sa != null)} sa.enabled={(sa != null && sa.enabled)} sa.valid={(sa != null && sa.valid)} initialSkin={(sa != null ? sa.initialSkinName : "-")}");
                    if (sa != null)
                    {
                        var sk = sa.skeleton;
                        sb.AppendLine($"[Diag] skeleton={(sk != null)} data={(sk != null && sk.Data != null)}");
                        if (sk != null)
                        {
                            sb.AppendLine($"[Diag] 当前 skin = {(sk.Skin != null ? sk.Skin.Name : "<null>")}");
                            sb.AppendLine($"[Diag] skeletonTransform.localScale={sa.transform.localScale}  X={sk.X:0.##} Y={sk.Y:0.##}");
                            sb.AppendLine($"[Diag] slots={sk.Slots.Count}  slotsWithAttachment=" + CountAttached(sk));
                        }
                        var mr = sa.GetComponent<MeshRenderer>();
                        sb.AppendLine($"[Diag] MeshRenderer={(mr != null)} enabled={(mr != null && mr.enabled)} " +
                                      $"mat={(mr != null && mr.sharedMaterial != null ? mr.sharedMaterial.name : "<null>")}");
                        var mf = sa.GetComponent<MeshFilter>();
                        sb.AppendLine($"[Diag] MeshFilter={(mf != null)} mesh={(mf != null && mf.sharedMesh != null)}");
                    }
                    var tr = hero.transform;
                    sb.AppendLine($"[Diag] transform pos={tr.position} localScale={tr.localScale} layer={hero.gameObject.layer}");
                    var sr = hero.GetComponent<UnityEngine.SpriteRenderer>();
                    sb.AppendLine($"[Diag] SpriteRenderer(角色底图)={(sr != null)} " +
                                  $"{(sr != null ? $"enabled={sr.enabled} sprite={(sr.sprite != null)} color={sr.color}" : "")}");
                }
                catch (Exception e) { sb.AppendLine("[Diag] 读取 Hero 状态失败: " + e); }
            }
            if (found == 0) sb.AppendLine("[Diag] !! 场景里没有找到对应的 Hero 实例（模型根本没创建？）");

            // 战斗相关
            try
            {
                var fc = FightController.Instance;
                sb.AppendLine($"[Diag] FightController={(fc != null)} fightState={(fc != null ? fc.fightState.ToString() : "-")}");
            }
            catch (Exception e) { sb.AppendLine("[Diag] FightController 读取失败: " + e.Message); }
            sb.AppendLine("========== [Diag] 结束 ==========");
            Log?.LogInfo(sb.ToString());
            _diagText = sb.ToString();
        }

        static int CountAttached(Spine.Skeleton sk)
        {
            int n = 0;
            try
            {
                for (int i = 0; i < sk.Slots.Count; i++)
                    if (sk.Slots.Items[i].Attachment != null) n++;
            }
            catch { }
            return n;
        }

        string _diagText = "";
        Vector2 _diagScroll;

        // ================================================================ 衣柜
        private static string WKey(HeroData hd) => (hd?.name ?? "?") + "|" + (hd?.jobName ?? "?");

        private static int WardrobeIdFor(HeroData hd)
        {
            if (hd == null) return -1;
            int v; return Wardrobe.TryGetValue(WKey(hd), out v) ? v : -1;
        }

        private void SetWardrobe(HeroData hd, int id)
        {
            if (hd == null) return;
            string k = WKey(hd);
            if (id < 0) Wardrobe.Remove(k); else Wardrobe[k] = id;
            SaveWardrobe();
            ApplySkinFor(hd);
        }

        private static void LoadWardrobe()
        {
            Wardrobe.Clear();
            try
            {
                if (!File.Exists(WardrobePath)) return;
                foreach (var line in File.ReadAllLines(WardrobePath))
                {
                    var p = line.Split('\t');
                    int v;
                    if (p.Length == 2 && int.TryParse(p[1], out v)) Wardrobe[p[0]] = v;
                }
            }
            catch (Exception e) { Log?.LogWarning("读取衣柜失败: " + e.Message); }
        }

        private static void SaveWardrobe()
        {
            try
            {
                var lines = new List<string>();
                foreach (var kv in Wardrobe) lines.Add(kv.Key + "\t" + kv.Value);
                File.WriteAllLines(WardrobePath, lines.ToArray());
            }
            catch (Exception e) { Log?.LogWarning("保存衣柜失败: " + e.Message); }
        }

        // ================================================================ 预设
        private PresetData Capture(HeroData hd) => new PresetData
        {
            name = string.IsNullOrWhiteSpace(_presetName) ? "preset" : _presetName.Trim(),
            sex = hd.sex,
            faceID = new List<int>(Scripts.FaceList(hd)),
            skinId = WardrobeIdFor(hd)
        };

        private void ApplyPreset(HeroData hd, PresetData p)
        {
            if (hd == null || p == null) return;
            hd.sex = p.sex;
            var l = Scripts.FaceList(hd);
            for (int i = 0; i < 8; i++) l[i] = (p.faceID != null && i < p.faceID.Count) ? p.faceID[i] : -1;
            SetWardrobe(hd, p.skinId);
            Scripts.Recalc(hd, true);
        }

        private void ExportPreset(HeroData hd)
        {
            try
            {
                var p = Capture(hd);
                string safe = p.name;
                foreach (char c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '_');
                string path = Path.Combine(PresetDir, safe + ".json");
                File.WriteAllText(path, JsonUtility.ToJson(p, true));
                Log.LogInfo("[Preset] 导出: " + path);
            }
            catch (Exception e) { Log.LogError("[Preset] 导出失败: " + e.Message); }
        }

        private void ImportPreset(HeroData hd, string file)
        {
            try
            {
                var p = JsonUtility.FromJson<PresetData>(File.ReadAllText(file));
                if (p == null) return;
                ApplyPreset(hd, p);
            }
            catch (Exception e) { Log.LogError("[Preset] 导入失败: " + e.Message); }
        }

        private static string[] PresetFiles()
        {
            try { return Directory.GetFiles(PresetDir, "*.json"); } catch { return new string[0]; }
        }

        // ================================================================ 面板
        private void OnGUI()
        {
            if (!_show) return;
            _win = GUILayout.Window(0x48423232, _win, DrawWindow, $"{NAME} v{VERSION}   [{CfgHotkey.Value}] 开关");
        }

        private void DrawWindow(int id)
        {
            GUILayout.BeginHorizontal();

            // ---------- 左：队伍 ----------
            GUILayout.BeginVertical(GUILayout.Width(210));
            GUILayout.Label($"队伍成员 ({_roster.Count})");
            _rosterScroll = GUILayout.BeginScrollView(_rosterScroll, GUILayout.ExpandHeight(true));
            for (int i = 0; i < _roster.Count; i++)
            {
                var hd = _roster[i];
                if (hd == null) continue;
                string job = JobName(hd);
                string label = $"{hd.name}  {job}  Lv{hd.lv}  {(hd.sex != 0 ? "女" : "男")}";
                bool now = _sel == i;
                if (GUILayout.Toggle(now, label, "Button") && !now) { _sel = i; _skinPickerOpen = false; _jobPickerOpen = false; _pendingSex = -1; _pendingJob = -1; }
            }
            GUILayout.EndScrollView();
            if (GUILayout.Button("刷新全部")) { RefreshRoster(); foreach (var h in _roster) Scripts.Recalc(h); }
            GUILayout.EndVertical();

            // ---------- 右：页签 ----------
            GUILayout.BeginVertical();
            HeroData cur = (_sel >= 0 && _sel < _roster.Count) ? _roster[_sel] : null;

            if (cur == null)
            {
                GUILayout.Label("← 先选一个队员（营地/战斗中都能改）");
            }
            else
            {
                GUILayout.Label($"当前修改：{cur.name} | {JobName(cur)} | Lv{cur.lv} | {(cur.sex != 0 ? "女" : "男")} | 年龄{cur.age} 身高{cur.height} 体重{cur.weight}");
                _tab = GUILayout.Toolbar(_tab, TabNames);
                _bodyScroll = GUILayout.BeginScrollView(_bodyScroll, GUILayout.ExpandHeight(true));

                if (_tab == 0) DrawFaceTab(cur);
                else if (_tab == 1) DrawAttriTab(cur);
                else if (_tab == 2) DrawSpeTab(cur);
                else DrawJobTalentTab(cur);

                GUILayout.EndScrollView();
            }
            GUILayout.EndVertical();
            GUILayout.EndHorizontal();

            GUILayout.Label("提示：改动即时写入存档｜服装记在 HB2CharEditor\\wardrobe.tsv｜改职业会清空已选天赋并洗点（与游戏剧情转职一致）");
            GUILayout.Space(2);
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            if (GUILayout.Button($"关闭面板  ({CfgHotkey.Value})", GUILayout.Width(150), GUILayout.Height(24))) _show = false;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUI.DragWindow(new Rect(0, 0, 10000, 22));
        }

        private static string JobName(HeroData hd)
        {
            try { var jd = Scripts.Job(hd); if (jd != null && !string.IsNullOrEmpty(jd.name)) return jd.name; } catch { }
            return hd?.jobName ?? "?";
        }

        // ---------------------------------------------------------- 页签 0 外貌
        private void DrawFaceTab(HeroData cur)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("性别", GUILayout.Width(46));
            if (GUILayout.Button(cur.sex != 0 ? "女 ✓" : "女", GUILayout.Width(60))) RequestSex(cur, 1);
            if (GUILayout.Button(cur.sex == 0 ? "男 ✓" : "男", GUILayout.Width(60))) RequestSex(cur, 0);
            GUILayout.Label("（切换后会自动重建模型）", GUILayout.Width(200));
            if (GUILayout.Button("修复隐身", GUILayout.Width(90))) FixInvisible(cur);
            GUILayout.EndHorizontal();

            // 职业不支持目标性别时的二次确认
            if (_pendingSex >= 0)
            {
                string jn = JobNameById(CurrentJobId(cur));
                GUILayout.Label($"[警告] 当前职业「{jn}」没有{(_pendingSex != 0 ? "女" : "男")}性模型素材 —— " +
                                "强制修改会导致角色隐形（可用「修复隐身」救回，或切回原性别）。是否强制修改？");
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("强制修改", GUILayout.Width(110)))
                {
                    int s = _pendingSex; _pendingSex = -1;
                    SwitchSex(cur, s);
                }
                if (GUILayout.Button("取消", GUILayout.Width(80))) _pendingSex = -1;
                GUILayout.EndHorizontal();
            }
            if (!string.IsNullOrEmpty(_diagText))
            {
                GUILayout.Label("—— 上次诊断结果（同时写进了 LogOutput.log）——");
                _diagScroll = GUILayout.BeginScrollView(_diagScroll, GUILayout.Height(120));
                GUILayout.Label(_diagText);
                GUILayout.EndScrollView();
            }

            GUILayout.Space(4);
            GUILayout.Label("—— 长相（-1 = 隐藏，循环：隐藏→1→…→上限→隐藏）——");
            var parts = Scripts.PartNames();
            var face = Scripts.FaceList(cur);
            for (int i = 0; i < 8; i++)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label(parts[i], GUILayout.Width(46));
                int max = MaxIndex(cur.sex, i);
                if (GUILayout.Button("◀", GUILayout.Width(28))) { face[i] = PrevValue(face[i], max); Scripts.Recalc(cur, true); }
                GUILayout.Label(face[i] < 0 ? "隐藏" : face[i].ToString(), GUILayout.Width(52));
                if (GUILayout.Button("▶", GUILayout.Width(28))) { face[i] = NextValue(face[i], max); Scripts.Recalc(cur, true); }
                if (GUILayout.Button("隐藏", GUILayout.Width(46))) { face[i] = -1; Scripts.Recalc(cur, true); }
                if (GUILayout.Button("随机", GUILayout.Width(46))) { face[i] = RandValue(cur.sex, i); Scripts.Recalc(cur, true); }
                GUILayout.Label($"1~{max}", GUILayout.Width(52));
                GUILayout.EndHorizontal();
            }
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("随机整张脸", GUILayout.Width(110)))
            {
                for (int i = 0; i < 8; i++) face[i] = (i == 5 && cur.sex != 0) ? -1 : RandValue(cur.sex, i);
                Scripts.Recalc(cur, true);
            }
            if (GUILayout.Button("全部隐藏", GUILayout.Width(100))) { for (int i = 0; i < 8; i++) face[i] = -1; Scripts.Recalc(cur, true); }
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            GUILayout.Label("—— 服装（跨职业，不影响职业属性）——");
            GUILayout.BeginHorizontal();
            int wid = WardrobeIdFor(cur);
            GUILayout.Label("服装", GUILayout.Width(46));
            string widLabel = wid < 0 ? "跟随职业（默认）" : $"[{wid}] {JobNameById(wid)}";
            if (GUILayout.Button(widLabel + (_skinPickerOpen ? "  ▲" : "  ▼"), GUILayout.Width(330)))
                _skinPickerOpen = !_skinPickerOpen;
            if (GUILayout.Button("恢复职业装", GUILayout.Width(100))) { SetWardrobe(cur, -1); _skinPickerOpen = false; }
            GUILayout.EndHorizontal();

            if (_skinPickerOpen)
            {
                var valid = ValidSkins(cur.sex);
                _skinScroll = GUILayout.BeginScrollView(_skinScroll, GUILayout.Height(150));
                bool follow = wid < 0;
                if (GUILayout.Toggle(follow, "跟随职业（默认）", "Button") && !follow)
                {
                    SetWardrobe(cur, -1);
                    _skinPickerOpen = false;
                }
                foreach (int id in valid)
                {
                    bool sel = wid == id;
                    string label = $"[{id}] {JobNameById(id)}";
                    if (GUILayout.Toggle(sel, sel ? "★ " + label : label, "Button") && !sel)
                    {
                        SetWardrobe(cur, id);
                        _skinPickerOpen = false;
                        break;
                    }
                }
                GUILayout.EndScrollView();
                GUILayout.Label($"当前性别可用服装 {valid.Count} 套（自动按性别过滤）");
            }

            GUILayout.Space(8);
            GUILayout.Label("—— 预设 ——");
            GUILayout.BeginHorizontal();
            GUILayout.Label("名称", GUILayout.Width(40));
            _presetName = GUILayout.TextField(_presetName ?? "preset1", GUILayout.Width(150));
            if (GUILayout.Button("导出当前", GUILayout.Width(90))) ExportPreset(cur);
            if (GUILayout.Button("套用到全队", GUILayout.Width(100)))
            {
                var snap = Capture(cur);
                foreach (var hd in _roster) if (hd != null) ApplyPreset(hd, snap);
            }
            GUILayout.EndHorizontal();
            _presetScroll = GUILayout.BeginScrollView(_presetScroll, GUILayout.Height(100));
            var files = PresetFiles();
            if (files.Length == 0) GUILayout.Label("（预设目录为空）");
            foreach (var f in files)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label(Path.GetFileNameWithoutExtension(f), GUILayout.Width(220));
                if (GUILayout.Button("导入到当前", GUILayout.Width(100))) ImportPreset(cur, f);
                GUILayout.EndHorizontal();
            }
            GUILayout.EndScrollView();
        }

        // ---------------------------------------------------------- 页签 1 属性
        private void DrawAttriTab(HeroData cur)
        {
            GUILayout.Label("—— 品质（星级）——");
            GUILayout.BeginHorizontal();
            GUILayout.Label("品质", GUILayout.Width(46));
            if (GUILayout.Button("◀", GUILayout.Width(28))) Scripts.SetStar(cur, cur.star - 1);
            var oldc = GUI.color;
            GUI.color = Scripts.RarityColor(cur.star);
            GUILayout.Label($"{cur.star} 星  {Scripts.RarityName(cur.star)}", GUILayout.Width(160));
            GUI.color = oldc;
            if (GUILayout.Button("▶", GUILayout.Width(28))) Scripts.SetStar(cur, cur.star + 1);
            for (int s = 1; s <= 5; s++)
            {
                if (GUILayout.Button($"{s}", GUILayout.Width(26))) Scripts.SetStar(cur, s);
            }
            GUILayout.EndHorizontal();
            GUILayout.Label("品质挂钩：开局基础属性点总数 · 开局角色天赋点数 · 图标颜色与品质名 · 角色价值(2^(星-1)倍) · 遣散返还。改已有角色的品质只影响后三项，不会重算已生成的属性/天赋。");

            GUILayout.Space(6);
            GUILayout.Label("—— 年龄 / 身高 / 体重（改完自动重算，身高还会改变体型大小）——");

            // 年龄
            GUILayout.BeginHorizontal();
            GUILayout.Label("年龄", GUILayout.Width(46));
            if (GUILayout.Button("-10", GUILayout.Width(40))) Scripts.SetAge(cur, cur.age - 10);
            if (GUILayout.Button("-1", GUILayout.Width(32))) Scripts.SetAge(cur, cur.age - 1);
            GUILayout.Label(cur.age.ToString(), GUILayout.Width(46));
            if (GUILayout.Button("+1", GUILayout.Width(32))) Scripts.SetAge(cur, cur.age + 1);
            if (GUILayout.Button("+10", GUILayout.Width(40))) Scripts.SetAge(cur, cur.age + 10);
            GUILayout.Label("加成: " + Scripts.AgeBonusText(cur), GUILayout.Width(220));
            GUILayout.EndHorizontal();

            // 身高
            GUILayout.BeginHorizontal();
            GUILayout.Label("身高", GUILayout.Width(46));
            if (GUILayout.Button("-10", GUILayout.Width(40))) Scripts.SetHeight(cur, cur.height - 10);
            if (GUILayout.Button("-1", GUILayout.Width(32))) Scripts.SetHeight(cur, cur.height - 1);
            GUILayout.Label(cur.height.ToString(), GUILayout.Width(46));
            if (GUILayout.Button("+1", GUILayout.Width(32))) Scripts.SetHeight(cur, cur.height + 1);
            if (GUILayout.Button("+10", GUILayout.Width(40))) Scripts.SetHeight(cur, cur.height + 10);
            GUILayout.Label("加成: " + Scripts.HeightBonusText(cur), GUILayout.Width(220));
            GUILayout.EndHorizontal();

            // 体重
            GUILayout.BeginHorizontal();
            GUILayout.Label("体重", GUILayout.Width(46));
            if (GUILayout.Button("-10", GUILayout.Width(40))) Scripts.SetWeight(cur, cur.weight - 10);
            if (GUILayout.Button("-1", GUILayout.Width(32))) Scripts.SetWeight(cur, cur.weight - 1);
            GUILayout.Label(cur.weight.ToString(), GUILayout.Width(46));
            if (GUILayout.Button("+1", GUILayout.Width(32))) Scripts.SetWeight(cur, cur.weight + 1);
            if (GUILayout.Button("+10", GUILayout.Width(40))) Scripts.SetWeight(cur, cur.weight + 10);
            GUILayout.Label("加成: " + Scripts.WeightBonusText(cur), GUILayout.Width(220));
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            GUILayout.Label("—— 基础属性（每项最少 1）——");
            var names = Scripts.AttriNames();
            var baseA = Scripts.BaseAttri(cur);
            for (int i = 0; i < 5; i++)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label(names[i], GUILayout.Width(50));
                if (GUILayout.Button("-", GUILayout.Width(26))) { baseA[i] = Mathf.Clamp(baseA[i] - 1, 1, 999); Scripts.Recalc(cur); }
                GUILayout.Label(baseA[i].ToString(), GUILayout.Width(44));
                if (GUILayout.Button("+", GUILayout.Width(26))) { baseA[i] = Mathf.Clamp(baseA[i] + 1, 1, 999); Scripts.Recalc(cur); }
                if (GUILayout.Button("+5", GUILayout.Width(34))) { baseA[i] = Mathf.Clamp(baseA[i] + 5, 1, 999); Scripts.Recalc(cur); }
                int total = (cur.totalAttri != null && i < cur.totalAttri.Count) ? cur.totalAttri[i] : 0;
                GUILayout.Label($"→ 最终 {total}", GUILayout.Width(90));
                GUILayout.EndHorizontal();
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label("未分配点数", GUILayout.Width(90));
            if (GUILayout.Button("-", GUILayout.Width(26))) { cur.leftAttri = Mathf.Max(0, cur.leftAttri - 1); Scripts.Recalc(cur); }
            GUILayout.Label(cur.leftAttri.ToString(), GUILayout.Width(50));
            if (GUILayout.Button("+", GUILayout.Width(26))) { cur.leftAttri += 1; Scripts.Recalc(cur); }
            if (GUILayout.Button("+10", GUILayout.Width(40))) { cur.leftAttri += 10; Scripts.Recalc(cur); }
            GUILayout.Label($"(总计 {cur.CountAllBaseAttri()} 点)", GUILayout.Width(150));
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("洗点（全部退回未分配）", GUILayout.Width(180))) { cur.ResetAllAttri(); Scripts.Recalc(cur); }
            if (GUILayout.Button("全属性 +5", GUILayout.Width(100)))
            {
                for (int i = 0; i < 5; i++) baseA[i] = Mathf.Clamp(baseA[i] + 5, 1, 999);
                Scripts.Recalc(cur);
            }
            if (GUILayout.Button("全属性设为 20", GUILayout.Width(120))) { for (int i = 0; i < 5; i++) baseA[i] = 20; Scripts.Recalc(cur); }
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            GUILayout.Label("—— 派生属性（实时）——");
            GUILayout.Label($"生命上限 {cur.maxhp:0.#}   实际 {cur.realmaxhp:0.#}   当前 {cur.hp:0.#}    士气 {cur.morale:0.#}/{cur.maxMorale:0.#}");
            GUILayout.Label($"伤害 {cur.minDam:0.#}~{cur.maxDam:0.#}   攻击力 {cur.attackPower:0.#}   护甲 {cur.def:0.#}   反甲 {cur.antiDef:0.#}");
            GUILayout.Label($"命中 {cur.acc:0.#}   闪避 {cur.evade:0.#}   暴击 {cur.critRate:0.##}% / 暴伤 {cur.critDam:0.##}%   格挡 {cur.blockRate:0.##}%");
            GUILayout.Label($"速度 {cur.speed:0.##}   经验率 {cur.expRate:0.##}%   医疗 {cur.medRate:0.##}%   补给开销 {cur.supplyCost:0.#}");
        }

        // ---------------------------------------------------------- 页签 2 天赋加成
        // 游戏内显示规则（IL 实证）：
        //   showPercent = true  → 显示值 = 存储值 × 100，带 %
        //   showPercent = false → 显示值 = 存储值
        //   （HUD 里「天赋 +10%」存的就是 0.1；「力量 +5」存的就是 5）
        private bool _showAllSpe;
        private int _speSel = -1;
        private string _speInput = "";

        private void DrawSpeTab(HeroData cur)
        {
            GUILayout.Label("—— 角色天赋加成（按「点数」修改，与游戏内部分配方式一致）——");
            GUILayout.Label("游戏里的随机天赋/事件奖励/装备词条都是按「点数 × 每点数值」发放的；这里也按点数加减。");

            GUILayout.BeginHorizontal();
            _showAllSpe = GUILayout.Toggle(_showAllSpe, "显示全部 26 项", GUILayout.Width(150));
            if (GUILayout.Button("清零全部加成", GUILayout.Width(120))) { Scripts.ClearAllSpe(cur); _speSel = -1; _speInput = ""; }
            GUILayout.Label($"非零 {Scripts.SpeNonZero(cur)} / {Scripts.SpeCount()} 项", GUILayout.Width(150));
            GUILayout.Label("⚠ 清零会同时清掉职业天赋与事件奖励", GUILayout.Width(280));
            GUILayout.EndHorizontal();

            GUILayout.Space(2);
            int count = Scripts.SpeCount();
            for (int i = 0; i < count; i++)
            {
                float raw = Scripts.SpeGet(cur, i);
                bool nz = Math.Abs(raw) > 1e-6f;
                if (!nz && !_showAllSpe) continue;

                bool pct = Scripts.SpeIsPercent(i);

                GUILayout.BeginHorizontal();
                Color old = GUI.color;
                if (!nz) GUI.color = new Color(0.62f, 0.62f, 0.62f);
                GUILayout.Label($"{i,2}. {Scripts.SpeName(i)}", GUILayout.Width(130));
                GUILayout.Label(Scripts.SpeValueText(raw, pct), GUILayout.Width(90));
                GUILayout.Label(Scripts.SpePointText(i), GUILayout.Width(110));
                if (GUILayout.Button("-5", GUILayout.Width(44))) Scripts.SpeAddPoints(cur, i, -5);
                if (GUILayout.Button("-1", GUILayout.Width(44))) Scripts.SpeAddPoints(cur, i, -1);
                if (GUILayout.Button("+1", GUILayout.Width(44))) Scripts.SpeAddPoints(cur, i, +1);
                if (GUILayout.Button("+5", GUILayout.Width(44))) Scripts.SpeAddPoints(cur, i, +5);
                GUI.color = old;
                bool isSel = _speSel == i;
                if (GUILayout.Toggle(isSel, isSel ? "● 选中" : "选中", "Button", GUILayout.Width(60)) && !isSel)
                {
                    _speSel = i;
                    _speInput = "";
                }
                GUILayout.EndHorizontal();
            }

            // ---------------- 精确输入区（按点数） ----------------
            GUILayout.Space(6);
            GUILayout.Label("—— 按点数精确设定（点上面的「选中」选择要改的项）——");
            if (_speSel < 0 || _speSel >= count)
            {
                GUILayout.Label("尚未选中任何项。");
                return;
            }

            bool pctSel = Scripts.SpeIsPercent(_speSel);
            float curRaw = Scripts.SpeGet(cur, _speSel);
            float pv = Scripts.SpePointValue(_speSel);
            int curPoints = Math.Abs(pv) > 1e-9f ? Mathf.RoundToInt(curRaw / pv) : 0;
            GUILayout.Label($"目标：{_speSel}. {Scripts.SpeName(_speSel)}   当前 {Scripts.SpeValueText(curRaw, pctSel)}"
                          + $"  ≈ {curPoints} 点   （{Scripts.SpePointText(_speSel)}）");

            GUILayout.BeginHorizontal();
            GUILayout.Label("点数", GUILayout.Width(36));
            GUILayout.Label(string.IsNullOrEmpty(_speInput) ? "—" : _speInput, GUILayout.Width(130));
            if (GUILayout.Button("应用", GUILayout.Width(70))) ApplySpeInput(cur, pctSel);
            if (GUILayout.Button("清空输入", GUILayout.Width(84))) _speInput = "";
            if (GUILayout.Button("该项归零", GUILayout.Width(84))) { Scripts.SpeSet(cur, _speSel, 0f); _speInput = ""; }
            GUILayout.EndHorizontal();

            // 数字键盘（纯鼠标操作，避免输入框抢焦点的问题）
            GUILayout.BeginHorizontal();
            for (int d = 1; d <= 7; d++) { int dd = d; if (GUILayout.Button(dd.ToString(), GUILayout.Width(38))) AppendSpeInput(dd.ToString()); }
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            for (int d = 8; d <= 9; d++) { int dd = d; if (GUILayout.Button(dd.ToString(), GUILayout.Width(38))) AppendSpeInput(dd.ToString()); }
            if (GUILayout.Button("0", GUILayout.Width(38))) AppendSpeInput("0");
            if (GUILayout.Button("±", GUILayout.Width(38))) ToggleSpeSign();
            if (GUILayout.Button("←", GUILayout.Width(38))) BackspaceSpeInput();
            GUILayout.Label("填整数点数，支持负数", GUILayout.Width(140));
            GUILayout.EndHorizontal();
        }

        private void AppendSpeInput(string s)
        {
            if (s == "." && _speInput.Contains(".")) return;
            if (s == "." && (_speInput.Length == 0 || _speInput == "-")) _speInput += "0";
            if (_speInput.Replace("-", "").Replace(".", "").Length >= 7) return;   // 防止无限长
            _speInput += s;
        }

        private void ToggleSpeSign()
        {
            if (_speInput.StartsWith("-")) _speInput = _speInput.Substring(1);
            else _speInput = "-" + _speInput;
        }

        private void BackspaceSpeInput()
        {
            if (_speInput.Length > 0) _speInput = _speInput.Substring(0, _speInput.Length - 1);
        }

        private void ApplySpeInput(HeroData cur, bool pct)
        {
            int pts;
            if (!int.TryParse(_speInput, System.Globalization.NumberStyles.Integer,
                              System.Globalization.CultureInfo.InvariantCulture, out pts))
            {
                Log.LogWarning($"[Spe] 输入无效：\"{_speInput}\"（这里填的是「点数」，只接受整数）");
                return;
            }
            Scripts.SpeSet(cur, _speSel, pts * Scripts.SpePointValue(_speSel));
            Log.LogInfo($"[Spe] {Scripts.SpeName(_speSel)} 设为 {pts} 点 = {Scripts.SpeValueText(Scripts.SpeGet(cur, _speSel), pct)}");
            _speInput = "";
        }

        // ---------------------------------------------------------- 页签 3 职业·天赋树
        private void DrawJobTalentTab(HeroData cur)
        {
            GUILayout.Label("—— 等级（升级会补发属性点、并按门槛解锁技能）——");
            GUILayout.BeginHorizontal();
            GUILayout.Label("Lv", GUILayout.Width(24));
            if (GUILayout.Button("-10", GUILayout.Width(40))) Scripts.SetLevel(cur, cur.lv - 10, CfgGrantAttri.Value);
            if (GUILayout.Button("-1", GUILayout.Width(32))) Scripts.SetLevel(cur, cur.lv - 1, CfgGrantAttri.Value);
            GUILayout.Label($"{cur.lv} / {Scripts.MaxLevel()}", GUILayout.Width(80));
            if (GUILayout.Button("+1", GUILayout.Width(32))) Scripts.SetLevel(cur, cur.lv + 1, CfgGrantAttri.Value);
            if (GUILayout.Button("+10", GUILayout.Width(40))) Scripts.SetLevel(cur, cur.lv + 10, CfgGrantAttri.Value);
            if (GUILayout.Button("满级", GUILayout.Width(56))) Scripts.SetLevel(cur, Scripts.MaxLevel(), CfgGrantAttri.Value);
            GUILayout.Label($"经验 {cur.exp:0}/{cur.maxExp:0}", GUILayout.Width(150));
            GUILayout.Label(CfgGrantAttri.Value ? "（升级补发属性点）" : "（不补发属性点）", GUILayout.Width(160));
            GUILayout.EndHorizontal();

            GUILayout.Space(6);
            GUILayout.Label("—— 职业（切换会：清空已选天赋 → 洗点 → 换技能，与游戏剧情转职一致）——");
            GUILayout.BeginHorizontal();
            int curId = CurrentJobId(cur);
            GUILayout.Label("职业", GUILayout.Width(46));
            if (GUILayout.Button($"[{curId}] {JobNameById(curId)}" + (_jobPickerOpen ? "  ▲" : "  ▼"), GUILayout.Width(330)))
                _jobPickerOpen = !_jobPickerOpen;
            GUILayout.Label("选中的职业会立即应用", GUILayout.Width(200));
            GUILayout.EndHorizontal();

            if (_jobPickerOpen)
            {
                _jobScroll = GUILayout.BeginScrollView(_jobScroll, GUILayout.Height(200));
                for (int id = 0; id <= 50; id++)
                {
                    var jobItem = JobById(id);
                    if (jobItem == null) continue;

                    bool maleOk = JobSupportsSex(jobItem, 0);
                    bool femaleOk = JobSupportsSex(jobItem, 1);
                    bool sexOk = cur.sex != 0 ? femaleOk : maleOk;

                    string tag = "";
                    if (!maleOk && femaleOk) tag = "（女性限定）";
                    else if (maleOk && !femaleOk) tag = "（男性限定）";
                    else if (!maleOk && !femaleOk) tag = "（无模型素材）";

                    bool sel = id == curId;
                    string label = $"[{id}] {jobItem.name}{(jobItem.hide ? "（隐藏职业）" : "")}{tag}";
                    if (!sexOk && !sel) label += "  ← 当前性别不可用";
                    if (GUILayout.Toggle(sel, sel ? "★ " + label : label, "Button") && !sel)
                    {
                        if (sexOk) DoChangeJob(cur, id);
                        else _pendingJob = id;        // 不支持当前性别 → 先弹确认
                    }
                }
                GUILayout.EndScrollView();

                // 职业不支持当前性别时的二次确认
                if (_pendingJob >= 0)
                {
                    var pj = JobById(_pendingJob);
                    string pjn = pj != null ? pj.name : ("#" + _pendingJob);
                    GUILayout.Label($"[警告] 职业「{pjn}」没有{(cur.sex != 0 ? "女" : "男")}性模型素材 —— " +
                                    "强制切换会把服装换成该性别可用的替代套装（不然模型会隐形）。是否继续？");
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button("强制切换", GUILayout.Width(110)))
                    {
                        int j = _pendingJob; _pendingJob = -1;
                        DoChangeJob(cur, j);
                    }
                    if (GUILayout.Button("取消", GUILayout.Width(80))) _pendingJob = -1;
                    GUILayout.EndHorizontal();
                }
            }

            GUILayout.Space(4);
            GUILayout.Label("—— 主动技能（解锁门槛来自游戏常量 GlobalData.UnlockSkillLv）——");
            var unlock = Scripts.UnlockSkillLv();
            int slots = cur.skillLevel != null ? cur.skillLevel.Count : 0;
            for (int i = 0; i < Mathf.Max(3, slots); i++)
            {
                string sname = (cur.skillData != null && i < cur.skillData.Count && cur.skillData[i] != null) ? cur.skillData[i].name : "（空）";
                int need = i < unlock.Length ? unlock[i] : 0;
                int lv = (cur.skillLevel != null && i < cur.skillLevel.Count) ? cur.skillLevel[i] : -1;
                GUILayout.BeginHorizontal();
                GUILayout.Label($"技能{i + 1}: {sname}  需 Lv{need}  等级 {(lv < 0 ? "未解锁" : lv.ToString())}", GUILayout.Width(340));
                if (GUILayout.Button("-", GUILayout.Width(26)))
                {
                    if (cur.skillLevel != null && i < cur.skillLevel.Count && cur.skillLevel[i] > 0) { cur.skillLevel[i]--; Scripts.Recalc(cur); }
                }
                if (GUILayout.Button("+", GUILayout.Width(26)))
                {
                    if (cur.skillLevel != null && i < cur.skillLevel.Count)
                    {
                        if (cur.skillLevel[i] < 0) cur.skillLevel[i] = 0; else cur.skillLevel[i]++;
                        Scripts.Recalc(cur);
                    }
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(6);
            GUILayout.Label("—— 天赋树（每层需 Lv5×层数；★ = 已选）——");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("清空全部天赋（差值回滚）", GUILayout.Width(200))) Scripts.ClearTalents(cur);
            GUILayout.Label($"已选 {Scripts.TalentsChosen(cur)} 层 / 共 {(JobOf(cur)?.talent?.Count ?? 0)} 层", GUILayout.Width(200));
            GUILayout.Label(CfgAllowEarlyTalent.Value ? "（允许提前选）" : "（按等级解锁）", GUILayout.Width(140));
            GUILayout.EndHorizontal();

            _talentScroll = GUILayout.BeginScrollView(_talentScroll, GUILayout.Height(260));
            var jd = JobOf(cur);
            if (jd?.talent != null)
            {
                int chosen = Scripts.TalentsChosen(cur);
                for (int t = 0; t < jd.talent.Count; t++)
                {
                    var tier = jd.talent[t];
                    if (tier?.talentChoice == null) continue;
                    int needLv = (t + 1) * 5;
                    bool unlocked = cur.lv >= needLv;
                    bool isChosen = t < chosen;
                    int curChoice = isChosen ? cur.talentAdded[t] : -1;

                    GUILayout.BeginHorizontal();
                    string state = isChosen ? $"★ 已选[{curChoice}]" : (unlocked ? "可选取" : "未解锁");
                    GUILayout.Label($"第{t + 1}层 (Lv{needLv})  {state}", GUILayout.Width(160));
                    for (int c = 0; c < tier.talentChoice.Count; c++)
                    {
                        bool sel = isChosen && curChoice == c;
                        bool can = isChosen || (t == chosen && (unlocked || CfgAllowEarlyTalent.Value));
                        string txt = (sel ? "★ " : "") + Scripts.SpeText(tier.talentChoice[c]);
                        if (!can)
                        {
                            var old = GUI.color;
                            GUI.color = new Color(0.6f, 0.6f, 0.6f);
                            GUILayout.Button(txt, GUILayout.Width(210));
                            GUI.color = old;
                        }
                        else if (GUILayout.Button(txt, GUILayout.Width(210)) && !sel)
                        {
                            Scripts.SelectTalent(cur, t, c);
                        }
                    }
                    GUILayout.EndHorizontal();
                }
            }
            GUILayout.EndScrollView();

            GUILayout.Space(4);
            string leader = "（无）";
            try { if (jd?.leaderSkill != null && !string.IsNullOrEmpty(jd.leaderSkill.name)) leader = jd.leaderSkill.name; } catch { }
            GUILayout.Label($"队长技能: {leader}    职业天赋加成合计: {Scripts.SpeText(cur.baseSpeAddData)}");
        }
        // ================================================================ 小工具
        private static JobData JobOf(HeroData hd) => Scripts.Job(hd);

        private static int CurrentJobId(HeroData hd)
        {
            try
            {
                var gd = ReGameDataController.Instance;
                if (gd != null)
                {
                    var jd = gd.GetJobData(hd.jobName);
                    if (jd != null) { int v; if (int.TryParse(jd.id, out v)) return v; }
                }
            }
            catch { }
            return 0;
        }

        private static int StepJob(int cur, int dir)
        {
            for (int k = 1; k <= 52; k++)
            {
                int nid = cur + dir * k;
                if (nid < 0) nid += 51;
                if (nid > 50) nid -= 51;
                if (JobById(nid) != null) return nid;
            }
            return cur;
        }

        private static JobData JobById(int id) => Scripts.JobById(id);

        private static string JobNameById(int id)
        {
            var jd = JobById(id);
            return jd != null && !string.IsNullOrEmpty(jd.name) ? jd.name : "未知";
        }

        private static int ClampSkin(int id, int sex) => id < 0 ? -1 : (IsSkinValid(id, sex) ? id : -1);

        private static int MaxIndex(int sex, int i)
        {
            var arr = sex != 0 ? MaxFemale : MaxMale;
            if (i < 0 || i >= arr.Length) return 1;
            return Math.Max(arr[i], 1);
        }

        // 循环： -1 -> 1 -> ... -> max -> -1
        private static int NextValue(int cur, int max)
        {
            if (max <= 1) return -1;
            if (cur < 0) return 1;
            if (cur >= max) return -1;
            return cur + 1;
        }

        private static int PrevValue(int cur, int max)
        {
            if (max <= 1) return -1;
            if (cur < 0) return max;
            if (cur <= 1) return -1;
            return cur - 1;
        }

        private static int RandValue(int sex, int i)
        {
            int max = MaxIndex(sex, i);
            return max <= 1 ? -1 : UnityEngine.Random.Range(1, max + 1);
        }

        private int StepSkin(HeroData hd, int cur, int dir)
        {
            int start = cur < 0 ? (dir > 0 ? -1 : 51) : cur;
            for (int k = 1; k <= 52; k++)
            {
                int nid = start + dir * k;
                if (nid < -1) return -1;
                if (nid > 50) return -1;
                if (nid < 0) return nid;
                if (IsSkinValid(nid, hd.sex)) return nid;
            }
            return -1;
        }
    }
}
