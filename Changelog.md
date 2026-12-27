# 更新日志

## 0.5.0（开发中）

- 页面框树新增 PIM v1 结构化正文和列表载荷，可保留振假名、训点、割注、残损、实体范围和列表项身份。旧版 Markdown 修订继续按原格式读取。
- 结构化页面通过 patchouli-page-3 XML 交换。正文、读音和翻译分别从同一份语义树生成。写入 PIM 后，书库要求使用 0.5.0 或更新的宿主。

## 0.4.4

发布：2026-12-27 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.4.4) · [提交记录](https://github.com/kwadraten/patchouli/compare/v0.4.3...0.4.4)

- 桌面端新增英文界面（#86）。界面语言默认跟随系统，也可在设置中固定使用中文或英文。重启后保留语言偏好。
- Zotero Connector（#87）支持从浏览器上传 PDF 附件，保存 arXiv 题录时可一并保存子笔记。
- 引用设置新增 Zotero 转换器商店（#88）。本地和远程书库均可下载、管理第三方转换器并同步到浏览器。离线时可继续使用缓存的转换器目录。

## 0.4.3

发布：2026-12-07 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.4.3) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.4.2...0.4.3)

- 远程书库访问与分层收敛（#84）：统一通过用例级会话契约（本地 / 远端透传）驱动界面，移除 UI 对底层 Infrastructure / OCR / MCP / LLM 项目的直接引用。
  - **服务端与客户端分离**：本机共享开关、端口、长期可轮换明文凭据（持久化于 `settings.json`）与自定义 TTL 短期凭据迁入「设置 → 书库 → 远程访问」；连接入口改为「书库 → 连接远程书库…」模态弹窗，默认优先一键 SSH 远程连接（不自动部署远端二进制），次选手动端点 + 凭据。
  - **无头共享模式**：支持 `Patchouli.UI --headless --peer`（`--db`、`--peer-port`、`--peer-token`、`--peer-ttl-minutes`、`--peer-scope`、`--peer-print-ready`）。
  - **统一 UI 与全量远端对齐**：合并为单一书库界面与右侧详情栏，远端完整接入集合树、标签云与增删改、题录新建/回收站/恢复/清空/去重合并、BibLaTeX 导出与文本导入、任务队列、OCR 预设与入队、CSL 引用复制、批量元数据补全、全文翻译入队及文档内全文检索；状态栏「变更：已订阅」仅在远端模式显示。
- 远程交互体验与 PDF 翻页防抖：移除远程 Peer 过严的请求限流与并发上限，改为平滑排队等待，消除远程 PDF 快速翻页触发 HTTP 429 的问题；在「设置 → 外观 → 阅读」新增可配置的「翻页防抖（毫秒）」（默认 80ms，支持 0–1000ms，设为 0 关闭防抖），快速连续翻页时立即更新页码并取消前序挂起请求。
- 启动时序修复：首次启动引导（`FirstRunPage`）尚未完成建库前不自动触发远程共享初始化，避免干扰新库引导流程。
- Zotero Connector 与外部 Translation Server 基础兼容（#59 M1–M3 阶段）：在 23119 共享兼容监听器上支持 `/connector/ping`、`getSelectedCollection`、`saveItems`、`saveAttachment`（流式 PDF 附件暂存与校验）及本机/远端透传，并在「设置 → 引用兼容」提供 Zotero Connector 开关；同时内置外部 Translation Server 适配器。

## 0.4.2

发布：2026-11-19 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.4.2) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.4.1...0.4.2)

- 书库版本门禁（#62）：书库记录所需的最低 Patchouli 版本（新建库为 0.4.2，已有库迁移时记为 0.4.1）。打开前以只读方式检查，版本过低、书库过旧或结构损坏时拒绝打开且不改动数据库文件，并给出对应提示；CLI 与 headless 宿主直接报告原因。快照清单升至 v2 并记录最低版本，导入时同时校验清单与各分片；旧版 v1 快照仍可导入。
- 扩展升级（#71、#72）：内置扩展只有行尾差异时自动修复，不再因此无法绑定；同版本但内容确有修改时保留用户副本并记录警告。社区扩展安装遵循 SemVer：默认拒绝静默降级，同版本不覆盖不同内容；内置扩展检查保留已安装的更新版本。
- CLI（#75）：访问本机 MCP 时不再经过环境变量中的 HTTP 代理。
- Linux：Fedora Atomic/Silverblue 等 `/home -> /var/home` 布局下 Agent Skill 维护不再失败，受管目录内的链接仍被拒绝（#73）；Sway 等没有托盘宿主的环境中，关闭窗口会真正退出，不再留下无法恢复的后台进程（#74）。
- 设置页重组分类并支持设置搜索（#53）；统一出站代理设置，修复 macOS 代理环境下下载出现 SSL 错误（#56）；页面渲染与 OCR 磁盘缓存设置上限并自动清理（#57）。
- 全文搜索结果交互改进；彻底删除条目时可选择同时删除本地文件；Historical Research 引用格式细节修正。
- 开发与发布自动化统一为跨平台 F# 脚本，Linux 打包新增 arm64。

## 0.4.1

发布：2026-11-14 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.4.1) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.4.0...0.4.1)

