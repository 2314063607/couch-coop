# 本项目相对原项目的改动

本文集中记录 CouchCoop 定制版增加和调整的功能，方便了解本分支与原项目的区别。
原项目通用功能及版本历史见 [README](README.md) 和 [CHANGELOG](CHANGELOG.md)。

## 对比范围

- 整理日期：2026-12-23；源码快照：`custom/main` 的 `c88e7be`。
- 原项目：`tfoxy/sts2-couch-coop`；本仓库：`2314063607/couch-coop`。
- 本地共同祖先为 `8c5af21`，其后既有上游修复的择取同步，也有定制提交。
- 对照本地已有的 `upstream/main`（`d4622d8`），结合提交补丁与现有源码整理；未联网刷新上游。
  下述“定制”指本分支增加或调整的内容，不表示原项目未来不会提供同类能力。
- **源码具备某项功能，不代表已安装版本已生效。** 本文不是部署记录，也不是实机测试通过清单。

## 1. 资源缓存与预下载

在原有浏览器资源加载能力上，增加可管理的持久缓存与加入前预下载。

- 加入页面可分别预下载经典渲染器、新渲染器资源，也可依次下载两种。
- 显示缓存占用、下载进度、持久存储授权状态；支持取消后保留已下载部分，再次下载复用缓存。
- 增加带二次确认的“清空网页资源缓存”，清理当前站点的预下载及自动缓存内容。
- 网页缓存上限提高到动态范围：默认 5 GiB，按浏览器可用配额在 5–8 GiB 间调整（保留 512 MiB 给其他站点数据）；主动预下载资源优先保留。
- 对内容寻址资源、带版本的经典资源，以及带哈希的前端文件使用本地缓存；合并重复请求并重试部分网络失败。
- 主机提供资源目录、批量下载及已转发的新渲染器资源缓存；部分静态响应与场景消息增加压缩。
- Service Worker 调整为避免继续保留陈旧页面或重复缓存大体积游戏资源。
- 预下载仍存于 IndexedDB（5 GiB）并带 pinned 保护；图片/字体/背景/Spine 预览等原生加载也统一经本地缓存 blob 出图，
  新渲染器各 carrier 的资源请求也经 IndexedDB 读写，二次进入弱网下无需重新下载已缓存素材。
- 新增页面常驻的“网络空闲自动预下载”：不需手动点预下载按钮，静默窗口内小批下载主机目录中尚未缓存的项；
  断网、后台隐藏、省流量/2G 或手动预下载时自动暂停。
- 修复 `no-store` / 降级单帧替身被误存为正式缓存的缺陷；目录项 404 跳过不再中止整批，超容量选择改为跳过塞不下的项继续装小项。
- 后续加强：后台空闲预下载单批收紧到最多 2 项 / 512 KiB，一旦出现 WebSocket 或非预下载实时流量立即中止当前批并冷却 6 秒，
  被动读取已有 ping/pong 测得的 RTT 超 120ms 时暂停（不主动发 ping）；核心工厂胶水 JS 也改经 IndexedDB 读出后以稳定 `blob:` URL 导入
  （失败回退原 URL），即使手机清了原生 HTTP 缓存也不需重拉。会话内已交付给元素的 blob URL 不再被中途 `revokeObjectURL`，
  九宫格底图预热失败后带冷却允许重试。
- 修复自动预下载被 5 秒 ping/pong 保活饿死：只把真实场景/流负载和非预下载缓存 miss 视为实时活动；一次空闲排空只读一次目录并连续写小批，
  小项用完后按单项处理大项（512 KiB 上限只用于小批节奏），失败指数退避；底图 worker、tunnel 渲染流和静态背景 `<img>` 同样走本地缓存，
  加入页的缓存占用随后台写入实时更新。
- 主机转发的新渲染器资源 GET 向上游固定协商 `gzip`（原样透传压缩体给浏览器，不在中继二次压缩），使 `StreamDownloadCache`
  能把 gzip/identity 解码并校验为 `.bin` 落盘，修复 Edge 带 `zstd` 时新渲染的资源只进浏览器不进主机目录、后续玩家预下载拿不到的问题；
  经典目录补充已缓存的角色模型 icon 路由，加入页模型 icon 与鼠标光标均在拿到版本 token 后经 IndexedDB 支持的 `fetch` 转为 `blob:` 出图，
  去掉不带版本号的静态光标预加载提示，消除弱网重进时这几处非目录请求。
