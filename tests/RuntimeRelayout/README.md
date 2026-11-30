# Runtime v6 重排与绑定回归

执行 `dotnet run --project tests/RuntimeRelayout/RuntimeRelayout.csproj`（.NET 9 SDK）。不访问业务项目，不启动引擎，无第三方测试包。

项目链接生产的 v6 协议模型、布局求解、响应式解析、布局会话、建树、WindowManager、绑定系统、按钮状态机、图片/进度条/边框绘制层与转场播放。EngineStubs 仅提供控件属性/父子树、帧调度和不相关的行为/音效/特效替身；WindowManager 从临时目录读取工程与页面，pop_in / pop_out 转场走生产代码。

断言四类绑定（text / visible / disabled / value）与业务直接写在控件上的运行态（文本、字色、显隐、底色、禁用、进度值）在各条重排路径上的表现：先 Set 再 OpenWindow 的建树、视口变化去抖重排（粒度事件与统一事件两条订阅路径）、关闭转场中途重开、窗口池复用、宽屏层切换与层内重排；另覆盖 image 绑定与 SetImage 的沿用，以及 SetNodeUpdater 新旧两种签名。

口径：窗口打开期间的重排保留运行态，仅 authored 值自身变化（宽屏层切换）的字段重新写入，绑定值在每次重排后重放；窗口池复用按建树首放口径重放 JSON 声明过的 authored 字段再重放绑定，未声明 authored 值的属性不写回。

这是源码执行回归，不包含引擎实际渲染、输入或截图验证。实机验收需由业务会话同步 Runtime 后验证。