- 修复 MCP 设置保存：显式 `AuthRequired` 现在优先生效，旧配置仍按 Token 兼容推断；修改后“保存并重启服务”横幅常驻，可放弃更改，服务停止时也能按已保存端口启动，并显示真实失败原因。
- 翻译扩展迁移：启动时直接识别并替换旧 1.0.0 工作副本为内置 1.1.0 XML 包，保留 `config.json`，删除旧 `extension.yml`、状态与世代；设备级迁移不再复制旧 YAML 文件。
- PDF 工作台：缩放比例可手动输入（Enter/失焦确认、Esc 取消，1%–400%），缩放下限降至 5%，适合高度/宽度模式保持原有行为。
- 确认对话框：长内容限制最大高度并显示纵向滚动条，避免文件下载等长列表把窗口撑出屏幕。
- 图标一致性：MCP 权限树与 PDF 章节目录改用 Lucide Chevron 图标，不再依赖平台字体中的文字三角。
- 下载诊断：网络错误区分代理隧道、TLS 握手、DNS、连接与认证失败，且不泄露下载 URL 或代理地址。
- OCR 默认值：未显式配置时，文档级、页面级、区域级默认使用 MinerU（首次启动已要求填写 MinerU Token）；已有显式配置不变。
- 内部清理：移除退役 OCR 预设对话框、未使用的自定义 Markdown 控件、分页游标类型、旧 NdlKoten/NdlLite/RapidOCR adapter 与占位 adapter，更新相关 ADR；用户可见功能与兼容 ID 保持不变。

## 0.4.0

发布：2026-11-13 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.4.0) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.16...0.4.0)

**里程碑版本：插件架构完整落地。** 应用从「内置扩展」进化为可运行的插件平台——stdio 插件可声明并挂载 Web View、由宿主托管文件供给与会话桥接，配合统一的插件/扩展管理界面与社区扩展签名索引，第三方功能可以正式插件形式安装、升级与管理。

- 插件架构：stdio 插件按声明挂载 Web View，宿主为插件声明的托管文件提供供给与生命周期管理；插件与宿主经 web-view 文件桥与会话机制通信；扩展运行时迁移到设备级数据目录，与库数据解耦。
- 统一的插件/扩展管理器：应用菜单新增扩展入口，集中管理内置扩展、第三方插件与视图；行操作改用图标按钮；应用可从签名索引安装社区扩展并在商店变更后即时刷新运行中的注册表。
- 共享任务队列：模型与应用下载、OCR 运行统一经由带逐文件进度的任务队列受理与跟踪，状态栏入口直达队列；OCR 运行由队列协调器统一调度。
- 搜索与书库：工具栏筛选弹窗直接驱动书库元数据搜索；集合与未打标签过滤条件下推到分页查询，避免全库扫描；未知标签错误给出现有标签建议；文档域查询保持 FTS 匹配；虚拟链接文本按条目标识符解析。
- OCR 工作台：框拆分/合并/接续关系选择移入专用对话框；原生 OCR 引擎独立为 Patchouli.Ocr.Engines；用户页面旋转在视图与 OCR 间持久化，正在写入的旋转在页面重载间保持生效。
- LLM：模型传输层由 LlmTornado 替换为 models.dev 协议与 Codex 认证，设置页提供 models.dev 目录与订阅提供方配置。
- 元数据与引用：新增内置 Historical Research 引用样式。
- MCP 另新增条目文档链接与 OCR 索引状态过滤；`runs/` 保留 OCR、翻译与元数据三个独立任务子树。
- 平台与界面：注册并激活 `patchouli://` 协议链接；Windows 增加应用程序清单；主题升级为双模式调色板并加强 on-primary 对比；P/Invoke 迁移到 `LibraryImport`（按 `SYSLIB1054` 门禁）；托管文件清单与生命周期统一，域与宿主组合边界进一步澄清；清理遗留 document-tree revision 行。
- MCP 删除独立的 `patchouli.view` 工具，改为通过 `patchouli.fetch` 读取新增的只读 `patchouli://images/` 虚拟域：`patchouli://images/{document-id}/page-{n}.png` 按需从原始 PDF 渲染，不落盘；`?rev=` 读历史修订、`?box=` 按框裁剪、`?overlay=boxes` 叠加与页面 XML 顺序一致的编号框、`?max_edge=` 限制最长边。单次 fetch 含 images/ URI 时只能含该一个 URI，不可混批文本、不可用 range；图片永不按文本 `limit_bytes` 截断，沿用渲染器的 8 MiB 上限。图片以原生 image 内容块返回，文本包络只带图片元数据。
- `fetch` 文本页（page/evidence/translation）与 `find --long` 投影现在直接给出可取用的 `image_uri`；`find patchouli://images/` 列出各文档的图片目录，`find patchouli://images/{document-id}/` 列出该文档的逐页图片。
- 权限以 `images × fetch` 取代 `view`：动词表与 texts/translations 的 view 支持删除，迁移把已显式开启的 view 授权转为 images.fetch，未显式开启者一律得到 `images.fetch` 拒绝，迁移不扩大授权。插件注册的 `view` 动作与插件 UI View 加载机制不变。
- CLI 删除 `view` 命令（改用 `fetch patchouli://images/.../page-<n>.png --output <image.png>`），`fetch` 新增 `--output/--overwrite`；images/ 取图缺 `--output` 时直接报用法错误。
- 修复元数据 `mapType` 未识别 `JournalArticle`：Semantic Scholar 返回的 `JournalArticle` 经小写化为 `journalarticle` 后此前无匹配分支，`SuggestedItemType` 为空；共享 `Support.fsx` 新增 `"journalarticle"` 分支，映射为 `article-journal`（DOI 10.1038/nature12373 回归测试覆盖）。
- 受影响的 15 个内置元数据扩展（除 Crossref 外均包含共享 `Support.fsx`）版本由 `1.1.0` 升至 `1.1.1`，遵循 ADR 0055：同 SemVer 下不得修改包内容；已安装 1.1.0 扩展的升级路径由回归测试覆盖，升级时自动替换为新包且不触发版本冲突。

