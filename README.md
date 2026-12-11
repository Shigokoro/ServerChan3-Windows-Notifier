# ServerChan3-Windows-Notifier

> 把 [Server酱³](https://sc3.ft07.com/) 的推送变成 **Windows 原生通知**（进通知中心），点击通知打开**本地详情窗口**——按标签分类、可标记已读/未读、可清理，**不跳浏览器**。

**单个 exe，无第三方依赖，常驻内存约 35 MB。**

![界面预览](ui-preview.png)

> 当前版本的真实界面截图（Windows 11 / 125% 缩放）；图中数据为演示用合成数据。

## 特性

| 能力 | 说明 |
|---|---|
| 后台同步 | 固定 15 秒增量拉取（官方 App 用系统推送、无可配置间隔，故不设间隔项）；**睡眠恢复 / 解锁 / 打开详情窗口时再立刻同步一次** |
| Max 接收 | 邮箱验证码登录 **Server酱 Max**（与 SC3 SendKey **二选一**），token 用 DPAPI 加密存本机，按 `after_id` 增量同步；超出 72 小时中转窗口时明确提示 |
| 会员与用量 | 只读展示会员等级、到期时间、今日发送额度、中转保留时长、Key / 设备数 —— **不含任何充值或购买入口** |
| 原生通知 | WinRT toast，可带 `[标签]` 前缀，点击打开详情 |
| 详情窗口 | 左侧标签分类（带条数）/ 未读筛选 / 列表正文预览；右侧**通知内容卡片**（标题 · 时间 · 标签 · 正文，卡片内滚动） |
| 正文结构化 | 自动从正文里认出**小节标题 / 键值 / 列表 / 表格 / 代码块 / 引用**，按小节排成小卡片；`卡片 / 原文` 一键切换（默认卡片） |
| 指标可视化 | 百分比与温度画成**进度条**（按阈值变色：正常 / 偏高 / 报警），状态词（成功 / 失败 / 已连通）带彩色圆点 |
| 正文链接 | 网址与 `[文字](链接)` 直接标在正文里：主题色 + 下划线、悬停手型、点击用默认浏览器打开；超长网址自动缩成简短文本（`example.com/a/b…`），不再另设链接区 |
| 已读未读 | 未读=白字+圆点，已读=灰字；支持全部已读 |
| 清理 | 删除当前 / 清理已读 / 全部清理（带确认，只删本机记录） |
| 手动同步 | 详情窗口工具栏左侧的 ⟳ 一键立刻拉取并刷新列表；托盘菜单 / `GET /sync` 同样可用 |
| 托盘常驻 | 打开详情 / 立即同步 / 全部已读 / 设置 / 退出 |
| 本地投递 | `POST /notify`，任何程序都能弹通知（默认只监听 127.0.0.1） |

## 快速开始

1. 从 [Releases](../../releases) 下载 **`WinPushReceiver.exe`**（就一个文件）
2. 双击运行 —— 无窗口，托盘出现图标
3. 右键托盘图标 → **设置** → 二选一：
   - **推荐**：填 Server酱 Max 邮箱 → 「发送验证码」→ 填验证码 → 「登录」（登录令牌用 Windows DPAPI 加密存在本机，登录后不再显示账号与验证码输入框）
   - **兼容通道**：展开「旧版兼容：Server酱³ SendKey」，粘贴 [sc3.ft07.com/sendkey](https://sc3.ft07.com/sendkey) 的账号主 SendKey → 保存并同步

程序的数据与配置保存在**它自己所在的目录**（便携式）：换目录不会带走数据。

## 自行编译

只需系统自带的 csc（无需 Visual Studio / SDK / NuGet）：

```powershell
.\build.ps1
```

## 用法

```text
WinPushReceiver.exe                                   # 常驻（自启/计划任务用）
WinPushReceiver.exe --show "winpush://show?id=<id>"   # 打开详情（点通知走这里）
WinPushReceiver.exe --settings                        # 设置窗口
WinPushReceiver.exe --cleanup                         # 清理弹窗
```

本地 HTTP 接口：`POST /notify`（`title`/`body`/`url`/`tags`，支持 JSON 与表单）、`GET /notifications?limit=N`、`/show?id=`、`/settings`、`/sync[?full=1]`、`/reload`、`/health`、`/cleartoasts`（只清本应用的通知）。

## 配置

`PushReceiver.ini`（就在 exe 旁边，也可用设置窗口改）：

```ini
listen=127.0.0.1   # 0.0.0.0 = 局域网（必须设 token；token 为空时自动退回 127.0.0.1）
port=8765
token=             # HTTP 接口鉴权：非空时**所有**路由都要带 X-Token 头或 ?token=
click=window       # 点通知：window=本地窗口 / url=直接打开链接
sendkey=           # Server酱³ 主 SendKey（sctp 开头）
poll=1（后台自动同步开关）
firstrun=import    # 首次同步：import=只弹最新一条 / all / skip
toast_tag=1        # 通知标题显示 [标签]
source=auto        # auto=有 Max token 就用 Max，否则用 SC3；可强制 sc3 / scmax
scmax_email=       # Server酱 Max 登录邮箱（token 另存为加密文件，不写进 ini）
```

容量上限：`POST /notify` 请求体 256 KB（超出返回 413）· 单条正文入库 20,000 字符（超出截断）· 通知记录保留最近 2,000 条（按条数裁剪，不再按文件大小一刀切）。

数据文件（同目录）：`notifications.jsonl` 通知记录 · `read.txt` 已读 · `seen.txt` 已同步 id（**删掉会重新导入最近 100 条**）· `PushReceiver.log` 日志 · `scmax.token` Max 登录令牌（Windows DPAPI 加密，只能由当前用户本机解开）· `scmax.state` Max 增量同步游标。

## 工作原理

- **发送**走 Server酱 官方接口，本项目不改动它。
- **接收（SC3 通道）**：`POST bot.ftqq.com/login/by/sendkey` 换 token → `GET /sc3/push/index` 分页拉取。非官方公开文档，可能变更。
- **接收（Max 通道）**：`api.max.ft07.com` 的 `POST /api/v1/auth/otp/send|verify` 登录 → `GET /api/v1/messages/sync?after_id=N` 增量拉取（`has_more` 翻页，`retained_since` 判断是否超窗）。这是官方 App 内部使用的**非公开接口**，本文档站未收录，只用于个人在本机接收；任何一步失败都会在日志与设置页显示，并可回退到 SC3 通道。
- 服务端只保留约 **72 小时**消息，超窗无法取回；Max 的服务端同样只做 72 小时中转，长期存储在其 App 本机。

## 免责声明

1. 接收接口非官方，可能失效；本项目与 Server酱官方无关。
2. SendKey 是账号级凭据，明文保存在本机 ini 中；Max 登录令牌用 DPAPI 加密存于 `scmax.token`。请勿分享，泄露后请到官网重置 / 退出登录。
3. 默认只监听 `127.0.0.1`。若改成 `0.0.0.0` **却没设 token**，启动时会自动退回 `127.0.0.1` 并在日志说明——因为 `token` 未设置时 HTTP 接口对同网段是开放的。
3. 仅支持 Windows（需 .NET Framework 4.8，Win10/11 自带）。
4. 按 MIT 协议“原样”提供，不承担使用后果。

## 致谢

- [Hurk1n/ServerChanDesktop](https://github.com/Hurk1n/ServerChanDesktop) —— 其逆向笔记公开了收件箱接口的线索。
- [Server酱](https://sc3.ft07.com/) —— 推送服务本体。
- [DeepSeek](https://www.deepseek.com/) —— 代码/界面/文档在 **DeepSeek Harness** 中与 DeepSeek 模型协作完成。

## 许可

[MIT](LICENSE)
