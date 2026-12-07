# 功能引导制作器

开发工具里的可视化教程制作器：开发者和插件作者在主界面上逐个点选或框选功能区域，填写作用与引导文案，按步骤编排、预览，并保存为可复用的 JSON 配置。目标是让功能引导不再依赖“口述 → AI 生成 DOM/控件路径”的链路。

入口：工具页 →「开发工具」→「功能引导制作器」。制作器是归属主窗口的独立工具窗口，在任务栏有单独按钮（`ShowInTaskbar=True`），可从任务栏切回；拾取或预览期间自动隐藏，结束后回原位置。

## 使用流程

1. **添加步骤**：左侧列表新增一步，右侧填写标题与作用文案。
2. **拾取目标**：点「拾取目标」后制作器自动隐藏，进入主窗口拾取模式。
   - 单击：选中指针下的控件（可交互容器优先，其次首个具名元素）。
   - 拖动：框选任意矩形区域，适合没有名称的视觉区域。
   - 滚轮可滚动页面；Esc 或右键取消。
   - 顶部提示条会随悬停目标自动避让（默认贴底部状态栏上方，被占用时移到导航栏下方），不再压住导航项与高亮框。
3. **调整展示**：高亮外扩、说明卡片方位（自动/上/下/左/右）、是否“点击目标继续”。
4. **编排顺序**：上移/下移/复制/删除，序号即为播放顺序。
5. **预览**：按当前选中步骤开始，在真实界面上逐步骤高亮；←/→ 切换，Esc 退出。
6. **保存 / 导出**：保存写入本地目录；导出得到单文件 JSON，可直接交付或在其它机器导入。

## 配置结构

`HD2Mimnt.Core.Tutorials.TutorialDefinition`（camelCase、枚举按名字、中文不转义）：

```json
{
  "schemaVersion": 1,
  "id": "library-tour",
  "title": "模组库入门",
  "description": "导入、启用与部署",
  "createdUtc": "2026-12-07T13:00:00+00:00",
  "updatedUtc": "2026-12-07T13:05:00+00:00",
  "steps": [
    {
      "id": "6f1c...",
      "title": "导入模组",
      "body": "点击工具栏的导入按钮。",
      "target": {
        "kind": "anchor",
        "anchorKey": "name:ImportButton",
        "candidates": ["name:ImportButton", "anchor:library.import"],
        "displayName": "ImportButton",
        "controlType": "Button"
      },
      "cardPlacement": "auto",
      "targetPadding": 6,
      "advanceOnTargetClick": false,
      "pageIndex": 1
    }
  ]
}
```

- `target.kind`：`anchor` 跟随真实控件，`region` 使用相对内容区的归一化矩形（窗口缩放后仍贴合）。
- `candidates`：控件改名后的兜底链，按顺序尝试首个可见匹配。
- `pageIndex`：录制时所在页面（导航 Tag）。预览到该步骤会先切页；固定页 0–7，插件页从 8 起顺延。
- `cardPlacement`：`auto` 按可用空间选择，指定方位放不下时自动回退到可用方位。

## 锚点键

制作器优先使用 `anchor:`（显式登记），其次 `automation:`（自动化 ID），最后 `name:`（控件 `x:Name`）。
名称随布局重构容易变化，长期维护的功能区建议显式登记：

```xml
<Button x:Name="ImportButton" controls:TutorialAnchor.Key="library.import" .../>
```

解析顺序与制作时一致：显式锚点 → 可交互容器（TextBox/ComboBox/ListBoxItem/TreeViewItem/Expander/Button 系）→ 首个具名元素。

## 存储与复用

- 本地目录：`<应用数据目录>/Tutorials/<配置标识>.json`（应用数据目录可由「设置 → 存储位置」迁移）。
- 写入先落 `.tmp` 再替换，保存中断不会留下半份配置；列表会跳过无法解析的单个文件，不影响其它配置。
- `TutorialDefinitionService` 是保存/读取/导入导出的统一门面：`SaveAsync` 先规范化与校验，失败不落盘；`Import` 只解析不写入，便于覆盖前确认。
- 单份损坏或版本更高（`schemaVersion` 大于当前支持）时，读取会给出明确原因而不是静默降级。

## 后续替换正式文案

配置把“定位”和“文案”分开：目标、顺序、方位不变，只改 `title` / `body` 即可。界面上的固定文字走 `TutorialMaker.*` 资源键（`Strings.resx` / `Strings.zh-CN.resx` / `Strings.zh-TW.resx`），正式文案到位后按既有本地化流程替换三语文案，不需要改动代码。

## 验证

- `tests/HD2Mimnt.Tests/Tutorials/`：序列化契约、规范化、校验、文件存储与导入导出。
- `tests/HD2Mimnt.UITests/TutorialMakerUiTests.cs`：步骤编排、保存回读、锚点解析优先级、预览层高亮几何与卡片文案、目标缺失提示、窗口 XAML 加载。