- 缓存上限改为随浏览器配额在 5–8 GiB 动态调整（预留 512 MiB 给其他数据，预下载开始时刷新限额），避免配额充足却卡在 5 GiB；
  经典预下载目录再纳入主机已预渲染的静态 Spine 帧（启动预渲染与已服务静态帧写入持久日记，与已缓存 `SpineClipWire` 交叉校验生成 `/spines/...&still=1&b=...`，目录接口不再重复做主线程场景扫描，且按稳定优先收录并对易变 `mat` 变体限流 256 项防过期键膨胀），
  使常规生物/UI Spine 的攻击、受击、待机静态帧在首次进入战斗的弱网下也直接命中 IndexedDB，无需现场拉取。
- 预下载请求带同源归属标记，网络包装层不再把经典模型 icon 等目录请求误判为实时活动，也不再在预下载校验前抢先写一份缓存；
  经典与新版渲染器的目录下载统一由预下载校验长度/哈希后落库，修复自动预下载批次被自己触发的中断反复取消的问题。
- 自动预下载的缺失项扫描改为一次只读元数据快照，避免对约 1.4 万项目录逐项开启 IndexedDB 事务；扫描前后检查取消信号。
- 预下载的已有项 pin/刷新与最终保留确认改为元数据免读回（同时核对资源 key 与大小索引），不再把整包资源逐个读回
  `ArrayBuffer`；保留 `pin`、LRU 刷新以及“元数据写入失败不把完整缓存误判为缺失”的语义。
- 自动预下载的暂停闸门（手动预下载、RTT 超阈值）改为状态变化事件驱动：进入时立即中止在途批次，解除时在半个静默窗口后恢复；
  RTT 走独立订阅，pong 仍不当作实时活动；协作式中止不再累加失败退避。
- 自动预下载不再把 `partial` / 404 跳过项当成完成：校验后仍缺失的项进入 deferred 尾队列，活动项继续排空；
  deferred 逐项重试并沿用失败退避，活动队列与 deferred 都清空才置 `satisfied`；失败的 deferred 项轮转到队尾，
  避免坏项挡住健康同伴。普通批次异常仍整批退避，避免全局存储/网络故障扫遍目录。
- 自动预下载启用单项校验隔离：某一项响应长度或 SHA-256 与目录不符时只跳过该项，健康同伴在同一批继续完成并落库，
  坏项经 deferred 退避重试；手动预下载不启用该模式，仍向用户报校验错误。网络错误、非 404/410 的 HTTP 错误与
  存储/配额错误仍按整批退避处理。
- 主机静态根存在完整、自洽的新版渲染器核心（`rs_gsw_wasm_client.js`、`rs_gsw_wasm_bg.wasm`、`core-build`）时，
  经典与新版资源目录都会以 `?build=<rs_core_tree>` 列出这三项；手动“预下载新渲染器资源”和自动预下载均可缓存它们。
  `basis-worker.js` / `basis_transcoder.wasm` 因由 worker 原生取文件、绕过 IndexedDB 包装层，暂不列入。
- 新渲染器弱网恢复：核心加载超时预算调大到 90s、WebTransport `auto` 打开超时从 3s 调大到 10s；非超时类核心加载失败在点“重试”
  时可真正恢复而不再必须刷新整页；对网络瞬断类失败加有上限退避的自动重试阶梯，并保留页面级常驻的最近失败原因与卸载前统计快照。
- 经典场景流控 ACK 超时改为按实测平滑 ACK 间隔自适应（3 倍平滑值夹在 350ms–1500ms，无样本时仍 1500ms）；顺序结构增量 `orderPatch`
  改为自检重放通过且序列化后严格小于全量 `orderedIds` 时优先采用（上限 512 个变更父节点），减少大结构变动时全量数组回退。
