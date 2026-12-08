# LyricCast Step 9.1 调查报告：配对 UI 可行性

调查环境与版本（均来自本机实际安装/编译产物，不是网络文档）：

| 项目 | 实际值 | 证据 |
| --- | --- | --- |
| 宿主 | BetterLyrics 1.3.563.0（Store 包 `37412.BetterLyrics_1.3.563.0_x64__rd1g0rsrrtxw8`） | `Get-AppxPackage` |
| 已安装 SDK 程序集 | `BetterLyrics.Sdk.dll` ProductVersion `1.0.3+02af6ff4...` | 文件版本信息 |
| 插件项目引用的 SDK | 通过 `HostAppDir` 指向上述已安装目录（`LyricCast.Plugin.csproj`） | 编译产物 |
| 本机 UI 文化 | `zh-CN` | `CultureInfo.CurrentUICulture` |
| 宿主进程运行时 | .NET 10.0.10，WinUI3（MSIX） | 探针日志 `host process ... runtime=10.0.10` |
| 源码参考 | 本地 BetterLyrics 仓库 HEAD `87028ff`（比已安装 SDK 新） | `git log` |

> 说明：仓库源码比已安装 SDK 新，因此下面凡是关于“SDK 有哪些类型/成员”的结论，都另外用反射在**已安装的 `BetterLyrics.Sdk.dll`** 上核对过；凡是关于“宿主会怎么渲染/刷新”的结论，都标注了源码位置，并在真实宿主中做了可复现实验。

---

## 1. SDK 设置类型调查

### 1.1 类型清单（已安装程序集反射核对）

`BetterLyrics.Sdk.Models.SettingsSchema` 下只有 5 种具体类型 + 1 个基类：

| 类型 | 成员 | 说明 |
| --- | --- | --- |
| `SettingDef`（abstract） | `Key`、`Header`、`Description`、`Value` | 纯 POCO |
| `TextSettingDef` | `+ IsPassword: bool` | 没有独立的 `PasswordSettingDef` 类型 |
| `BoolSettingDef` | 无新增成员 | |
| `NumberSettingDef` | `Min`、`Max`、`Step` | |
| `ChoiceSettingDef` | `Options: List<string>` | |
| `ActionSettingDef` | `ButtonText: string`、`Action: Action<string>` | **同步 void 委托** |

关键点（反射确认）：

- 所有类型都**没有实现 `INotifyPropertyChanged`**（`GetInterfaces()` 为空）。
- `ActionSettingDef.Action` 的签名是 `Action<string>`（`System.Action`1`），返回 `void`，不是 `Func<Task>`。

### 1.2 设置字典的生成与渲染

宿主 `PluginBase<TConfig>.GetSettingDefDict()`（SDK）通过反射把 `Config` 的公共属性转成 `SettingDef`；`SettingBuilder.Bool/Text/Password/Number/Choice/Action` 会把 `loc[$"Settings.{Key}.Label"]` / `.Desc` 一次性取成字符串填进 `Header/Description`。

宿主渲染在 `BetterLyrics.WinUI3/Controls/PluginItemControl.xaml.cs`：

```csharp
private void RebuildItems()
{
    RootExpander.Items.Clear();
    if (PluginInfo == null) return;
    if (PluginInfo.IsEnabled)
    {
        var configDict = PluginInfo.Plugin?.GetSettingDefDict();   // 每次都重新问插件要
        foreach (var kvp in configDict) RootExpander.Items.Add(CreateSettingCard(kvp));
    }
}

case ActionSettingDef act:
    var btn = new Button { Content = act.ButtonText };
    btn.Click += (s, e) => act.Action?.Invoke(act.Key);           // UI 线程同步调用
    inputControl = btn;
    break;

