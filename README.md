# AutoTrade（卫月 / Dalamud 版）

<img src="Assets/icon.png" width="96" alt="AutoTrade 图标">

复刻`LlamaBotBases.AutoTrade`：向目标玩家交付清单里的物品与金币，并自动接受他人发起的交易。全部交互改用 Dalamud + FFXIVClientStructs，不依赖任何 RB API。

## 工程结构

```
AutoTrade/
├─ AutoTrade.csproj          工程文件（源码在 src/，图标在 Assets/）
├─ AutoTrade.json            插件清单（卫月读取，跟 dll 一起输出）
├─ README.md
├─ .gitignore                排除 bin/ obj/ .idea/ rbSrc/
├─ src/                      全部插件源码
│  ├─ Plugin.cs              插件入口、/autotrade 命令、Framework 帧驱动、窗口管理
│  ├─ Svc.cs                 Dalamud 服务容器
│  ├─ Configuration.cs       配置：金币总额、清单（物品 + HQ + 数量）
│  ├─ Inventory.cs           主背包扫描、HQ 的 TrueItemId、堆叠合并
│  ├─ TradeApi.cs            交易窗口按钮点击、数量窗口、确认框、申请/填金币/放物品
│  ├─ TradeRunner.cs         交易流程协程 + 勾选框驱动的自动接受交易
│  ├─ MainWindow.cs          ImGui 界面，替代原版 WinForms 设置表单
│  ├─ IconTexture.cs         图标（窗口内显示）：从嵌入资源取纹理
│  ├─ Coroutine.cs           帧驱动协程
│  └─ NativeInput.cs         Win32 鼠标兜底点击
├─ Assets/
│  └─ icon.png               唯一一份图标（512×512 正方形），既嵌进 dll 又拷到输出 images\
└─ rbSrc/                    RB 原版参考源码，不参与编译、不进仓库
```

图标只有一个源文件 `Assets/icon.png`，两种用途都从它来：

| 用途 | 途径 |
| --- | --- |
| 卫月插件列表 | csproj 里 `Link="images\icon.png"`，构建时拷成 `bin\Release\images\icon.png`（Dalamud 固定读这个路径） |
| 插件窗口内部 | `EmbeddedResource` 打进 dll，`LogicalName=AutoTrade.Assets.icon.png`，`IconTexture.cs` 按这个名字取 |

## 与 RB 版的功能对照

| RB 版行为 | 本插件实现 |
| --- | --- |
| `BotBase` 启动/停止 | 界面唯一的「开始交易 / 停止交易」按钮（按状态切换）、`/autotrade start\|stop`、`/autotrade dump` |
| 目标校验（PC、非自己、交互距离内） | `TradeRunner.Start` / 每轮开始前复查 |
| 库存不足跳过、按堆叠上限拆分队列 | `BuildQueue`（`Math.DivRem` 按 `StackSize` 拆分） |
| `CombineStacks` 合并零散堆 | `Inventory.MergeStacks`（`MoveItemSlot` 合并两次） |
| `target.OpenTradeWindow()` | `InventoryManager.SendTradeRequest(entityId)` |
| 每笔金币上限 1,000,000 并分批 | 金币 > 1,000,000 时自动分多笔（`(总额+999999)/1000000` 笔），每笔成交后按**实际扣掉的金额**从顶部金币数里减去并存盘，不会因为超上限停住 |
| 金币输入后清空 | 金币 > 0 时输入框右侧出现「清空」，点一下归 0 并存盘 |
| 背包只看能交易的 | 扫描 1~4 号包，排除 `IsUntradable`、`IsCollectable`（收藏品）；水晶袋不进列表（水晶放不进交易窗口） |
| 输入金币（InputNumeric） | `SetTradeGilAmount` 直接写入（少一次 UI 往返） |
| 右键物品 → Trade 放入交易栏 | 优先用 `AgentInventoryContext` 里注册的「交易」右键项（Handler + CallbackParam 由客户端给出）；失败时退回「打开右键菜单 → 点交易」 |
| 数量窗口确认 | `AddonInputNumeric.FireCallbackInt(qty)`，并按 `TradeItemsLocal` 复核实际放入数量 |
| 点「提出条件」、等对方、点「是」 | 「提出条件」三种办法依次尝试（事件监听者 → 交易窗口 → 真实鼠标点击）；确认框「是」也三种（是按钮事件 → 鼠标点 → `FireCallbackInt(0)`）。每种点完都用 `TradeLocalState` / 对话框是否关闭验证，成功的那一种会被记住复用 |
| 交易结束校验金币/物品是否真的转出 | 对比交易前后 `GetGil()` 与背包数量 |
| 失败 3 次停止 | 连续失败 **5** 次停止，并把最后一次失败原因写进状态栏；失败后先取消残留交易窗口再重试，避免物品叠加 |
| 交付完自动结束 | 清单与金币都发完后视为停止，状态显示「已停止：清单与金币已全部交易完成。」 |
| 自动接受交易（RB 的 `AcceptTrades`） | **勾选框「自动接受交易」**，与 RB 一致：勾上就常驻生效，不需要点开始按钮。对方发起交易后状态 3 点「提出条件」把本方条件锁住 → 等 `LocalState ≥ 4` → 确认框出来点「是」。启动按钮只负责主动发货 |
| 交易清单可改数量、可删除 | 界面表格内 `InputInt` + 删除按钮 + 按库存修正 |
| — （RB 版没有） | 左侧背包列表**双击物品直接加入交易清单**（按当前可交易数量），单击仍是勾选 |

