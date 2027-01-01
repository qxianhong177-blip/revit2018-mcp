# 大学生高频实战 Prompt 模板库（v5.2）

> **v5.2 懒人一句话入口（专为 DeepSeek `dsh` / 轻量模型降低门槛）**：  
> 现在不再需要每次手动粘贴几十行规则！MCP 已内置 `revit_get_workflow` 作业卡工具和标准 MCP Prompts，你只需发一句：  
> **`请先调用 revit_get_workflow(scene="bim_exam") 读取规范，然后按我发给你的图纸在 Revit 2018 里完成建模并终检出图！`**  
> （可选场景：`bim_exam` 建筑/BIM 考证、`cad_to_bim` CAD 翻模、`rc_frame` 土木多层框架与配筋、`custom_family` 自定义可载入族 3-5 分钟速建）。

如果需要精细控制每一步，也可以直接复制下面对应的详细模板：

---

## 模板 0：60 秒首秀测试（刚装完 1 分钟跑出第一个带门窗的混凝土框架单间）

> 适用场景：刚装完 MCP 第一次上手，验证 Revit 2018 连接、新建项目、结构柱/梁/板、墙体、门窗与出图全链路正常（适合任何模型，含 DeepSeek / 轻量模型）。

```text
请使用 revit2018-bridge 完成一次 60 秒快速测试：
1. 调用 revit_health() 确认连接正常；如果当前没有打开项目，调用 revit_new_document() 新建一个空项目；
2. 用 revit_create_levels_grids(cleanup_default_levels=true) 创建 1F(0mm) 与 RF(3600mm) 两道标高，以及 1/2 (X=0, 6000mm) 与 A/B (Y=0, 6000mm) 轴网；
3. 用 revit_create_columns(structural=true) 在 4 个轴网交点建 400×400 框架柱，用 revit_create_beams 在 RF 建 4 道 250×500 围梁，用 revit_create_floor(structural=true) 建 1F 与 RF 楼板；
4. 用 revit_create_walls 围合四面外墙，再通过 revit_resolve_arch_family(load=true) 载入一樘门和两扇窗并用 revit_place_openings 装在南墙和东墙上；
5. 最后调用 revit_clash_check() 确认 0 碰撞，并用 revit_export_view 导出 {三维} 视图给我验收！
```

---

## 模板 1：看 PDF / 建筑图纸从零建模（防翻车黄金版，适配 DeepSeek / 轻量模型）

> 适用场景：全国 BIM 技能等级考试真题（如别墅/教学楼 PDF）、建筑课程设计图纸。

```text
请使用 revit2018-bridge 在当前打开的 Revit 2018 项目中，严格按我发给你的建筑图纸绘制完整三维模型、平面图、立面图和剖面图：

【可选：如果题目给了自定义 .rfa 族，写在这里】
- 本机题目自定义族文件夹：C:\Users\你的用户名\Desktop\题目族文件夹（包含 C5飘窗.rfa、入户门廊.rfa 等，请先用 revit_inspect_rfa 检查并用 revit_load_family 载入）

请严格按以下工程流程执行：
1. 先调用 revit_health 和 revit_summary 确认当前空项目；新建标高轴网时调用 revit_create_levels_grids 并传 cleanup_default_levels=true 清理默认多余的 标高 1 / 标高 2；
2. 严禁使用 DirectShape 或常规模型代替树木、柱子、门窗、栏杆或踏步！
   - 柱子用 revit_create_columns；栏杆用 revit_create_railing；
   - 室外入口踏步用 revit_create_steps（实心落地）；场地树木用 revit_place_trees；
   - 门窗优先用题目族或 revit_resolve_arch_family(load=true)；如果是异形飘窗/三面飘窗/拱窗（如 C5），直接用 revit_create_custom_window_rfa(style="bay_3sided", type_mark="C5") 生成真 OST_Windows 族（严禁做成公制常规模型！），并用 revit_place_openings 放置且保持 auto_orient_exterior=true；
   - 双跑/转折楼梯直接用 revit_create_stair(mode="u_shaped" 或 "l_shaped") 生成原生 Stairs，再配 revit_create_railing(stair_id=...)；
   - 门廊/雨棚等外部可载入族，放完必须用 revit_align_element(snap={...}) 按三维实体包围盒 0mm 贴齐外墙皮与地面；
3. 上层楼板遇到楼梯间必须用 revit_create_floor(..., thickness_mm=150, openings_mm=[...]) 或 revit_cut_floor_opening 掏出楼梯洞口；
4. 收尾必须按顺序执行：
   - revit_fix_elevations()
   - revit_create_section(name="1-1剖面图", ...)
   - revit_auto_annotate_plan 对每一层主平面图加四向轴网尺寸与门窗编号
   - revit_audit_model() 跑完 14 项体检并修到 total_issues=0
   - revit_export_view(return_image=true) 导出 {三维}、各层平面、南立面、1-1剖面图核对无误后保存。
```