return new SettingsCard { Header = def.Header, Description = def.Description, Content = inputControl };
```

`Header/Description` 在这里被复制进 `SettingsCard` 的属性，之后与 `SettingDef` 对象再无关联。

---

## 2. 动态文本支持情况

逐项回答任务 3.1：

1. **Label/Description 支持动态内容吗？**
   只能在“生成字典的那一刻”动态计算。`GetSettingDefDict()` 里写什么字符串，页面就显示什么；之后不会更新。没有模板、没有绑定、没有回调。
2. **是否存在只读文本 / 信息展示 / 自定义内容类型？**
   没有。只有 Bool / Text（可密码）/ Number / Choice / Action 五种控件，没有 Label/Markdown/Info 类只读展示。
3. **页面创建后插件能主动更新已显示内容吗？**
   不能。`SettingDef` 无 `INotifyPropertyChanged`，宿主也不保留对 `SettingDef` 的引用；修改 `Header` 对界面无影响。
4. **是否存在通知/绑定/刷新机制？**
   不存在面向插件的机制。`IConfigurator.OnConfigChanged` 事件在宿主里**没有任何订阅者**（全局搜索仅 `PluginConfigurator` 自己触发），改配置不会刷新 UI。
5. **修改 SettingDef 属性宿主页面会自动刷新吗？**
   不会（同上）。

**A 方案的一个变体（仅用官方 API 能做到的最大程度）**：在 `GetSettingDefDict()` 被调用时现生成一个配对码并写进 `Header`，界面会显示当时的码。但：
- 3 分钟有效期无法倒计时、到期不会变灰/消失；
- 重新生成后旧文本仍留在界面上；
- 用户必须关闭再打开设置窗口才能看到新码。
这与 Step9.1 要求的“当前动态配对码 + 有效期 + 重新生成”差距太大，判定为**不适合**。

---

## 3. ActionSettingDef 实际行为（真实宿主验证）

宿主源码（见 1.2）显示：点击 = 在 UI 线程同步调用 `Action(key)`，没有结果展示、没有刷新、异常会直接抛到 WinUI 点击事件里。

为验证“实际能做到什么”，用独立的探针插件 `LyricCast.HostProbe`（不修改正式插件）在真实宿主 1.3.563.0 中做了实验。探针：

- 显式重实现 `IPlugin.GetSettingDefDict()`，只返回一个 `ActionSettingDef`：
  `Header="Step9.1 探针"`、`ButtonText="打开本地页面"`、`Action = _ => OnProbeAction()`；
- `GetSettingDefDict` 每次被调用都写日志（用于观察宿主刷新时机）；
- `OnProbeAction` 记录线程，并尝试
  `Process.Start(new ProcessStartInfo("http://127.0.0.1:41234/") { UseShellExecute = true })`。

真实宿主结果（两次运行，均已重启宿主后复现）：

```text
# 运行 1：先进入“插件”分区（构建卡片），再点击 Action
[21:11:11.812] [T002] [settings] GetSettingDefDict 被调用 count=1 thread=T2
[21:11:11.819] [T002] [settings] GetSettingDefDict 被调用 count=2 thread=T2
[21:12:00.212] [T002] [action] 按钮被点击 count=1 thread=T2 isUiThread=True
[21:12:00.279] [T002] [action] Process.Start(UseShellExecute) 成功 pid=73944
# 点击后计数仍为 2（未刷新）