## 速度：怎么把它压到最快

原来的实现里到处是「写完之后盲等固定时间」，这些时间才是真正的开销。现在全部改成**轮询到条件成立就立刻往下走**，只有实在没有可观测信号的地方才留极短固定等待：

| 位置 | 原来 | 现在 |
| --- | --- | --- |
| 填金币后 | 盲等 0.4 秒 | 读回交易栏第 6 格（`TradeItemsLocal[5].Quantity`）确认金币到位就立刻走，最多等 0.5 秒兜底 |
| 确认数量窗口后 | 盲等 0.3 秒 | 轮询 `TradeItemQuantity` 达到目标即走，最多 1.2 秒兜底 |
| 每放完一件物品 | 0.2 秒 | 0.05 秒 |
| 点「提出条件」后 | 先 0.2 秒再轮询 | 先 0.05 秒再轮询 `LocalLockedIn` |
| 点确认框「是」后 | 先 0.2 秒再轮询 | 先 0.05 秒再轮询对话框是否关闭 |
| 发货侧提交条件前的错峰 | 0.3–0.8 秒 | 0.15–0.35 秒（自动接受侧仍等对方先锁，3.0–3.8 秒，用来防死锁） |
| 成交后核对金币/物品 | 死等 1.5 秒 | 轮询「金币或物品数量真的变少了」立刻走，最多 2 秒兜底 |
| 每轮之间的间隔 | 1.5 秒 | 0.35 秒（下一轮的「申请交易」自己会等开窗） |
| 失败/窗口没开的重试间隔 | 3 秒 / 1 秒 | 1.5 秒 / 0.5 秒 |
| 所有轮询粒度 | 0.05 秒 | 0.02 秒（约一帧） |

单笔交易里剩下的等待基本都是网络往返（等对方接受交易、等对方确认），那部分改不掉。物品按每种 5 组一批自动拆分，一轮最多 5 件；想让大批量更快，就保证物品都堆满、少零散堆（插件会先 `MergeStacks` 合堆再排队）。

## 使用

1. `/autotrade` 打开窗口（或 `/xlplugins` → 开发插件）。
2. **只收不发**：勾上工具栏的「自动接受交易」，什么都不用点，别人找你交易会自动走完。
3. **要主动发货**：选一个玩家作为目标（距离 6 米内），左侧背包里**双击**物品就加进清单（也可以勾选多个后点「加入交易清单」），顶部填金币总额（>0 时可点「清空」一秒归零）。
4. 金币数会随成交递减：每完成一笔交易，发出去的金币就从顶部数字里扣掉并存盘，扣到 0 就算交完。物品清单保持你填的原样，不会自动减数量。
5. 点唯一的「开始交易 / 停止交易」按钮（按当前状态自动切换功能）。状态栏显示当前阶段；失败与停止原因同时写进状态栏和 Dalamud 日志。

### 停止条件与状态文案

| 触发 | 状态栏 |
| --- | --- |
| 清单与金币都发完 | `已停止：清单与金币已全部交易完成。` |
| 连续 5 次交易失败 | `已停止：连续 5 次交易失败（最后一次：…）` |
| 连续 6 次双方同时提交导致卡死 | `已停止：连续 6 次双方同时提交条件导致交易卡死，已停止。` |
| 手动点「停止交易」 | `已停止：手动停止。` |
| 目标离开交互范围 | `已停止：交易对象已经离开交互范围。` |
| 流程抛出异常 | `已停止：交易流程异常（详见日志）。` |

