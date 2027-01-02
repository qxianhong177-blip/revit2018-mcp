# Revit 2018 Bridge MCP (`revit2018-bridge`)

> **专为国内高校土木 / 建筑 / 工程造价 / BIM 专业大学生打造的开源 Revit 2018 MCP 服务**  
> Zero-dependency C# Add-in + Python stdio MCP Server + DeepSeek Harness (`dsh-market`) Plugin Bundle (`v5.2.3`, **52 Native Tools**) for **Windows x64 + Autodesk Revit 2018** (.NET Framework 4.6) + **Python 3.8+**

[![Revit](https://img.shields.io/badge/Autodesk%20Revit-2018%20(x64)-0696D7?style=flat-square)](#)
[![MCP](https://img.shields.io/badge/Protocol-MCP%20stdio-10B981?style=flat-square)](#)
[![Dependencies](https://img.shields.io/badge/Dependencies-Zero%20(Stdlib%20%2B%20csc.exe)-F59E0B?style=flat-square)](#)
[![CI](https://img.shields.io/github/actions/workflow/status/qxianhong177-blip/revit2018-mcp/ci.yml?style=flat-square&label=CI)](https://github.com/qxianhong177-blip/revit2018-mcp/actions)
[![Downloads](https://img.shields.io/github/downloads/qxianhong177-blip/revit2018-mcp/total?style=flat-square&label=Downloads&color=22C55E)](https://github.com/qxianhong177-blip/revit2018-mcp/releases/latest)
[![Stars](https://img.shields.io/github/stars/qxianhong177-blip/revit2018-mcp?style=flat-square&color=EAB308)](https://github.com/qxianhong177-blip/revit2018-mcp/stargazers)
[![License](https://img.shields.io/badge/License-MIT-blue?style=flat-square)](LICENSE)

目前社区里绝大多数 Revit MCP 项目仅支持 Revit 2023–2026（.NET 8）且需要 Visual Studio / NuGet 编译；而国内高校机房、BIM 课程设计及“全国 BIM 技能等级考试”仍有大量同学在使用 **Revit 2018**。

**Revit 2018 Bridge MCP** 让 **Antigravity / Cursor / Claude Desktop / Cline** 等 AI Agent 通过原生 Revit 2018 API 直接驱动你电脑上打开的 Revit 2018——**无需 Visual Studio、无需管理员权限、无需 pip 安装任何第三方包**，一条 PowerShell 命令即可开箱使用。

---

## 安全机制与风险披露（Security & Risk Disclosure）

在安装前请先了解本插件的运行边界与权限（完全透明，无隐瞒）：

1. **`revit_exec`（默认开启）**：提供在运行中的 Revit 2018 进程内动态编译执行 C# 5 代码的能力（仅用于 50 个原生工具覆盖不到的非常规几何兜底）。如不需要或用于受限/机房环境，启动 Revit 2018 前设置系统或用户环境变量 **`REVIT_BRIDGE_DISABLE_EXEC=1`** 即可彻底关闭 `/exec` 路由。
2. **Revit 警告与模态弹窗自动应答**：所有建模事务通过 `IFailuresPreprocessor` / `FailuresProcessing` 自动忽略警告（Warning）并回滚致命错误（Error）；`DialogBoxShowing` 护盾自动取消非破坏性提示框（已对“保存更改/删除/覆盖”等破坏性弹窗拦截 `Ok`/`No` 自动点击，避免误丢更改）。
3. **未签名本地编译 DLL**：`install.bat` 使用 Windows 自带 `.NET Framework 4.x csc.exe` 从本仓库开源 `.cs` 源码现场编译未签名 DLL 至 `%LOCALAPPDATA%\Revit2018Bridge\Revit2018Bridge_v2.dll`，并写入 `%APPDATA%\Autodesk\Revit\Addins\2018\Revit2018Bridge.addin`，首次打开 Revit 2018 时需由你手动点击「总是加载」。
4. **本地传输门锁**：仅绑定回环地址 `127.0.0.1:48884`（不暴露局域网）、强制 `X-Bridge-Token` 常量时间校验、拒绝携带浏览器 `Origin` 头的跨站请求；默认不在终端明文回显令牌（防截图泄露）。

---

## 最新更新：v5.2.3 包装与安全披露加固 · v5.2.2 DSH 插件包 · v5.2.1 四轮代码审查

- **`v5.2.3`（DSH Market 包装与安全合规加固）**：
  - `package.json` 明确声明 `"os": ["win32"]`、精简 `engines.dsh` 为 `">=0.2.0-rc.1"`，并将 `screenshots.json` 引用的 6 张实测图完整打入 `.tgz`；
  - `revit_health()` / `call_bridge()` 在未安装 `.addin` 时自动返回 `setup_required: true` 及当前 profile 下精确的 `install.bat` / `install.ps1` 命令，告别用户翻找 `node_modules` 或静默无响应；
  - 升级内置 `skills/revit2018-mcp/SKILL.md` 为安装引导 + 危险操作护栏 Skill（明确 `revit_exec` 人工确认与 `dry_run` 先行约束）；
  - `install.ps1` 默认改为 `[y/N]`（回车不擅自改其他 AI 客户端配置）且默认隐藏控制台明文 Token（防截图泄露，按需 `-ShowToken`）；
  - 在 README 与插件市场条目中完整披露 `revit_exec`、弹窗自动应答、未签名本地 DLL 与 Windows x64 + Revit 2018 + Python 3.8+ 要求（自动化测试增至 **22/22 全过**）。
- **`v5.2.2`（DSH 插件市场适配）**：新增零依赖免编译 DSH Cordis 插件包（`package.json` + `cordis.patch.yml` + `index.cjs` + `screenshots.json` + `assets/icon.png` + `skills/revit2018-mcp/SKILL.md`），自动探测 DSH 内置 Python 或本机 Python 3 并跳过 Windows Store 空壳；`configure_clients.py` 与 `doctor.bat` 同步支持识别 DSH 插件包安装状态并防 `serverName` 冲突。

> 在 `v5.2.0` 补齐 52 个原生工具后，`v5.2.1` 围绕**“杜绝嘴硬报成功、杜绝静默兜底改坏模型、防误删与防丢修改”**完成了 4 轮逐行 C# + Python 深度审查与全量回归测试（本地 `csc.exe /warn:4` 0 错误 0 警告，CI 5/5 全绿）：

| 加固维度 | `v5.2.1` 已落地的核心改进 |
|---|---|
| **1. 状态诚实度 & 零静默兜底** | 100% 检查全部 `Transaction.Commit()` / `SubTransaction.Commit()` / `StairsEditScope.Commit()` 返回值；全路由回传文档级真实 `committed` 与 `succeeded_ids`；畸形数组/错类型对象/显式 `null`/`NaN`/越界 RGB 与尺寸一律 HTTP 400 拒绝或原子回滚；超时/被拒任务立即出队作废，绝不事后偷跑 |
| **2. 防误伤共享族与级联删除** | 修改楼板 `thickness_mm` 或柱/梁/基础/门窗等共享 `ElementType` 参数时自动隔离复制，绝不牵连全楼同类型构件；`revit_delete_elements` 与 `revit_rollback_batch` 内置关键基础设施级联拦截（标高/轴网/视图/族类型/材质/参照平面/尺寸标注/组/链接）及 `dry_run` 真实级联预览 |
| **3. 防丢更改弹窗盾 & 原子回滚账本** | 全路由挂接模态弹窗盾，遇到删除/覆盖/保存更改类弹窗**仅试 `Cancel`，绝不误点 `No`/`Ok`** 防丢未保存改动；回滚账本按文档路径+项目指纹跨进程加锁、`fsync` + `File.Replace` 原子落盘且损坏自动备份隔离，重启或另存为不丢不串账 |
| **4. 出图、明细表与只读检查精准化** | `revit_export_view` 找不到指定视图直接报错且用唯一临时前缀防旧 PNG 冒充新图；`revit_create_sheet` 视口搬移原子化、标题栏严格 hit-and-stop 防误改全局项目信息；`revit_create_schedule` 改用 Revit 收集器精确判空；`revit_inspect_rvt_readonly`/`revit_inspect_rfa` 改为只读临时副本隔离打开 |
| **5. Python / CLI / Doctor 加固** | 防畸形 JSON-RPC 崩溃，强化 `oneOf` 与 `export_view.views` 形状校验；`doctor` 严格校验客户端配置字段与布尔类型；自动化测试补齐全部 CLI 子命令 payload 与退出码双向断言（现已扩展至 22/22 全过） |

---

## 实测效果展示

### 1. v5.2.0 真实实测复盘：DeepSeek Harness (`dsh` / `deepseek-flash`) 挑战第 26 期 BIM 二级别墅真题 → 成果展示与全量修复

> 本次版本不是“纸上谈兵”，而是直接用轻量模型 **`deepseek-flash`**（通过 DeepSeek Harness `dsh`）全程无人手绘实测挑战**第 26 期全国 BIM 二级建筑别墅真题**，把实测中真实撞到的每一处 Revit 2018 API 坑、弹窗卡死、误报与上下文瓶颈全部复盘并在 **`v5.2.0`** 一次性修透：

| DSH 实测生成：别墅三维全景（多坡屋面 + 门头 + 飘窗 + 场地绿化） | DSH 实测生成：1-1 建筑剖面图（五级标高 + 轴网 + 室内门窗） |
| :---: | :---: |
| ![DSH Villa 3D](docs/showcase/13_dsh_villa_3d.png) | ![DSH Villa Section 1-1](docs/showcase/14_dsh_villa_sec_1_1.png) |
| **DSH 实测生成：1F 平面图（自动四向轴网尺寸标注 + 飘窗 + 门头）** | **DSH 实测生成：国标 A1 图纸（`A-102 南立面图` 自动套框排版）** |
| ![DSH Villa 1F Plan](docs/showcase/15_dsh_villa_plan_1f.png) | ![DSH Sheet A-102](docs/showcase/16_dsh_sheet_a102.png) |

| DSH 实测自定义族：入户门头族 | DSH 实测自定义族：三面飘窗 `C5` | DSH 实测自定义族：双跑转折楼梯族 |
| :---: | :---: | :---: |
| ![DSH Family Porch](docs/showcase/17_dsh_fam_porch.png) | ![DSH Family Bay C5](docs/showcase/18_dsh_fam_bay_c5.png) | ![DSH Family Stair](docs/showcase/19_dsh_fam_stair.png) |

#### DSH 实测遇到的真实问题 → `v5.2.0` 已解决清单

| 实测遇到的真实痛点 | `v5.2.0` 已落地的解决方案 |
|---|---|
| **1. 模态弹窗卡死主线程 + C# 5 / 2018 API 踩坑 + 空起始页失败**（造 3 个族时触发 12 次模态约束警告，耗掉约 30 分钟；`$"..."`/`?.`/`Plane` 构造报错） | `revit_exec` 外层挂接**全局临时 `Application.FailuresProcessing` 防弹窗护盾**（脚本内手写事务也不再卡死）；默认超时提至 `120s` 且 Python 自动同步 `timeout_ms`；编译失败返回 C# 5 / Revit 2018 精准修复提示并内置 `StartSafeTx`/`CreateFamilyDoc`；`revit_health` 无文档时主动引导先 `revit_new_document()` |
| **2. 可载入族英尺放大 304.8 倍 + 常规模型冒充门窗导致门窗表为空**（`deepseek-flash` 用 `公制常规模型.rft` 造出 C1–C5、M1–M5，原生门窗表为 0） | 新增 **`revit_create_custom_window_rfa`**：原生基于 `公制窗.rft` **~10 秒一键生成**三面飘窗（`bay_3sided`）、矩形飘窗（`bay_rect`）、多格平开窗（`casement`）或拱窗（`arched`）**真 `OST_Windows` 族**并自动载入打 `type_mark`；`revit_audit_model` 严抓常规模型冒充门窗及 >50m 的 304.8 倍单位错 |
| **3. 原生楼梯只有直跑/螺旋，无法表达双跑转折**（被迫用常规模型凑数，不被识别为原生 `Stairs`） | `revit_create_stair` 新增 **`mode="u_shaped"`（180° 双跑+自动休息平台）** 与 **`mode="l_shaped"`（90° 转折+自动平台）**，直接产出原生 `OST_Stairs` |
| **4. 二层/露台楼板落到 `Z=0`、厚度参数写入无效 & 屋顶标高找不到**（旧版 `available_levels` 返回 `"檐口 (6600mm)"` 导致模型原样传入报错） | 修复 `revit_create_floor` 直接在目标标高建板并新增 **`thickness_mm`** 真改 `CompoundStructure` 层厚；新增 **`revit_set_parameters`** 与 **`revit_delete_elements`** 精细单构件编辑；`available_levels` 改回纯裸名且 `GetLevel` 自动容错剥离括号注释 |
| **5. 审计误报（嵌套水槽/台下盆/室内楼板）& 房间批量创建连带回滚**（单间边界不闭合导致整批房间消失，且只报“不在闭合区域”） | `revit_audit_model` 升级至 14 项：跳过嵌套子族、挂墙/台面盆与室内楼板误报，并新增**防偷懒半成品门控**；`revit_create_rooms` 改为**每间独立 `SubTransaction` 隔离**，失败时吐出当前层 `available_closed_circuits_mm`（闭合环坐标与面积）定位缺口 |
| **6. 空明细表返回成功、图纸视图不能跨图复用、编号变 `A-102-2` & 图签默认占位**（如上图 `A-102` 右侧仍为默认“所有者/项目名称”） | `revit_create_schedule` 汇报真实 `element_count`/`is_empty` 并支持 **`delete_if_empty=true`**；`revit_create_sheet` 新增 **`replace_existing=true`**（杜绝 `-2` 后缀）、**`steal_viewports=true`**（跨图搬移视图）与 **`titleblock_params`**（一键填项目名/考生/设计/审核） |
| **7. 轻量模型提示词门槛高 + 上下文消耗大**（每次要贴几十行防呆规则，工具返回缩进冗余） | 新增 **`revit_get_workflow`** 与 MCP 原生 **`prompts/list` / `prompts/get`**（一句话按需拉取 4 阶段作业卡）；52 工具初始握手上下文比 v5.1（48 工具）反而**压缩 30.9%**；全链路改紧凑单行 JSON + 重复警告折叠 `(xN)` + `revit_export_view(return_image=true)` 内联回传 PNG |

> **当前功能边界说明**：20 fps 室外漫游动画与高质量材质离屏渲染超出 Revit 2018 原生无头 API 范围（建议建模后进 Enscape/Lumion 出片）；极端复杂多山墙不等坡交接屋面与金属檐沟详图仍需人工微调；柱/梁/基础/真实三维钢筋 MCP 均已有原生工具（见下方实测 2 & 3），按作业卡即可补齐真实工程量。

---

### 2. v5.0.1 极限实测：5 层圆角玻璃幕墙双创孵化中心 + 16G101 真三维配筋 + 地下室基坑开挖
全新空样板从起始页静默新建，全自动生成 **5 层四角圆弧（`R=6.6m`）玻璃幕墙公建 + 中央圆角钢构采光中庭天窗 + 首层环绕悬挑雨篷 + 三座出屋面机房/楼梯间 + `-1F` 地下室建筑地坪开挖**（42 独基、252 框架柱、452 框架/天窗 H 型钢梁、56 道直线/弧线幕墙、53 间房间净面积 `8,378.01 m²`、**1,368 根实体三维钢筋 / 5.91 吨**，`revit_clash_check` **1.57 秒零碰撞通过**）：

| 5 层圆角双创孵化中心三维全景（弧形幕墙 + 环绕雨篷 + 采光天窗） | v5.0.1 16G101 平法真三维配筋透视（1,368 根实体钢筋 / 5.91 t） |
| :---: | :---: |
| ![Incubator Center 3D](docs/showcase/09_incubator_3d_hero.png) | ![Incubator 3D Rebar X-Ray](docs/showcase/10_incubator_rebar_xray.png) |
| **1-1 纵向建筑剖面图（地下室基坑挖空 + 5 层贯通中庭 + 采光天窗）** | **国标 A1 建筑施工图（`A-101` 首层/标准层自动注释裁剪居中 + 门窗表）** |
| ![Incubator Section 1-1](docs/showcase/11_incubator_sec_1_1.png) | ![Incubator Sheet A-101](docs/showcase/12_incubator_sheet_a101.png) |

### 3. v5.0 旗舰实测：12 层双塔四翼商业中心 + 16G101 平法真三维配筋 + 国标 A1 施工图
全楼 **696 根框架柱、1,036 根框架梁、60 个独立基础、306 道玻璃幕墙/核心筒墙、22 座楼梯、402 根实体三维钢筋** 均由本 MCP 驱动 Revit 2018 全自动生成（标准层一键复刻、`revit_clash_check` **0 碰撞通过**、一键导出现浇混凝土 `8,070.87 m³` + 实配钢筋 `2,139.69 kg` Excel 算量表）：

| 12 层双塔四翼商业中心三维全景（基座 + 幕墙 + 钢雨棚） | v5.0 16G101 平法真三维钢筋透视（柱/梁/腰筋/加密箍筋/基础双网） |
| :---: | :---: |
| ![Commercial Center 3D](docs/showcase/05_commercial_3d_hero.png) | ![16G101 3D Rebar X-Ray](docs/showcase/06_rebar_3d_xray.png) |
| **国标 A1 综合施工图（`A-101` 平立剖面 + 门/房间表自动排版）** | **2-2 建筑横剖面图（12 层连续楼梯核心筒 + 独立基础）** |
| ![Sheet A-101](docs/showcase/07_commercial_sheet_a101.png) | ![Section 2-2](docs/showcase/08_commercial_sec_2_2.png) |

### 4. 建筑与 BIM 考证实测（第二十四期 BIM 二级建筑真题全楼实测）

以下四张视图均由本 MCP 驱动 Revit 2018 全自动建模（含自定义弧顶落地窗 `C7` 族、三类参数化装饰柱族、90° 弧形 7.2% 下沉车库坡道、弧形道路与立体绿化、自动立面校准与模型质检）并静默导出：

| 3D 东南全景（建筑主体 + 弧顶窗 + 弧形道路绿化） | 3D 西南车库视角（90° 弧形下沉坡道直连 B1） |
| :---: | :---: |
| ![Villa 3D SE](docs/showcase/01_villa_3d_se.png) | ![Garage Ramp 3D](docs/showcase/02_garage_ramp_3d.png) |
| **总平面图（弧形机动车道 / 人行道 / 90° 弯坡道）** | **南立面图（六级标高 / 装饰柱分级 / `C7` 弧顶落地窗）** |
| ![Site Plan](docs/showcase/03_site_plan.png) | ![South Elevation](docs/showcase/04_south_elevation.png) |

---

## 核心特性

- **四轮代码审查级生产健壮性加固（v5.2.1 新增）**：
  - **严格诚实的状态与原子回滚**：100% 检查全部 `Transaction.Commit()` 与 `SubTransaction.Commit()` 返回值；所有响应统一回报真实 `committed` 与 `succeeded_ids`；任何畸形参数、`NaN`/`Infinity`、越界 RGB/尺寸、类型错误或部分失败均直接拒绝或整单回滚，杜绝“嘴硬报 `ok: true` + 静默兜底”；
  - **防误伤共享族与级联删除守卫**：修改楼板厚度或柱/梁/基础/门窗类型参数时自动隔离复制（零推移同类型其他构件）；`revit_delete_elements` 与 `revit_rollback_batch` 内置关键基础设施级联拦截（`Level/Grid/View/ElementType/Family/ProjectInfo/Phase/Material/ReferencePlane/Dimension/Group/Link`）及 `dry_run` 真实级联模拟；
  - **防丢更改弹窗护盾 + 跨进程原子落盘回滚账本**：全路由挂接防破坏弹窗盾（命中保存/删除类弹窗仅试 `Cancel`，绝不误点 `No`/`Ok`）；回滚账本按文档路径+项目指纹跨进程加锁、`fsync` + `File.Replace` 原子落盘且损坏自动备份隔离；`revit_inspect_rvt_readonly` / `revit_inspect_rfa` 改为只读临时副本隔离打开；`revit_export_view` 杜绝找不到视图静默导活动视图及旧 PNG 冒充新图；
- **真正零依赖**：
  - Revit 端插件 `Revit2018Bridge.cs` 使用 Windows 自带 `.NET Framework 4.x csc.exe` 直接编译，**不需要安装 Visual Studio 或 NuGet**；
  - MCP 端 `revit2018_mcp.py` 仅使用 Python 3 标准库，**不需要 `pip install`**；
  - 本地回环纯 TCP 通信（`127.0.0.1:48884`），**不需要管理员权限或 `netsh urlacl`**，机房普通账号也能跑。
- **杜绝模态弹窗卡死（v5.2 全局护盾升级）**：所有原生事务内置 `IFailuresPreprocessor` 自动吞并警告、安全回滚致命错误；v5.2 在 `revit_exec` 外层进一步挂接临时 `Application.FailuresProcessing` 全局防弹窗护盾（即使脚本里手写 `new Transaction(fdoc, ...)` 也不会弹出阻塞主线程的警告框）；载入带 `.txt` 类型目录的族时自动调用 `LoadFamilySymbol`。
- **原生参数化异形窗/飘窗 `.rfa` 一键生成器 + 双跑转折楼梯 + 精细 CRUD（v5.2 实测重构新增）**：
  - **`revit_create_custom_window_rfa`**：原生基于 `公制窗.rft` 自动生成三面飘窗（`bay_3sided`）、矩形飘窗（`bay_rect`）、多格平开窗（`casement`）或拱形窗（`arched`）**真 `OST_Windows` 可载入族**并自动载入项目与打 `type_mark`——彻底告别用 `OST_GenericModel` 冒充窗导致门窗表为空，把自定义窗族建模从 30 分钟压到 10 秒！
  - **`revit_create_stair` 新增双跑转折模式**：除直跑/螺旋外，原生支持 `mode="u_shaped"`（180° 双跑+自动休息平台）与 `mode="l_shaped"`（90° 双跑+自动平台），直接产出真原生 `OST_Stairs`；
  - **精细单构件编辑与清理**：新增 **`revit_delete_elements`**（按 ID 批量删除，支持 `dry_run=true`）与 **`revit_set_parameters`**（改任意实例/类型参数，支持 `thickness_mm` 真改楼板 `CompoundStructure` 层厚）；`revit_create_floor` 同步修复了上层标高生成位置并支持直接传 `thickness_mm`；
  - **房间/明细表/图纸防踩坑全面加固**：`revit_create_rooms` 改为逐房间 `SubTransaction` 隔离（单个未闭合边界不再回滚整批有效房间，失败时自动吐出当前层 `available_closed_circuits_mm` 闭合环坐标）；`revit_create_schedule` 自动汇报 `element_count`/`is_empty` 并支持 `delete_if_empty=true` 防空表；`revit_create_sheet` 支持 `replace_existing=true`（告别 `-2` 后缀）、`steal_viewports=true`（跨图重用视图）及 `titleblock_params`（一键填写图签项目名/设计/审核）；
  - **专为 DeepSeek (`dsh` / `flash`) 降低提示词门槛 & 节省上下文**：新增 **`revit_get_workflow`** 工具与标准 MCP **`prompts/list` / `prompts/get`**（一句话任务自动按需拉取 4 阶段作业卡，不再每次手动贴几十行提示词）；精简工具 Schema、全链路改用紧凑单行 JSON（省 30–50% 返回 Token）、自动合并重复警告为 `(xN)`，并支持 `revit_export_view(return_image=true)` 直接内联回传 PNG 供视觉复核；
  - **14 项体检精准消误报 + 防偷懒守门**：`revit_audit_model` 消除厨房嵌套水槽、挂墙/台下洗手盆及室内楼板的悬空误报，同时严抓 `OST_GenericModel` 冒充门窗/304.8 倍英尺单位错误及“画完墙体却零门窗/零楼板/零楼梯”半成品偷懒行为。
- **16G101 / 22G101 中国平法标注 → 自动配真三维钢筋（v5.0 王炸新增）**：新增 **`revit_create_rebar`**，直接把平法标注丢给 AI（如 `KZ1 500x500 12C20 C10@100/200`、`KL1 250x600 C8@100/200(2) 2C20; 4C22 G4C12`、`DJJ01 B:C12@150/C12@150`），即可在框架梁、结构柱、独立基础及现浇楼板内原生生成**真三维 `OST_Rebar` 实体钢筋**（含上下纵筋、腰筋 `G/N`、三段式抗震加密/非加密封闭箍筋 + 135° 弯钩、基础/楼板双向正交钢筋网），并自动开启 `{三维}` 视图无遮挡实体显示与精确钢筋重量计算；
- **CAD `.dwg`/`.dxf` 智能双墙合并 & 矩形柱识别（v5.0 重磅升级）**：升级 **`revit_read_linked_cad`**，在 C# 底层直接将平行且间距 `90～400mm` 的双墙线**自动合并成墙中心线 + 实测墙厚（`detected_walls`）**，并把闭合矩形柱框**自动识别成柱中心 `(x,y)` + 截面 `b×h`（`detected_columns`）**，让 DeepSeek / 轻量模型不再面对几百根散线算晕，直接无脑喂给建墙/建柱工具！
- **土木课设/毕设“框架结构全家桶”（v4.5 新增）**：补齐土木工程毕业设计 90% 高频刚需的**钢筋混凝土框架结构**核心积木——新增 **`revit_create_beams`**（按轴网端点批量建混凝土矩形主次梁/钢梁）、**`revit_create_foundations`**（在全部底层柱脚一键居中生成矩形/坡形/三阶独立基础或桩基承台，零重复算坐标）与 **`revit_copy_level_elements`**（**标准层 3 秒一键复制**：把建好的 `2F` 柱、梁、板、洞口、墙、门窗整层复制到 `3F～6F` 并自动重绑顶底标高，零偏移漂移）；
- **专治 DeepSeek (`dsh`) / 轻量模型“眼睛不好 + 多层健忘”的空间雷达（v4.5 新增）**：
  - **`revit_clash_check`（纯文本三维硬碰撞与支座雷达）**：精准抓出**梁压门窗**、**悬空梁端（未搭在柱/主梁/墙上）**、**框架柱挡门窗**、**上层悬空柱**、**梁穿楼梯净空**及**重复重叠构件**，直接输出一行一条中文修复指令，把视觉难题翻译成 DeepSeek 最擅长的文本纠错；
  - **`revit_spatial_summary`（防失忆极简拓扑摘要）**：`< 1k Token` 一眼汇总全楼轴网跨度、各层标高/层高、柱梁板墙门窗统计与缺漏标记，盖 6～8 层教学楼不再“画到 4 层忘 1 层”；
- **土木毕设/工程造价一键导出 Excel 算量表（v4.5 → v5.0 实配精准算量）**：**`revit_export_bom_csv`** 自动区分**现浇混凝土**与**砌体填充墙**，按楼层提取内核真实体积（`m³`）、B-Rep 实体面模板接触面积（`m²`）、经验估算钢筋量，并在 v5.0 自动附带**按钢筋型号与直径分组的三维实配钢筋精确重量表（`kg / t`）**，直接生成带 `UTF-8 BOM` 头的 `.csv` 文件（Windows Excel 双击打开零乱码！）；
- **打通大作业/BIM 考试“最后 1 公里”（v4.0 新增）**：新增 **`revit_create_rooms`**（自动识别围合房间 + 载入中国有面积房间标记）、**`revit_create_schedule`**（一键生成国标门明细表/窗明细表/房间面积表/墙柱工程量表并回传表格数据）与 **`revit_create_sheet`**（自动载入 A0–A3 国标图框并将平/立/剖面图与门窗表自动网格排版布图）；
- **全套原生建筑构件零代码 JSON 积木（v3.0–v4.0）**：覆盖标高轴网、墙体、**建筑/结构柱（`revit_create_columns`）**、楼板（支持 `replace_floor_id` 重修与 `openings_mm` 开洞）、坡屋顶、门窗（自动外翻反装飘窗）、直跑/螺旋楼梯、**阳台/楼梯栏杆（`revit_create_railing`）**、**标准剖面图（`revit_create_section`）**、实体落地踏步、立体绿化树——95%+ 常规建筑构件零 C# 门槛！
- **弱模型防呆护栏 + 真实几何自动纠偏（v3.1–v3.2）**：
  - **可载入族 0.0 mm 三维实体贴墙/贴地对齐**：`revit_align_element` 与 `revit_place_furniture` 按真实 3D 实体包围盒对齐 X/Y/Z，无视外部 `.rfa` 门廊/雨棚偏心原点；`revit_inspect_rfa` 自动给出原点偏移与外凸方向提示；
  - **MCP 自动上岗守则 + 13 项全模型体检**：连接即自动注入工程铁律，禁止用灰色 `DirectShape`/常规模型冒充树、柱、踏步；`revit_audit_model` 一键抓包**楼梯穿楼板未开洞**、**飘窗内凹反装**、**屋顶漏盖**、**悬空踏步**、**常规模型滥用**、**门窗缺编号**及**平面图零标注**；
- **一键环境诊断 + 自动化测试 + 弱模型强护栏（v5.1.0 新增）**：
  - **双击 `doctor.bat` 一键体检**（或 `python src/revit_cli.py doctor`）：自动核查 Revit 2018 目录、Python 是否为 Windows Store 空壳、`.addin`/DLL 状态、**Python MCP 与 Revit 已加载 DLL 版本是否一致**、端口 `48884`、Token 鉴权、`bridge.log` 报错与本地 AI 客户端配置（输出自动脱敏令牌，可直接复制贴进 Issue）；
  - **弱模型参数前置校验 + 具体修复建议**：Python 端在请求 Revit 前完成零开销参数校验，自动抓出字段拼写错误（如把 `p0/p1` 写成 `start/end`、`x_mm` 写成 `x`）并直接告诉模型改成哪个键；C# 端遇到标高/视图/文档不存在时自动附带 `available_levels`、`available_views` 和中文 `hint`；
  - **高危/大批量操作 `dry_run` 预览 + 可选精简工具集**：`revit_rollback_batch`、`revit_copy_level_elements`、`revit_create_rebar` 支持 `dry_run=true` 先预览影响范围再执行；支持 `--profile arch|civil|all`（按需精简工具数，减轻小上下文模型负担）；
  - **零依赖自动化测试 + GitHub Actions CI + Release SHA-256 校验和**：全部 52 工具路由与 C# 路由自动对齐校验，杜绝“改一个工具坏另一个”。
- **可选自动写入 6 大 AI 客户端配置（v4.0 → v5.2.3 加固）**：双击 `install.bat` 编译前会自动检测 `Revit.exe` 是否占锁，编译完列出本机探测到的 **DeepSeek Harness (`dsh`) / Cursor / Claude Desktop / Cline (VS Code) / Trae / Cherry Studio** 配置文件，**默认 `[y/N]` 不擅自修改**，仅在你明确输入 `y`（或传 `-AutoConfigure`）后自动备份并写入配置；终端输出默认隐藏明文 Token 防截图泄露；
- **一键撤回与快照备份**：每次建模自动写入 `MCP:<batch_id>` 批次标签，画错直接 `revit_rollback_batch` 一键清空重来；大改前可 `revit_checkpoint` 一键留存时间戳备份；
- **全原生编译 + 内存防泄漏 + 本地门锁**：全部 52 个内置工具（50 个 C# 原生路由 + 2 个本地 Python 工具）零动态编译内存泄漏，`/exec` 启用 SHA-256 编译缓存且支持 `REVIT_BRIDGE_DISABLE_EXEC=1` 禁用；本地端口内置 **`X-Bridge-Token` 鉴权 + 拒绝浏览器跨域 `Origin` 请求**。
- **深度适配中国本土建筑/土木建模与 BIM 考试**：
  - 内置 24 类高频中国建筑与结构族库语义解析（混凝土矩形梁、H 型钢梁、矩形/坡形/三阶独立基础、桩承台、混凝土框架矩形柱/圆柱、卷帘门、带贴面平开窗/上悬窗、三层三列组合窗、飘窗、入户防盗门、带亮窗嵌板玻璃门/推拉门、建筑装饰柱、乔木/灌木等）；
  - 支持核心居轴 + 外保温偏心复合墙、原生 `TopographySurface` + `BuildingPad` 基坑开挖、防呆斜坡道生成器、平面多道轴网标注与门窗自动标记；
  - 内置 `revit_audit_model` 13 项一键体检器，自动揪出楼梯穿楼板未开洞、飘窗内凹反装、屋顶漏盖、悬空踏步、常规模型冒充树木、门窗缺编号、平面图零标注、悬空家具、露天浴缸/床、柱穿阳台、平躺假坡道与内部立面相机等常见失误。

---

## 3 步极速安装

### 环境要求（仅限 Windows x64）
- **Windows 10 / 11 (64-bit)**（`package.json` 已声明 `"os": ["win32"]`，不支持 macOS / Linux）
- **Autodesk Revit 2018 (x64)**
- **Python 3.8+**（DSH Desktop 内置 Python 3.12；`dsh web` 或其他客户端请安装官方 Python 3.8+，避开 Windows Store 空壳）

### 方式 A：通过 DeepSeek Harness (`dsh-market`) 安装（2 步：市场装 MCP + 首次注册 Revit 插件）
> **先说清楚**：市场安装只负责把 Python MCP 服务和安装/安全护栏 Skill 装进 DSH；要驱动 Revit 2018，**首次使用前必须在 Windows 本机运行一次 `install.bat`** 来现场编译并注册 Revit 2018 的 C# Add-in。

1. **安装 DSH 插件包**（二选一）：
   - **DSH Desktop 图形界面**：打开 **Plugins → Plugin Market**，搜索 `revit2018-mcp` 安装（落盘在 `profiles\desktop`）；
   - **命令行**（把 `<profile>` 换为你实际使用的 profile，如 `desktop` 或 `web`）：
     ```sh
     dsh plugin --profile <profile> add -w "https://github.com/qxianhong177-blip/revit2018-mcp/releases/download/v5.2.3/revit2018-mcp-5.2.3.tgz"
     ```
2. **首次注册 Revit 2018 端 C# 插件（仅需一次）**：
   - 先关闭正在运行的 Revit 2018；
   - 运行对应 profile 插件目录里的 `install.bat`（无需手翻目录——直接在 DSH 聊天里让 AI 调用一次 `revit_health()`，它会自动返回当前 profile 下精确的 `install.ps1` 一键命令；常见路径如下）：
     - DSH Desktop：`%USERPROFILE%\.dsh\profiles\desktop\node_modules\revit2018-mcp\install.bat`
     - `dsh web` / 自定义 profile：`%USERPROFILE%\.dsh\profiles\<profile>\node_modules\revit2018-mcp\install.bat`
   - 安装脚本会用系统自带 `csc.exe` 编译未签名的本地 DLL 并写入 `.addin`（自动识别 DSH 插件包，不会重复写入冲突配置）；重启 Revit 2018 后在弹窗点击 **“总是加载 (Always Load)”**，再用 `doctor.bat` 核对全绿即可。

### 方式 B：通用客户端（Cursor / Claude Desktop / Cline / Trae / Antigravity）3 步安装

### 第 1 步：下载安装压缩包或克隆仓库
- **小白直接下载（推荐）**：前往右侧 [Releases 最新发行版](https://github.com/qxianhong177-blip/revit2018-mcp/releases/latest)，下载 **`revit2018-mcp-v5.2.3.zip`** 并完整解压到本地任意文件夹（不要在压缩包预览界面里直接双击）。
  - 可选校验压缩包完整性（与 Release 页 `SHA256SUMS.txt` 对比）：
    ```powershell
    Get-FileHash .\revit2018-mcp-v5.2.3.zip -Algorithm SHA256
    ```
- **使用 Git / AI Agent 自动拉取**：
  ```powershell
  git clone https://github.com/qxianhong177-blip/revit2018-mcp.git
  cd revit2018-mcp
  ```

### 第 2 步：一键安装（双击即可）
请先**关闭正在运行的 Revit 2018**（防止 DLL 文件被占用；若忘了关闭，`install.ps1` 会自动检测并提醒你先保存退出），然后：

- **最简单（推荐小白）**：直接鼠标双击根目录下的 **`install.bat`**，等待 3 秒自动编译注册完成；最后脚本会列出本机探测到的 **DeepSeek Harness / Cursor / Claude Desktop / Cline / Trae / Cherry Studio** 配置文件（默认 `[y/N]` 不修改，需要自动写入时输入 **`y`** 回车即可备份并写入；默认不在控制台打印明文 Token）。
- **命令行方式**（如需手动指定非常规 Revit 安装目录、全自动静默配置或先演练）：
  ```powershell
  # 默认自动探测安装（交互确认是否自动写客户端配置）
  powershell -ExecutionPolicy Bypass -File .\install.ps1

  # 全自动编译 + 自动写入检测到的 AI 客户端配置
  powershell -ExecutionPolicy Bypass -File .\install.ps1 -AutoConfigure

  # 手动指定非常规安装目录
  powershell -ExecutionPolicy Bypass -File .\install.ps1 -RevitDir "E:\Autodesk\Revit 2018"

  # 仅演练检测，不写入任何文件
  powershell -ExecutionPolicy Bypass -File .\install.ps1 -DryRun
  ```

脚本会自动完成：
1. 自动探测 Revit 2018 安装目录与 `RevitAPI.dll` / `RevitAPIUI.dll`；
2. 用系统自带 `csc.exe` 将 `src\Revit2018Bridge.cs` 编译至 `%LOCALAPPDATA%\Revit2018Bridge\Revit2018Bridge_v2.dll`；
3. 自动生成并注册 `%APPDATA%\Autodesk\Revit\Addins\2018\Revit2018Bridge.addin`；
4. 在终端直接打印可直接粘贴的 MCP 客户端配置 JSON。

### 第 3 步：启动 Revit 2018 并接入 AI 客户端
1. 启动 Revit 2018，首次加载插件弹窗时点击 **“总是加载 (Always Load)”**。
2. 将 `install.ps1` 输出的配置添加到你使用的 MCP 客户端中（不绑定特定客户端或大模型，支持 **Cursor / Claude Desktop / Cline / Cherry Studio / Trae / Antigravity / DeepSeek Harness (`dsh`)** 等所有标准 MCP 客户端）：

**通用 MCP 客户端（JSON 格式：Cursor / Claude Desktop / Cline / Cherry Studio / Antigravity）**：
```json
{
  "mcpServers": {
    "revit2018-bridge": {
      "command": "C:\\Path\\To\\python.exe",
      "args": ["C:\\Path\\To\\revit2018-mcp\\src\\revit2018_mcp.py"],
      "env": {
        "REVIT_BRIDGE_URL": "http://127.0.0.1:48884",
        "REVIT_BRIDGE_TOKEN": "<install.bat 自动生成的本地令牌>"
      }
    }
  }
}
```

**DeepSeek Harness (`dsh` Desktop) 接入（`~/.dsh/profiles/desktop/cordis.patch.yml`）**：
```yaml
- id: mcp-manager
  name: "@deepseek-ai/dsh-mcp-manager"
  config:
    servers:
      revit2018-bridge:
        enabled: true
        transport: stdio
        command: "C:\\Path\\To\\python.exe"
        args:
          - "C:\\Path\\To\\revit2018-mcp\\src\\revit2018_mcp.py"
        env:
          REVIT_BRIDGE_URL: "http://127.0.0.1:48884"
        toolCallTimeoutMs: 120000
        startupTimeoutMs: 15000
```

> **多语言 / 自定义族库路径**：默认自动按 `China → Chinese → US Metric → Generic → Libraries` 探测 `C:\ProgramData\Autodesk\RVT 2018\Libraries`。如果你的族库在其它盘符，在 `env` 中补充 `"REVIT_LIBRARY_ROOT": "D:\\RVT2018\\Libraries\\China"` 即可。  
> **轻量模型省 Token 模式（可选）**：如果客户端上下文较紧，可在 `args` 里追加 `"--profile", "arch"`（仅建筑/BIM 考证工具，47 个）或 `"--profile", "civil"`（仅土木框架/配筋工具，44 个），默认 `"all"` 暴露全部 52 个工具。

### 第 4 步（推荐）：1 秒体检 + 60 秒跑出你的第一个模型！
1. 启动 Revit 2018 后，双击根目录 **`doctor.bat`**（或在终端运行 `python src\revit_cli.py doctor`），确认全绿 `PASS`（自动核对版本、端口、令牌与客户端配置）。
2. 打开你接入的 AI 客户端（DeepSeek Harness / Cursor / Claude 等），直接复制下面这段**60 秒首秀测试提示词**发给 AI：

```text
请使用 revit2018-bridge 完成一次 60 秒快速测试：
1. 调用 revit_health() 确认连接正常；如果当前没有打开项目，调用 revit_new_document() 新建一个空项目；
2. 用 revit_create_levels_grids(cleanup_default_levels=true) 创建 1F(0mm) 与 RF(3600mm) 两道标高，以及 1/2 (X=0, 6000mm) 与 A/B (Y=0, 6000mm) 轴网；
3. 用 revit_create_columns(structural=true) 在 4 个轴网交点建 400×400 框架柱，用 revit_create_beams 在 RF 建 4 道 250×500 围梁，用 revit_create_floor(structural=true) 建 1F 与 RF 楼板；
4. 用 revit_create_walls 围合四面外墙，再载入一樘门和两扇窗用 revit_place_openings 装在南墙和东墙上；
5. 最后调用 revit_clash_check() 确认 0 碰撞，并用 revit_export_view 导出 {三维} 视图给我验收！
```

> 更多大作业/考证/毕设级模板见 [examples/prompts.md](examples/prompts.md)（共 7 套：含 60 秒首秀、看 PDF 建别墅、**CAD 双墙/矩形柱傻瓜翻模**、13 项体检修复、出图布图、5 层框架教学楼与 **16G101 平法真三维配筋**）。

### 一键卸载
关闭 Revit 2018 后，直接双击 **`uninstall.bat`**（或在 PowerShell 中运行 `powershell -ExecutionPolicy Bypass -File .\uninstall.ps1`）。

---

## 全部 52 个原生 MCP 工具一览

| 分类 | 工具名 | 核心能力 |
|---|---|---|
| **连通、作业卡与智能 CAD 翻模** | `revit_health` | 检查桥接连通性、鉴权状态、Revit 版本、当前文档与族库路径 |
| | `revit_get_workflow` | **v5.2 新增**：按场景（`bim_exam`/`cad_to_bim`/`rc_frame`/`custom_family`）按需拉取紧凑阶段作业卡与防偷懒红线（同步暴露为 MCP Prompts） |
| | `revit_summary` | 只读 X-Ray 透视当前文档的标高(mm)、轴网(mm)、可打印视图与构件统计 |
| | `revit_spatial_summary` | **v4.5 新增**：`<1k Token` 防失忆多层拓扑摘要（轴网跨度、各层柱梁板墙统计与缺漏提示） |
| | `revit_query_elements` | 按楼层/类别查询构件 ID、三维包围盒(mm)、墙/梁端点、板面积、钢筋与门窗朝向 |
| | `revit_new_document` | **v5.0 新增**：空 Revit 起始页下静默新建 `.rvt` 项目并自动套用中国 `.rte` 样板激活 |
| | `revit_open_document` | 静默打开并激活本地 `.rvt` 项目文件 |
| | `revit_inspect_rvt_readonly` | **防崩后台只读巡检**：不切 UI 标签页、自动关闭，安全对比多个 `.rvt` |
| | `revit_read_linked_cad` | **v5.0 升级**：链接 `.dwg`/`.dxf`、提取轴网，并**自动合并墙双线为中心线（含墙厚）+ 识别闭合矩形柱框** |
| **土木框架结构与 16G101 平法配筋 (v4.5–v5.0)** | `revit_create_rebar` | **v5.0 王炸新增**：16G101/22G101 平法标注直出**真三维 `OST_Rebar` 实体钢筋**（梁/柱/基础/楼板、加密区箍筋 135° 弯钩、腰筋、`{三维}` 实体透视） |
| | `revit_create_beams` | **v4.5 新增**：纯 JSON 批量建混凝土矩形主次梁/钢梁（自动载入官方梁族并对齐梁顶标高） |
| | `revit_create_foundations` | **v4.5 新增**：在全部底层柱脚一键居中生成矩形/坡形/三阶独立基础或桩基承台 |
| | `revit_copy_level_elements` | **v4.5 新增**：标准层 3 秒一键复制到多层（如 `2F -> 3F~6F`），自动重绑顶底标高与洞口 |
| | `revit_clash_check` | **v4.5 新增**：纯文本三维碰撞与支座雷达（抓梁压门窗、悬空梁、柱挡门窗、上层悬空柱、重复构件） |
| | `revit_export_bom_csv` | **v5.0 升级**：按楼层统计现浇混凝土、模板面积、砌体方量与**三维实配钢筋按直径精确重量**，直出 Excel 不乱码 `.csv` |
| **零代码 JSON 建筑建模积木** | `revit_create_levels_grids` | 纯 JSON 批量创建/更新标高与 X/Y 轴网（自动拉伸全楼高层轴网与立面标高线、清理多余 `标高 1/2`） |
| | `revit_create_walls` | 纯 JSON 批量建直墙/弧墙或**商业玻璃幕墙（`店面`/`幕墙`）**（支持 CoreCenterline 与顶底约束） |
| | `revit_create_columns` | **v4.5 增强**：纯 JSON 批量放真建筑柱或混凝土框架结构柱（`structural=true` 自动载入混凝土柱族） |
| | `revit_create_floor` | 纯 JSON 创建或替换（`replace_floor_id`）楼板，支持 `thickness_mm` 真改复合层厚与同步切楼梯洞口（`openings_mm`） |
| | `revit_create_roof` | 纯 JSON 创建平/坡屋顶（支持全局坡度或逐边坡度，自动容错带标高注释的层名） |
| | `revit_place_openings` | 纯 JSON 批量放门窗（自动吸附宿主墙、**自动外翻反装飘窗**、支持 `type_mark` 自动编号） |
| | `revit_create_stair` | **v5.2 增强**：纯 JSON 创建原生直跑、螺旋、**U 型双跑（`u_shaped`）与 L 型转折（`l_shaped`）楼梯**并回传包围盒 |
| | `revit_create_railing` | **v4.0 新增**：按折线生成阳台/露台栏杆扶手，或一键绑定至已有楼梯 |
| | `revit_create_steps` | 实体落地室外入口踏步（每级直抵地坪，零悬空缝隙） |
| | `revit_place_trees` | 批量布置真实 `OST_Planting` 立体绿化乔木（告别灰色常规模型） |
| **房间、明细表、剖面与布图 (v4.0)** | `revit_create_section` | **v4.0 新增**：两点一键切出标准建筑剖面图（如 `1-1剖面图`），自动算好方向与全楼高度 |
| | `revit_create_rooms` | **v4.0 新增**：批量放房间（支持自动探测全部围合空间）并自动贴中国有面积房间标记 |
| | `revit_create_schedule` | **v4.5 增强**：一键生成门/窗/房间面积/墙体/柱/框架梁/独立基础国标明细表并返回表格数据 |
| | `revit_create_sheet` | **v4.0 新增**：自动套用 A0–A3 国标图框并网格排版平面、立面、剖面、三维与门窗表 |
| **精细编辑、撤回与备份 (v3.0–v5.2)** | `revit_delete_elements` | **v5.2 新增**：按 `element_id`/`element_ids` 精确删除构件（支持 `dry_run=true` 预览） |
| | `revit_set_parameters` | **v5.2 新增**：修改任意构件实例/类型参数（支持 `params_mm` 毫米自动换算与 `thickness_mm` 真改楼板层厚） |
| | `revit_list_batches` | 列出模型内所有 MCP 建模批次（`MCP:<batch_id>`）与构件分类统计 |
| | `revit_rollback_batch` | 一键删除指定批次或最新一批（`batch_id="latest"`）构件，防画错重叠 |
| | `revit_checkpoint` | 自动保存并复制带时间戳的 `.rvt` 安全快照至 `checkpoints/` 目录 |
| **族库与精细构件** | `revit_search_library` | 离线检索本地 Revit 2018 三维 `.rfa` 族库并标记 `.txt` 类型目录 |
| | `revit_resolve_arch_family` | 语义映射 24 类中国建筑与结构族并原生一键载入改尺寸与写入 `type_mark` |
| | `revit_create_custom_window_rfa` | **v5.2 新增**：基于 `公制窗.rft` 一键生成三面飘窗/矩形飘窗/平开窗/拱窗**真 `OST_Windows` `.rfa`** 并自动载入打编号（可进原生窗明细表） |
| | `revit_inspect_rfa` | 只读拆解 `.rfa` 族放置类型、内部实体包围盒与可写参数 |
| | `revit_load_family` | 安全载入 `.rfa` 族（自动绕过 `.txt` 类型目录弹窗） |
| | `revit_create_asymmetric_wall_type` | 原生创建**核心居轴 + 外保温装饰层**偏心复合墙 |
| | `revit_place_furniture` | 一键改参数、转朝向并按**真实三维实体包围盒 X/Y/Z 0.0 mm 精准贴墙贴地**布置外部族/门廊/家具 |
| | `revit_align_element` | **v3.2 新增**：对已有构件（门廊、雨棚、反装飘窗、柱、家具）执行 0.0 mm 实体对齐、旋转或翻转 |
| | `revit_cut_floor_opening` | 切割楼板洞口并自动校验切割前后真实面积变化 |
| **场地、坡道与脚本兜底** | `revit_create_topography_and_pad` | 原生创建 `TopographySurface` 地形表面与 `BuildingPad` 地下基坑 |
| | `revit_create_sloped_ramp` | 原生防呆直线/弧形斜坡道生成器（自动校验三维高差） |
| | `revit_exec` | 高阶兜底：带 SHA-256 编译缓存的 C# 5 Revit API 执行器 |
| **质检、标注与出图** | `revit_audit_model` | **v5.2 升级（14 项体检）**：精准消误报（嵌套水槽/台下盆/室内板），抓楼梯穿板、飘窗反装、屋顶漏盖、常规模型冒充门窗/304.8x 单位错、偷懒半成品门控、悬空踏步、缺编号/标注、柱穿板、假坡道与内部立面相机 |
| | `revit_fix_elevations` | 自动校准南/北/东/西立面相机到场地外侧、关闭远剪裁并隐藏植物 |
| | `revit_auto_annotate_plan` | 一键添加四向多道轴网尺寸标注与防重复门窗标记（自动补载标记族） |
| | `revit_export_view` | 静默批量导出高清白底 PNG（平面/立面/剖面/3D），支持 `return_image=true` 直接内联回传图像 |
| | `revit_switch_view` | 切换 Revit 活动视图（精确区分 `FloorPlan` 与 `EngineeringPlan`） |
| | `revit_save` | 静默保存或另存为当前 `.rvt` 文档 |

> - 大学生开箱即用提示词模板见 [examples/prompts.md](examples/prompts.md)（含 60 秒首秀、看 PDF 建模、**CAD 双墙/矩形柱傻瓜自动翻模**、13 项体检修复、一键出图、土木多层框架教学楼毕设、**16G101 平法 10 秒配真三维钢筋** 7 套黄金模板）！
> - AI 工程建模避坑规范见 [docs/PLAYBOOK.md](docs/PLAYBOOK.md)（v5.1 已通过 MCP `instructions` 自动下发核心铁律）。

---

## 常见问题排查（FAQ）

> **最快排查方式**：先双击根目录 **`doctor.bat`**（或执行 `python src\revit_cli.py doctor`），工具会一次性检测 Revit 2018、Python、DLL 版本一致性、端口 `48884`、Token 鉴权、日志报错与 AI 客户端配置；若仍需提 Issue，可直接粘贴其输出（令牌已自动脱敏）。

1. **`Bridge unreachable at http://127.0.0.1:48884`**
   - 确认 Revit 2018 已经启动，且首次启动时在安全提示框点了 **“总是加载”**；
   - 查看 `%LOCALAPPDATA%\Revit2018Bridge\bridge.log` 确认监听日志；
   - 如果公司/学校电脑开了全局代理，本 MCP 已内置 `ProxyHandler({})` 绕过本地回环代理，无需关闭代理。
2. **`Unknown route` 或 `version_mismatch: true`**
   - 说明你更新了 Python 脚本，但 Revit 2018 里加载的还是旧版本 DLL。请先关闭 Revit 2018，重新双击 **`install.bat`** 编译最新 DLL，再重启 Revit 2018。
3. **编译 `install.ps1` 报错“无法写入 DLL”**
   - Revit 2018 运行时会锁定已加载的 DLL，请先完全关闭 Revit 2018 再重新运行 `.\install.ps1`。
4. **搜索不到中国族库（`library_exists: false`）**
   - 检查本机是否安装了 Revit 2018 Content 族库，或在 MCP 配置的 `"env"` 中手动设置 `"REVIT_LIBRARY_ROOT"` 指向你的 `.rfa` 根目录。
5. **Revit 2018 一启动就在许可阶段闪退（`0xc0000005` / `adlmint_libFNP.dll`）**
   - 这通常是 Windows 勾选了 **“Beta 版：使用 Unicode UTF-8 提供全球语言支持”** 且计算机名含中文，触发了 Revit 2018 老版授权模块缓冲区 Bug（与本插件无关）。按 `Win+R` 运行 `intl.cpl` → **管理** → **更改系统区域设置** → 取消勾选 UTF-8 Beta（或把电脑名改为纯英文）并重启电脑即可解决；`doctor.bat` 也会自动检测并预警此项。

---

## 开发者自测与打包

```powershell
# 运行零依赖 Python 自动化测试（校验 52 工具/50 C# 路由一致性、参数校验、上下文压缩、Prompts 与诊断模块）
python -m unittest discover -s tests -p "test_*.py" -v

# 打包带 SHA256SUMS.txt 校验和的 Release 压缩包（输出到 dist/）
powershell -ExecutionPolicy Bypass -File .\scripts\build_release.ps1
```

---

## 安全与版权声明

- **本地安全门锁（v3.0）**：桥接服务仅监听 `127.0.0.1:48884`，强制校验本机随机令牌 `X-Bridge-Token`（存放于 `%LOCALAPPDATA%\Revit2018Bridge\bridge.token`），并直接拦截所有携带浏览器 `Origin` 请求头的跨站访问（返回 `403`）。请勿将令牌分享给他人或把本地端口转发到公网。
- **版权合规**：本仓库仅包含原创 C# / Python / PowerShell 开源代码及文档，**不包含**任何 Autodesk 官方二进制文件（`RevitAPI.dll`、`.rfa` 族库、`.rte` 样板）或第三方考试真题原件；使用者需自行拥有合法授权的 Autodesk Revit 2018（学生可通过 Autodesk 教育版免费申请）。

---

## License

本项目基于 [MIT License](LICENSE) 开源，欢迎高校师生、BIM 社团及开发者提交 Issue 与 PR！  
如果这个项目帮到了你的课程设计或 BIM 等级考试，欢迎顺手点右上角 **⭐ Star** 支持一下，让更多用 Revit 2018 的同学看到它！