# 运行 2：关闭并重开设置窗口
[21:14:38.579] [T002] [settings] GetSettingDefDict 被调用 count=1 thread=T2
[21:14:38.581] [T002] [settings] GetSettingDefDict 被调用 count=2 thread=T2
[21:15:54.632] [T002] [settings] GetSettingDefDict 被调用 count=3 thread=T2
[21:15:54.633] [T002] [settings] GetSettingDefDict 被调用 count=4 thread=T2
```

结论：

1. **按钮能绑定插件方法**：是，点击后回调被执行。
2. **能执行异步方法吗**：委托是 `void`，宿主不会等待。可以写 `async void` 启动后台工作，但 UI 没有“执行中/完成”状态；异常会成为未观察异常。建议 Action 只做“立即完成”的事（如打开页面）或把耗时工作丢到后台并自行记日志。
3. **成功/失败反馈**：宿主不提供任何反馈控件（InfoBar/Toast/Dialog）。探针点击后界面无任何变化。失败只能写日志。
4. **执行后刷新设置页吗**：**不会**。点击后 `GetSettingDefDict` 计数仍是 2，没有增加。
5. **点击后显示动态配对码**：设置页内不可能；但 Action 内可以打开本机浏览器页面，把配对码显示在页面里——真实宿主已实测 `Process.Start` 成功（MSIX 宿主进程内同样可用）。

设置页实际渲染截图（真实宿主，探针卡片 + Action 按钮）：
[step9-settings-action.png](Tools/Step5Artifacts/step9-settings-action.png)

---

## 4. 设置页面生命周期与刷新能力（真实宿主验证）

源码事实：

- `PluginItemControl.RebuildItems()` 的触发点只有三处：
  1. `PluginInfo` 依赖属性变化（`OnPluginInfoChanged`）；
  2. 启用开关 `ToggleSwitch_Toggled`（切换插件启用状态）；
  3. 控件/列表项被重新创建（页面重建、ListView 虚拟化重新实例化）。
- 打开/关闭 `SettingsExpander` 不会重新取字典。
- 设置页使用 `SwitchPresenter` 切换分区，切换分区**不会**重建 `PluginManagerControl`（控件实例复用）。
- `WindowManagerProvider.OpenOrShowWindow<SettingsWindow>()`：窗口关闭时从 `_activeWindows` 移除；再次打开会 `new SettingsWindow()`（新页面、新控件）。

真实宿主实验（探针日志）：

| 操作 | `GetSettingDefDict` 累计次数 | 结论 |
| --- | --- | --- |
| 新窗口打开设置页，进入“插件”分区 | 1、2（一次页面加载触发两次） | 进入分区会构建卡片 |
| 在“应用外观与行为”和“插件”之间切换 | 仍为 1、2 | **同一窗口内切换分区不刷新** |
| 点击 Action | 仍为 2 | **Action 之后不刷新** |
| 关闭设置窗口后重新打开，再进入“插件” | 3、4 | **关闭再打开窗口会重新读取字典** |

补充结论：

- 插件**无法感知**设置页打开/关闭（没有事件）。唯一的“可观测信号”是 `GetSettingDefDict()` 被调用——插件可以在该方法里记录时间/计数，但这只是被调用，不代表页面可见。
- **没有官方的“刷新设置页”接口**。如果在按钮里改了配置，界面不会变；官方可行的刷新方式是用户关闭并重新打开设置窗口，或在同一窗口里切换插件启用开关（会重建卡片，但会重启插件，不实用）。
- 若要“原地刷新”，只能反射调用 `PluginItemControl.RebuildItems()` 或模拟 `PluginInfo` 变化，属于**非官方方案**，本阶段不建议采用。

---

## 5. 三种 UI 方案对比

### 方案 A：设置页直接显示动态配对码

| 维度 | 结论 |
| --- | --- |
| 官方可行性 | **不可行**。文本是构建时快照，无绑定/通知/刷新；无法倒计时，代码轮换后界面残留旧码 |
| 最短操作路径 | 优点成立，但前提不成立 |
| 需要非官方手段 | 若一定要原地刷新，需要反射/伪造 PluginInfo 变化，脆弱且不在支持范围 |

### 方案 B：设置页 Action 打开本地配对管理页面

| 维度 | 结论 |
| --- | --- |
| 官方可行性 | **可行，已实测**：Action 正常回调；`Process.Start(url, UseShellExecute=true)` 在真实 MSIX 宿主进程内成功启动默认浏览器 |
| 页面内容 | 完全自由：当前码、倒计时、重新生成、设备列表、撤销、二维码都可做 |
| 刷新问题 | 不存在（页面自己轮询/WebSocket 更新） |
| 权限隔离 | 管理页只允许回环地址（127.0.0.1 / ::1）访问；手机在局域网访问 `/admin` 一律 403 |
| 缺点 | 多一步“打开浏览器”；需要设计管理页与普通页的权限边界 |

### 方案 C：设置页只放静态说明 + Action

- 与 B 的差别只是“设置页是否有静态说明文字”。单独使用时**没有地方展示配对码**，因此只能作为 B 的补充，不能独立成立。
- 若用 `IGlobalToastProvider`（Core 的非 SDK 接口）弹 Toast 显示码，可行但属非官方依赖，且没有倒计时/设备管理。

### 推荐

**方案 B + C 的组合**：

```
LyricCast
设备配对
在电脑上打开配对页面，查看当前配对码并管理已配对设备。
[打开设备配对页面]
已配对设备：1（在配对页面管理）
```

- 设置页只放静态 `Header/Description` + 一个 `ActionSettingDef`（官方能力内 100% 可靠）。
- Action 内用 `Process.Start` 打开 `http://127.0.0.1:<Port>/admin`。
- 配对码、倒计时、重新生成、设备列表/撤销全部在本地管理页完成；管理页仅回环可访问。
- 不依赖任何宿主源码修改、不依赖反射。

