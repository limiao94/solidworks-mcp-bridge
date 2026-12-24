# mcp-sw-bridge

SolidWorks MCP 桥 — 让 AI agent（Claude Code）通过 MCP 协议控制 SolidWorks。

**当前状态：Phase 2 已完成，Phase 3 部分推进** — 运行宏/模型查询/重建诊断/截图/本地 API 文档查询/VBA watchdog 均已可用；完整调试闭环已多次实跑（面向外部的演示待整理）。

## 技术栈

- .NET 9 + 官方 [ModelContextProtocol](https://csharp.sdk.modelcontextprotocol.io/) NuGet 包（2.1.0）
- stdio 传输（Claude Code 以子进程方式启动）
- COM 早期绑定连接运行中的 SolidWorks（Interop 程序集，见下文「环境要求与依赖」）

## 环境要求与依赖

- Windows（SolidWorks 仅支持 Windows）
- .NET 9 SDK
- 本机安装并正在运行的 SOLIDWORKS（实测 2024，API 兼容到 2018）
- 构建需要本机 SOLIDWORKS Interop 程序集；`lookup_api` 可选依赖本地 `_api-docs/`

### SOLIDWORKS Interop 程序集（构建必需，不随仓库分发）

本项目采用**早期绑定**引用 SolidWorks Interop 程序集，下面两个 DLL **不包含在本仓库中**，需要从你的 SolidWorks 安装目录复制：

| 文件 | 来源 |
|---|---|
| `SolidWorks.Interop.sldworks.dll` | `<SolidWorks 安装目录>\api\redist\`（例如 `D:\SW2024\SOLIDWORKS\api\redist\`） |
| `SolidWorks.Interop.swconst.dll` | 同上 |

放到仓库根目录的 `lib\` 目录下：

```text
solidworks-mcp-bridge\
├─ lib\
│  ├─ SolidWorks.Interop.sldworks.dll
│  └─ SolidWorks.Interop.swconst.dll
├─ McpSwBridge.csproj
└─ ...
```

`lib/` 已加入 `.gitignore`——**不要把达索的 DLL 提交到公开仓库**（存在再分发授权风险）。

也可以不复制文件，构建时用 MSBuild 属性直接指定 DLL 所在目录（指向 `api\redist` 即可）：

```powershell
dotnet build -p:SolidWorksInteropDir="D:\SW2024\SOLIDWORKS\api\redist"
```

> 注意：`EmbedInteropTypes` 必须保持 `False`，设为 `True` 会导致运行时 SW API 调用出现类型转换错误。

### 本地 API 文档 `_api-docs/`（可选，`lookup_api` 使用）

`lookup_api` 查询 `_api-docs/sldworksapi/` 下的离线 HTML 文档（由 SolidWorks 2024 安装目录的官方 API CHM 反编译得到）。由于体积大且属于本机资料，**不随仓库分发**，已在 `.gitignore` 中排除。

没有配置文档时，除 `lookup_api` 外的工具都能正常工作；`lookup_api` 会返回清晰提示，告诉你目录缺失以及如何配置。

配置方式（任选其一）：

1. 把文档放到仓库根目录的 `_api-docs\sldworksapi\`（程序会从 `bin\Debug\net9.0\` 逐级向上自动查找）；
2. 设置环境变量 `SW_API_DOCS`，指向 `_api-docs` 目录，或直接指向其中的 `sldworksapi` 目录：
   ```powershell
   setx SW_API_DOCS "D:\SolidWorksApiDocs\_api-docs"
   ```
   设置后需要重新打开终端 / 重启 MCP 客户端才会生效。

如需自行生成文档：从本机 SolidWorks 安装目录的 API 帮助 CHM 解包/反编译出 HTML，按原始命名（`SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.<接口>~<成员>.html`）放到 `_api-docs\sldworksapi\` 即可。

## 当前工具

| 工具 | 说明 |
|---|---|
| `echo` | 原样返回消息，验证通路 |
| `get_solid_works_status` | 检测 SolidWorks 是否运行，返回版本号 |
| `run_macro` | 运行宏（.swp/.swb/.dll），返回执行结果+错误码解读，可选读取宏日志文件 |
| `get_macro_methods` | 列出 .swp 宏的无参入口过程（`模块名.过程名`） |
| `query_model` | 查询当前文档：类型/路径/活动配置/完整特征树（含错误状态） |
| `rebuild_and_check` | 强制重建 + What's Wrong 错误/警告特征诊断 |
| `screenshot` | **离屏渲染模型视图**（SaveAs 导出 PNG，SW 内部渲染）——与窗口状态无关，SW 被遮挡/最小化也能截到完整模型，**后台调试推荐** |
| `screenshot_window` | 截取 SW 窗口画面（含特征树/菜单/对话框 UI，PrintWindow 捕获）——SW 被遮挡可用，但**最小化时失效** |
| `lookup_api` | 查本地官方 API 文档（_api-docs）：方法签名/参数/返回值/Remarks，支持精确查+列接口成员+关键词搜索（文档目录可选，见「环境要求与依赖」） |
| `list_windows` | 列出 SW 可见顶层窗口（含模态对话框标记），判断宏是否被对话框阻塞 |
| `dismiss_dialogs` | 立即扫描 SW 进程，自动关闭 VBA 错误对话框并返回错误信息（手动触发） |
| `get_vba_errors` | 读取后台 watchdog 自动关闭 VBA 错误框时捕获的错误历史日志 |

## VBA 对话框 watchdog（后台自动运行）

MCP server 启动时自动开启后台 watchdog（每秒扫描 SW 进程）：

- 发现 **VBA 运行时错误对话框**（类名 `#32770`、标题 `Microsoft Visual Basic`）→ 自动点击"结束"按钮关闭
- 关闭时把**错误信息记录到 `%TEMP%\sw_vba_watchdog.log`**
- **只处理 VBA 运行时错误框，不碰宏里主动 `MsgBox` 弹的业务对话框**（那是留给 agent/用户判断的）

**作用**：宏运行时抛未处理错误（如 438/13/6）会弹模态对话框阻塞自动化——没有 watchdog 时 `run_macro` 永久挂起，有了它宏即使出错也能继续/返回。**这是可靠自动化调试的基础设施**。

## 构建

```powershell
cd solidworks-mcp-bridge
# 先把两个 Interop DLL 放到 lib\（见上文「环境要求与依赖」）
dotnet build

# 或者不复制 DLL，直接指定 SolidWorks 的 api\redist 目录：
# dotnet build -p:SolidWorksInteropDir="D:\SW2024\SOLIDWORKS\api\redist"
```

## 注册到 Claude Code

在仓库根目录执行（`$PWD` 会自动展开为当前仓库路径；也可以换成绝对路径）：

```powershell
claude mcp add --scope user mcp-sw-bridge -- dotnet "$PWD\bin\Debug\net9.0\McpSwBridge.dll"
claude mcp list   # 验证连接
```

注意：注册的是**编译产物**路径，改代码后需先 `dotnet build` 再重启 Claude Code 会话。

## 协议层自测（不依赖 Claude Code）

```powershell
# 向 stdin 喂 JSON-RPC 消息，观察 stdout 响应
dotnet "bin\Debug\net9.0\McpSwBridge.dll"
```

## 已知踩坑

- **stdout 被 MCP 协议独占**：所有日志走 stderr（`LogToStandardErrorThreshold`），严禁 `Console.WriteLine`
- **`Marshal.GetActiveObject` 是 .NET Framework 专属**，.NET 9 不存在 → 用 P/Invoke oleaut32 的 `GetActiveObject`（见 `ComHelper`），行为与 VBA `GetObject(, "ProgId")` 一致
- **`Microsoft.VisualBasic.Interaction.GetObject` 在 .NET Core 下未找到对象时返回 null 而非抛异常**，会炸 dynamic 绑定 → 不用它
- **SW 2024 跨进程后期绑定 GetTypeInfo 失败（0x8002802B）**（实测确认）：外部进程拿到 ROT 里的 SW 对象后，`IDispatch.GetTypeInfo()` 返回 `TYPE_E_ELEMENTNOTFOUND`（注册表/TypeLib/ROT 全部正常，SW 进程内 VBA 后期绑定正常，仅外部进程跨 ROT 时失败）。.NET 的 `dynamic`/`InvokeMember` 后期绑定依赖 GetTypeInfo 做参数转换，直接全部断掉。**解决：早期绑定**——引用 `SolidWorks.Interop.sldworks.dll`，把 ROT 对象 cast 成 `ISldWorks` 后 vtable 调用，实测 `RevisionNumber()` 返回 `32.5.0`。诊断链路：CLSIDFromProgID ✅ → GetActiveObject ✅ → QI(IDispatch) ✅ → GetTypeInfoCount ✅ → **GetTypeInfo ❌ 0x8002802B** → GetIDsOfNames ✅
- **`CLSIDFromProgID` 必须 Unicode 封送**：P/Invoke 声明要 `EntryPoint="CLSIDFromProgID", CharSet=CharSet.Unicode`。默认 ANSI 封送返回 `0x800401F3`（CO_E_CLASSSTRING），容易误判为"SW 没装/没注册"
- **错误处理别把所有 COMException 都当成"SW 未运行"**：早期版本 `catch (COMException)` 把上面两个失败都吞成了"未检测到运行中的 SolidWorks"，掩盖真实根因。应该分类处理或记录 HRESULT
- **`ISketchManager.CreateCornerRectangle` 返回线段数组而非 Sketch 对象**（VBA 实测）：`Set sk = swSketchMgr.CreateCornerRectangle(...)` 直接报 424"要求对象"（把数组赋给对象变量）。接收返回值要用 `Dim vSegs As Variant: vSegs = ...` 或干脆不接收。排查"画不了矩形但已进入草图"时先查这条
- **`InsertSketch` 返回值不可靠，不要用它判断是否进入草图**（VBA 实测）：`InsertSketch(True)`/`InsertSketch(False)` 都可能返回 False，但 `ActiveSketch` 属性非 Nothing 说明草图已激活。判断进入草图成功与否用 `ActiveSketch` 而非返回值
- **MCP 工具返回图片（SDK 2.x）**：工具方法返回类型是 `ModelContextProtocol.Protocol.CallToolResult`（不是 v1 的 CallToolResponse），图片块是 `ImageContentBlock`，其 `Data` 属性 = **base64 字符串的 UTF-8 字节**（`ReadOnlyMemory<byte>`），`MimeType` 设为 "image/png"。序列化输出协议格式为 `{"type":"image","data":"<base64>","mimeType":...}`
- **截 SolidWorks 图必须离屏渲染，不能用屏幕截图**（SW 2024 实测）：`Graphics.CopyFromScreen` 截物理屏幕——SW 被遮挡截到别的东西，最小化截到错误内容；`PrintWindow` 能拿被遮挡窗口，但 **SW 最小化时 GPU 不渲染 3D 内容，任何窗口截图都拿不到模型**。**正解：`IModelDocExtension.SaveAs(path.png, 0, swSaveAsOptions_Silent, null, ref errors, ref warnings)`**——SW 内部离屏渲染成 PNG，与窗口状态完全无关（实测 SW 最小化时成功输出 2897x1827 完整模型图）。注意 SaveAs 的 errors/warnings 参数是 `ref` 不是 `out`
- **`GetViewDIB`/`GetViewDIBx64` 在外部进程不可用**：返回的是 SW 进程内的 DIBSECTION 指针，外部进程（MCP server 等）无法 `PtrToStructure` 读取。官方示例只 `Debug.Print` 指针，未给出跨进程读法。要走"宏在 SW 进程内渲染"的路线才可行，但既然 SaveAs PNG 已解决，不必走那条路
- **`.swb` 宏弹 VBA 错误框 = 自动化永久卡死**（SW 2024 实测）：宏内未处理的运行时错误（438/13/6 等）弹出 `#32770` 对话框，`RunMacro2` 挂起不返回。之前靠人肉点"结束"，现在 `VbaWatchdog` 后台自动处理。**写宏/调试宏务必带 `On Error GoTo` + 日志**（见 `templates/MacroTemplate.swb`），从根上避免错误框
- **`RunMacro2` 直接跑 `.swb` 时，模块级 `Private` 变量可能触发 438**（实测关联）：debug 版宏用 `Private f As Object` 模块级变量时报 438 且弹框；改成过程内局部变量后正常。虽然最终确认原宏源码（只有 `Private Const`）能正常跑，但**自动化调试宏时优先用"过程内局部变量 + 无模块级声明"的写法**，更稳妥
- **`Add3` 返回值是结果码不是布尔**：`ICustomPropertyManager.Add3` 返回 `swCustomInfoAddResult_e`，**0 = 成功**（`swCustomInfoAddResult_AddedOrChanged`），1=GenericFail, 2=类型不匹配, 3=值不符类型, 4=遗留架构。VBA 里 `bRet = Add3(...)` 显示为 `False` 会误读为失败——**要查 `swCustomInfoAddResult_e`，别把 0 当失败**
- **`ICustomPropertyManager.Get2` 签名是 `Get2(FieldName, ByRef ValOut, ByRef ResolvedValOut)`**：第三参数是"求值后的值"字符串，不是 Boolean。VBA 里传 Boolean 会报 13 类型不匹配。列出属性用 `GetNames` + `Get2`（三个 string 参数）

- **`GetWhatsWrong` 返回值表示"调用是否成功"而不是"是否有问题"**：判断 What's Wrong 有无问题项必须先用 `IModelDocExtension.GetWhatsWrongCount()`（官方示例同此用法），`GetWhatsWrong` 返回 `false` 只表示调用失败，不能当成"无错误"（`rebuild_and_check` 曾因此误报，已修复）
- **`lookup_api` 文档目录可用环境变量 `SW_API_DOCS` 覆盖**：指向 `_api-docs` 或其下的 `sldworksapi` 均可；默认从程序目录逐级向上查找，不再依赖固定"向上 4 层"

## Phase 1 完成情况

- [x] `run_macro` 工具（RunMacro2 + 文本宏工作流）— **.swb 文本宏直接运行已实测通过**（关键实验）
- [x] 模型查询工具 — `query_model` 已在真实零件上验证；`rebuild_and_check` 的 `GetWhatsWrongCount` 判定修正后待在 SW 环境复测
- [x] 截图工具（视觉反馈）— MCP image content 协议验证通过（PNG base64 直接返回给 AI）
- [x] 对话框 watchdog（防模态对话框死锁）— 已在 Phase 2 完成（见下）
- [ ] `_api-docs/` 封装为 Resource（差异化优势）— 未实现；当前由 `lookup_api` 工具满足，暂缓

## 验证过的完整调试闭环（实测记录）

1. 写 .swb 文本宏（含日志 + On Error 错误处理模板）
2. `run_macro` 直接运行（**无需编译 .swp、无需 VBA trust access**）
3. 宏日志自动读回（GBK/UTF-8 自动识别）
4. `query_model` 查看特征树验证效果（实测返回 29 个特征含拉伸）
5. `rebuild_and_check` 验证模型健康（实测 0 错误）
6. `screenshot` 视觉确认（image content 直接给 AI 看图）

测试宏在 `test/` 目录：`TestMacro.swb`（除零错误路径）、`CreateTestPart.swb`（建零件+拉伸+保存）。

### CommandManager 标签诊断宏（`test/CmTab*.swb`）

排查"插件标签取消勾选后重启又出现 / 插件抢激活标签"这类问题用。全部只读或只改标签选择，不动文档内容：

| 宏 | 作用 | 输入 / 日志 |
|---|---|---|
| `CmTabDump.swb` | 打印当前文档的激活标签 + 所有原生标签及可见性 | → `%TEMP%\cmtab_state.txt` |
| `CmTabAddinTabs.swb` | 枚举 `ICommandManager::CommandTabs` 的 add-in 标签（名/Active/Visible），标记指定名 | `%TEMP%\cmtab_target.txt` → `cmtab_addin.txt` |
| `CmTabActivate.swb` | 按名把激活标签切到指定标签 | `cmtab_target.txt` → `cmtab_activate.txt` |
| `CmTabSwitchAway.swb` | 切到任意一个**不同名**的原生标签（做"会不会被抢回去"的 A/B 前置步骤） | `cmtab_target.txt` → `cmtab_switchaway.txt` |
| `CmTabDocReopen.swb` | 切标签 → 关闭并重开文档 → 看激活标签是否保持 | `cmtab_target.txt` + `cmtab_doc.txt` → `cmtab_docreopen.txt` |

用法示例（验证"开文件后插件抢标签"）：`CmTabSwitchAway` → 打开一张图 → `CmTabDump`，看激活标签是不是又变回插件。

两个必须知道的坑：
- **`CommandTabs` 只列当前可见的 add-in 标签**，隐藏的标签压根不出现——"没列出来"≠"没注册"。注册状态要看注册表
  `HKCU\Software\SolidWorks\SOLIDWORKS <版本>\User Interface\CommandManager\<Ctx>\TabN` 的
  `Tab Props = "名,可见,活跃,内部ID"`（add-in 标签内部 ID 恒为 `-1`）。详见 `_notes/SW插件CommandManager标签行为.md`
- **`.swb` 里的中文路径字面量会被按 ANSI 读取**：文件存 UTF-8 时中文变乱码、`OpenDoc6` 返回 `errors=1`。
  所以这几个宏把路径/标签名放在 `%TEMP%` 外部文本文件里传参，宏本体保持 ASCII；若确实要塞中文进宏，把 `.swb` 存成 **GBK(936)**


## Phase 2 完成情况

- [x] `lookup_api` 工具 — **差异化优势**：agent 写宏/插件时直接查本地 14,400 页官方文档（签名/参数/返回值/Remarks），不用凭记忆猜 API。三种模式实测通过；文档目录支持 `SW_API_DOCS` 环境变量覆盖（也可放在仓库根目录 `_api-docs\sldworksapi` 自动查找）：
  - 精确查方法：`lookup_api(interfaceName="IFeatureManager", memberName="FeatureExtrusion2")` → 完整签名+23参数说明+Remarks
  - 列接口成员：`lookup_api(interfaceName="IFeature")` → 属性+全部方法名
  - 关键词搜索：`lookup_api(keyword="RunMacro")` → 匹配文件列表
- [x] 窗口/对话框工具 — `list_windows` 只检测（列出含 `[模态]` 标记的顶层窗口，避免误关用户对话框）；`dismiss_dialogs` 手动扫描关闭 VBA 错误框；`get_vba_errors` 读取 watchdog 捕获的错误日志
- [x] `screenshot_window` — PrintWindow 窗口截图（含特征树/菜单/对话框 UI；SW 最小化时失效，此时用离屏 `screenshot`）
- [x] 宏模板库 — `templates/MacroTemplate.swb`：带日志 + On Error 统一错误处理的标准脚手架（agent 复制改写业务逻辑即可，约定：无 MsgBox、关键步骤写日志）
- [x] **VBA 对话框 watchdog**（2026-08-08 完成并实测）— 后台每秒扫描，自动关闭 VBA 错误框（#32770 + "Microsoft Visual Basic"标题）+ 记录错误到日志。**只关 VBA 运行时错误框，不碰业务 MsgBox**。实测：故意抛 438 错误的宏被 watchdog 自动关框、错误被记录、SW 无残留
  - 2026-12-24 增强：兼容英文 `End` 按钮、收集全部 Static 文本、改用 `PostMessage` 防止阻塞、防重入保护；该增强版待在 SW 环境复测

## Phase 3 规划

- [x] 完整调试闭环已多次实际跑通（跑宏 → 查日志 → `lookup_api` 查错 → 修 → 重跑）
- [ ] 面向外部的完整演示（示例流程/录屏）尚未整理
- [ ] `_api-docs/` 封装为 MCP Resource（当前工具实现已满足需求，暂缓）
- [x] `lookup_api` 文档目录可通过环境变量 `SW_API_DOCS` 覆盖（默认从程序目录逐级向上查找 `_api-docs\sldworksapi`）
- [ ] 可配置：宏日志目录
