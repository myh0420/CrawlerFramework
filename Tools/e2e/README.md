# 仓库自带的 UI 断言脚本

这目录里的脚本验的是"页面到底有没有把判定接到 DOM 上"，以及"断开 / 高分屏 / 窄屏这类环境变化下，
界面说的是不是真话"。它们不在 `dotnet test` 里，因为需要真起一个后端和真跑一个浏览器。

判定的**纯逻辑**部分（按钮矩阵、进度条形态、同行合并）在 `CrawlerMonitor/wwwroot/js/console-state.js`，
由 `node --test` 在仓库根跑，CI 的 `Test frontend logic` 步骤就是它。

## 前置

1. 有一个跑着的后端（`CrawlerMonitor.exe`），默认 `http://127.0.0.1:5180`；
2. 后端配置里填了能抓到的种子（脚本要走 `Idle → Running → Paused → Resume → Stopping → Done`）；
3. 一个 Chromium 内核浏览器：
   - `-ChromePath <exe>`，或
   - 环境变量 `CRAWLER_E2E_CHROME`，或
   - 装了 Playwright 的 chromium / 本机 Chrome / Edge（脚本会自己找）

## 脚本

| 脚本 | 验什么 | 典型用法 |
| --- | --- | --- |
| `assert-states.ps1` | 首页控制区六个状态：按钮可用性、进度条 `data-state` 与文案、连接徽标、内联矩阵是否已移除 | `.\assert-states.ps1 -Port 9333 -Skin comic` |
| `reconnect-probe.ps1` | 连接生命周期三种断法（见下） | `.\reconnect-probe.ps1 -Mode kill -BackendExe ..\..\CrawlerMonitor\bin\Debug\net9.0\CrawlerMonitor.exe` |
| `viewport-probe.ps1` | 高分屏（dpr）与窄屏布局 | `.\viewport-probe.ps1 -Width 1440 -Height 900 -Scale 1.5` |
| `merge-and-timeout.ps1` | ① 同一 URL 先成功后失败时的合并行为；② `serverTimeout` 与"静默断感知时间"的因果（`-TimeoutMatrix` 可给多点） | `.\merge-and-timeout.ps1 -BackendPid (Get-Process CrawlerMonitor).Id -TimeoutMatrix 8000,15000,25000` |
| `reconnect-cadence.ps1` | 重连节拍：档位是否走完才落 `offline`、之后是否每 5 秒再试 | `.\reconnect-cadence.ps1 -BackendPid <pid> -BackendExe <exe> -BackendWorkDir <dir> -ObserveSeconds 100` |
| `shell-dpr.ps1` | 桌面壳 WebView2 内的 `devicePixelRatio`（1 / 1.5 / 2），截图真实像素与横向溢出 | 先设 `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--remote-debugging-port=9222` 起壳，再 `.\shell-dpr.ps1 -CdpPort 9222` |
| `shell-probe.ps1` | 桌面壳内的同一批断言（是否同一份 `console-state.js`、徽标、按钮矩阵、进度条、能否截图） | 同上，`.\shell-probe.ps1 -CdpPort 9222` |
| `shell-dpi-identity.ps1` | 壳的内核版本、进程 DPI 感知、窗口 DPI 上下文（是不是 PerMonitorV2）、本机 DPI | 同上，`.\shell-dpi-identity.ps1 -CdpPort 9222` |
| `minimized-cadence.ps1` | 窗口最小化（收进托盘）后的重连节拍：页面是否被判 hidden、档位是否照走、"5 秒再试"有没有被降频 | `.\minimized-cadence.ps1 -BackendPid <pid> -BackendExe <exe> -BackendWorkDir <dir> -ObserveSeconds 420` |
| `config-print-pages.ps1` | Config 页 8 个页签各出一份真 PDF，断言每个都只占 1 页（"纸上多一张白纸"这类问题只有真 PDF 才现形） | `.\config-print-pages.ps1 -Port 9355 -OutDir D:\Work\_run145\repo-run` |

`reconnect-cadence.ps1` 的观测点选在链接徽标 `#linkState` 的 `data-state` 上，**不要改成数 WebSocket**：
SignalR 每次重连先走 HTTP `negotiate`，`negotiate` 失败就根本不会建 WebSocket，数出来永远是 1 条。
这条在 143 项里踩过一次（100 秒只数到 1 条，三条断言全 FAIL）。

`minimized-cadence.ps1` 的 `-ObserveSeconds` 默认 100 秒够看档位，但要验「隐藏 5 分钟后会不会被降频到 1 次/分钟」
必须给到 420 秒以上 —— 144 项实测 420 秒内 59 次间隔全是 6 秒，没降频；另外隐藏态下的"5 秒"实测是 6 秒
（隐藏页定时器被放宽到 1 秒粒度），首次落 `offline` 也从 62 s 变成约 66 s。

`shell-dpi-identity.ps1` 里查 DPI 上下文**必须用 `GetWindowDpiAwarenessContext(hwnd)`**。写成
`GetThreadDpiAwarenessContext()` 会拿到本脚本那个 PowerShell 线程的上下文（Unaware），于是把
PerMonitorV2 的壳误判成不是 V2 —— 144 项第一次就是这么错的。

`config-print-pages.ps1` 数页数用的是 PDF 里的 `/Type /Page` 对象数，不依赖第三方库。
两个注意点：① `Page.printToPDF` 在部分内核上会**挂死且不返回**，所以这个脚本要由外层带超时启动
（`Start-Process pwsh … ` + `Wait-Process -Timeout`），不要在会话里直接前台等；
② 点完页签必须等 **2.6 秒**再打印 —— bootstrap 的 `.fade` 要等 `transitionend` 才补 `show`，
无头渲染不推进过渡，只等 900ms 会拿到「有 active、没 show」的中间态，打出来是空白页。

`reconnect-probe.ps1` 的三种模式代价不同，验的东西也不同：

- `-Mode kill`：杀进程。TCP 立刻 RST，传输层当场感知，预期 1 秒左右切"重连中"；
- `-Mode silent`：挂起进程（`NtSuspendProcess`，socket 不断、只是不响应），等价于拔网线 / 路由黑洞，
  只能等 SignalR 的 server timeout（默认 30 秒）—— **这才是真实网络故障的延迟**；
- `-Mode exhaust`：断开后一直不重启，等自动重连档位 `[0,2,5,10,15,30]` 全耗尽 → `onclose` → 5 秒后再连。

## 注意

- `simulate`/`silent` 模式会挂起后端进程，脚本在 `finally` 里兜一次 `NtResumeProcess`；手工中断时请自己确认进程没被留在假死状态。
- 每个端口用一次就换：同一个 `-Port` 重跑前脚本会清掉自己的 `cdp-<port>` profile 目录，但**同一个端口同时只能有一个浏览器**。
- 截图落在 `-OutDir`（默认 `%TEMP%\crawler-e2e\out`），断言明细同时写 `assert-*.txt`。
- 这些脚本**不进 CI**：它们要真后端、真浏览器、真种子站点，跑起来几十秒到两分钟，不适合每次 push 都跑。
