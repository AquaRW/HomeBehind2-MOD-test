# 敌人等级上限（HB2 Enemy Level Cap）

把《归家异途2》的**敌人等级**锁在上限以内（默认 **35 级**）。轻量、只做一件事。

---

## 为什么需要它

游戏里玩家等级上限是 30 级（`GlobalData.MaxLv = 30`），但敌人等级是单独算的：

```
敌人等级 ≈ round( Random(1.35, 1.65) × 所在区域强度(dangerLv) )
```

而且游戏给敌人升级的循环里**没有做上限检查**，所以后期区域强度涨到 20~25 之后，
会出现 35~40 级甚至更高的敌人——抓过来直接比你精心培养的 30 级队员还强。

本 MOD 在敌人**生成完成时**把等级夹到上限。不改玩家上限，也不改敌人数量、
属性、装备、血量、掉落。

---

## 安装

下载 [`HB2EnemyLevelCap_v1.0.0.zip`](HB2EnemyLevelCap_v1.0.0.zip)，**解压到游戏根目录**即可。
包内已内置 BepInEx 5.4.23.6 x64，不需要另外安装任何东西。

解压后：

```
HomeBehind2.exe
winhttp.dll                          ← 内置 BepInEx
doorstop_config.ini
BepInEx\
├─ core\
└─ plugins\HB2EnemyLevelCap.dll      ← 本体
```

也可以把游戏文件夹拖到包内的 `install.bat` 上自动安装。
已经装过 BepInEx 或其它 MOD 的话，直接覆盖不会影响它们。

---

## 配置

配置文件：`BepInEx\config\com.aquaregia.hb2.enemylevelcap.cfg`（首次启动后生成）

| 项 | 默认 | 说明 |
|---|---|---|
| `[General] EnemyLevelCap` | `35` | 敌人等级上限。改成 `30` 就是与玩家完全一致 |
| `[General] LogClamped` | `true` | 前 20 次压制时在日志里记一行，方便确认生效 |

---

## 怎么确认生效

进战斗后打开 `BepInEx\LogOutput.log`，应该能看到：

```
[Info :HB2 Enemy Level Cap] === HB2 Enemy Level Cap v1.0.0 ===  敌人等级上限 = 35
[Info :HB2 Enemy Level Cap] [Cap] 敌人等级 38 → 35  (名字, 职业 xxx)
```

或直接在游戏里查看敌人信息，等级不会再超过 35。

---

## 实现方式

补丁打在 `ReGameController.HeroGenerator(int, bool, string, float)` 上——这是敌人生成的
**唯一真正实现**，另外 3 个重载最终都会调用它，所以一个 Postfix 就能覆盖全部生成路径
（地图敌人、车队战、剧情增援、营地 NPC 等）。

```csharp
// 生成完成后
if (!isNPC) return;                    // 只处理 NPC
if (hd.lv > cap) {
    hd.lv = cap;
    hd.maxExp = hd.GetMaxExp();        // 等级变了必须同步经验门槛
}
```

---

## 说明与限制

- 只影响之后**新生成**的敌人；已经出现在地图上的敌人保持原等级
- 队里已有的、原本超过上限的队员不会被降级
- 只压等级，不压敌人的属性点 / 装备 / 血量（这些按各自公式独立计算）
- 需要统一**玩家**上限的话，请用 [角色属性修改](../角色属性修改/) 那个 MOD
- 适配游戏版本 v1.0.3f；游戏大更新后可能需要更新

---

## 卸载

删掉 `BepInEx\plugins\HB2EnemyLevelCap.dll` 即可。
如果没装别的 BepInEx MOD，可以连 `winhttp.dll` 和 `BepInEx\core` 一起删。

---

## 源码

`源码/HB2EnemyLevelCap.cs` — 完整源码（单文件 BepInEx 5 插件，约 130 行）。
编译方式为 Roslyn 直连游戏 `Managed\mscorlib.dll` 离线编译，不依赖 NuGet。

内置 BepInEx 版权归 [BepInEx 项目](https://github.com/BepInEx/BepInEx) 所有（LGPL-2.1）。

---

## 更新日志

### v1.0.0
- 敌人等级上限锁定（默认 35，可配置）
- 补丁打在 `HeroGenerator` 唯一实现上，覆盖全部敌人生成路径