## 0.3.16

发布：2026-11-06 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.16) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.15...0.3.16)

- 扩展平台升级到 `patchouli.extensions/4`，保留 `/3` 兼容；内置扩展按 SemVer 替换，随应用分发编译制品和只读源码模板；用户可从模板复制为独立 ID 的自定义扩展，NuGet 依赖提供 .NET SDK 检查与安装提示。
- 版面识别模型成为独立扩展目录（PP-DocLayoutV3、DocLayout-YOLO），多模态 OCR 与视觉引导文字层通过统一能力调用；设置页提供独立模型目录和管理入口。
- 全文搜索分词升级为 Unicode/符号感知并重建 FTS 缓存；工具栏支持按工作区选择文档内/全局搜索，整书搜索结果可直接跳转到页面和框，手动重建 FTS 在 Blocking 弹窗中显示逐阶段和批次进度，启动时缓存重建在 loading 页内完成。
- MCP/CLI 响应明确 `meta.outcome` 与摘要，错误可保留内容但始终视为失败；`library.yml` 支持原子管理集合和标签目录，题录 YAML 管理归属，空标签可持久化并随快照同步；浏览和过滤查询使用新索引降低全库扫描。
- PDF 工作台支持旋转页面的框选、侧边栏与视口坐标对齐，改进编辑中导航确认、整书搜索与框交互；OCR 输入按旋转后图像基座传递并回落到未旋转坐标。
- MinerU 结果按内容校验并优先使用信息更完整的树产物，拒绝同名误认和格式混用，不再用 Markdown 或旧投影冒充结构化树。
- 翻译写入跳过旧版空接续框，结构失败返回逐框 `structure_diff`；普通段落译文意外形成列表时，在完整校验通过的前提下自动转义并保留文字。
- Windows、macOS 和 Linux 发布将 UI、CLI 与扩展编译器共享同一套依赖和运行时目录，安装器迁移旧 PATH 并清理重复运行时；新增 0.3.16 数据库索引、题录目录和标签定义迁移。
- 设置页、状态栏、滚动条、开关和对话框交互统一视觉与控件规范，减少解释性文案并改进分组、图标工具栏和可见状态。

## 0.3.15

发布：2026-10-28 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.15) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.14...0.3.15)

- OCR 预设支持组合识别引擎、独立 PDF 文字层提供器与缺失文字处理策略，内置 XyCut、GapTree 和视觉引导文字层提取；非 MinerU 引擎通过任务级编译 FSX 扩展执行。队列受理时固定引擎与文字层提供器版本，配置变更不影响已受理任务，受理失败也保留可查询的失败记录。
- 改进 PDF 原生文字层提取：修复双向文字的词内顺序、混合横竖排中生成空白字符对方向判断的干扰，以及 GapTree 布局扫描越界问题。
- 兼容 MinerU 云端返回的 v3 产物：从布局数据恢复各物理框自己的文字，将旧接续标记转换为显式关系，并将表格归一为受限 HTML；提交失败提示只列出阻塞诊断。
- 页面坐标统一为显示坐标基准，迁移 055 同步历史页面数据，使旋转页面的渲染、边界框与文字层使用一致坐标。
- MCP / CLI 补齐实现目录、OCR 预设与固定版本选择、任务提交及运行列表查询，复用宿主的受理、权限和状态机制；导入仍不自动启动 OCR。
- 将页面、任务队列加载和永久删除等阻塞资源操作移出 UI 线程，切换书库与关闭页面时校验上下文并等待已受理工作结束；改进设置分组、路径选择和非主文档的题录关联查询。
- 关联文件删除改为完整且有防护的文档删除：清理 OCR 采纳、全文索引映射、索引状态与译文，阻止与活动 OCR、翻译任务冲突；删除前明确提示不可逆范围并再次确认，保留用户源文件，已打开阅读页会报告文档已删除。
- 外部 Agent 子进程使用经过访问校验的工作区临时目录，仅设置子进程的 TEMP、TMP 和 TMPDIR，避免终端启动时使用不可写的临时路径。

## 0.3.14

发布：2026-10-24 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.14) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.13...0.3.14)