---

## 模板 2：链接 `.dwg` CAD 图纸傻瓜全自动精准翻模（v5.0 智能合并双墙线 + 识别矩形柱）

> 适用场景：老师发了 `.dwg` CAD 建筑/结构平面图，无需手算双墙中心线或柱坐标，直接一键识别翻模。

```text
我有一份 CAD 平面图：【C:\Users\你的用户名\Desktop\一层平面图.dwg】。
请用 revit2018-bridge (v5.0) 帮我把这份 CAD 全自动翻模成 Revit 2018 三维模型：

1. 直接调用 revit_read_linked_cad(dwg_path="【填你的dwg路径】", level="1F", summary_only=true, auto_recognize=true)，直接读取：
   - 自动识别出的轴网坐标 suggested_x_grids_mm / suggested_y_grids_mm；
   - C# 自动合并双墙线输出的墙中心线清单 detected_walls（含精确 p0/p1 与实测墙厚 thickness_mm）；
   - C# 自动识别闭合矩形柱框输出的柱清单 detected_columns（含精确 x_mm/y_mm/width_mm/depth_mm）；
2. 如果图纸图层名非常规，可再带 layer_filter 针对墙图层或柱图层复核一次；
3. 按识别清单依次调用 revit_create_levels_grids、revit_create_columns(structural=true)、revit_create_walls 和 revit_create_floor 完成一键翻模；
4. 建完后跑 revit_clash_check、revit_audit_model 和 revit_auto_annotate_plan 确认 0 报错，并导出 1F 平面图和 {三维} 截图给我验收。
```

---

## 模板 3：已有模型 13 项全自动体检修复 + 门窗标注

> 适用场景：自己手绘或之前 AI 画完的模型毛病太多（屋顶漏盖、楼梯封板、飘窗反了、立面切进屋里、没标尺寸门窗号）。

```text
请对当前 Revit 2018 打开的模型做一次全面工程体检并自动修复：
1. 先用 revit_checkpoint(label="before_fix") 做一份安全快照备份；
2. 调用 revit_audit_model() 检查全部 13 项问题（楼梯穿楼板未开洞、飘窗内凹反装、顶层屋顶漏盖、DirectShape/常规模型冒充树木柱子、悬空踏步、门窗缺编号、平面零标注、悬空家具、露天卫浴、柱穿楼板、假坡道、内部立面相机、窗高于墙）；
3. 逐项修复发现的所有问题：
   - 楼梯穿楼板用 revit_cut_floor_opening 掏洞；
   - 反装飘窗用 revit_align_element(flip_facing=true) 翻正；
   - 悬空踏步改用 revit_create_steps，灰色方块树改用 revit_place_trees；
   - 调 revit_fix_elevations() 和 revit_auto_annotate_plan() 补齐标注与编号；
4. 重新运行 revit_audit_model() 直到 passed=true，导出修复后的平面图与三维图。
```

---

## 模板 4：交作业最后 1 公里（房间面积 + 门窗表 + 剖面图 + 一键布图）

> 适用场景：三维模型已经建好了，需要快速补齐课程大作业/BIM 二级考试要求的房间面积、门窗统计表、剖面图和 A1/A2 排版图纸。

```text
当前 Revit 2018 模型主体已完成，请帮我补齐交作业所需的全套出图成果：
1. 房间与面积：调用 revit_create_rooms(level="1F", auto_detect=true, tag_rooms=true) 和 level="2F"，自动识别全部围合房间并打上带面积的房间标记，把房间面积清单列给我；
2. 剖面图：调用 revit_create_section 沿楼梯间和客厅位置切出一张【1-1剖面图】（比例 1:100）；
3. 工程量明细表：调用 revit_create_schedule(delete_if_empty=true) 分别生成【门明细表】（category="doors"）、【窗明细表】（category="windows"）和【房间面积明细表】（category="rooms"）；
4. 一键布图：调用 revit_create_sheet(sheet_number="A-101", sheet_name="建筑平立剖面及门窗表", paper_size="A1", views=["1F", "2F", "南", "1-1剖面图"], schedules=["门明细表", "窗明细表"], replace_existing=true, steal_viewports=true, titleblock_params={"项目名称": "【填项目名】", "设计": "【填姓名】"}) 自动套国标 A1 图框、填图签并排版；
5. 最后导出新建图纸 A-101 的高清 PNG 给我核对排版效果并保存。
```