---

## 6. 配对认证机制设计（本阶段只设计，不实施）

### 6.1 配对码

| 项 | 设计 |
| --- | --- |
| 生成 | `RandomNumberGenerator`（CSPRNG） |
| 格式 | 8 位，字母表 `23456789ABCDEFGHJKMNPQRSTUVWXYZ`（32 字符，去掉 O/0/I/1/L） |
| 空间 | 32^8 = 2^40 ≈ 1.1×10^12 |
| 有效期 | 180 秒 |
| 使用次数 | 一次性，成功即失效 |
| 轮换 | 重新生成/成功使用/过期后新码立即替换旧码 |
| 尝试限制 | 同一码最多 5 次失败；超过立即作废并轮换；按来源 IP 限速（如 10 次/分钟）；全局失败计数用于日志告警 |
| 存储 | **仅进程内存**（`PairingManager`），不写文件、不写日志、不放进 URL、不随 `.blp` 发布 |

对比现状（Step5/Step8 实现）：6 位数字、10 分钟、可用 5 次、**错误尝试不限次数**、且会明文写入插件目录的 `pairing-code.txt`。新设计需要替换这些行为（见第 10 节文件列表）。

### 6.2 设备凭证

| 项 | 设计 |
| --- | --- |
| 凭证 | 32 字节 CSPRNG，Base64Url（43 字符），每设备独立 |
| 服务端存储 | 只存 `SHA-256(credential)` + `deviceId` + `name` + `createdAt` + `lastSeenAt` |
| 设备端存储 | 浏览器：`HttpOnly` Cookie；不写 localStorage，不放进 URL |
| Cookie | `lyriccast_device=<credential>; HttpOnly; SameSite=Lax; Path=/; Max-Age=...` |
| Secure | 当前是局域网 HTTP，**无法设置 Secure**；这是已知风险（见第 7 节），不作为隐性假设 |
| 持久化 | `plugins/LyricCast.Plugin/devices.json`（只含摘要），原子写入；可选 DPAPI 加密 |
| 撤销 | 删除记录 + 立即关闭该设备的所有 WebSocket + 后续 HTTP 返回 401 |
| 上限 | 建议 8 台，超出时管理页提示先撤销旧设备 |

### 6.3 配对接口

| 接口 | 认证 | 说明 |
| --- | --- | --- |
| `POST /api/pair` | 无会话；必须携带有效配对码 | body `{ "code": "...", "deviceName": "..." }`；校验 Host/Origin/私网/JSON；成功后签发设备 Cookie，只返回 `deviceId/name`，不返回凭证明文 |
| `GET /api/devices` | **仅管理员（回环）** | 返回设备列表（id/name/createdAt/lastSeenAt），不含凭证或摘要 |
| `POST /api/pair/revoke` | 仅管理员 | body `{ "deviceId": "..." }`；删除记录并断开该设备 WS |
| `POST /api/pair/code` | 仅管理员 | 重新生成配对码，返回 `{ code, expiresAt }`（仅回环响应里出现） |
| `GET /admin` | 仅管理员（回环） | 管理页 HTML；非回环直接 403 |
| 现有 `GET /api/state` `/api/cover` `/ws` | 设备 Cookie（兼容期也接受旧 AccessToken） | 行为不变 |

配对流程：