- 适配 MinerU v4 接续语义：Middle JSON 的 `continues_prev` 显式标记按阅读顺序与适用块类型（text/ref_text/list/table 同类型）解析为接续关系，同页跨栏、跨页与多框链均可往返；每个框保留自己的文字，不再凭空框推断。旧版 content_list 产物的空框推断降为以 `[Obsolete]` 标记的兼容导入路径。PDF 工作台可建立、纠正与解除接续关系（经页面草稿/提交机制，含自引用、循环、越文档与类型校验），框树摘要改显本框文字、接续来源作独立提示；旧版接续数据经迁移 054 分类，本框无自有文字者显式标记为未恢复（全文仍在源框），不猜拆、不复制全文。页面 XML 新增只读属性 `continues_from`、`continues_from_page` 与 `continuation_state` 表达接续关系与兼容状态，put 往返删改关系将被拒绝。
- 保持 `patchouli.extensions/3` 的 retrieval SDK 与显式搜索重排入口兼容；不将其接入默认搜索，也不宣称已交付默认向量或混合搜索。
- 批量提交的接续关系校验仅扫描一次完整未来快照，页、修订与框 ID 集合使用有界 SQL 参数，避免随文档规模重复整批校验或触及 SQLite 变量上限；非法跨页变更仍整批回滚并保留草稿。
- 接续的阅读与 Markdown 投影按显式框身份组合安全的正文链，并保留逐框来源映射与跨页定位；列表和简单表格仅在结构兼容时组合，复杂结构保留原内容并给出诊断。跨页译文导出仍按页保留并明确提示，避免猜测合并；原文跨页导出保留各页独立内容，不重复或搬移数据库正文。提交时统一校验跨页接续两端的类型与抑制状态，旧版未恢复框仅修改关系时不会被误标为已恢复。
- MCP `view` 新增 `boxes` 参数（CLI 为 `--boxes`）：返回整页图时可叠加带序号的边界框，序号与页面 XML 中 `<box>` 的文档顺序一致，文本元数据同时给出序号与 box id 的对照，agent 可据此定位布局框并纠正文本方向与顺序问题。
- MCP `view` 不再要求页面已有边界框树：没有已提交 revision 的页面也可返回整页源图（与 PDF 工作台直接显示页面图一致）；box 目标与显式指定的历史 revision 仍严格校验，缺失时明确失败而不静默替换。
- MCP `runs/ocr|translation|metadata/control` 端点描述新增 `implementations`：实时枚举各域可用的内部实现——OCR 引擎（含 `default` 别名与当前配置默认引擎标记）、翻译扩展、元数据来源及其支持的标识符 scheme，供 agent 选择传入 control 的 id，不再靠猜测或失败信息发现。

- 翻译语言改为规范标签：契约层新增专用语言类型，宿主在创建翻译任务时经统一入口归一（zh-CN 归一为 zh-Hans，zh-TW/zh-HK/zh-MO 归一为 zh-Hant），扩展配置中声明为语言的字段在解析与读取时同样归一，原始文本不再直达引擎；各翻译引擎改为消费规范标签并各自映射厂商代码——腾讯简繁同映为 zh（繁体目标不再被拒）、Microsoft 直接使用 zh-Hans/zh-Hant、DeepL 网页版简繁同映为 ZH、DeepLX 映为 ZH-HANS/ZH-HANT、Google 映回 zh-CN/zh-TW。修复目标语言为 zh-Hans 时腾讯引擎因只认 zh-CN 而整篇翻译失败的问题。
- 未选择翻译引擎时默认使用 Microsoft Edge，保留已有明确选择及 LLM 模型/并发配置；Tencent Transmart 的匿名客户端识别码改由软件自动生成并在同一 worker 中复用，不再要求用户手动填写。
- 改进翻译失败隔离与结构保护：失败批次可二分定位问题片段，表格损坏单元格单独重译，GFM 表格与列表按安全结构重组，避免单个异常片段拖垮整批。
- 统一超链接处理：阅读视图（原文/译文预览、整书阅读）、更新日志页、关于页第三方链接与 Agent 终端中的链接统一经由公共导航服务——patchouli:// 链接在应用内导航；http(s) 链接先弹出显示实际目标地址的确认，确认后才交给系统默认应用打开，打开失败有明确提示；无效地址与不支持的协议（如 javascript:、file:）一律拒绝并提示。取消确认不产生任何副作用，一次点击只触发一次导航。
- 表格编辑器升级为图标工具栏：撤销、重做、上下插入行、删除行、左右插入列、删除列、合并选中单元格与拆分单元格；表格结构编辑改为按数据模型校验后保存，纯样式变更被忽略而不再阻止保存；RichEditor 右键菜单与内置界面完成中文化；编辑区随窗口自适应拉伸。阅读视图中的整书内联 HTML 表格按网格渲染，不再显示原始标签。
- FSX 扩展采用可信编译包：源码经真实 F# 编译器检查并编译为 DLL，以 generation 和 lease 固定运行版本，支持配置元数据、检查、应用与恢复副本；已经开始的任务不受后续激活影响。扩展在宿主进程内执行，不是沙箱；使用第三方扩展前应审阅源码。冷 NuGet 还原需要 .NET SDK。
- 翻译扩展改为统一任务级接口：扩展接收整个任务，自行分页、跨页合批、并发与重试；宿主按需给页、提供冻结的参考上下文，并对每一页做身份与 revision 校验后原子提交。内置翻译引擎支持跨页合批与按需读取上下文，LLM 引擎在回填上一页译文开启时保持页序。当前宿主 API 为 `patchouli.extensions/3`：外部 FSX 扩展需声明当前接口并按新契约编写，旧接口包不会被加载。
- FSX SDK 增加 F# `option` 支持；新增 `Job.progress` 从任务取得进度观察者，`JobTranslator.Finish` 以 `Result` 接收每项结果，失败批次不再留下空槽。扩展契约按可空标注与编译器 nullness 检查校验，缺少必填字段时明确失败。服务方明确拒绝的翻译请求以 `translation_request_rejected` 报告，不再按页重试。
- 元数据来源改为随包 FSX 扩展（Crossref、DataCite、OpenAlex、PubMed、arXiv、Open Library、Google Books 及多国国家图书馆目录等），可在“元数据来源”中逐项配置；MCP/CLI 新增 `runs/metadata/control` 端点，提供只读查找、确认后应用、单条补全与后台批量补全，批量任务状态在 `runs/metadata/` 查询。
- 按各来源的真实响应修复多个元数据解析问题：CiNii 改按 Dublin Core JSON-LD 解析标题、作者、出版者与标识符（原按 schema.org 词表读取导致有记录也报未找到）；中国国家图书馆兼容 Aleph 页面无引号的 HTML 属性；日本国立国会图书馆支持 URL 形 BibID 查询、摘要改取 dc:description；德国国家图书馆 GND 改查规范库端点，其 SRU 不支持的 URN 索引不再声明；法国国家图书馆 ARK 查询恢复 `ark:/` 全形、FRBNF 改用 bib.recordid 索引、260 字段按 INTERMARC 语义读取（$c 为出版者、$d 为日期）；OpenAlex 修复发现标识符时 DOI 被截断并补上 MAG；美国国会图书馆改从 item 内读取作者、语言与主题，并解析出版项自由文本。来源返回无标题记录时，查找失败会明确说明原因，不再笼统显示「未找到记录」。
- 新增统一的 `patchouli` Agent Skill：一个入口加按需阅读的领域、MCP/CLI、文档处理、引用与扩展指南。托管 Agent 工作区自动准备 Skill；设置页按 Agent 提供用户级「注入／清除已有」按钮，不依赖已打开书库或启用内嵌终端。优先使用已有用户级目录，不诊断或覆盖用户修改；可通过清除再注入重置。托管启动清理可见的托管重复副本，已登记的安装随应用升级维护。
- 更新 README、关于页第三方项目与许可证清单，补齐终端、富文本、Markdown、F# 编译器、版面模型和数据格式依赖，并区分 Blake3.NET 包装层与 BLAKE3 底层项目。
- 修复 Windows、macOS 与 Linux 发布打包时 MSBuild 对共享中性输出的并发写入竞态；打包发布统一串行执行并禁用共享 C# 编译器，新增 Windows/macOS PR 冷打包 smoke。将 SDK 预检的递归路径准备移出异步状态机，修正严格 Release 编译中的 FS3511，保留警告视为错误与既有取消/缓存语义。

