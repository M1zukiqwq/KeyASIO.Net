# KeyASIO 客户端 UI 操作审查

基于 `master` 的 `6842a15`，2026-12-14。配套的 [UI 逻辑重写方案](ui-rewrite-plan.zh-CN.md) 说明如何分批替换。这里列的是当前版本的行为和建议修法，尚未改动应用。

## 先修什么

| 优先级 | 处理时机 | 对用户的影响 |
| --- | --- | --- |
| P0 | 建议在下个版本前单独修复 | 跳过向导会开启上报，隐藏窗口后还会录入按键，空设备可清除原输出 |
| P1 | 优先覆盖主操作链路 | 试听后丢失原设备、切页失守、皮肤偏好丢失、同步开关与实际状态不符、音量或配置保存不一致 |
| P2 | 随相应页面迁移 | 过期提示、错误叠层、预设标记、向导按钮、翻译和数值显示 |

## 验证边界

- **页面实测**使用 Avalonia Headless 加载项目实际 AXAML 和 SukiUI 主题。通过控件属性、命令和弹窗按钮触发操作。主窗口测试隔离了真实启动流程。
- **逻辑实测**调用当前 ViewModel 和服务，使用临时 YAML、模拟音频引擎、键盘事件和同步源。**时序实测**通过延迟任务或模拟停止失败控制完成顺序，说明问题可发生，不能据此推断发生频率。
- 现有 Debug 测试程序集由 xUnit v3 直接运行，110 项通过，0 失败，0 跳过。常规 `dotnet test` 的 VSTest 宿主在监听父进程时遇到 Win32 错误 5，测试程序集已成功构建。下列额外验证在临时目录运行，未计入这 110 项。
- 未使用用户的音频设备、全局键盘钩子或游戏进程做端到端测试。Windows 托盘、驱动实际出声、热插拔、插件和正式构建的上报行为仍需实机验收。文中的 A、B 均为模拟设备。

## P0 · 三个可以独立修复的问题

### 01　跳过向导会把崩溃上报改成开启