---

## 模板 5：土木工程毕业设计 / 混凝土课设（多层框架教学楼 + 碰撞雷达 + 工程量 Excel 直出，v4.5 专属）

> 适用场景：土木工程本科毕业设计、混凝土结构课程设计（5～8 层钢筋混凝土框架教学楼/办公楼/宿舍楼），完美契合 DeepSeek (`dsh`) 算跨度强、批量 JSON 快的优势！

```text
请使用 revit2018-bridge (v4.5) 在当前 Revit 2018 空项目中，建立一栋【5 层钢筋混凝土框架结构教学楼】（轴网跨度与层高按我给的参数，或默认按横向 3×7200mm + 走廊 2400mm、纵向 6×6000mm、首层 3900mm、标准层 3600mm）：

请严格按 v4.5 土木框架标准工作流执行，避免逐层手写重复坐标：
1. 标高与柱网：一次调用 revit_create_levels_grids(cleanup_default_levels=true) 建好基础顶标高、1F～5F 及屋面标高与 X/Y 轴网；
2. 首层与独立基础：
   - 调用 revit_create_columns(structural=true) 在轴网交点批量布置框架柱（如 KZ1 500×500）；
   - 调用 revit_create_foundations(auto_under_columns=true, kind="rect", length_mm=2000, width_mm=2000, thickness_mm=600) 一键在所有底层柱脚生成独立基础；
3. 标准层（2F）精细建模：
   - 建好 2F 的框架柱（revit_create_columns）、框架主梁 KL 与次梁 L（revit_create_beams）、带楼梯洞口的现浇楼板（revit_create_floor, structural=true, openings_mm=[...]）、砌体填充墙（revit_create_walls）、门窗（revit_place_openings）及直跑双跑楼梯（revit_create_stair）；
   - 先对 2F 跑一次 revit_clash_check()，确保 0 处“梁压门窗”、“悬空梁端”或“柱挡门窗”后再往上复制！
4. 标准层一键复制：调用 revit_copy_level_elements(source_level="2F", target_levels=["3F", "4F", "5F"])，3 秒整栋拔起，再补齐屋面女儿墙与屋面板；
5. 空间雷达体检与工程量导出：
   - 调用 revit_spatial_summary() 核对各层柱、梁、板、墙数量完整无缺漏；
   - 依次调用 revit_clash_check() 和 revit_audit_model()，把所有碰撞与质检问题修到 0；
   - 调用 revit_export_bom_csv() 一键导出分楼层《BIM 工程量汇总表.csv》（含现浇混凝土 m³、模板面积 m²、估算钢筋重 t、砌体方量），把汇总表数据和文件保存路径发给我，并导出 {三维}、标准层平面和剖面图验收！
```

---

## 模板 6：16G101 / 22G101 平法标注 → 10 秒全自动配真三维钢筋 + 精确钢筋算量（v5.0 王炸玩法）

> 适用场景：全国 BIM 二级结构考试、混凝土结构课程设计、土木工程毕设框架梁柱基础配筋与钢重统计。

```text
请使用 revit2018-bridge (v5.0) 为当前 Revit 2018 框架结构模型按以下 16G101 平法标注自动配满真三维钢筋，并开启 {三维} 实体透视：

1. 先调用 revit_spatial_summary() 确认当前楼层与结构柱、框架梁、独立基础数量；
2. 批量配筋（直接调用 revit_create_rebar，保持 show_solid_in_3d=true）：
   - 全部 1F 框架柱：target_category="columns", level="1F", pingfa="KZ1 500x500 12C20 C10@100/200"；
   - 全部 2F 框架主梁：target_category="beams", level="2F", pingfa="KL1 250x600 C8@100/200(2) 2C20; 4C22 G4C12"；
   - 全部底层独立基础：target_category="foundations", pingfa="DJJ01 B:C12@150/C12@150"；
   - 2F 现浇楼板（双层双向）：target_category="floors", level="2F", x_dia_mm=8, x_spacing_mm=150, y_dia_mm=8, y_spacing_mm=150, top_mesh=true, top_mesh_spacing_mm=200；
3. 调用 revit_export_bom_csv() 导出最新《BIM 工程量汇总表.csv》，把附表里的“按直径汇总实配三维钢筋精确总重量（kg / t）”汇报给我，并导出 {三维} 高清图验收配筋效果！
```