## 0.3.13

发布：2026-10-20 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.13) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.12...0.3.13)

- 新增“更新设置”和手动检查更新入口：启动后异步检查 GitHub Releases，支持检查频率限制、下载进度、完整性校验和安装前确认；仅确认的 Windows Inno Setup 安装支持内置安装，AppImage、DMG、外部管理及未知安装方式引导前往 Release 页面手动更新。
- OCR 与全文翻译统一进入“文献加工”和任务队列，保留各自执行机制并可并行处理；支持按任务类型筛选，以及暂停、恢复、取消和重试操作。
- 改进书库集合与标签切换时的加载反馈、东亚作者姓名显示、原始 HTML 表格翻译，以及写入 MCP 配置后的 Agent 自动重启。
- 移除 Agent 页面中指向旧工具栏启动按钮的过时提示，完善阅读、编辑与章节入口和翻译语言选择。
- 内置 Agent 与 F# 工作流系统移除，改为外部 Agent 集成：在嵌入式终端中直接运行 OpenCode（默认）、Claude Code、Codex、Kimi Code、Antigravity 等 CLI Agent；设置页「Agent 集成」可查看各 Agent 检测状态、选择默认项、指定自定义路径或暂不启用，OpenCode 支持一键安装（官方下载、原子落位、失败回滚）。
- 新增「Agent 集成」工作区页面：终端内运行所选 Agent；四个预置提示词（整理题录、调查主题、梳理文献、反向提问）作为可编辑模板填入输入区，绝不自动发送；Zed 风格的可搜索题录引用面板插入标题、Item ID 与规范 URI（不含本地路径）；内容可复制或注入终端但不自动回车；可为 Agent 生成受限、可撤销的 Patchouli MCP 连接配置。
- 新增不依赖 Agent 的全文直接翻译：按 Box 分段、批量并行请求大模型，支持目标语言、批量大小、并发、请求间隔、超时与重试设置；主窗口菜单、书库右键与阅读工具栏均可启动，进度窗口实时显示各页状态并可取消；冲突自动重读重试，已提交页面在取消或部分失败时保持不变。
- MCP/CLI 新增 `translation.start`/`translation.cancel` 动作与 `runs/translation/` 状态查询，权限矩阵增加相应授权项；移除 `runs/agent` 与 `workflows` 资源树及内置 Agent 设置项（旧快照中的相关载荷仍可导入，将被忽略）。
- 仓库整理：`tools/` 更名 `sidecar/`，调色板生成脚本迁移为 PowerShell；Agent 目录由 `scripts/update-agent-catalog.ps1` 从 ACP registry 生成，支持 `-Check` 漂移检测。

## 0.3.12

发布：2026-10-18 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.12) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.11...0.3.12)

