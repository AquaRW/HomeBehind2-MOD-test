# 归家异途2 / Home Behind 2 — MOD 合集

给《归家异途2》做的游戏内修改 MOD 合集。所有 MOD 都基于 **BepInEx 5.4.x (Mono / x64)**，
发布包内置加载器，**解压到游戏根目录即可使用**。

| MOD | 版本 | 说明 | 目录 |
|---|---|---|---|
| 角色属性修改 | v0.5.0 | 游戏内面板：外貌 / 服装 / 属性 / 品质 / 等级 / 天赋 / 职业 | [角色属性修改/](角色属性修改/) |
| 敌人等级上限 | v1.0.0 | 把敌人等级锁在上限内（默认 35 级），解决后期出现 40 级怪的问题 | [敌人等级上限/](敌人等级上限/) |

---

## 通用安装方式

1. Steam 库 → 右键《归家异途2》→ 管理 → 浏览本地文件，找到游戏根目录
   （通常为 `...\steamapps\common\Home Behind 2`）
2. 把对应版本 zip 里的**所有文件和文件夹**解压到游戏根目录
3. 启动游戏

解压后游戏根目录应长这样：

```
HomeBehind2.exe
winhttp.dll              ← 内置的 BepInEx
doorstop_config.ini
BepInEx\
├─ core\                 （BepInEx 本体）
└─ plugins\<MOD>.dll     ← MOD 本体
```

> 已经装过 BepInEx 的话直接覆盖即可，不会影响其它 MOD 与设置。
> 也可以把游戏文件夹拖到包内的 `install.bat` 上自动安装。

---

## 说明

- 仅适配当前游戏版本（Unity 2017.4.30 / Mono x64），游戏大更新后可能需要更新 MOD
- 内置的 BepInEx 版权归 [BepInEx 项目](https://github.com/BepInEx/BepInEx) 所有（LGPL-2.1）
- 修改会写入游戏存档，请自行备份存档