- 默认公共 Website/PWA 地址改为 `https://sts2.flandretiamat.dpdns.org`（同时作用于 Website 二维码链接、`app-boot.json` 来源许可与 WebSocket Origin 白名单，`COUCHCOOP_WEB_ORIGIN` 仍可覆盖）。
  访问该地址的公共引导页 `#boot` 和完整客户端壳都会显示可关闭的 PWA“下载安装到主屏幕/桌面”引导：有原生安装事件时一键调系统安装框，
  不可用时给出 iOS Safari“分享→添加到主屏幕”、安卓/桌面浏览器菜单或微信内置浏览器先转系统浏览器等对应手动步骤（关闭后 24 小时内不再自动弹出）。
- HTTPS 证书自动续签：续签脚本（`renew.ps1` / `renew.py`）覆盖域名 Let's Encrypt 证书（`%LOCALAPPDATA%\CouchCoop\https\server.pem`）、
  `secure-cert` 的 `*.my.local-ip.co` 安全源缓存（拉取上游新证、校验私钥匹配与签发中间证书后原子写入）以及 Direct-IP 本地 CA 叶子证书
  （保持 CA 不变重签叶子，手机已装根证书不受影响）。域名与 Direct-IP 默认 30 天到期窗口才重签（手动脚本加 `-Force` / `-ForceDirectIp` 可强制），
  支持 `-DryRun` 纯内存预演。Mod 在每次窗口模式主机启动约 20 秒后自动静默运行一次脚本（隐藏 PowerShell、Bypass 策略、无窗口不弹 UAC、无轮询、
  5 分钟超时收尾、游戏退出时清理子进程，不阻塞游戏线程；日志写入 `%LOCALAPPDATA%\CouchCoop\https\renew-last.log`），续签生效新证书在下次启动加载，
  设置 `COUCHCOOP_CERT_AUTO_RENEW=0` 可关闭启动自动检查。

预下载只涵盖主机当前已有的目录。尚未生成的场景资源仍需首次下载，游戏状态和操作始终需要连接主机。
浏览器缓存按协议、域名、端口隔离；切换座位路径可复用匹配资源，切换 HTTP/HTTPS 或入口域名则需另建缓存。

主要位置：[前端定制模块](frontend/src/custom/)、[主机定制模块](src/CouchCoop.Mod/Custom/)。
代表提交：`9119d1c`、`e778d57`、`afb437e`、`2253049`、`5881da0`、`cd5dd4c`。

## 2. 流量面板与省流设置

- 增加可拖动的流量悬浮面板，记住位置，并可恢复默认位置。
- 显示 HTTP、WebSocket 上下行、缓存命中次数与读取量，以及滚动传输速率；支持重置统计。
- 提供一键省流设置：默认设为 12 FPS，并组合启用静态背景、角色/粒子冻结、静态着色器等选项。
  另有更省流的 **4 FPS** 档位。
- 修正新渲染器省流设置中的角色冻结及装饰、粒子处理，使相应设置更一致。

统计为应用层估算，不包含运营商封装、重传或隧道开销；压缩连接中的 WS 统计为解压后载荷，不能直接当作实际账单流量。

主要位置：[TrafficOverlay.vue](frontend/src/custom/TrafficOverlay.vue)、[traffic.ts](frontend/src/custom/traffic.ts)。
代表提交：`1ae6a6a`、`2eb1c3e`、`8b3ac86`、`5881da0`。

## 3. 实例预启动、保留与管理

- 主机连接区域增加“预启动实例”和名称输入框，允许玩家加入前准备无头客户端。
- 后续调整为按人数预启动：预启动框输入**本次总人数（含主机）** `N`，自动准备 `N-1` 个无名匿名预启动实例
  （默认 4，上限随当前 lobby 槽位上限；复用已有匿名实例、缺多少启动多少，调小人数只关闭多余的未认领匿名实例）。
  未认领匿名实例不再出现在浏览器的加入候选玩家列表里；浏览器输入名称加入后才自动认领其中一个并绑定该名字，
  认领后按正常玩家实例显示。同名重复加入复用原实例，池耗尽后新名字才按需另起实例，与自起实例不重复。