- MCP / CLI 新增 `add` 本地 PDF、CSL 导入和 `view` 页面、边界框原图读取；内置 Agent 支持原生图像结果，可对照原件校勘正文。入库不自动启动 OCR，显式 OCR 工具入口留待后续版本。
- 支持将 PDF 拖入主窗口导入；MCP 与拖拽可分别配置保留原位或移动到首个文件搜索根，完善根目录顺序、去重及移动失败恢复。
- 题录语言统一规范化为语言代码，编辑器提供中文语言选项；新增全局 CSL 本地化规则，支持中日韩文献采用中文分支、其他语言采用英文分支，并保留样式自身语言设置及完整列表排序、编号与消歧。
- 已安装 CSL 样式、在线样式和题录本地化统一进入设置页，改进分组导航、固定页签、滚动和重新加载行为。
- 题录编辑器补齐附注和副标题，附注支持带行号的多行编辑及 BibLaTeX 换行往返；同时改进标签、集合和右键菜单组织，限制回收站中的不可用操作。
- 支持 MinerU v4 中间结果，统一正文、图片、表格、公式等文档框类型，改进阅读预览、页面 XML、翻译和搜索对这些类型的处理。
- 修复上一实例遗留编辑会话阻塞页面重新编辑的问题；启动时清理失效会话，关闭标签页和切换书库时等待对应草稿清理，取消 OCR 后继续保留手动编辑。
- 修复原件位置校验与已知文件位置不一致、文件监听重复导入及书库刷新遗漏，并改善 RapidOCR 模型下载的兼容性。
- 同步检查点和设备绑定采用窄写入，避免覆盖字体、模型等偏好；设置保存后通知现有运行时应用点。修复 MCP 授权回读后丢失，离开相关设置时可显式放弃或保存并重启服务。
- 修复 OCR 引擎下拉框为空、重复加载后丢失选中项的问题，保留已保存配置和未完成草稿。

## 0.3.11

发布：2026-10-16 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.11) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.10...0.3.11)

- MCP 改用 YAML 文献与书库元数据、XML 页面边界框树，支持按 box 原子局部写入；CLI 同步支持新格式与细粒度编辑。
- 保留旧 bib、Markdown、TOON 的兼容解析，统一输出新资源链接，并支持省略 patchouli 协议前缀的 VFS 寻址；旧接口将在 0.4.0 弃用。
- 修复 CSL 日期及带类型元数据在 YAML 往返转换中的丢失，保留文献的精确类型与年份信息。
- 在线多模态 OCR 默认使用本地版面识别，可选择 PP-DocLayoutV3、DocLayout-YOLO 或直接识别整页；版面模型在本地文件页统一下载、校验与管理。
- 用户框选区域直接识别；已有边界框的识别仅生成文本，避免重复生成坐标。支持由大语言模型确定区域阅读顺序，并发识别后保持顺序。
- 多模态 OCR 新增独立推理强度与并发数设置，推理强度通过 LLMTornado 通用接口传递；聊天与工作流也支持配置推理强度。
- 修复多模态 OCR 默认预设与队列路由，将 NDL Koten OCR Lite 显示名称统一为 NDL古典籍OCR-Lite，并改善无界面测试的线程隔离与运行时序。

## 0.3.10

发布：2026-10-14 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.10) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.9...0.3.10)

- 产品名称统一为 Patchouli.NET，同步界面、文档、程序集元数据及各平台安装包名称。
- Agent 工作流新增显式上下文选择，主上下文保持连续，独立 worker 隔离历史与 FSI 状态；每次执行使用独立 activation，允许阶段切换工具与指令而不破坏确定性重放。
- 工作流协议升级到 `/8`：旧脚本需显式选择上下文，旧自动化快照需新建会话，原始历史仍可读取。
- 新增 Linux deb、rpm、AppImage、Flatpak 打包，GitHub Release 同时发布 Windows、macOS 和四种 Linux 安装包。
- 改进 Linux CLI 的宿主查找与 CSL 样式标识校验，统一三个平台的打包默认版本。
- Avalonia 升级至 12.1.3，修复单实例激活测试使用的 headless 会话启动与释放竞态，并保留 Windows、Linux、macOS CI 测试日志。
- LLMTornado 升级至 3.8.74，修正 Anthropic 工具结果缓存标记的序列化。

## 0.3.9

发布：2026-10-11 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.9) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.8...0.3.9)

- Agent 工具调用、FSI 和工作流输出纠错不再消耗请求重试额度；临时模型请求失败使用可取消的指数退避，成功响应立即重置计数。
- 模型设置新增自动重试次数，默认 3 次，可调整为 0–20 次；0 表示关闭自动重试。
- 工作流编辑器根据 F# 参数声明生成独立配置表单，启动前统一校验，并保存参数与模型选择；无效配置会定位到对应字段并保留草稿。
- 改进 Agent 上下文预算、工具结果折叠和历史分页检索，保留原始记录与稳定的模型输入，增强恢复和重放的一致性。
- 工作流重试与重放协议升级：旧会话历史保留，自动运行需从现有脚本新建会话，无需重写脚本。

## 0.3.8

发布：2026-10-09 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.8) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.7...0.3.8)

- OCR 菜单新增引擎快速切换，可分别为文档级、页面级和区域级选择引擎，选择后立即保存。
- 搜索方式与 OCR 引擎统一使用单选菜单样式，明确显示当前选择；OCR 级别菜单仅用于展开子菜单。
- 修复工作区标签页共享页面导致的显示与状态问题，各标签页保留独立页面。
- 默认隐藏书库中的可选列，并修复首次设置后书库侧栏状态未及时更新的问题。

## 0.3.7

发布：2026-10-09 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.7) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.6...0.3.7)