### 自动接受交易（勾选框，独立于开始按钮）

工具栏上的「自动接受交易」勾上就**常驻生效**，不需要点「开始交易」：

- 谁发起交易都接：对方开窗 → 本方（状态下 3）点「提出条件」锁住自己 → 等 `LocalState ≥ 4` → 确认框出现点「是」。
- 与 RB 的 `AcceptTrades` 语义一致，勾选状态存进配置，下次进游戏还在。
- 「开始交易」按钮只做一件事：按清单 + 金币主动向选中的目标发货。发货进行中由发货流程独占，自动接受让位；发货结束（停止或交完）后自动接受继续待命。
- 清单为空且金币为 0 时点开始，只提示「没有内容可发」，不再有接收方模式那套确认框。

⚠️ 交易窗口里的 `✓確定` 是**状态文字**（本方/对方已锁定），不是按钮。所以流程只有两步：点「提出条件」锁住自己 → 出现「以该条件进行交易吗？」后点「是」。

### 双向交易（双方互换物品）死锁

两边都跑插件、又都往交易栏里放东西时，双方几乎同时点「提出条件」会把锁包撞掉，表现就是两边的确认按钮都变灰、两边都提示「对方未确认」，然后一直挂着。现在做了三层处理：

1. **错开时机**：发货方点「提出条件」前只做 0.3–0.8 秒随机延迟（先锁）；自动接受侧先等对方锁定，最多等 3.0–3.8 秒再点（后锁）。一前一后就不会撞。
2. **卡死判定**：本方 `LocalState >= 4` 后，如果对方 `RemoteState < 4` 持续超时，或双方都锁了却一直没出确认框（已经点过「是」的不算），就判定为卡死。发货流程 10 秒、自动接受 15 秒（给手动操作的人留时间）。
3. **自动中止重来**：判定卡死后点「中止交易」关掉这笔（找不到按钮就退回 `RefuseTrade()`），状态栏写「交易卡住（对方未确认），已中止本笔，等对方重新发起。」，然后重新开窗交易。发货侧的这类中止**不计入 5 次失败预算**，另有 6 次重试上限。

### 卡住时看日志

每次交易窗口出现都会把窗口结构写进日志，之后按「事件监听者 → 交易窗口 → 鼠标」三种办法依次点「提出条件」，确认框出现后再按「是按钮事件 → 鼠标点是 → 窗口回调制」三种办法点「是」，每试一种都会打一行结果，并验证是否真的生效：

```
[AutoTrade] Trade 窗口 0x... visible=True ready=True
[AutoTrade] LocalState=3 RemoteState=4 对方EntityId=...
[AutoTrade] 按钮 #33 「提出条件」 可见=True 可用=False 事件：[ButtonClick param=0 listener=0x... 全局=False]
[AutoTrade] 按钮 #34 「中止交易」 可见=True 可用=True 事件：[ButtonClick param=1 listener=0x... 全局=False]
[AutoTrade] 点「提出条件」用事件监听者：已派发
[AutoTrade] 「事件监听者」生效，本方条件已提交
[AutoTrade] 交易状态 3 → 5（对方 5）
[AutoTrade] 点确认框「是」用是按钮事件：已派发
[AutoTrade] 「是按钮事件」生效，确认框已关闭
```

确认框那一步失败时会额外 dump 一份 `SelectYesno` 结构（提示文本、「是」按钮的可见/可用/事件列表），一眼能看出是按钮指针读不到、还是事件没登记：

```
[AutoTrade] SelectYesno#1 0x... ready=True 提示「以该条件进行交易吗？」
[AutoTrade] 「是」按钮 #6 可见=True 可用=True 事件：[ButtonClick param=0 listener=0x...]
```

哪一步没出现，日志里就有答案。也可以手动打 `/autotrade dump` 把当前窗口结构写进日志。

作为开发插件加载：`/xlplugins` → 开发插件 → 添加插件路径 `D:\Projects\Dalamud\AutoTrade\bin\Release`。

用 Rider 打开时**打开 `AutoTrade.sln` 而不是单个 `AutoTrade.csproj`**：只有存在解决方案文件，工具栏右侧（运行按钮组左边）才会出现 Build 配置下拉，可以在 `Debug | x64` 和 `Release | x64` 之间切换。sln 里只保留这两个配置，因为工程 `<Platforms>` 只有 x64。

注意两点：