- 可同时预启动多个实例；命名实例供同名玩家加入，匿名实例可供新玩家领取。
- 结束一局、放弃或保存退出后尽量保留实例待机，主机开启下一局时复用并重新加入。
- 增加运行实例列表，可单独关闭某个实例，保留其他实例。
- 增加运行实例改名：保留进程和座位，释放旧名称，使新名称可用于加入、重连。
  名称限 1–64 字符且不能重复；正在启动的实例会拒绝改名，浏览器本地保存的旧名字不会自动修改。
- 多次调整预启动条的宽度与位置，减少超出主机视口或遮挡连接区域的问题。

**当前界面问题：** 源码入口仍显示“关闭实例”，改名相关部分文案为字面问号。
虽然改名逻辑已实现，不能把提交说明中的“管理实例”视作当前实际按钮名称；在线昵称同步仍待实测。

主要位置：[CouchCoopPrewarmPanel.cs](src/CouchCoop.Mod/Custom/CouchCoopPrewarmPanel.cs)、
[HeadlessClientManager.Prewarm.cs](src/CouchCoop.Mod/Custom/HeadlessClientManager.Prewarm.cs)、
[实例会话模块](src/CouchCoop.Mod/Session/)。
代表提交：`afb437e`、`a9e3277`、`42f385d`、`babf173`、`bc2ec89`。

## 4. 弱网连接与画面恢复

- 经典场景流允许最多两个未确认帧，并增加流控与探测恢复，改善高延迟连接下的等待。
- 协调延长实例准备、首次联系、加入、重连、心跳、HTTP/TLS、流转发和预下载等超时，减少慢设备被过早断开。
- 加强断线恢复、浏览器恢复前台后的处理，以及新旧渲染器与定制流控的衔接。
- 设置中增加“刷新游戏画面”，重建接收器时保留座位。
- 新渲染器流结束后，等待主机会话确认超过 30 秒可回退经典渲染器。
- 调整结束回合按钮的位置同步，减少旧隐藏动画干扰显示。

上述画面恢复和按钮调整是针对故障的修复措施；偶发断开、按钮消失的根因尚未完全复现或确认，仍需实际对局验证。

主要位置：[镜像前端](frontend/src/mirror/)、[流扩展](frontend/src/stream-ext/)、
[服务端](src/CouchCoop.Mod/Server/)。
代表提交：`7ee0a32`、`2253049`、`96b6697`、`454a59b`、`cb47da5`。

## 5. IPv6 与可选域名 HTTPS

- 通配地址监听改为 IPv4/IPv6 双栈，二维码网络列表中的 IPv6 地址与网卡关联，确保可选择。
- 游戏内连接地址支持复制。
- 在主机使用默认通配绑定及首选端口 13337、且本机存在有效 PEM 证书时，可额外提供原生 **HTTPS 443**。
  HTTPS 启动成功后，二维码网络列表增加相应域名入口，HTTP 入口保留。
- 缺少有效证书或 443 无法监听时保留原有 HTTP 服务；本改动不提供 80 端口跳转，也不要求反向代理。

IPv6/HTTPS 仍要求客户端能够访问主机、网络规则允许连接。这里增加的是双栈与域名证书入口；
原项目已有的其他 HTTPS 能力不属于本次新增。HTTPS 也不替代原有访问控制，使用前应阅读
[安全说明](docs/security.md)。证书、私钥及个人网络配置不属于可分发的 Mod 内容。

主要位置：[HotReloadableBrowserServerHost.cs](src/CouchCoop.Mod/Server/HotReloadableBrowserServerHost.cs)、
[二维码界面](src/CouchCoop.Mod/HostUi/)。
代表提交：`ff24cfa`、`ee15f2a`、`c88e7be`。

## 6. Android 客户端外壳

- 增加 Android WebView 客户端，输入完整 HTTP/HTTPS 加入地址即可打开主机网页。
- 应用私有目录为匹配资源提供独立的 **512 MiB** 缓存，包括内容寻址渲染资源及带哈希的 JS/CSS。
- 跟随同源导航，沿用系统 HTTPS 证书校验；仍需连接主机取得状态与发送操作。

这是新增的可选外壳，不影响原有浏览器加入方式；原项目已有的其他原生座位客户端不应计作本分支新增。
Android 私有文件缓存与网页 5 GiB IndexedDB 缓存是两层不同缓存，清空方式也不同。

