# 大学生高频实战 Prompt 模板库（v4.0）

把下面对应场景的提示词直接复制到已接入 `revit2018-bridge` 的 AI 客户端（**DeepSeek Harness `dsh` / Cursor / Claude Desktop / Cline / Antigravity**）中，把 `【...】` 替换成你自己的文件名或路径即可直接跑！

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
   - 门窗优先用题目族或 revit_resolve_arch_family(load=true)，并用 revit_place_openings 放置，必须传入 type_mark（如 M1/C1/C5）且保持 auto_orient_exterior=true 防止飘窗反装；
   - 门廊/雨棚等外部可载入族，放完必须用 revit_align_element(snap={...}) 按三维实体包围盒 0mm 贴齐外墙皮与地面；
3. 上层楼板遇到楼梯间必须用 revit_create_floor(..., openings_mm=[...]) 或 revit_cut_floor_opening 掏出楼梯洞口；
4. 收尾必须按顺序执行：
   - revit_fix_elevations()
   - revit_create_section(name="1-1剖面图", ...)
   - revit_auto_annotate_plan 对每一层主平面图加四向轴网尺寸与门窗编号
   - revit_audit_model() 跑完 13 项体检并修到 total_issues=0
   - revit_export_view 导出 {三维}、各层平面、南立面、1-1剖面图核对无误后保存。
```

---

## 模板 2：链接 `.dwg` CAD 图纸全自动精准翻模（v4.0 王炸玩法）

> 适用场景：老师发了 `.dwg` CAD 建筑平面图，不想手动描图、也不想让 AI 盲猜像素坐标。

```text
我有一份 CAD 建筑平面图：【C:\Users\你的用户名\Desktop\一层平面图.dwg】。
请用 revit2018-bridge 帮我把这份 CAD 自动翻模成 Revit 2018 三维建筑模型：

1. 先调用 revit_read_linked_cad(dwg_path="【填你的dwg路径】", level="1F", summary_only=true)，列出所有 CAD 图层名、图纸边界和自动识别出的轴网坐标 suggested_x_grids_mm / suggested_y_grids_mm；
2. 根据识别出的轴网图层（如 AXIS/DOTE）和墙体/柱图层（如 WALL/COLUMN），再分别带 layer_filter 调用 revit_read_linked_cad 读取精确到 0.1mm 的线段坐标；
3. 先建标高与轴网（revit_create_levels_grids），再按精确坐标批量生成外墙/内墙（revit_create_walls）、建筑柱（revit_create_columns）、楼板（revit_create_floor）和门窗（revit_place_openings）；
4. 建完后跑 revit_auto_annotate_plan、revit_fix_elevations 和 revit_audit_model 确认 0 报错，并导出 1F 平面图和 {三维} 截图给我验收。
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
3. 工程量明细表：调用 revit_create_schedule 分别生成【门明细表】（category="doors"）、【窗明细表】（category="windows"）和【房间面积明细表】（category="rooms"）；
4. 一键布图：调用 revit_create_sheet(sheet_number="A-101", sheet_name="建筑平立剖面及门窗表", paper_size="A1", views=["1F", "2F", "南", "1-1剖面图"], schedules=["门明细表", "窗明细表"]) 自动套国标 A1 图框排版；
5. 最后导出新建图纸 A-101 的高清 PNG 给我核对排版效果并保存。
```