**逻辑实测**　让 `EnableErrorReporting` 分别为 `null` 和 `false`，在欢迎页点「跳过」。两次内存和临时文件都变成 `true`。[向导默认勾选](../src/Apps/KeyAsio/ViewModels/WizardViewModel.cs#L102)且[跳过与完成共用 Finish](../src/Apps/KeyAsio/ViewModels/WizardViewModel.cs#L309)。[主窗口](../src/Apps/KeyAsio/Views/MainWindow.axaml.cs#L283)只在偏好为空时再询问。[上报处理器](../src/Apps/KeyAsio/Services/KeyAsioSentryEventProcessor.cs#L26)在非 Debug 构建检查此值。验证的是偏好被改写，未验证有事件发出。

**修改与验收**　分开「跳过」和「完成」。跳过可以记录已经看过首次引导，保持上报偏好原值。重开向导从已有设置初始化，首次未决定时不预选同意。只有在隐私页明确选择后才写入。覆盖 `null / false / true` × 首次 / 重开 × 跳过 / 完成，重启读回核对。

### 02　关闭到托盘后，按键仍会被追加并保存

**页面实测**　在绑定编辑框打开时调用窗口关闭，窗口已隐藏，再发模拟按键 Q。未点「确定」，临时 YAML 里已有 Q。通过对话框管理器从外部关闭后也能复现。[编辑器](../src/Apps/KeyAsio/ViewModels/KeyEditorDialogViewModel.cs#L15)订阅全局事件并操作原集合，[集合变化](../src/Apps/KeyAsio/ViewModels/KeyBindingViewModel.cs#L54)立即保存并全量重注册，[只有确认按钮](../src/Apps/KeyAsio/ViewModels/KeyBindingViewModel.cs#L119)释放订阅，[窗口关闭](../src/Apps/KeyAsio/Views/MainWindow.axaml.cs#L234)只隐藏。这里记录的是新增的绑定键。

**修改与验收**　用独立有序草稿，固定正在编辑的模式。仅在对话框可见、窗口活动且处于录入状态时接收事件。失焦、隐藏、弹窗被替换、展示失败和退出均停止录入，已投递到 UI 队列的旧事件也要失效。「确定」只保存和更新注册一次，失败恢复旧绑定，「取消」保持原状。对 mania 按列编辑，避免删掉中间键后整列左移或多出的按键被[越界保护](../src/Core/KeyAsio.Sync/AudioProviders/ManiaHitsoundSequencer.cs#L95)忽略。

### 03　选择没有输出设备的后端，点应用会把原设备清空

**页面及逻辑实测**　已有 WASAPI 设备 A，选择 SDL。设备数为 0，应用按钮仍可见且可点击。执行应用后，运行设备和临时文件中的 `PlaybackDevice` 都为空。[下拉框列出整个枚举](../src/Apps/KeyAsio/ViewModels/AudioSettingsViewModel.cs#L62)，其中[包含 SDL](../src/Core/KeyAsio.Core.Audio/WavePlayerType.cs#L4)，而[设备管理器只枚举三种后端](../src/Core/KeyAsio.Core.Audio/AudioDeviceManager.cs#L139)。[应用](../src/Apps/KeyAsio/ViewModels/AudioSettingsViewModel.cs#L197)将空选择传给[允许空设备的事务](../src/Apps/KeyAsio/Services/AudioDeviceOperationCoordinator.cs#L108)，效果等同停用。无 ASIO 设备时也有同一条路径。

**修改与验收**　按已支持的后端构建选项。无设备时显示原因和刷新按钮，禁用应用，命令与协调器再次检查。普通 `ApplyAsync` 拒绝空设备，只有独立的「停用输出」入口能执行 `ClearAsync`。保留合法的 `WASAPI Auto`，其设备对象存在但 `DeviceId` 为空。空列表、加载中或枚举失败时，A 必须继续播放，配置文件不变。

## P1 · 设备、导航和向导

### 04　确认离开之前页面已切换，保存失败仍跳转

**页面及逻辑实测**　在音频页修改设备，点设置。弹窗还在，侧栏已从索引 2 切到 3。取消能切回来。模拟驱动启动失败，点「保存」后旧设备恢复，目标页仍被选中，草稿还标记为已修改。[SelectedItem 双向绑定](../src/Apps/KeyAsio/Views/MainWindow.axaml#L77)触发[属性修改前回调](../src/Apps/KeyAsio/ViewModels/MainWindowViewModel.cs#L266)，此时给属性赋旧值无法取消外层 setter。[应用失败](../src/Apps/KeyAsio/ViewModels/AudioSettingsViewModel.cs#L212)只返回，调用者仍导航。直接调用 [NavigateToSettings](../src/Apps/KeyAsio/ViewModels/MainWindowViewModel.cs#L204) 还会绕过询问。

**修改与验收**　区分请求页和已确认页。侧栏、快捷入口和托盘退出共用一个异步离开检查，只检查当前页。确认前内容保持原页。保存必须返回明确结果，成功才切页，失败保留草稿和错误。放弃要等待还原完成，取消不动。重复点击只出现一个对话框，隐藏到托盘保留页面。

### 05　重新运行向导，返回或跳过后可能没有声音

**逻辑实测**　已运行 A，重开向导选手动模式，未试听就按「上一步 → 跳过」，A 被停止，文件仍记 A，混音开关也被改掉。另一次试听 B，在询问是否听到音乐时文件已写 B，音频页仍选 A。再返回并跳过，结果为运行设备空、文件 B、编辑器 A。

[选模式直接改设置](../src/Apps/KeyAsio/ViewModels/WizardAudioConfigViewModel.cs#L225)，[试听直接 Apply](../src/Apps/KeyAsio/ViewModels/WizardAudioConfigViewModel.cs#L260)，[返回直接 Deactivate](../src/Apps/KeyAsio/ViewModels/WizardAudioConfigViewModel.cs#L387)。[预设](../src/Apps/KeyAsio/ViewModels/Dialogs/PresetSelectionDialogViewModel.cs#L37)与[手选路径](../src/Apps/KeyAsio/ViewModels/WizardViewModel.cs#L142)也立即写入。[首次启动](../src/Apps/KeyAsio/Views/MainWindow.axaml.cs#L113)退出向导后还有一次初始化，设置页重开时没有这一步。首次初始化也可能把已试听成功的设备重复启停。

**修改与验收**　进入时分别记录实际运行状态和已保存状态。选择模式、预设、路径只改向导草稿。协调器增加临时试听会话，未开始试听时返回不操作设备。返回、取消、跳过恢复进入时运行状态，原先无输出就恢复无输出。完成才一次提交并通知音频页、首页、托盘。若试听设备已符合提交参数则直接沿用。恢复失败必须显示实际状态和重试入口。

### 06　跳过后仍在扫描路径，晚到的结果还能重启测试音

**逻辑及时序实测**　进入连接页，填不存在的目录也能继续。此页跳过后，扫描令牌没有取消。[每 3 秒轮询](../src/Apps/KeyAsio/ViewModels/WizardViewModel.cs#L183)仍可能覆盖手选路径。[能否继续](../src/Apps/KeyAsio/ViewModels/WizardViewModel.cs#L259)只检查非空。[进程查找](../src/Common/KeyAsio.Application/Utils/OsuLocator.cs#L27)仅用 stable 分支，需单独覆盖仅安装 lazer 的环境。再把设备应用挂起，此时「上一步」「跳过」仍可执行。跳过后让应用成功返回，[试听逻辑](../src/Apps/KeyAsio/ViewModels/WizardAudioConfigViewModel.cs#L276)仍调用了模拟测试音服务。

**修改与验收**　每次打开创建一个会话，关闭时先将会话标为已结束，取消并等待扫描、设备操作和试听清理。回到 UI 写入前核对会话和步骤。对不能中断的驱动调用，等待完成后恢复原设备。手动选择优先于自动建议，按客户端验证路径。退出后再释放挂起的任务，不得改路径、重启测试音或跳步。

### 07　同一时间的设备操作会提交或显示旧状态

**时序实测**　以下三个测试分别控制了不同的等待点。

| 操作 | 观察结果 | 修改与验收 |
| --- | --- | --- |
| [应用 B 期间排队重载](../src/Apps/KeyAsio/Services/AudioDeviceOperationCoordinator.cs#L74)，让第一次停止 A 触发一次重试 | 两个操作均报成功，文件 B，运行 A | 队列内区分“应用指定快照”和“重载当前配置”。重载、初始化、清除使用的当前值在取得锁后读取。重载应得到 B |
| [提交 96000 Hz](../src/Apps/KeyAsio/ViewModels/AudioSettingsViewModel.cs#L212)，等待期间改为 44100 Hz | 返回后编辑框 44100，未保存标记为 false | 提交前冻结设备和采样率，成功后用这份快照更新基线。锁住编辑或保留后续修改的未保存标记 |
| [快速切换驱动](../src/Apps/KeyAsio/ViewModels/AudioSettingsViewModel.cs#L285)，让两次枚举按相反顺序返回 | 选中 WASAPI，设备却是 ASIO | 列表刷新附带递增版本，只接收最后一次，提交时再验证设备属于所选后端。真实缓存通常复用任务，重点覆盖[缓存失效](../src/Core/KeyAsio.Core.Audio/AudioDeviceManager.cs#L290)时 |

### 08　已保存设备离线时，点击放弃也回不到干净状态

**逻辑实测**　已保存 A，枚举只剩 WASAPI Auto 和其他后端。[初始化](../src/Apps/KeyAsio/ViewModels/AudioSettingsViewModel.cs#L345)找不到 A 就选第一项，未编辑已显示有修改，点「放弃」后仍然如此。[底层 WASAPI 创建失败时](../src/Core/KeyAsio.Core.Audio/AudioDeviceManager.cs#L105)还有回退默认设备的分支，[返回描述](../src/Core/KeyAsio.Core.Audio/AudioDeviceManager.cs#L80)仍可能指向原请求。后者属于代码风险，未接真实设备验证。

**修改与验收**　保留带设备标识的「A 已离线」占位，只在用户主动选择替代设备后标记修改。设备变化刷新列表，不自动覆盖有效草稿。明确告诉用户是否正在使用默认输出。拔出、重插后，放弃能还原，草稿与保存值始终可比较。

### 09　外部弹窗占用或提前关闭，向导任务可能一直等待

**逻辑实测**　用真实 SukiDialogManager 先显示另一弹窗，再调用 [ShowWizardAsync](../src/Apps/KeyAsio/Views/MainWindow.axaml.cs#L254)，第二次展示被拒，关闭第一弹窗也未完成等待。成功展示向导后调用[外部关闭](../src/Apps/KeyAsio/Services/PluginInteractionService.cs#L19)，同样未完成。首次运行时后续启动逻辑在等待这一任务。[向导构造时还会暂停皮肤管理](../src/Apps/KeyAsio/ViewModels/WizardViewModel.cs#L87)。

**修改与验收**　先取得对话框展示权，再暂停相关服务。处理 `TryShow == false`、正常完成、外部关闭和应用退出，统一执行一次清理。仅关闭自己持有的弹窗。首启遇占用时排队或提供重试，确保初始化能继续。用两个竞争弹窗验证任务完成、订阅解除和服务恢复。

## P1 · 同步、音量与保存

### 10　皮肤列表刷新会清空已保存的偏好

**页面实测**　打开[同步页](../src/Apps/KeyAsio/Views/Pages/SyncModePage.axaml#L40)，选择 SkinA，使用相同列表连续调用两次[皮肤列表发布逻辑](../src/Common/KeyAsio.Application/Services/SkinManager.cs#L657)。第一次界面仍是 SkinA，文件中的 stable 偏好已经为空。第二次选中了内置皮肤。[程序性选择保护](../src/Common/KeyAsio.Application/Services/SkinSelectionPreferences.cs#L16)只包住最终赋值，之前的 `Skins.Clear()` 让 ComboBox 双向回写了空选择。[关闭自动加载](../src/Common/KeyAsio.Application/Services/SkinManager.cs#L460)也有同样结构。

**修改与验收**　短期将清空、补充列表和恢复选择一起放入保护范围，所有分支都处理。长期只在用户明确选中时保存，临时空值与加载回退不改变偏好。分别测 stable 文件夹名和 lazer 唯一标识、缓存后接全量刷新、关闭再开启自动加载。验证下拉框和文件，尤其是第一次刷新后。

### 11　快速切换「仅按键」后，界面显示同步已开，实际已停

**时序实测**　让模拟同步源的停止任务挂起，关闭同步后立刻打开，再完成停止。最终 `EnableSync=true`，来源只启动过一次，实际已停止。[关闭分支未等待停止](../src/Core/KeyAsio.Sync/Sources/MemorySyncBridge.cs#L82)，再次开启时[旧的运行标志仍为 true](../src/Core/KeyAsio.Sync/Sources/MemorySyncBridge.cs#L103)，启动被忽略。停止结束后没有再核对用户选择。

**修改与验收**　在 `MemorySyncBridge` 内串行执行启停，记录最后一次期望状态，每次异步操作结束后重新核对。页面显示正在启停和异常状态。用可控的 `StopAsync` 测试开关反复切换，最终只运行所需的一组来源。

### 12　关闭扩展音量后，音乐和音效可能仍超过 100%

**页面实测**　主窗口已加载、混音器未展开。设主音量 120%、音乐 134%、音效 129%，关闭扩展音量。结果为 100%、134%、129%，模拟引擎的音乐增益仍为 1.34。主音量有[常驻控件](../src/Apps/KeyAsio/Views/MainWindow.axaml#L177)，另两路依赖[混音器滑块](../src/Apps/KeyAsio/Views/Controls/VolumeMixerControl.axaml#L84)，[设置监听器](../src/Apps/KeyAsio/Services/SettingsManager.cs#L83)只保存扩展开关。

**修改与验收**　在加载配置、切换上限和修改音量时，统一限制三路值，更新引擎并合并保存。测试从未打开、已打开、关闭混音器三种情况，重启后再次核对。重新开启扩展时不应意外放大。

### 13　语言保存失败抛出异常，快速退出可能丢最后一次调节

**逻辑实测**　独占锁住临时 YAML 后切换语言。[通用设置监听](../src/Apps/KeyAsio/Services/SettingsManager.cs#L122)已尝试保存并捕获异常，[语言存储](../src/Apps/KeyAsio/Services/Localization/AppSettingsLanguagePreferenceStore.cs#L21)再次直接保存，向外抛出 `IOException`，内存语言和显示语言分离。按键、上报确认和部分路径写入也有重复保存入口。

**退出风险**　将音量从 50 调到 58 后立即释放 [SettingsManager](../src/Apps/KeyAsio/Services/SettingsManager.cs#L158)，文件仍为 50。保持 UI 消息循环继续运行后，旧回调才写入 58。退出时并不保证该回调还能运行，未断言每次退出都丢失。

**修改与验收**　统一保存入口。普通滑块按最后值合并写入，重要设置返回明确结果。退出先停止接收新操作，取消定时器并等待最后一次写入，隐藏到托盘不执行退出。写入失败保留可重试的更改，不能弹成功消息。锁定测试还留下了两份临时 YAML，[文件复制失败](../dependencies/Milki.Extensions/src/Milki.Extensions.Configuration/ConfigurationFactory.cs#L178)时也应清理本次临时文件。使用临时目录测试锁定、恢复、500 ms 内退出及并发变更。

## P2 · 显示与交互准确性

| 编号 | 实测操作和现象 | 修复与验收 |
| --- | --- | --- |
| 14 | **页面**　A 仍在运行，音频页只选中 ASIO 还没应用，[托盘](../src/Apps/KeyAsio/Views/MainWindow.axaml#L40)已显示控制面板。[判断条件](../src/Apps/KeyAsio/ViewModels/AudioSettingsViewModel.cs#L88)读草稿，[实际命令](../src/Apps/KeyAsio/ViewModels/AudioSettingsViewModel.cs#L237)要求运行中是 ASIO | 编辑区使用草稿驱动，托盘和[首页](../src/Apps/KeyAsio/Views/Pages/DashboardPage.axaml#L205)使用实际设备与同一个 `CanExecute`。测试切换、失败回滚、向导完成和停用 |
| 15 | **页面**　设备切换失败后旧设备恢复，[同一 Panel 内的错误和设备详情](../src/Apps/KeyAsio/Views/Pages/DashboardPage.axaml#L248)同时可见，布局区域相交 | 卡片主体互斥显示无输出、运行、故障。已回滚时保留 A 的详情，在独立区域提示 B 失败。回滚失败单独显示恢复动作，避免重复通知 |
| 16 | **页面**　主窗口创建时为 Fast，其他入口改为 Extreme，重开[缓存的预设弹窗](../src/Apps/KeyAsio/ViewModels/MainWindowViewModel.cs#L174)，Fast 仍标为激活且[不可点击](../src/Apps/KeyAsio/Views/Dialogs/PresetSelectionDialog.axaml#L40) | [当前预设](../src/Apps/KeyAsio/ViewModels/Dialogs/PresetSelectionDialogViewModel.cs#L24)每次打开时按真实配置重新计算。手改任一受控字段后显示自定义。比较向导和设置页两条入口 |
| 17 | **逻辑**　模拟安装虚拟声卡后点[刷新](../src/Apps/KeyAsio/ViewModels/WizardAudioConfigViewModel.cs#L419)，检测为真，但警告文字仍是“未检测到”，输出列表仍旧。初始即存在时字符串为空，[空值回退](../src/Apps/KeyAsio/Views/Controls/WizardAudioConfigView.axaml#L532)不会处理空串 | 用同一份新枚举结果更新检测状态、文案和候选列表，保留有效选择。覆盖首次存在、安装、卸载和枚举失败 |
| 18 | **页面**　[欢迎页的上一步](../src/Apps/KeyAsio/Views/Dialogs/WizardDialogView.axaml#L229)可见且可点击，点击后仍在第 0 步。当前比较的是数字和字符串参数 | 绑定 `CanGoBack`，同时用于可见性和命令。第一步隐藏，试听时根据子步骤和忙碌状态确定是否能返回 |
| 19 | **页面**　切换到英语后资源值已变，已加载的[音频提示条](../src/Apps/KeyAsio/Views/Pages/AudioEnginePage.axaml#L24)仍是中文。[向导](../src/Apps/KeyAsio/Views/Controls/WizardAudioConfigView.axaml#L29)和[未保存弹窗](../src/Apps/KeyAsio/ViewModels/MainWindowViewModel.cs#L277)还混有硬编码文案 | 复用[语言版本通知](../src/Apps/KeyAsio/Localization/I18NExtension.cs#L34)，动态资源键也订阅版本，状态模型只存错误码和参数。切换中英文后不重开页面即可看到新文案 |
| 20 | **逻辑**　[目标延迟滑块](../src/Apps/KeyAsio/Views/Pages/AudioEnginePage.axaml#L70)设为 10.9，保存基线为 10。[比较](../src/Apps/KeyAsio/ViewModels/AudioSettingsViewModel.cs#L385)和[提交](../src/Apps/KeyAsio/ViewModels/AudioSettingsViewModel.cs#L204)都截断成 10，未保存标记为 false | 统一用整数毫秒显示、编辑、比较和提交，滑块按 1 ms 吸附。对不同驱动按实际能力校验，明确 0 的含义 |

## 还需实机确认

- **操作卡顿**　[设备协调器](../src/Apps/KeyAsio/Services/AudioDeviceOperationCoordinator.cs#L95)在锁和停止操作立即完成时仍可能同步运行。引擎[捕获当前线程上下文](../src/Core/KeyAsio.Core.Audio/AudioEngine.cs#L121)，[初始化、预热和播放](../src/Core/KeyAsio.Core.Audio/AudioEngine.cs#L182)可能挡住 UI。用真实 ASIO 和 WASAPI 记录切换时的 UI 响应、首声和回滚时间。若确有卡顿，将驱动生命周期放到固定的专用线程，保留 ASIO 的 STA 要求。
- **窗口恢复**　[托盘唤起](../src/Apps/KeyAsio/ViewModels/MainWindowViewModel.cs#L184)与[二次启动唤起](../src/Apps/KeyAsio/Services/IpcService.cs#L33)对最小化处理不同。在 Windows 上覆盖最小化、隐藏、最大化后唤起和多显示器场景，合并为一个窗口恢复命令。
- **窗口过渡**　在同一无头测试进程内反复创建主窗口、复用同一 ViewModel 时，SukiUI 的 `SukiTransitioningContentControl` 记录了一次取消令牌源已释放的异常，测试继续运行。普通单窗口流程尚未复现。先验证单窗口快速切页与托盘恢复，再决定是否调整过渡效果。
- **插件事件**　如果插件在后台线程触发[状态变化](../src/Apps/KeyAsio/ViewModels/PluginManagerViewModel.cs#L56)，页面订阅者可能直接修改控件资源。用测试插件从工作线程发事件，验证所有 UI 更新经调度器，关闭后无回调。
- **实际路由**　分别验证无 ASIO、驱动占用、WASAPI Auto、独占失败、热插拔、仅有 lazer、无 ProMix 及插件在运行中失效。每次同时核对界面、真实声音、YAML 和重启后的结果。