构建要求和限制见 [android/README.md](android/README.md)。代表提交：`9119d1c`。

## 7. 兼容性与开发维护

- Windows 实例启动时限制句柄继承，避免子进程继承主机网络套接字，影响实例退出与连接清理。
- 准备座位时同步主机的 `ModConfig` 配置目录，让依赖它的 Mod 继承当前配置。
- 补强实例退出、断开、资源清理和热重载交付；调整关联渲染仓库的依赖版本。
- 增加并维护缓存、压缩、实例管理、网络及恢复相关自动测试；修正 Windows 路径、
  Node 26 存储模拟和计时相关的前端测试兼容性。
- 增加 [custom-sync.ps1](scripts/custom-sync.ps1)，用于查看上游更新及显式选择变基。
  同步上游后仍需检查定制逻辑与依赖，不能把脚本执行成功视为兼容性验证。

代表提交：`db348f3`、`5d2644d`、`fafd3ae`、`5881da0`、`27a3223`。

## 8. 从原项目同步的内容

本分支还择取了上游修复，包括：手机端本地手牌动画与拖拽、目标定位、手机默认静态背景、
部分 GPU 的低延迟兼容、主机画面恢复、座位名称传递、其他 Mod 的网络通道与主机身份传递，
以及主机热键适配。这些是**上游同步成果**，不应全部描述为本项目独创改动。

`499f47f` 至 `81650aa` 的一组提交，在本地 `git cherry upstream/main HEAD` 中具有上游等价补丁；
`052da80` 则包含本分支同步保留的静态背景隐藏图层修正。分支未完整合并该上游快照的所有后续变更。

## 维护本文

### 后续修复：已加入玩家残留加载记录

自动预览主机画面的连接在停止观看或失去授权后撤销预览记录；正式加入会替换同一连接的预览，
避免把取消的预览保存成“正在加载游戏画面”的历史警告。保留协调连接及真正失败的诊断，
不按设备名称合并不同浏览器连接，不新增轮询。
源码入口：[ConnectionRegistry.cs](src/CouchCoop.Mod/Connections/ConnectionRegistry.cs)、
[CouchCoopWebSocketConnection.cs](src/CouchCoop.Mod/Server/CouchCoopWebSocketConnection.cs)。

### 后续增加：主机网络悬浮面板与旧座位恢复

- 主机游戏中增加可拖动、收起的“延迟 / 丢包”面板：后续精简为只按当前连接中的其他玩家逐行显示
  名称、延迟（ms）与丢包率（%，应用 ping 探测超时口径，`Missed/Samples`），有几个其他玩家就几行；
  同名去重，已断开页面不再占行，不再显示上下行流量或主机累计统计。
- 复用浏览器保留的主机 WebSocket，每 5 秒上报已有流量统计并做一次延迟回声探测，不另开连接。
  探测使用 10 秒期限，超时率统计最近 60 次完成的探测；浏览器隐藏时暂停，避免把后台休眠算作网络失败。
- **探测超时率不是 TCP 丢包率**；浏览器无法从 WebSocket 得到真实底层丢包率。
  流量来自浏览器应用层统计，涵盖渲染线程，WS 为解压后载荷，不含 TCP/TLS、重传等开销。
  这不是网卡或运营商计费统计。清空浏览器流量面板的统计不会清空主机累计，重连同一页面不会重复计数。
- 兼容旧版本浏览器和服务器：仅在主机会话声明支持后开始上报；座位及渲染连接不重复创建探测。
- `390a9dc` 修复读取多人存档时旧座位编号超出当前人数分配范围、导致原玩家无法重新加入的问题；
  恢复原身份时保留原编号，新名字的座位分配范围保持原限制。

源码入口：[HostNetworkOverlay.cs](src/CouchCoop.Mod/Custom/HostNetworkOverlay.cs)、
[HostNetworkMonitor.cs](src/CouchCoop.Mod/Custom/HostNetworkMonitor.cs)、
[hostNetworkReporter.ts](frontend/src/custom/hostNetworkReporter.ts)。