```
管理页(回环) 生成/显示配对码
   ↓ 用户输入
手机 POST /api/pair {code, deviceName}
   ↓ 服务端校验：Host/Origin/私网/码有效/尝试未超限
签发 device credential → 只存摘要 → Set-Cookie(HttpOnly) → 返回 deviceId
   ↓
手机后续请求 /api/state /api/cover /ws 携带 Cookie
   ↓
管理页撤销 → 删除摘要 → 关闭该设备 WS → 后续请求 401
```

**管理员判定**：请求的 TCP 远端地址是回环（`IPAddress.IsLoopback`）**且** Host 校验通过，且管理类 POST 要求 `X-LyricCast-Admin: 1` 自定义头与 `application/json`（阻断跨站表单/简单请求）。普通设备凭证访问 `/api/devices`、`/admin` 一律 403。

**WebSocket 认证**：浏览器 WS 无法自定义头，使用握手时的 `Cookie`；服务端按摘要查设备。撤销时通过 `sessionId → deviceId` 映射立即 `Close/Abort`。

**不把长期凭证放 URL**：新流程只允许 Cookie；现有 `/?token=` 302 迁移在兼容期保留，迁移完成后移除。

### 6.4 兼容与迁移

1. 保留 `AccessToken` 作为**过渡期管理员/兼容凭证**：旧客户端仍可用，但新前端改用设备 Cookie。
2. `POST /api/pair` 成功后不再把静态 `AccessToken` 写进 Cookie（现在就是这么做的），改为设备凭证。
3. 已配对过的旧浏览器（Cookie 里是 AccessToken）在升级后被识别为“无设备”，需重新配对一次；这是安全升级的预期代价。
4. 现有禁用/卸载/停止逻辑（Step8）不需要改：设备表持久化，停止时清内存会话与配对码，重启后自动换新码。

---

## 7. 安全性与兼容性分析（逐项）

1. **配对码日志泄露**：新设计禁止写日志（只记录长度/失败次数）。**当前实现会把码写入 `pairing-code.txt`，必须删掉**。
2. **Referer 泄露**：新流程码只出现在管理页响应与手机 POST body，不进入 URL；管理页设置 `Referrer-Policy: no-referrer`。当前 `/?token=` 会让长期令牌进入浏览器历史和 Referer，应在迁移完成后移除。
3. **局域网暴力尝试**：32^8 空间 + 180s + 一次性 + 5 次失败即轮换 + 每 IP 限速，暴力可行度极低；仍需防“恶意耗尽尝试次数导致用户无法配对”（每 IP 配额 + 轮换后旧码立刻失效，属可接受 DoS）。
4. **CSRF**：设备 Cookie 用 `SameSite=Lax`；管理接口仅回环且要求自定义头 + JSON（跨站表单无法携带），配合已有 Origin 同源校验。`POST /api/pair` 本身不需要 Cookie，Origin 校验阻止网页跨站调用。
5. **DNS Rebinding / Host Header**：沿用现有 Host 白名单（端口一致 + 私网 IP/localhost/机器名）与 Origin 同源校验，管理接口额外限制回环。
6. **普通设备访问管理接口**：非回环 403；即使拿到设备 Cookie 也访问不了设备列表/撤销。
7. **撤销后旧 WebSocket**：设计为撤销即关闭对应会话；HTTP 每次请求按摘要验证，撤销后立即 401。
8. **插件停止时清理**：停止时清空内存配对码/尝试计数并关闭所有 WS；设备表保留在磁盘（不影响安全）。
9. **宿主重启后是否需要重新配对**：不需要（设备摘要已持久化）；配对码每次启动重新生成，符合“首次授权凭证不长期有效”。
10. **凭证持久化风险**：`devices.json` 只有 SHA-256 摘要，泄露文件无法直接冒充设备；仍建议限制文件权限、可选 DPAPI。设备 Cookie 在 HTTP 下可能被同网段嗅探，这是当前协议的最大残余风险（见下）。

