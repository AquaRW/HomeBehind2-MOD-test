# 制作编辑器（HB2 Craft Editor）

《归家异途2》制作 / 强化的编辑器。按 **F9** 打开面板，两个页签：

| 页签 | 内容 |
|---|---|
| **装备制作** | 护甲品质强制、装备词条方案 |
| **饰品制作** | 饰品品质强制、饰品产出类型、饰品专属词条方案 |

通用开关（两页共享）：**自选词条** / **制作·强化必成功** / **材料减免**。

全部默认关闭 —— 不动任何开关时，游戏行为与原生完全一致。

---

## 游戏原本的制作机制（逆向所得）

```
成功率 = 30 + forgeSuccessRate×100 − 10×护甲等级
         + RoundToInt(0.5 × armorExp[id]) + craftRecipeSuccessRateAdd

强化成功率 = (0.9 − 0.1 × 强化等级 + enhanceSuccessRateAdd) × 100
强化消耗   = 4 种材料 × GetEnhanceCost(...)
实际材料   = num × ForceData.forgeCostRate
```

品质（`rareLv` 0~6）决定词条：

```
RareData { rareName, pointMin, pointMax, maxSpeNum }

词条条数 n ∈ [ ceil(词条总点数 / 5), maxSpeNum ]
```

也就是说：**品质不是"结果"，而是"生成参数"** —— 改 rareLv 之后词条总点数、
条数、价值全部按新品质重新算。所以本 MOD 强制品质不会出现数值错乱。

饰品生成器原版把品质钳在 `2~6`，类型只有 `Random.Range(0, 4)`
（挂坠 / 手表 / 水壶 / 书籍），而 `DecorationTypeName` 表里其实有 9 项。

---

## 通用开关

| 开关 | 效果 |
|---|---|
| **自选词条** | 制作护甲 / 饰品时用你的方案替换随机词条。**只影响制作**，掉落、商店、敌人装备保持原版随机 |
| **制作·强化必成功** | 成功率拉满，时机条的成功区间铺满 → 必定成功 |
| **材料减免** | 制作与强化的材料消耗按倍率缩放（0 = 免费，0.5 = 半价）。关掉开关会自动还原成游戏原本数值 |

> ⚠️ **必成功的副作用**：成功区间被铺满时，大成功区间也一起铺满，所以品质通常
> 直接给最高档。想要特定品质就用下面的**品质强制**。

---

## 页签一：装备制作

**护甲品质强制** —— 随机（原生）或强制 `0~6`。

**装备词条方案** —— 从游戏自身的 26 种加成类型里挑（力量 / 生命上限 / 伤势抗性 /
命中 / 战利品…），**按游戏内显示值填**：百分比类输入 `6` 就是 +6%。
支持 `±0.1` / `±1` 步进，也可选中后用数字键盘精确输入（小数、负数）。
条数受品质上限 `maxSpeNum` 限制，超出会截断（日志有记录）。

---

## 页签二：饰品制作

**饰品品质强制** —— 随机，或 `2~6`（原版本身就把饰品钳在 2~6）。

**饰品产出类型** —— 随机（原生，只会出前 4 种）或指定：挂坠 / 手表 / 水壶 / 书籍。

> 这 4 种饰品在游戏里只有名字和图标不同，词条池与数值**完全一致**，
> 不存在"某种饰品只出某些词条"的机制。

**饰品专属词条方案** —— 与装备方案完全独立，各存各的。可以给护甲堆防御、
给饰品堆输出。

---

## 安装

发布包**已内置 BepInEx 加载器**，不需要另外装任何东西。

1. Steam 库 → 右键《归家异途2》→ 管理 → 浏览本地文件，找到游戏根目录
2. 把 `HB2CraftEditor_v1.1.0.zip` 里的**所有文件和文件夹**解压到游戏根目录
3. 启动游戏，按 **F9** 打开面板

解压后应该是：

```
HomeBehind2.exe
winhttp.dll                              ← 本包带的 BepInEx
doorstop_config.ini
BepInEx\
├─ core\
└─ plugins\HB2CraftEditor.dll            ← 本 MOD
```

也可以把游戏文件夹拖到包内的 `install.bat` 上自动安装。
已装过 BepInEx 或其它 MOD 的话，直接覆盖不会影响它们。

---

## 配置