### 后续调整：降低对局中主机与座位的常态内存

- 浏览器音频改为**每次页面加载默认关闭**（忽略浏览器 localStorage 旧的 `audio: true`），当前页面仍可手动开启；
  音频私有 FMOD 渲染后端延迟到首个非缓存音效渲染才创建，最后订阅退出时释放内存 WAV 缓存（磁盘缓存保留）。
  跨局实例保留与自动重进逻辑保持不变。
- 普通（非 streaming）无头 mirror 座位的纹理像素驱逐在 VRAM 压缩格式之外加入 `Rgba8`（仍只限磁盘 `.ctex` 支撑的
  `CompressedTexture2D`，运行时 `ImageTexture` 不动）；可在启动前用 `COUCHCOOP_HEADLESS_RGBA_EVICT=off` 关闭。
- 场景增量合并器对上游每次新建的顺序数组直接持只读引用，不再按每个连接复制一份完整顺序数组。
- 场景合并器复用 volatile 投影：源节点 record 引用未变时直接共享 `ToVolatile` 投影结果，不再为每个观看连接、
  每次发送把每个节点克隆两份大 record（节点更新/删除/Full 时自动失效清理）。
- WebSocket 多片消息共用一个超时 `CancellationTokenSource`（逐分片重置 120s 超时）；session 的 `WithRenderStream`
  只计算一次；JSON 热路径（输入结果、pong、进度、HTTP JSON 响应等）直接 `SerializeToUtf8Bytes`，省去中间 UTF-16 字符串。
- 视觉冻结器的 4 个状态账本在已有 1 秒重扫中只清除**已销毁实例**的条目（不碰树外暂存节点），避免长开累积死 id；
  Spine 动画、静态背景、Geoclip 的共享烘焙改为按 `TaskCompletionSource` single-flight，单个等待者取消不再拆掉共享任务。

代表提交：`9eccdbdb`（音频）及本轮 `perf(memory)` 提交。
源码入口：[mirrorSettings.ts](frontend/src/mirror/mirrorSettings.ts)、
[AudioService.cs](src/CouchCoop.Mod/Audio/AudioService.cs)、
[HeadlessTextureImageEvictor.cs](src/CouchCoop.Mod/Session/HeadlessTextureImageEvictor.cs)、
[SceneDeltaCoalescer.cs](src/CouchCoop.Mod/Server/SceneDeltaCoalescer.cs)、
[CouchCoopSceneObserver.cs](src/CouchCoop.Mod/Server/CouchCoopSceneObserver.cs)、
[SingleFlightTasks.cs](src/CouchCoop.Mod/Server/SingleFlightTasks.cs)、
[FrozenNodeStates.cs](src/CouchCoop.Mod/Session/FrozenNodeStates.cs)。
### 连接面板残留、设置按钮文案与窗口主机画面恢复

- 设备面板同一玩家残留“正在加入”：新会话从旧会话手中接管同一槽位时（旧会话从槽位归属摘除处），同步调用
  `ConnectionRegistry.SupersedeSession` 退休旧会话已分配槽位但卡在加载画面的陈旧行；某个非空玩家名已有会话进入
  `Complete` 时，顺带收掉同名其他尚未完成的在途行（不隐藏正在并发冷启动的 6 步行，也不隐藏真实失败报告）。
  同时把 30 秒慢加载计时绑定到 socket 生命周期（不随 join 重试的 CTS 释放而失效），并补 `ObjectDisposedException` 收尾。
- `settings.redrawStream` 恢复中文“刷新游戏画面”及法/波/土/日/韩/俄/泰各目录的正常译文（不再显示 `??????`）；
  修复实例菜单重命名相关文案的 `????` 编码乱码。
- 设置面板 `SettingsHelpTip` 气泡改为 `pointer-events: auto` 并在点击气泡时关闭自身，杜绝手机上想关掉提示却穿透点到下层按钮（如刷新画面按钮）。
- 窗口主机宽屏画面及时还原：窗口主机的最后一个 render-stream 观众离开时立即 `Disarm` 恢复玩家原本的画面宽高设置，
  不再保留 90 秒宽屏宽限；若 native 拒绝 `Disarm`（可能不再回调 `Disarmed`），窗口主机也立即还原视口宽高设置（保留失败与未就绪发布标志）。无头座位的 90 秒宽限不变。