- 新增内置 AI 聊天与持久化会话，支持模型提供程序配置、订阅连接、上下文压缩与历史检索，以及会话内 F# REPL。
- 新增 F# 工作流定义、脚本编辑、运行检查点与菜单入口；工作流和聊天可通过统一宿主访问书库资源，快照同步包含相关内容。
- MCP / CLI 新增 `send` 与运行资源，使用资源域与动作权限矩阵控制访问，并保持凭据隔离。
- 新增多模态 LLM OCR，可复用模型提供程序配置，在文档与区域识别中选择对应模型。
- 设置按功能重新分组，改进自动保存、无效配置草稿保留、提供程序凭据与模型选择；新增应用内更新日志。
- 改进文件导入去重、快照文件载荷、永久删除确认，以及聊天 Markdown 与资源链接导航。

## 0.3.6

发布：2026-10-01 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.6) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.5...0.3.6)

- PDF 导入整本原子提交，失败时回滚；少量坏页保留页序并显示诊断占位，失败页比例阈值默认 20%，可在设置中调整。
- 全书阅读改用原生阅读组件，按需加载 Markdown 页面，支持图片、表格、页码导航，以及原文与译文并排或段落下方对照；字体、字号与对照布局可配置。
- 修复 OCR 设置草稿被刷新覆盖、引擎选择保存，以及搜索改写规则部分保存失败后重试产生重复规则的问题。
- 优化回收站永久删除、单文档搜索索引、MCP 页级读取和译文目录；资产回收使用引用索引，题录缓存按变更范围刷新，快照分片复用一次一致性备份。

## 0.3.5

发布：2026-09-17 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.5) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.4...0.3.5)

- 新增页级译文存储、编译、显示与编辑，PDF 工作台和阅读模式可查看译文；MCP 增加译文资源目录和页级写入。
- 同一书库由一个桌面或无界面运行时宿主管理，支持宿主发现与桌面接管，并改进 CLI 的连接处理。
- 新增系统托盘图标，将初始化工作延后到首帧显示之后；扫描、导入、OCR 与 MCP 等活动统一显示运行状态。
- 书库列表改用游标分页，OCR 队列改进唤醒机制和分阶段进度显示；设置按字段持久化。
- 修复切换书库后旧异步结果覆盖当前界面、关闭标签页后单例内容被释放，以及进入阅读模式时未定位到当前页的问题。

## 0.3.4

发布：2026-09-12 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.4) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.3...0.3.4)

- 新增 RapidOCR 和 NDLOCR-Lite 本地 ONNX 引擎，并修正 NDL Koten OCR 流程与上游实现的差异。
- 新增全书阅读模式，围绕视口按需加载页面；支持阅读字体、字号设置，以及点击页码返回对应 PDF 工作台页面。
- PDF 工作台侧栏增加阅读视图；切换标签页后可恢复已加载的阅读内容，草稿编辑后及时更新 Markdown 缓存。
- 新增书库的一层集合，完善题录组织；修复列表刷新后丢失选择的问题。
- 新增 OpenCC 简繁体搜索查询改写，放宽 BibTeX 导入格式兼容性，并提高桌面单实例监听的稳定性。

## 0.3.3

发布：2026-09-10 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.3) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.2...0.3.3)

- 新增题录搜索模式和高级筛选条件，改进连续展开搜索结果时的布局稳定性。
- 书库表格切换至 ProDataGrid，桌面框架升级至 Avalonia 12.1.2。
- BibLaTeX 自定义字段支持导入、编辑与导出往返，并显示验证警告。
- 完善 PDF 工作台边界框的选择与删除；删除逻辑页面时同步删除子框。
- OCR 成功但没有识别到文字的页面保留空白占位；优化 NDL Koten 行识别并行度和检测过滤。
- 提取桌面与 MCP 共用的运行时宿主层，并补充 HTTP 传输的 TOON/JSON 编码协商验证。

## 0.3.2

发布：2026-09-04 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.2) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.1...0.3.2)

- 新增桌面单实例启动与激活，再次启动时唤起已有窗口。
- 新增可选配色方案，统一各配色下的选择高亮和状态栏颜色。
- 新增文档修订谱系可视化，便于查看版本之间的关系。
- 改进书库侧栏与详情检查面板的交互。

## 0.3.1

发布：2026-08-19 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.1) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.3.0...0.3.1)

- 完善题录生命周期，新增标签管理、重复检测、题录合并、回收站与永久清除。
- 统一文档工作稿和已提交修订，增加文档级提交与带版本的证据引用。
- 新增 NDL Koten OCR Lite 本地 ONNX 引擎，完善 OCR 队列及引擎相关界面。
- 新增文件资产垃圾回收和本机文件管理设置，清理不再被引用的资产。

## 0.3.0

发布：2026-08-03 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.3.0) · [提交记录](https://github.com/kwadraten/patchouli/compare/v0.2.6...0.3.0)

- MCP 生产接口迁移为结构化资源协议，通过虚拟文件系统提供 `find`、`fetch`、`put`、`cite`，支持 TOON/JSON 输出；移除生产路径对虚拟 Shell sidecar 的依赖。
- 新增随桌面应用分发的 `patchouli-cli`，通过 MCP HTTP 访问书库资源。
- 完善题录和 CSL 样式的受限写入能力，修正文档边界框的兄弟顺序输出。
- 优化运行时、OCR、PDF 查看、书库首屏和界面响应，建立性能回归入口。
- 修复 Windows 安装后 PATH 环境变量变更未及时广播的问题。

## 0.2.6

发布：2026-07-31 · Git 标签：`v0.2.6` · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/v0.2.6) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.2.5...v0.2.6)

