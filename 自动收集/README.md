# 自动收集（HB2 Auto Collect）

《归家异途2》探索资源点自动收集。装上就生效，屏幕右上角常驻两个开关：

```
[自动收集 ON/OFF]   [自动开锁 ON/OFF]
```

不需要热键、不需要打开面板。按钮**只在正式游玩时显示**（公司 logo 动画和主菜单不显示），贴屏幕最上沿。

---

## 做什么

| 场景 | 行为 |
|---|---|
| **室外横版探索** | 走到资源点附近自动收取，陷阱箱不点 |
| **室内房间** | 自动收取家具容器，上锁的自动完美开锁 |

**效果和你手点完全一致** —— 不是重写发放逻辑，而是替玩家调用游戏自己的 `PickUp.OnMouseDown()` / `Furniture.OnMouseDown()` / `LittleLockController.LockButtonClicked()`。所以物品飞入动画（从点的位置起飞）、音效、角色台词、成就计数、装备按品质滚词条，全部走原生代码。

> 唯一不同的是没有鼠标悬停的描边高亮 —— 那需要鼠标真的停在物体上，自动收集不经过这一步。

---

## 两个按钮

**自动收集**（绿 = 开 / 灰 = 关，默认关）

开启后走进资源点的判定范围就自动收取。和手点完全同一个距离标准：

```
|点的X − 玩家X| < 1.0       ← 游戏自己 OnMouseDown 里的判定，只比 X 轴（横版场景）
```

**自动开锁**（青 = 开 / 灰 = 关，默认开）

开锁小游戏里，指针转进绿色成功区的那一帧替你点击，**100% 成功**。原版判定失败会让容器直接作废（东西永久拿不到），所以自动反而比手点更保险。这个开关不依赖「自动收集」，单独生效。

判定公式（IL 实证）：

```
绿区中心 = lockSuccessBar.localEulerAngles.z + fillAmount × 0.5 × 360
圆周距离(指针, 绿区中心) / 360 ≤ fillAmount × 0.5  →  成功
```

---

## 会收集什么

全部类型都收，不做筛选：

| 类别 | 内容 |
|---|---|
| 普通资源 | 金钱 / 补给 / 石油 / 材料 / 药品 / 石块 / 木材 / 金属 / 电子元件 |
| 装备 | 武器 / 护甲 / 饰品 / 装备（按该点的品质生成） |
| 特殊 | 情报纸条 / 战术卡 / 外交 / 赌博券 / 菜谱 / 车辆蓝图 |
| 药草 | 固定资源点 |
| 多方箱 | 需要点击多次的资源点，自动连点到收取为止（例如铁箱需点 4 次） |

---

## 不会碰什么

| 对象 | 原因 |
|---|---|
| **陷阱箱**（`bombbox`，破碎木箱缺口闪红光） | 唯一会扣血惩罚的点：全团扣血 `Random(5+1.5×区域危险度, 15+1.5×区域危险度)`。**永远跳过，没有开关** |
| 门未开的房间里的容器 | 和游戏内置逻辑一致，不会替你开门 —— 原来点不到的，自动也点不到 |
| 战斗中的任何点 | 和游戏内置逻辑一致 |
| 装饰性家具 | 本来就不能点（`clickGetItem` 为空） |

---

## 游戏原本的机制（逆向所得）

### 室外 `PickUp.OnMouseDown`

```
1. UICamera.Raycast(鼠标位置) 命中 UI → 返回     ← 自动点击要放行这一关
2. fightState != 0（战斗中）→ 返回
3. |pickup.x − PlayerArmy.x| >= 1.0 → "太远了" → 返回
4. room != null 且 doorOpened == false → "得先进入房间才行"
5. clickTime > 1 → clickTime-- 后返回（需要连点）
6. clickExplodeDamage != 0 → 爆炸特效 + 全团扣血   ← 陷阱
7. 按 itemLimit / resource.sourceID 发放
```

### 室内 `Furniture.OnMouseDown`

```
1. UICamera.Raycast 命中 UI → 返回
2. fightState == 2 → 返回
3. clickItemGet == true（已取过）→ 返回
4. clickGetItem.Length <= 0（装饰家具）→ 返回
5. doorOpened == false → "得先进入房间才行"
6. |家具.x − player.x| >= 1.0 → "太远了"
7. locked → 开锁小游戏；否则 → 直接拿
```

> `scaryFurniture`（打开有怪笑 + 镜头抖动的柜子）只是演出，**没有任何数值惩罚**。

### 资源池实测（`AreaGameController.pickupPrefabs`，23 种）