- 座位进程在转场/场景未挂载期间（如 SL 场景拆除时）于主线程执行输入前同步检查一次转场/场景有效性：不安全时直接丢弃本次输入并取消半截按压，
  不执行 `PlaceTarget` 或输入注入，避免往已销毁场景节点灌输入；纯事实读取，不加任何定时器或轮询。

代表提交：`41bd496f`。
源码入口：[ConnectionRegistry.cs](src/CouchCoop.Mod/Connections/ConnectionRegistry.cs)、
[CouchCoopWebSocketConnection.Join.cs](src/CouchCoop.Mod/Server/CouchCoopWebSocketConnection.Join.cs)、
[HeadlessClientManager.Allocation.cs](src/CouchCoop.Mod/Session/HeadlessClientManager.Allocation.cs)、
[RenderStreamSwap.cs](src/CouchCoop.Mod/Session/RenderStreamSwap.cs)、
[HostBrowserAccessGameSource.cs](src/CouchCoop.Mod/Runtime/HostBrowserAccessGameSource.cs)、
[BrowserInputExecutor.cs](src/CouchCoop.Mod/Protocol/BrowserInputExecutor.cs)、
[SettingsHelpTip.vue](frontend/src/mirror/SettingsHelpTip.vue)、[messages.ts](frontend/src/i18n/messages.ts)。

### 新渲染器 8 帧误降、心跳优先发送、面板 RTT、被取代旧连接退役与座位待机减负

- 新渲染器（render-stream）在席时不再因 1 秒无输入或旧 DOM 场景增量停发而把座位 `Engine.MaxFps` 降到 8：
  座位流呈现接管期间与流退出后 2 秒缓冲内保持基线帧率，若已处空闲降帧则恢复基线；纯 DOM 座位原逻辑不变。
- 心跳 `pong`、`session`、`host-access` 与输入/操作结果包走高优先级控制车道，在整条 WebSocket 消息边界插队，
  不再排在已积压的大场景帧后面；保持分片绝不交叉、场景 keyframe/delta 顺序与防饿死上限；浏览器 `t0` 精确回声不变，
  主线程 ping 在途期间合并重复/多余请求并修复退出拒绝入队时的闸门名额泄漏。
- 顶部流量框展开后显示当前 WS RTT 与 p50/p95（超过 120ms 标红并给出说明），复用已有网络探测不额外发高频 ping。
- 被新会话取代的旧会话：主机主动向其协调 socket 发送 `4001 seat-superseded` 关闭，仅退役旧连接、不影响新会话也不释放座位；
  被关闭的旧页面清掉自动重连目标与座位重试目标、取消 `holdSeatView` 等全部重试定时器并锁死自动重连/自动重进，
  退回选人页等待用户手动点选或输名字（仅手动 `submitJoin` 解锁；手动主动接管别人的座位完全保留且不受限制）。
- 晚高峰画面减负：render-stream 中继默认不再叠加第二层 `permessage-deflate`（原生事务已含 zstd），原样透传画面帧。
- 座位待机减负：座位断连或待机且空闲 ≥5 秒、未在推流时执行一次节流 GC 与 Windows 工作集软归还（可用
  `COUCHCOOP_SEAT_MEMORY_CLEANUP=off` 关闭），不改变跨局保留实例数与任何画面画质。

代表提交：`598f5e01`。
源码入口：[CouchCoopHeadlessVisualSuspender.FpsThrottle.cs](src/CouchCoop.Mod/Session/CouchCoopHeadlessVisualSuspender.FpsThrottle.cs)、
[CouchCoopWebSocketConnection.Send.cs](src/CouchCoop.Mod/Server/CouchCoopWebSocketConnection.Send.cs)、
[CouchCoopWebSocketConnection.Supersede.cs](src/CouchCoop.Mod/Server/CouchCoopWebSocketConnection.Supersede.cs)、
[MirrorApp.vue](frontend/src/mirror/MirrorApp.vue)、[TrafficOverlay.vue](frontend/src/custom/TrafficOverlay.vue)、
[RenderStreamRelay.cs](src/CouchCoop.Mod/Server/RenderStreamRelay.cs)、
[SeatMemoryHygiene.cs](src/CouchCoop.Mod/Custom/SeatMemoryHygiene.cs)。

