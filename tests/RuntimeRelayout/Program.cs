using System.Text.Json;
using DjuiRuntime;
using GameUI.Control;
using GameUI.Enum;
using GameUI.Extensions;
using GameUI.Struct;

var checks = 0;
var firstChanceExceptions = new List<string>();
void OnFirstChance(object? _, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
    => firstChanceExceptions.Add($"{e.Exception.GetType().Name}: {e.Exception.Message}");
AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
void Check(bool ok, string message) { checks++; if (!ok) throw new Exception(message); }
void Near(float actual, float expected, string message) { checks++; if (MathF.Abs(actual - expected) > 0.001f) throw new Exception($"{message}: {actual} != {expected}"); }
void Settle(int ms) { for (var remaining = ms; remaining > 0; remaining -= 16) Game.Tick(); }
var viewport = GameUI.Device.DeviceInfo.PrimaryViewport;
T Get<T>(string id) where T : Control => DjuiWindowManagerV6.GetSingletonControl<T>("town_main", id)!;
Panel Visual(Control host) => DjuiWindowManagerV6.GetSingletonInstance("town_main")!.ImageVisuals.GetVisual(host)!;
// 改视口后等去抖稳定：视口事件只置脏，读数连续 2 帧不变才真正重排（细则见 RuntimeVisuals 视口去抖段）。
// unified=true 走引擎统一事件 OnViewportChanged（新客户端只发它），否则走三个粒度事件——两条订阅路径都要能触发保留运行态的重排
void Resize(float width, float height, bool unified = false)
{
    viewport.SetDesignResolution(width, height, ScaleMode.Contain);
    if (unified) viewport.NotifyUnified(); else viewport.Notify();
    Settle(64);
}
DjuiNodeV6 Node(string id, string starType = "Panel") => new() { Id = id, Name = id, StarType = starType, Transform = new() { X = 10, Y = 10, Width = 200, Height = 60 } };
DjuiExtensionsV6 Bind(string property, string key) => new() { Bindings = new() { [property] = key } };

// 一页覆盖四类绑定、业务直写的运行态节点与宽屏覆盖节点；popup 转场走生产的窗口几何转场代码
var mask = Node("mask"); mask.Basic = new() { Visible = false }; mask.Stretch = new() { Style = "Both" }; mask.Djui = Bind("visible", "mask_on");
var coin = Node("coin", "Label"); coin.Text = new() { Text = "0" }; coin.Djui = Bind("text", "coin_wen");
var upgrade = Node("upgrade", "Button"); upgrade.Text = new() { Text = "升级" }; upgrade.Djui = Bind("disabled", "upgrade_locked");
var bar = Node("bar", "Progress"); bar.Progress = new() { Value = 0.2f, ProgressionMode = "LeftToRight" }; bar.Appearance = new() { Image = "bar.png" }; bar.Djui = Bind("value", "bar_ratio");
var hero = Node("hero"); hero.Djui = Bind("image", "hero_image");
var directText = Node("direct_text", "Label"); directText.Text = new() { Text = "默认文案", TextColor = "#000000" };
var directInput = Node("direct_input", "Input"); directInput.Text = new() { Text = "占位", TextColor = "#000000" };
var directPanel = Node("direct_panel"); directPanel.Basic = new() { Visible = true }; directPanel.Appearance = new() { Background = "#FF0000" };
var directButton = Node("direct_button", "Button"); directButton.Basic = new() { Disabled = false }; directButton.Text = new() { Text = "提交" };
var plain = Node("plain");   // 不声明任何内容态 authored 值
var directBar = Node("direct_bar", "Progress"); directBar.Progress = new() { Value = 0.1f, ProgressionMode = "LeftToRight" }; directBar.Appearance = new() { Image = "bar.png" };
var wideLabel = Node("wide_label", "Label"); wideLabel.Text = new() { Text = "窄屏文案", TextColor = "#000000" };
var widePanel = Node("wide_panel"); widePanel.Basic = new() { Visible = false };
var page = new DjuiPageV6
{
    PageId = "town_main", Kind = "window",
    Window = new() { Mode = "popup", Transition = new() { Open = "pop_in", Close = "pop_out" } },
    Root = new() { Id = "root", StarType = "Panel", Children = [mask, coin, upgrade, bar, hero, directText, directInput, directPanel, directButton, plain, directBar, wideLabel, widePanel] },
    Responsive = new()
    {
        Wide = new()
        {
            Overrides = new()
            {
                ["wide_label"] = new()
                {
                    ["text.text"] = JsonSerializer.SerializeToElement("宽屏文案"),
                    ["text.textColor"] = JsonSerializer.SerializeToElement("#00FF00"),
                },
                ["wide_panel"] = new() { ["basic.visible"] = JsonSerializer.SerializeToElement(true) },
            },
        },
    },
};

// WindowManager 从 CWD 的 user_files/djui 读工程与页面：落一份临时工程
var originalCwd = Directory.GetCurrentDirectory();
var work = Path.Combine(Path.GetTempPath(), "djui-relayout-" + Guid.NewGuid().ToString("N"));
var djui = Path.Combine(work, "user_files", "djui");
Directory.CreateDirectory(Path.Combine(djui, "pages"));
File.WriteAllText(Path.Combine(djui, "project.json"), JsonSerializer.Serialize(new DjuiProjectV6()));
File.WriteAllText(Path.Combine(djui, "pages", "town_main.json"), JsonSerializer.Serialize(page));
Directory.SetCurrentDirectory(work);
try
{
    var openCount = 0; var closeCount = 0; var createCount = 0;
    DjuiWindowManagerV6.OnOpen("town_main", () => openCount++);
    DjuiWindowManagerV6.OnClose("town_main", () => closeCount++);
    DjuiWindowManagerV6.OnCreate("town_main", () => createCount++);

    // ===== A. 先灌绑定值再开窗（反馈报告最小复现）：建树收尾的重排不得把绑定值洗回 JSON 默认值 =====
    DjuiBindingSystem.Set("coin_wen", "128");
    DjuiBindingSystem.Set("mask_on", true);
    DjuiBindingSystem.Set("upgrade_locked", true);
    DjuiBindingSystem.Set("bar_ratio", 0.8f);
    DjuiWindowManagerV6.Initialize();
    var root = DjuiWindowManagerV6.OpenWindow("town_main");
    Settle(400);   // 等 pop_in 转场播完
    Near((float)root.Width, 900, "初始按 900x1600 视口解算");
    Check(Get<Label>("coin").Text == "128", "先 Set 后 OpenWindow：text 绑定值生效");
    Check(Get<Panel>("mask").Visible, "先 Set 后 OpenWindow：visible 绑定值生效");
    Check(Get<Button>("upgrade").IsActuallyDisabled, "先 Set 后 OpenWindow：disabled 绑定值生效");
    Near(Get<Button>("upgrade").Opacity, 0.5f, "disabled 绑定按钮建树即灰化");
    Near(Get<Progress>("bar").Value, 0.8f, "先 Set 后 OpenWindow：value 绑定值生效");
    Check(createCount == 1 && openCount == 1, "新建：OnCreate / OnOpen 各一次");

    // ===== B. 窗口打开期间视口变化去抖重排：业务直接写在控件上的运行态不得回退 =====
    Get<Label>("direct_text").Text = "运行期文案";
    Get<Label>("direct_text").TextColor = Color.FromArgb(255, 12, 34, 56);
    Get<Input>("direct_input").Text = "运行期输入";
    Get<Input>("direct_input").TextColor = Color.FromArgb(255, 98, 76, 54);
    var panel = Get<Panel>("direct_panel"); panel.Visible = false; panel.Background = Color.FromArgb(255, 0, 255, 0);
    DjuiButtonState.SetDisabled(Get<Button>("direct_button"), true);
    Get<Progress>("direct_bar").Value = 0.33f;
    DjuiBindingSystem.Set("coin_wen", "256");
    Resize(1000, 1700);
    Near((float)root.Width, 1000, "去抖重排已按新视口解算");
    Check(Get<Label>("direct_text").Text == "运行期文案", "重排不回退业务文本");
    Check(Get<Label>("direct_text").TextColor == Color.FromArgb(255, 12, 34, 56), "重排不回退业务字色");
    Check(Get<Input>("direct_input").Text == "运行期输入" && Get<Input>("direct_input").TextColor == Color.FromArgb(255, 98, 76, 54), "重排不回退输入框文本 / 字色");
    Check(!panel.Visible && panel.Background == Color.FromArgb(255, 0, 255, 0), "重排不回退业务显隐 / 底色");
    var disabledButton = Get<Button>("direct_button");
    Check(disabledButton.IsActuallyDisabled && disabledButton.Opacity == 0.5f, "重排不回退 SetDisabled 及其灰化视觉");
    Near(Get<Progress>("direct_bar").Value, 0.33f, "重排不回退业务进度值");
    Check(Get<Label>("coin").Text == "256" && Get<Panel>("mask").Visible && Get<Button>("upgrade").IsActuallyDisabled, "重排后 text / visible / disabled 绑定值仍在");
    Near(Get<Progress>("bar").Value, 0.8f, "重排后 value 绑定值仍在");
    Near(Get<Button>("upgrade").Opacity, 0.5f, "重排后 disabled 绑定按钮保持灰化");

    // ===== C. 关闭转场中途重开（CancelClosing）：不触发任何事件，运行态保留 =====
    DjuiWindowManagerV6.CloseWindow("town_main");
    Check(DjuiWindowManagerV6.IsOpen("town_main"), "关闭转场期间仍视为打开");
    Game.Tick();   // 转场推进一帧
    DjuiWindowManagerV6.OpenWindow("town_main");
    Settle(400);
    Check(openCount == 1 && closeCount == 0 && createCount == 1, "取消关闭不触发 OnClose / OnOpen / OnCreate");
    Check(DjuiWindowManagerV6.IsOpen("town_main"), "取消关闭后窗口仍打开");
    Check(Get<Label>("direct_text").Text == "运行期文案" && Get<Input>("direct_input").Text == "运行期输入" && !Get<Panel>("direct_panel").Visible && Get<Button>("direct_button").IsActuallyDisabled, "取消关闭的重排保留运行态");
    Near(Get<Progress>("direct_bar").Value, 0.33f, "取消关闭的重排保留业务进度值");
    Check(Get<Label>("coin").Text == "256" && Get<Panel>("mask").Visible && Get<Button>("upgrade").IsActuallyDisabled, "取消关闭后 text / visible / disabled 绑定值仍在");
    Near(Get<Progress>("bar").Value, 0.8f, "取消关闭后 value 绑定值仍在");

    // ===== D. 窗口池复用：重开的窗口回到 authored 出发点（JSON 声明过的内容态 + 绑定重放），运行动态内容由 OnOpen 重建 =====
    var coinBefore = Get<Label>("coin");
    Get<Panel>("plain").Visible = false;
    DjuiWindowManagerV6.CloseWindow("town_main");
    Settle(400);   // pop_out 播完 → OnClose → 摘栈进池
    Check(!DjuiWindowManagerV6.IsOpen("town_main") && closeCount == 1, "关闭转场结束：摘栈进池，OnClose 一次");
    DjuiBindingSystem.Set("coin_wen", "512");   // 池内先改绑定值，再重开
    DjuiWindowManagerV6.OpenWindow("town_main");
    Settle(400);
    var stats = DjuiWindowManagerV6.GetLifecycleStats();
    Check(stats.Built == 1 && stats.Reused == 1 && stats.Disposed == 0, "命中窗口池：不重建");
    Check(openCount == 2 && createCount == 1, "池复用只触发 OnOpen");
    Check(ReferenceEquals(Get<Label>("coin"), coinBefore), "池复用沿用原控件树");
    Check(Get<Label>("coin").Text == "512", "池复用：text 绑定值重放");
    Check(Get<Panel>("mask").Visible && Get<Button>("upgrade").IsActuallyDisabled, "池复用：visible / disabled 绑定值重放");
    Near(Get<Progress>("bar").Value, 0.8f, "池复用：value 绑定值重放");
    Near(Get<Button>("upgrade").Opacity, 0.5f, "池复用：disabled 绑定按钮灰化");
    Check(Get<Label>("direct_text").Text == "默认文案" && Get<Label>("direct_text").TextColor == Color.FromArgb(255, 0, 0, 0), "池复用：文本 / 字色回到 authored");
    Check(Get<Input>("direct_input").Text == "占位" && Get<Input>("direct_input").TextColor == Color.FromArgb(255, 0, 0, 0), "池复用：输入框文本 / 字色回到 authored");
    var resetPanel = Get<Panel>("direct_panel");
    Check(resetPanel.Visible && resetPanel.Background == Color.FromArgb(255, 255, 0, 0), "池复用：显隐 / 底色回到 authored");
    Check(!Get<Button>("direct_button").IsActuallyDisabled && Get<Button>("direct_button").Opacity == 1f, "池复用：禁用态回到 authored");
    Near(Get<Progress>("direct_bar").Value, 0.1f, "池复用：进度值回到 authored");
    Check(!Get<Panel>("plain").Visible, "池复用：未声明 authored 值的属性不写回（与建树首放同口径）");

    // ===== E. 宽屏层切换：authored 值确实变化的字段重新写入；同一层内的重排仍保留运行态 =====
    var wideText = Get<Label>("wide_label");
    Check(wideText.Text == "窄屏文案" && wideText.TextColor == Color.FromArgb(255, 0, 0, 0) && !Get<Panel>("wide_panel").Visible, "基础层：无覆盖值");
    wideText.Text = "窄屏运行期改写";
    Resize(1600, 900, unified: true);   // 物理宽高比 1.78 ≥ wideRatio 1.25 → 宽屏层
    Near((float)root.Width, 1600, "宽屏层重排已按新视口解算");
    Check(wideText.Text == "宽屏文案" && wideText.TextColor == Color.FromArgb(255, 0, 255, 0), "切到宽屏层：文本 / 字色覆盖生效");
    Check(Get<Panel>("wide_panel").Visible, "切到宽屏层：visible 覆盖生效");
    // 宽屏态的当前视图是每次重排新建的深拷贝：同一层内再重排，运行态仍须保留
    wideText.Text = "宽屏运行期改写";
    Get<Label>("direct_text").Text = "宽屏直接文案";
    Resize(1920, 1080);
    Near((float)root.Width, 1920, "宽屏层内重排已按新视口解算");
    Check(wideText.Text == "宽屏运行期改写" && Get<Label>("direct_text").Text == "宽屏直接文案", "宽屏层内重排不回退运行态");
    Check(Get<Label>("coin").Text == "512", "宽屏层内重排后 text 绑定值仍在");
    Resize(900, 1600);
    Check(wideText.Text == "窄屏文案" && wideText.TextColor == Color.FromArgb(255, 0, 0, 0) && !Get<Panel>("wide_panel").Visible, "切回基础层：覆盖失效");

    // ===== F. image 绑定 / SetImage 写穿会话模型：重排后沿用 =====
    DjuiBindingSystem.Set("hero_image", "image/djui/hero.png");
    var heroHost = Get<Panel>("hero");
    var heroVisual = Visual(heroHost);
    Check(heroVisual.Image == "image/djui/hero.png", "image 绑定首放");
    Resize(1000, 1700, unified: true);
    Check(ReferenceEquals(Visual(heroHost), heroVisual) && heroVisual.Image == "image/djui/hero.png", "重排后 image 绑定沿用同一绘制层");
    Check(DjuiWindowManagerV6.SetImage("town_main", "hero", "image/djui/hero2.png") && heroVisual.Image == "image/djui/hero2.png", "SetImage 换图");
    Resize(900, 1600);
    Check(heroVisual.Image == "image/djui/hero2.png", "重排后 SetImage 沿用");

    // ===== G. SetNodeUpdater 两种签名：新签名在非宽屏态下第二参与第一参同引用；旧签名照常回调 =====
    var rawLabel = Node("raw_label", "Label"); rawLabel.Text = new() { Text = "raw" };
    using var rawSession = new DjuiLayoutSessionV6("raw#1", new DjuiProjectV6(), new DjuiPageV6 { PageId = "raw", Root = new() { Id = "root", StarType = "Panel", Children = [rawLabel] } });
    rawSession.Register("raw_label", new Label());
    DjuiNodeV6? seenPrevious = null; var sameNode = false;
    rawSession.SetNodeUpdater((node, previous, _, _) => { seenPrevious = previous; sameNode = ReferenceEquals(node, previous); });
    rawSession.Relayout();
    Check(seenPrevious != null && sameNode, "非宽屏态重排：比对基准与当前节点同引用");
    var legacyCalls = 0;
    rawSession.SetNodeUpdater((_, _, _) => legacyCalls++);
    rawSession.Relayout();
    Check(legacyCalls == 1, "旧签名 SetNodeUpdater 仍可注册并回调");

    // ===== H. 零异常保障：构造/开窗/重排、SolveV6 判空、HasPage、TryParseColor 均不得触发首次机会异常 =====
    Check(firstChanceExceptions.Count == 0, $"建树/开窗/重排不应触发任何异常，实际: {string.Join(" | ", firstChanceExceptions)}");
    Check(DjuiLayoutSolverV6.SolveV6(null!, rawSession.CurrentPlan).Count == 0, "SolveV6(null, plan) 返回空字典");
    Check(DjuiLayoutSolverV6.SolveV6(new DjuiPageV6 { Root = null! }, rawSession.CurrentPlan).Count == 0, "SolveV6(Root=null) 返回空字典");
    Check(DjuiWindowManagerV6.HasPage("town_main"), "HasPage 已加载页面返回 true");
    Check(!DjuiWindowManagerV6.HasPage("not_exists"), "HasPage 不存在页面返回 false");
    Check(!DjuiWindowManagerV6.HasPage(""), "HasPage 空字符串返回 false");
    Check(DjuiTreeBuilderV6.TryParseColor("#0F8", out var c3) && c3 == Color.FromArgb(255, 0, 255, 136), "TryParseColor #RGB");
    Check(DjuiTreeBuilderV6.TryParseColor("#112233", out var c6) && c6 == Color.FromArgb(255, 17, 34, 51), "TryParseColor #RRGGBB");
    Check(DjuiTreeBuilderV6.TryParseColor("#11223380", out var c8) && c8 == Color.FromArgb(128, 17, 34, 51), "TryParseColor #RRGGBBAA");
    Check(DjuiTreeBuilderV6.TryParseColor("rgb(10, 20, 30)", out var crgb) && crgb == Color.FromArgb(255, 10, 20, 30), "TryParseColor rgb()");
    Check(DjuiTreeBuilderV6.TryParseColor("rgba(10, 20, 30, 0.5)", out var crgba) && crgba == Color.FromArgb(128, 10, 20, 30), "TryParseColor rgba()");
    foreach (var bad in new[] { "", "transparent", "#12", "#GGGGGG", "#1122334455", "rgba(1,2,3,bad)", "rgba(1,2,3,1.2.3)" })
        Check(!DjuiTreeBuilderV6.TryParseColor(bad, out _), $"TryParseColor 非法色值返回 false: {bad}");
    Check(firstChanceExceptions.Count == 0, $"判空/HasPage/TryParseColor 不应触发任何异常，实际: {string.Join(" | ", firstChanceExceptions)}");
}
finally
{
    AppDomain.CurrentDomain.FirstChanceException -= OnFirstChance;
    DjuiWindowManagerV6.CloseAll();
    Directory.SetCurrentDirectory(originalCwd);
    Directory.Delete(work, true);
}

Console.WriteLine($"PASS: {checks} checks; binding replay + runtime state across build/viewport/cancel-close/pool-reuse/wide-tier relayouts");
