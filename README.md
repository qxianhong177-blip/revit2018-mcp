# Revit 2018 Bridge MCP (`revit2018-bridge`)

> **专为国内高校建筑 / 土木 / BIM 专业大学生打造的开源 Revit 2018 MCP 服务**  
> Zero-dependency C# Add-in + Python stdio MCP Server (`v2.2.0`, **21 Tools**) for **Autodesk Revit 2018** (.NET Framework 4.6)

[![Revit](https://img.shields.io/badge/Autodesk%20Revit-2018%20(x64)-0696D7?style=flat-square)](#)
[![MCP](https://img.shields.io/badge/Protocol-MCP%20stdio-10B981?style=flat-square)](#)
[![Dependencies](https://img.shields.io/badge/Dependencies-Zero%20(Stdlib%20%2B%20csc.exe)-F59E0B?style=flat-square)](#)
[![License](https://img.shields.io/badge/License-MIT-blue?style=flat-square)](LICENSE)

目前社区里绝大多数 Revit MCP 项目仅支持 Revit 2023–2026（.NET 8）且需要 Visual Studio / NuGet 编译；而国内高校机房、BIM 课程设计及“全国 BIM 技能等级考试”仍有大量同学在使用 **Revit 2018**。

**Revit 2018 Bridge MCP** 让 **Antigravity / Cursor / Claude Desktop / Cline** 等 AI Agent 通过原生 Revit 2018 API 直接驱动你电脑上打开的 Revit 2018——**无需 Visual Studio、无需管理员权限、无需 pip 安装任何第三方包**，一条 PowerShell 命令即可开箱使用。

---

## 实测效果展示（第二十四期 BIM 二级建筑真题全楼实测）

以下四张视图均由本 MCP 驱动 Revit 2018 全自动建模（含自定义弧顶落地窗 `C7` 族、三类参数化装饰柱族、90° 弧形 7.2% 下沉车库坡道、弧形道路与立体绿化、自动立面校准与模型质检）并静默导出：

| 3D 东南全景（建筑主体 + 弧顶窗 + 弧形道路绿化） | 3D 西南车库视角（90° 弧形下沉坡道直连 B1） |
| :---: | :---: |
| ![Villa 3D SE](docs/showcase/01_villa_3d_se.png) | ![Garage Ramp 3D](docs/showcase/02_garage_ramp_3d.png) |
| **总平面图（弧形机动车道 / 人行道 / 90° 弯坡道）** | **南立面图（六级标高 / 装饰柱分级 / `C7` 弧顶落地窗）** |
| ![Site Plan](docs/showcase/03_site_plan.png) | ![South Elevation](docs/showcase/04_south_elevation.png) |

---

## 核心特性

- **真正零依赖**：
  - Revit 端插件 `Revit2018Bridge.cs` 使用 Windows 自带 `.NET Framework 4.x csc.exe` 直接编译，**不需要安装 Visual Studio 或 NuGet**；
  - MCP 端 `revit2018_mcp.py` 仅使用 Python 3 标准库，**不需要 `pip install`**；
  - 本地回环纯 TCP 通信（`127.0.0.1:48884`），**不需要管理员权限或 `netsh urlacl`**，机房普通账号也能跑。
- **杜绝模态弹窗卡死**：内置 `IFailuresPreprocessor` 自动吞并警告、安全回滚致命错误；载入带 `.txt` 类型目录的族（如 `办公桌 1.rfa`）时自动调用 `LoadFamilySymbol`，不再弹出卡死对话框。
- **深度适配中国本土建筑建模与 BIM 考试**：
  - 内置 10 类高频中国族库语义解析（卷帘门、带贴面平开窗/上悬窗、三层三列组合窗、带亮窗嵌板玻璃门/推拉门等）；
  - 支持核心居轴 + 外保温偏心复合墙、原生 `TopographySurface` + `BuildingPad` 基坑开挖、防呆斜坡道生成器、平面多道轴网标注与门窗自动标记；
  - 内置 `revit_audit_model` 一键体检器，自动揪出悬空家具、露天浴缸/床、柱穿阳台、平躺假坡道、内部立面相机等常见失误。

---

## 3 步极速安装

### 环境要求
- Windows 10 / 11 (64-bit)
- Autodesk Revit 2018 (x64)
- Python 3.8+（建议官方安装包，避开 Windows Store 空壳）

### 第 1 步：下载仓库
```powershell
git clone https://github.com/qxianhong177-blip/revit2018-mcp.git
cd revit2018-mcp
```
（或直接点击 GitHub 右上角 `Code -> Download ZIP` 解压到本地目录。）

### 第 2 步：一键安装（双击即可）
请先**关闭正在运行的 Revit 2018**（防止 DLL 文件被占用），然后：

- **最简单（推荐小白）**：直接鼠标双击根目录下的 **`install.bat`**，等待 3 秒自动编译注册完成，窗口会停住显示可直接复制的 MCP 配置 JSON。
- **命令行方式**（如需手动指定非常规 Revit 安装目录或先演练）：
  ```powershell
  # 默认自动探测安装
  powershell -ExecutionPolicy Bypass -File .\install.ps1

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
        "REVIT_BRIDGE_URL": "http://127.0.0.1:48884"
      }
    }
  }
}
```

**DeepSeek Harness (`dsh`) 接入（`cordis.yml`）**：
```yaml
- id: mcp-revit2018
  name: '@deepseek-ai/dsh-mcp-client'
  config:
    serverName: revit2018
    transport: stdio
    command: 'C:\Path\To\python.exe'
    args: ['C:\Path\To\revit2018-mcp\src\revit2018_mcp.py']
    env:
      REVIT_BRIDGE_URL: 'http://127.0.0.1:48884'
```

> **多语言 / 自定义族库路径**：默认自动按 `China → Chinese → US Metric → Generic → Libraries` 探测 `C:\ProgramData\Autodesk\RVT 2018\Libraries`。如果你的族库在其它盘符，在 `env` 中补充 `"REVIT_LIBRARY_ROOT": "D:\\RVT2018\\Libraries\\China"` 即可。

### 一键卸载
关闭 Revit 2018 后，直接双击 **`uninstall.bat`**（或在 PowerShell 中运行 `powershell -ExecutionPolicy Bypass -File .\uninstall.ps1`）。

---

## 全部 21 个 MCP 工具一览

| 分类 | 工具名 | 核心能力 |
|---|---|---|
| **连通与总览** | `revit_health` | 检查桥接连通性、Revit 版本、当前打开文档、活动视图与生效族库路径 |
| | `revit_summary` | 只读 X-Ray 透视当前文档的标高(mm)、轴网(mm)、可打印视图与构件统计 |
| | `revit_query_elements` | 按楼层/类别查询构件 ID、三维包围盒(mm)、墙端点、板面积与门窗朝向 |
| | `revit_open_document` | 静默打开并激活本地 `.rvt` 项目文件 |
| | `revit_inspect_rvt_readonly` | **防崩后台只读巡检**：不切 UI 标签页、自动关闭，安全对比多个 `.rvt` |
| **族库与精细构件** | `revit_search_library` | 离线检索本地 Revit 2018 三维 `.rfa` 族库并标记是否存在 `.txt` 类型目录 |
| | `revit_resolve_arch_family` | **语义映射真实建筑门窗族**（卷帘门/组合窗/平开窗/上悬窗/推拉门等）并一键载入改尺寸 |
| | `revit_inspect_rfa` | 只读拆解 `.rfa` 族的放置类型、内部实体包围盒与可写参数 |
| | `revit_load_family` | 安全载入 `.rfa` 族（自动绕过 `.txt` 类型目录弹窗与警告中断） |
| | `revit_place_furniture` | 一键改参数、旋转朝向并按三维包围盒 **0.0 mm 精准贴墙**布置家具/洁具 |
| **建筑、场地与坡道** | `revit_create_asymmetric_wall_type` | 创建**核心居轴 + 外保温装饰层**偏心复合墙（精准还原规范外廓尺寸） |
| | `revit_cut_floor_opening` | 切割楼板洞口并自动校验切割前后真实面积变化 |
| | `revit_create_topography_and_pad` | 一键创建原生 `TopographySurface` 地形表面与 `BuildingPad` 地下基坑 |
| | `revit_create_sloped_ramp` | 防呆多段直线/弧形斜坡道生成器（内置再生顺序保护与三维高差校验） |
| | `revit_exec` | 在 Revit 主线程动态编译执行 C# 5 API 脚本（内置完整几何/对齐辅助函数） |
| **质检、标注与出图** | `revit_audit_model` | **一键建筑质检**：检测悬空家具、露天卫浴/床、柱穿楼板、平躺假坡道、内部立面相机、超墙高门窗 |
| | `revit_fix_elevations` | 自动校准南/北/东/西立面相机到场地外侧、关闭远剪裁并在立面隐藏植物 |
| | `revit_auto_annotate_plan` | 一键为楼层平面添加四向多道轴网尺寸标注与门窗分类标记 |
| | `revit_export_view` | 静默批量导出高清白底 PNG（支持平面/立面/剖面/3D 视图） |
| | `revit_switch_view` | 切换 Revit 当前活动视图（精确区分 `FloorPlan` 与 `EngineeringPlan`） |
| | `revit_save` | 静默保存或另存为当前 `.rvt` 文档 |

> AI 工程建模避坑规范见 [docs/PLAYBOOK.md](docs/PLAYBOOK.md)（建议在首次对话中让 AI 先阅读该手册）。

---

## 常见问题排查（FAQ）

1. **`Bridge unreachable at http://127.0.0.1:48884`**
   - 确认 Revit 2018 已经启动，且首次启动时在安全提示框点了 **“总是加载”**；
   - 查看 `%LOCALAPPDATA%\Revit2018Bridge\bridge.log` 确认监听日志；
   - 如果公司/学校电脑开了全局代理，本 MCP 已内置 `ProxyHandler({})` 绕过本地回环代理，无需关闭代理。
2. **编译 `install.ps1` 报错“无法写入 DLL”**
   - Revit 2018 运行时会锁定已加载的 DLL，请先完全关闭 Revit 2018 再重新运行 `.\install.ps1`。
3. **搜索不到中国族库（`library_exists: false`）**
   - 检查本机是否安装了 Revit 2018 Content 族库，或在 MCP 配置的 `"env"` 中手动设置 `"REVIT_LIBRARY_ROOT"` 指向你的 `.rfa` 根目录。

---

## 安全与版权声明

- **仅限本地使用**：桥接服务默认仅绑定在 `127.0.0.1:48884`（不监听公网/局域网）。由于 `revit_exec` 会在本机 Revit 进程内编译执行 C# 代码，**切勿将其端口转发到公网或接入不可信的远程服务**。
- **版权合规**：本仓库仅包含原创 C# / Python / PowerShell 开源代码及文档，**不包含**任何 Autodesk 官方二进制文件（`RevitAPI.dll`、`.rfa` 族库、`.rte` 样板）或第三方考试真题原件；使用者需自行拥有合法授权的 Autodesk Revit 2018（学生可通过 Autodesk 教育版免费申请）。

---

## License

本项目基于 [MIT License](LICENSE) 开源，欢迎高校师生、BIM 社团及开发者提交 Issue 与 PR！