- `bin\Release` 是 Dalamud 的开发插件路径，切到 Debug 后产物落在 `bin\Debug`，游戏里加载的还是旧 dll。
- `csproj` 里 `<DebugType>none</DebugType>` 是全局的，Debug 配置也不产出 `.pdb`，断点调试需要把它改成按 `$(Configuration)` 条件区分。

## 图标

插件列表里的图标不是从 dll 里读的，而是**固定从 dll 同目录的 `images\icon.png` 读**（Dalamud `PluginImageCache.DownloadPluginIconAsync`：`plugin is { IsDev: true }` 时先找 `<dll 目录>\images\icon.png`，读不到才退回清单里的 `IconUrl`）。仓库里只保留**一份**源图，构建时一条 `Link` 搞定两条通路：

| 位置 | 用途 |
| --- | --- |
| `Assets\icon.png` | 唯一源图（512×512 正方形） |
| `bin\Release\images\icon.png` | 构建时由 `Assets\icon.png` 通过 `Link="images\icon.png"` 拷贝出来，卫月插件列表实际读取 |
| dll 内 `AutoTrade.Assets.icon.png` | 同一份图作嵌入资源，只供插件窗口自己绘制（`IconTexture.cs`） |

- 必须是**正方形**且不超过 512×512（Dalamud 用 `requireSquare: true` 校验，`PluginIconWidth/Height = 512`）。
- `AutoTrade.json` 里只有**一条** `IconUrl`，指向仓库里的 `Assets/icon.png`，作为第三方插件分发时才会用到（开发插件走同目录文件，用不到这条）。
- 换图后图标有缓存：`PluginImageCache.pluginIconMap` 按插件 ID 记一次，重载插件不会刷新，**要重启游戏（或重启 XIVLauncher 的 Dalamud）**才会重新读。

## 版本控制

仓库：<https://github.com/SuzukazeYuYa/AutoTrade>（SSH：`git@github.com:SuzukazeYuYa/AutoTrade.git`）

```cmd
cd /d D:\Projects\Dalamud\AutoTrade
git status
git add -A
git commit -m "fix: 说明这次改了什么"
git push
```

- 默认分支 `main`，已设置 `origin/main` 上游，直接 `git push` 即可。
- `.gitignore` 排除 `bin/`、`obj/`、`.idea/`、`*.user`，以及 `rbSrc/`（RB 原版参考源码属第三方代码，仅本地参考，不发布）。
- 本机 git 不在 PATH 上，完整路径 `D:\Program Files\Git\cmd\git.exe`。

## 构建

```cmd
cd /d D:\Projects\Dalamud\AutoTrade
dotnet build AutoTrade.csproj -c Release --nologo
```

默认引用 `%APPDATA%\XIVLauncherCN\addon\Hooks\dev`（Dalamud 15.0.4.2），可用 `-p:DalamudLibPath=...` 覆盖。产物：`bin\Release\AutoTrade.dll` + `AutoTrade.json`。

## 已验证 / 待游戏内确认

- 已验证（本机 FFXIVClientStructs 反射导出）：`TradeState` 取值 `NotTrading=1 / TradeRequestPending=2 / SelectingTradeGoods=3 / LockedIn=4 / WaitingForConfirmation=5 / Confirmed=6`；`AtkEventListener.ReceiveEvent(AtkEventType, int, AtkEvent*, AtkEventData*)` 可调用；`AtkResNode` 有 `ScreenX/ScreenY/Width/Height`；`AgentTrade.HandleCallback` 可用于放物品。
- 已修正：`TradeLocalState` 用 3/5 判定；不再用 `IsFullyLoaded()` 做窗口闸门（它会静默让整个接受流程什么都不做）；不再尝试点「确定」（该位置是状态文字，Addon 208 不是按钮）；确认框「是」不再只靠一条路径（实测「是按钮事件」那一路会空点，现已补上鼠标点与 `FireCallbackInt(0)`）。
- 日志实测结论：交易窗口按钮的事件 `listener` 与窗口地址相同，所以「提出条件」的派发通路是通的（`LocalState` 能走到 5），卡点只在确认框。
- 待确认（只能进游戏跑）：三种点击办法里哪一种在国服客户端上生效——日志里会明确写出来，成功后该办法会被记住复用。
  - `ContextCallbackInfos` 中「交易」条目的 `CallbackParam` 能让物品直接进入交易栏（如果不行，插件会自动退回右键菜单路径，需要背包窗口打开）；
  - 数量窗口回调值语义与堆叠数量一致。