| sprite | 说明 |
|---|---|
| bike / trash / buildtrash / trashcan / bucket / pot / suitcase / box / luggage | 普通杂物 |
| wood / stone / metal / elec / oil / medbag / berry / mud | 单类资源 |
| medgrass | 药草，固定资源 |
| enemyflag | 会加抵抗强度 0.1（是好事） |
| warruin / billboard | 带随机数量 |
| **bombbox** | **唯一陷阱**，`clickExplode=10` |
| **ironbox** | **需要点击 4 次** |

---

## 安装

发布包**已内置 BepInEx 加载器**，不需要另外装任何东西。

1. Steam 库 → 右键《归家异途2》→ 管理 → 浏览本地文件，找到游戏根目录
2. 把 `HB2AutoCollect_v0.2.1.zip` 里的**所有文件和文件夹**解压到游戏根目录
3. 启动游戏，进入存档 → 屏幕右上角出现两个按钮

```
HomeBehind2.exe
winhttp.dll                              ← 本包带的 BepInEx
doorstop_config.ini
BepInEx\
├─ core\
└─ plugins\HB2AutoCollect.dll            ← 本 MOD
```

也可以把游戏文件夹拖到包内的 `install.bat` 上自动安装。已装过 BepInEx 或其它 MOD 的话直接覆盖不会影响它们。

---

## 配置

`BepInEx\config\com.aquaregia.hb2.autocollect.cfg`（首次启动后生成，前两项与按钮双向同步）

```ini
[General]
Enabled = false            自动收集开关（就是屏幕上那个绿色按钮）
DryRun = false             干跑：只写日志不真点，排查用，界面不显示
Reach = 0.99               收集距离：|Δx| 小于该值才动手（不能 ≥ 1）
ScanIntervalMs = 200       扫描场景的间隔
ClickIntervalMs = 80       同一个点的连点间隔

[Lock]
AutoUnlock = true          自动开锁开关（屏幕上的青色按钮）

[UI]
AnchorXRatio = 0.647       按钮组左边缘位置（屏幕宽度比例）
AnchorYRatio = 0            按钮组上边缘位置（屏幕高度比例，0 = 贴顶）

[Debug]
Verbose = false            每次点击写一条日志
```

- 想让自动收集**默认就开着**：把 `Enabled` 改成 `true`
- 觉得按钮挡东西：调 `AnchorX` / `AnchorY` 挪位置

---

## 怎么确认生效

日志 `BepInEx\LogOutput.log`：

```
[Hook] UICamera.Raycast 放行补丁完成
[Lock] 开锁成功 指针 132.4° 绿区 128.0°±18.0°
[Click] PickUp box Δx=0.62                     （需要打开 Verbose）
```

游戏里最直观：走过去东西自动进包，不用点。

---

## 卸载

本 MOD **不修改任何游戏原版文件**，只做运行时补丁（BepInEx + Harmony），卸载很干净：

1. 删掉 `BepInEx\plugins\HB2AutoCollect.dll`
2. （可选）删掉 `BepInEx\config\com.aquaregia.hb2.autocollect.cfg`

如果没装其它 BepInEx MOD，可以连 `winhttp.dll`、`doorstop_config.ini`、`BepInEx\core` 一起删掉。

**注意**：已经收进背包的资源当然留在存档里；卸载后只是不再自动收集了。

---

## 说明与限制

- 只有「自动收集」和「自动开锁」两件事，不改任何数值、不改掉落、不加物品
- 收集判定完全沿用游戏自己的距离（`|Δx| < 1.0`），不会提前收、不会收得更远
- 陷阱箱永远是跳过的，没有开关可以打开
- 与其它 MOD 互不干扰，可以同时安装
- 适配游戏版本 v1.0.3f；游戏大更新后可能需要更新

---

## 源码

- `源码/HB2AutoCollect.cs` —— 插件源码（单文件，逐行注释）
- `源码/探索资源点_数据勘察.md` —— 完整逆向分析（两套系统、陷阱表、开锁公式、23 种资源点实测数据）

---

## 版本

**v0.2.1**

- 界面简化为屏幕右上角常驻的两个按钮，移除热键与面板
- 按钮贴屏幕最上沿，随分辨率等比缩放
- 只在正式游玩时显示（logo 动画与主菜单不显示）
- 加入目标锁定：多次点击的资源点会连续点到收取，不会被更近的点打断
- 移除「跳过剧情点」筛选

**v0.1.0**

- 自动收集（室外 PickUp + 室内 Furniture）
- 自动完美开锁
- 陷阱箱跳过

---

内置的 BepInEx 加载器版权归 [BepInEx 项目](https://github.com/BepInEx/BepInEx) 所有（LGPL-2.1）。