**HTTP 与 Secure Cookie 的现实约束**：局域网 HTTP 无法设置 `Secure`；同网段攻击者可嗅探 Cookie。可选缓解（本阶段不实施）：
- 后续提供可选 HTTPS（自签证书/局域网证书），届时启用 `Secure`；
- 缩短设备凭证有效期并支持轮换；
- 在 UI 明确提示“仅在可信局域网使用”。

---

## 8. 最终结论（对应 Step9.1 第九节）

1. **能否直接在设置页面显示动态配对码？**
   **不能**（官方能力）。文本只在 `GetSettingDefDict()` 被调用时生成一次的快照；无绑定、无通知、无刷新。仅能做到“每次重建页面时显示当时生成的码”，无法倒计时/自动更新。
2. **能否通过 Action 按钮重新生成配对码？**
   **能执行**（Action 是任意同步委托），但结果**不会**出现在设置页；只能写进内存并让管理页/日志感知。
3. **配对码更新后能否刷新设置页？**
   **不能**。同一窗口内切换分区不重建（实测）；Action 后不重建（实测）；唯一官方刷新是关闭并重新打开设置窗口（实测计数 1,2 → 3,4）。没有官方刷新接口，反射刷新属非官方方案。
4. **如果不能，能否通过 Action 打开本地配对管理页面？**
   **能，已实测通过**：真实 MSIX 宿主进程内 `Process.Start("http://127.0.0.1:41234/", UseShellExecute=true)` 成功（pid 73944）。
5. **三种方案中哪个最适合 LyricCast？**
   **方案 B（+ 静态说明）**：设置页放静态说明与一个 Action，管理页仅在回环可访问，配对码/倒计时/设备管理都在管理页。
6. **采用推荐方案需要修改哪些文件？** 见第 10 节。
7. **是否存在必须依赖宿主源码或非官方反射的部分？**
   **不需要宿主源码，也不需要反射**。唯一“非官方”的依赖是“管理页只能由本机回环打开”这一自定策略，以及 Action 内启动浏览器；两者都在现有公开能力内。若坚持“设置页内嵌动态码”，才需要反射/伪造宿主状态（不建议）。

---

## 9. 方案实施后的用户体验（设计稿）

```
BetterLyrics → 设置 → 插件 → LyricCast
  设备配对
  在电脑上打开配对页面，查看当前配对码并管理已配对设备。
  [打开设备配对页面]
  已配对设备：1
```

点击后浏览器打开 `http://127.0.0.1:41234/admin`：

```
LyricCast 设备配对
当前配对码：A7K9-P2MX        有效期 02:45   [重新生成]
在手机 LyricCast 页面输入以上配对码
已配对设备
  iPhone · 最近使用 2 分钟前   [撤销]
  iPad   · 最近使用 1 天前     [撤销]
```

手机端：首次访问若没有有效设备 Cookie，显示配对输入框（现有 UI 已有此结构，只需改为设备凭证）。

---

## 10. 需要修改的文件列表（下一阶段实施，本阶段未改）

**网络层（LyricCast.Server）**

| 文件 | 计划修改 |
| --- | --- |
| `PairingManager.cs`（新增） | 8 位码生成/轮换/过期/尝试限制；线程安全；只在内存 |
| `DeviceStore.cs`（新增） | 设备摘要持久化（`devices.json`，原子写、可选 DPAPI） |
| `LyricCastServer.cs` | 新增 `/admin`、`/api/devices`、`/api/pair/code`、`/api/pair/revoke`；`POST /api/pair` 改为签发设备凭证；`IsAuthorized` 增加设备摘要解析；管理员回环判定；撤销时关闭对应 WS；删除配对码写文件 |
| `wwwroot/admin.html`（新增） | 管理页：码/倒计时/重新生成/设备列表/撤销；`no-referrer` |
| `wwwroot/index.html` | 配对 UI 改为“设备凭证 Cookie + 配对码”；移除 `?token=` 长期用法 |
| `docs/HTTP_API.md`、`docs/WebSocket_Protocol.md` | 同步接口与认证说明 |

**插件层（LyricCast.Plugin）**