- 完善当时的 MCP 只读虚拟 Shell，限制执行范围与输出规模。
- OCR Markdown 增加列表项输出和 GFM 表格验证，允许安全的 HTML 行内标签。
- 增加界面多选支持并调整布局。
- 修复旧文件搜索根绑定结构的迁移兼容性问题，移除已弃用的 Gitee CSL 样式目录来源。

## 0.2.5

发布：2026-07-30 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.2.5) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.2.4...0.2.5)

- 新增 MCP 只读虚拟 Shell sidecar，并接入界面的资源导航与导入流程。
- 完善题录编辑和 OCR 工作流，修复导入题录元数据在编辑时未被保留的问题。
- 完善设备设置同步生命周期和迁移边界。
- 导入时可实体化云端占位文件，复杂表格保留 HTML 供 MCP 读取。
- 改进 BibLaTeX 冲突解决对话框，阻塞任务对话框高度随内容调整。

## 0.2.4

发布：2026-07-28 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.2.4) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.2.3...0.2.4)

- 新增基于 Rust 辅助程序的 BibLaTeX 解析、字段映射、导入预览与应用，以及导出界面。
- 修复 PDF 工作台未正确将文档 OCR 加入队列的问题，改进任务取消处理。
- 修复 macOS 文件搜索根扫描挂起，允许导入部分成功的扫描结果。
- Windows 安装时清理旧布局迁移文件，避免残留文件干扰新版数据库迁移。

## 0.2.3

发布：2026-07-28 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.2.3) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.2.2...0.2.3)

- 重构 OCR 队列协调流程，拆分 MinerU 上传与结果解析，连续普通页面可在逻辑文档 OCR 中批量处理。
- PDF 工作台支持边界框多选、批量移动与抑制。
- 增加布局重叠警告，并保留 MinerU 跨段续接关系。

## 0.2.2

发布：2026-07-27 · [GitHub Release](https://github.com/kwadraten/patchouli/releases/tag/0.2.2) · [发布比较](https://github.com/kwadraten/patchouli/compare/0.1.2...0.2.2)

- CSL 渲染切换至托管的 `Fsharp.Citeproc`，修正引用类型的兼容性问题。
- 完善 macOS 文件系统适配，PDF 渲染与 OCR 前实体化文件，默认路径采用平台应用目录。
- 建立标签触发的 Windows 安装包和 macOS 磁盘映像自动发布流程。
- 本次 Release 也包含下述 0.2.0、0.2.1 阶段的改动。

## 0.2.1

版本准备：2026-07-15 · [版本提交](https://github.com/kwadraten/patchouli/commit/cbcd032)

Git 历史中有 0.2.1 版本准备提交，未找到独立版本标签或 GitHub Release；这些改动随后包含在 0.2.2 中。

- 将旧布局树替换为页级文档边界框树，恢复 OCR 导入、证据引用和工作台编辑流程。
- 保留 MinerU 辅助载荷文本，完善文档边界框树的 OCR 工作台。
- 新增同步中心和完整快照同步生命周期，统一冲突解决流程及可执行的冲突处理动作。
- 完善快照设置生命周期，并在状态栏报告不兼容数据库结构版本被拒绝的原因。

## 0.2.0

本地标签日期：2026-07-13 · [版本提交](https://github.com/kwadraten/patchouli/commit/2dcf40b)

该版本有本地 Git 标签，未找到对应的 GitHub Release；改动随后包含在 0.2.2 中。

- PDF 预览改用 PDFium 像素数据，优化预览显示路径。
- 设置 JSON 统一管理提供程序凭据，MCP 服务设置移出 SQLite。
- 快照排除设备本地凭据，统一设置保存控件。

## 0.1.2

标签日期：2026-07-12 · [版本提交](https://github.com/kwadraten/patchouli/commit/9d1cd22) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.1.1...0.1.2)

- PDF 渲染和元数据读取切换至 PDFium，替换原 MuPDF.NET 路径。
- 加固 macOS 存储、文件搜索根访问、首轮导入与 OCR 文件处理。
- 调整平台应用路径和桌面打包配置，提高跨平台运行兼容性。

## 0.1.1

标签日期：2026-07-11 · [版本提交](https://github.com/kwadraten/patchouli/commit/83f2425) · [提交记录](https://github.com/kwadraten/patchouli/compare/0.1.0...0.1.1)

- 阻塞工作流改用模态对话框，快照操作支持取消，冲突处理由统一描述驱动。
- 应用数据采用平台目录，文件搜索根支持授权遍历和部分扫描结果报告。
- 完善应用生命周期、命令、后台任务、OCR 和 MCP 的意外异常捕获与诊断记录。
- 补充桌面打包、开发、问题反馈与代码质量检查指南。

## 0.1.0

标签日期：2026-07-10 · [版本提交](https://github.com/kwadraten/patchouli/commit/064e1cc)

- 建立 Avalonia 桌面应用，提供书库、题录编辑、PDF 工作台、搜索结果、OCR 队列、设置与关于页面。
- 支持扫描与导入用户管理的 PDF，使用 Blake3 哈希追踪文件身份，提供首轮初始化向导。
- 接入 MinerU OCR、结果导入与布局编辑，支持文档和区域 OCR，以及大文件分段上传。
- 新增 SQLite 持久化、混合中日韩文本搜索、证据复制与导出，以及快照分片与复用。
- 支持 CSL 题录渲染、可选样式目录和通过文献标识符获取元数据。
- 提供 MCP HTTP 服务和书目读取接口，加入 Windows/macOS 桌面打包脚本、许可证及第三方组件鸣谢。