### 玩家加入/新渲染器/网络关联自动诊断记录

- 新增 `PlayerDiagnosticsLog`（位于 `Custom/`，主程序集单一实例）：自动记录玩家加入失败（服务端 `joinRejection`
  各错误码、加入中 socket 断开、并发重复 join、面板 30 秒慢加载警告、其余连接 `Fail` 错误码）、新渲染器停止
  （座位 `RenderStreamSwap` 进入 `failed` 与捕获异常结束 `StreamEnded`、浏览器 `client-view-error` 渲染失败，以及浏览器
  新渲染器上下文 `stopped` 变化时经 `client-diag` 消息上报的停止原因）。
- 房主进程每 10 秒（`COUCHCOOP_NET_TIMELINE_INTERVAL_MS` 可调，3–120s）把内存中的网络状态写进 `timeline-YYYY-MM-DD.jsonl`
  （各设备 RTT、未应答计数、收发 KiB/s、在线浏览器数与连接各阶段计数、工作集内存），不读取游戏场景树。
- 每次事件写 `incidents-YYYY-MM-DD.jsonl` 且自带事发前最近 30 条网络历史；对加入失败、非主动渲染器停止等重要事故额外生成
  `incident-*.md` 中文报告（含网络时间线表格与常见原因说明）。`.md` 同类 30 秒节流、最多保留 200 份；日志保留 14 天。
- 默认输出目录为 `%APPDATA%\SlayTheSpire2\couch-coop\player-diagnostics`（可用 `COUCHCOOP_PLAYER_DIAGNOSTICS_DIR` 覆盖；
  公开代码不含个人绝对路径，本机通过目录联接指向工作区的“玩家连入报错”文件夹）。文件 I/O 在后台队列执行、失败只节流告警。

代表提交：`8c6f7f38`。
源码入口：[PlayerDiagnosticsLog.cs](src/CouchCoop.Mod/Custom/PlayerDiagnosticsLog.cs)、
[CouchCoopWebSocketConnection.Join.cs](src/CouchCoop.Mod/Server/CouchCoopWebSocketConnection.Join.cs)、
[CouchCoopWebSocketConnection.Receive.cs](src/CouchCoop.Mod/Server/CouchCoopWebSocketConnection.Receive.cs)、
[ConnectionRegistry.cs](src/CouchCoop.Mod/Connections/ConnectionRegistry.cs)、
[RenderStreamSwap.cs](src/CouchCoop.Mod/Session/RenderStreamSwap.cs)、
[mirrorClient.ts](frontend/src/mirror/mirrorClient.ts)、[useMirrorRenderer.ts](frontend/src/mirror/mirrorApp/useMirrorRenderer.ts)。

### 浏览器端自动化测试桥（仅 `?agent=1` 启用）

- 新增 `agentBridge.ts`：仅当页面 URL 带 `?agent=1` 时挂载 `window.__couchAgent`，普通页面完全不挂载。
  单页应用内加入座位或切到房主镜像时桥持续存活并读取当前 `activeClient`。
- 桥只读浏览器已持有的状态（会话/屏幕类型、房间角色与可加入状态、渲染器状态、连接权限与精简可交互节点中心坐标），
  点击/按键/滚轮/拖拽全部走与真人完全相同的 `sendInput` 真实输入通道（附当前流呈现 epoch/revision），不走游戏语义动作；
  `join`/`joinRow`/`viewHost` 复用列表手动提交的 `submitJoin` 入口。

代表提交：`814d9b19`。
源码入口：[agentBridge.ts](frontend/src/mirror/agentBridge.ts)、[MirrorApp.vue](frontend/src/mirror/MirrorApp.vue)。

增加、删除或改变定制功能时同步更新本文件，并保留代表提交和源码入口。
对比上游时同时检查提交与补丁等价关系，避免把择取同步误算为独立功能；部署状态与待办写入工作区交接文档。