配置文件：`BepInEx\config\com.aquaregia.hb2.crafteditor.cfg`
（第一次启动游戏后自动生成，与面板双向同步）

```ini
[UI]
Hotkey = F9                      打开面板的按键

[Craft]
CustomAffix = false              自选词条开关
ForceSuccess = false             制作/强化必成功
ReduceMaterial = false           材料减免开关
MaterialCostRate = 0             材料消耗倍率

[Quality]
ArmorForceRareLv = -1            护甲品质强制：-1=随机，0~6=强制
DecorationForceRareLv = -1       饰品品质强制：-1=随机，2~6=强制
DecorationForceType = -1         饰品类型：-1=随机，0=挂坠 1=手表 2=水壶 3=书籍

[Debug]
Verbose = false                  改 true 会在日志里打印每次词条覆盖的细节
```

两套词条方案保存在 `BepInEx\plugins\HB2CraftEditor\affix_preset.json`
（`picks` = 装备方案，`decoPicks` = 饰品方案）。

---

## 怎么确认生效

日志 `BepInEx\LogOutput.log` 里会有：

```
[Preset] 载入词条方案：装备 3 条 / 饰品 2 条
[Rarity] rareLv=0  普通  pointMin=.. pointMax=.. maxSpeNum=..     ← 启动时打印品质表
[Craft] 制作回调结束
[Affix] 皮甲 rareLv=6 应用 2/2 条（上限 4）
```

面板里也能看到：

- 条数上限（按品质）：游戏真实数据
- 品质 → 词条表：每一档的品质名、词条总点数范围、条数上限
- 本次会话已按方案制作 N 件

---

## 卸载

本 MOD **不修改任何游戏原版文件**，只做运行时补丁（BepInEx + Harmony），卸载很干净：

1. 删掉 `BepInEx\plugins\HB2CraftEditor.dll`
2. 删掉 `BepInEx\plugins\HB2CraftEditor\` 文件夹（里面是词条方案，想保留就留着）
3. （可选）删掉 `BepInEx\config\com.aquaregia.hb2.crafteditor.cfg`

如果没装其它 BepInEx MOD，可以连 `winhttp.dll`、`doorstop_config.ini`、
`BepInEx\core` 一起删掉，游戏就完全回到未安装状态。

**注意**：

- 已经做出来 / 强化过的装备保存在存档里，卸载后**不会还原**，会作为普通装备继续存在
- 材料消耗倍率在关闭开关或退出游戏时会自动还原成你原本的数值

---

## 说明与限制

- 只处理护甲和饰品 —— 本作没有武器制作途径（武器生成器只被掉落 / 商店 / 敌人使用）
- 自选词条只影响"制作"，掉落 / 商店 / 敌人装备保持原版随机
- 条数受品质上限限制，超出部分会被截断
- 强化成功率是**内联计算**的（0 级 90%，每级 −10%），MOD 在实测判定点统一拉满
- 强化界面那行"成功率百分比"文字由游戏自己绘制，MOD 只改实际判定结果，
  所以文字可能仍显示原始百分比，但结果必定成功 —— 这是预期行为
- 仅适配当前游戏版本；游戏大更新后可能需要更新

---

## 源码

- `源码/HB2CraftEditor.cs` —— 插件源码（单文件，逐行注释）
- `源码/锻造自选词条_理论方案.md` —— 制作系统的逆向分析与理论方案

编译环境：Roslyn `csc` / `netstandard2.0` / `langversion:7.3`，
引用游戏 `Managed\` 下的 `mscorlib.dll`、`UnityEngine*.dll`、`Assembly-CSharp.dll`
以及 BepInEx 的 `BepInEx.dll`、`0Harmony.dll`。

---

## 版本

**v1.1.0**

- 新增：护甲 / 饰品 品质强制（可随机，也可锁定 0~6 / 2~6）
- 新增：饰品产出类型自选（随机 / 挂坠 / 手表 / 水壶 / 书籍）
- 新增：装备与饰品各自独立的词条方案
- 面板改为两页：装备制作 / 饰品制作
- 新增：品质表与条数上限的实时显示

**v1.0.0**

- 自选词条（只影响制作）
- 制作必成功
- 材料减免

---

内置的 BepInEx 加载器版权归 [BepInEx 项目](https://github.com/BepInEx/BepInEx) 所有（LGPL-2.1）。