| 文件 | 计划修改 |
| --- | --- |
| `Plugin.cs` | `GetSettingDefDict` 增加静态说明 + `ActionSettingDef`（打开 `http://127.0.0.1:<Port>/admin`）；删除 `WritePairingCodeFile` |
| `PluginRuntime.cs` | 暴露管理页 URL / 重新生成入口；去掉配对码文件回调；停止时清空配对状态 |
| `Config.cs` | 视需要增加设备表路径/设备上限（不新增用户可见设置） |
| `Langs/*.json` | 新增 Action 的 Header/Desc/Button 文案（现有 19 个语言文件） |

**测试与文档**

| 文件 | 计划修改 |
| --- | --- |
| `Tools/LanServerProbe/Step5SecurityProbe.cs` | 配对码规则（8 位/3 分钟/一次性/尝试限制）与新接口用例 |
| `Tools/ClientProbe` | 支持 `--pair` 新流程与设备 Cookie |
| `LyricCast_Step9_*.md` | 实施与验证报告 |

---

## 11. 对现有功能的影响

1. **现有配对码行为变更**：6 位/10 分钟/5 次 → 8 位/3 分钟/一次性；`pairing-code.txt` 删除；旧测试用例需更新。
2. **Cookie 语义变更**：从“静态 AccessToken”变为“设备凭证”，已配对浏览器需重新配对一次。
3. **`/?token=` 迁移**：兼容期保留，之后移除（长期凭证不再进 URL）。
4. **设置页**：只新增静态说明与一个 Action，不改动 Port/Token/客户端数等既有设置。
5. **不影响**：快照 DTO、歌词/封面接口、逐字高亮、WebSocket 消息格式与前端渲染。
6. **管理页权限**：仅回环，手机访问 `/admin` 会 403；这是有意为之。

---

## 12. 尚未解决的问题

1. **HTTP 下无法 `Secure` Cookie**：同网段嗅探风险需要用户知悉；是否引入可选 HTTPS 未定。
2. **管理员=回环**的信任边界：本机任意进程都能调用管理接口（无 OS 级鉴权）；对局域网歌词工具可接受，但需要写入文档。
3. **Action 打开浏览器**只在当前机器/默认浏览器验证过一次；无默认浏览器、企业策略拦截等情况未验证，需要 fallback（例如同时把 URL 复制到剪贴板或在日志输出）。
4. **设备命名/上限**：默认名（浏览器 UA 推断？）与上限策略未定。
5. **旧 AccessToken 的最终去留**：作为管理员凭证还是完全移除，未定。
6. **设置页内嵌动态码**：官方不可行；除非接受反射方案（不建议）。
7. **配对管理页的实时更新方式**：轮询还是复用现有 WebSocket（需要管理会话）未定。
8. **二维码**：可选优化（手机扫码直接打开带一次性引导的页面，注意不要把码放进长期 URL）。

---

## 13. 本轮真实宿主实验记录（可复现）

探针工程：`LyricCast.HostProbe`（临时复制到 `plugins\LyricCast.HostProbe`，实验后已删除该目录；正式插件未改动）。

| 实验 | 操作 | 结果 |
| --- | --- | --- |
| 设置页读取字典 | 打开设置窗口 → 进入“插件” | `GetSettingDefDict` 调用计数 1、2（UI 线程 T2） |
| 分区切换 | “应用外观与行为” ↔ “插件” | 计数不变（不重建） |
| Action 点击 | UIA Invoke “打开本地页面” | 回调在 T2 执行；`Process.Start` 成功 pid=73944 |
| Action 后刷新 | 点击后等待 4s | 计数不变（不刷新） |
| 关闭重开窗口 | 关闭设置窗口 → 第二次 `OpenOrShowWindow` → 进入“插件” | 计数 3、4（重建并重新取字典） |

实验后已恢复环境：删除 `LyricCast.HostProbe` 插件目录，重启宿主，仅保留 `LyricCast.Plugin` 正常运行（`subs=2`、监听 41234）。

---

## 14. 附：证据截图

- 真实设置页中的 Action 卡片：[step9-settings-action.png](Tools/Step5Artifacts/step9-settings-action.png)
