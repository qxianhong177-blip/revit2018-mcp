# 大学生高频实战 Prompt 示例

把下面任意一段提示词复制到已接入 `revit2018-bridge` 的 AI 客户端（Antigravity / Cursor / Claude Desktop / Cline）中即可直接使用。建议先打开 Revit 2018 并建好或打开目标 `.rvt` 项目。

---

## 1. 先体检再干活：快速摸清当前模型现状

```text
请先调用 revit_health 和 revit_summary 查看当前打开的 Revit 2018 项目，
列出所有标高（mm）、轴网范围、楼层平面和各类构件数量，然后运行 revit_audit_model 帮我排查模型里有没有悬空家具、露天卫浴、柱穿楼板、平躺假坡道或立面相机错位等问题。
```

---

## 2. 按图纸新建标准建筑外墙 + 真实中国族库门窗（告别平板门窗）

```text
请按以下要求完善当前首层（F1）外墙和门窗：
1. 用 revit_create_asymmetric_wall_type 创建一个“地上外墙_200核心+100外保温”偏心复合墙（核心 200mm 居轴线中，外保温米黄色涂料 100mm 朝外）；
2. 用 revit_resolve_arch_family(load=true) 自动匹配并载入本机中国族库的真实建筑门窗族：
   - 车库门用 garage_shutter（4500x2400）
   - 露台推拉门用 sliding_glass_door（2100x3000）
   - 外窗用 combo_win_3x3（2400x3000）与 casement_mul（1500x1800）
3. 放完后导出 F1 平面图与南立面图核验。
```

---

## 3. 地下车库 90° 弧形下沉坡道 + 原生地形基坑开挖

```text
请为当前别墅模型制作地下室与室外场地：
1. 调用 revit_create_topography_and_pad 在 GL（-1200mm）创建草坪地形表面，并在 B1（-3000mm）按建筑基底轮廓切出原生 BuildingPad 基坑；
2. 调用 revit_create_sloped_ramp 创建宽 4.0m、坡度约 7.2% 的 90° 弧形下沉车库车道，从 GL（-1200mm）连续平滑降至 B1（-3000mm）直连西侧车库卷帘门；
3. 最后调用 revit_audit_model 确认坡道三维高差已真实生效，并导出 3D 视角检查。
```

---

## 4. 一键出图前的规范化处理（轴网标注 + 门窗标记 + 四向立面校准）

```text
我准备提交 BIM 课程大作业/等级考试图纸了，请帮我做以下收尾：
1. 对 F1、F2 平面图调用 revit_auto_annotate_plan，自动补齐四向多道轴网尺寸标注和门窗标记；
2. 调用 revit_fix_elevations(margin_mm=3000, hide_planting=true)，校准南/北/东/西立面相机到场地外侧并关闭远剪裁；
3. 调用 revit_audit_model 做最终体检，全部通过后用 revit_export_view 批量导出各层平面图、四向立面图和 3D 视图到桌面 `导出视图` 文件夹，最后 revit_save 保存项目。
```

---

## 5. 室内家具精细布置（自动零缝隙贴墙）

```text
请参考当前 F2 平面图的房间墙体边界（先用 revit_query_elements(level="F2") 确认精确墙面坐标）：
1. 用 revit_search_library 搜索中国族库中的双人床、衣柜、浴缸、坐便器和书桌；
2. 用 revit_place_furniture 将家具按真实三维包围盒（snap 参数）0.0mm 精准贴墙布置到主卧、主卫、书房内，避免穿墙或落到室外露台；
3. 布置后运行 revit_audit_model 确认无悬空家具与露天洁具，并导出 F2 平面图核对朝向。
```

---

## 6. 团队协作：无损对比组员交上来的多个 `.rvt` 模型

```text
请使用 revit_inspect_rvt_readonly 依次在后台只读检查以下三个组员的 .rvt 文件（不要切换我当前 Revit 窗口，也不要修改原文件）：
- D:\BIM作业\一层.rvt
- D:\BIM作业\二层与屋顶.rvt
- D:\BIM作业\地下室与场地.rvt
汇总对比三个文件的标高命名、轴网范围、墙体/门窗族类型和构件数量差异，帮我列出合模前需要先统一的标准。
```
