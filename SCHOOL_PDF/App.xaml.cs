using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SchoolPdf.Services;
using iNKORE.UI.WPF.Modern;

namespace SchoolPdf;

public partial class App : Application
{
    /// <summary>启动参数带入的 PDF 路径（MainWindow 首次 Loaded 消费一次后置空）。</summary>
    internal static string? StartupFilePath;

    /// <summary>--smoke-ui 的报告路径：窗口显示成功后写结果并退出（构建机验证 UI 能否正常起来）。</summary>
    private string? _smokeUiReport;

    /// <summary>--smoke-open 的报告路径：打开内嵌样例 PDF，等预热结束再校验每页位图（构建机验证打开进度）。</summary>
    private string? _smokeOpenReport;

    /// <summary>--smoke-open 的页数：默认 12 页（整份预热）；传 300 这类大值验证窗口懒加载。</summary>
    private int _smokeOpenPages = Features.Diagnostics.SmokePdf.PageCount;

    private static readonly object LogLock = new();

    /// <summary>日志路径：保存在用户数据目录下（error.log）。</summary>
    private static readonly string LogPath =
        Path.Combine(AppDataPaths.DataDirectory, "error.log");

    private const int AttachParentProcess = -1;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 构建机自检：不创建主窗口，跑完 OCR/导出/Office 回转后按结果退出。
        if (e.Args.Length >= 3 && string.Equals(e.Args[0], "--self-test", StringComparison.OrdinalIgnoreCase))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            MainWindow = null;
            int code;
            try
            {
                code = Features.Conversion.SelfTest.Run(e.Args[1], e.Args[2]);
            }
            catch (Exception ex)
            {
                Log("SelfTest", ex);
                code = 2;
            }
            Shutdown(code);
            return;
        }

        // 构建机自检（侧车）：--self-test-store <报告路径>，跑完持久化往返用例后按结果退出。
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--self-test-store", StringComparison.OrdinalIgnoreCase))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            MainWindow = null;
            int code;
            try
            {
                code = Features.Diagnostics.InkStoreSelfTest.Run(e.Args[1]);
            }
            catch (Exception ex)
            {
                Log("InkStoreSelfTest", ex);
                code = 2;
            }
            Shutdown(code);
            return;
        }

        // 构建机自检（PPT 放映渲染）：--self-test-ppt <报告路径>，生成样例 PPTX 并校验幻灯片位图像素。
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--self-test-ppt", StringComparison.OrdinalIgnoreCase))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            MainWindow = null;
            int code;
            try
            {
                code = Features.Diagnostics.PptSelfTest.Run(e.Args[1]);
            }
            catch (Exception ex)
            {
                Log("PptSelfTest", ex);
                code = 2;
            }
            Shutdown(code);
            return;
        }

        // 构建机自检（UInk 核心级 + Inkeys 附加级）：--self-test-uink <样例目录> <报告路径>
        if (e.Args.Length >= 3 && string.Equals(e.Args[0], "--self-test-uink", StringComparison.OrdinalIgnoreCase))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            MainWindow = null;
            int code;
            try
            {
                code = Features.Diagnostics.UInkSelfTest.Run(e.Args[1], e.Args[2]);
            }
            catch (Exception ex)
            {
                Log("UInkSelfTest", ex);
                code = 2;
            }
            Shutdown(code);
            return;
        }

        // 构建机自检（界面冒烟）：--smoke-ui <报告路径>，正常建窗、显示 3 秒后写结果退出。
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--smoke-ui", StringComparison.OrdinalIgnoreCase))
        {
            _smokeUiReport = e.Args[1];
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }

        // 构建机自检（打开预热）：--smoke-open <报告路径>，用内嵌 12 页样例 PDF 走完整打开流程，
        // 断言「预热结束后每页都有位图、进度文案已复位」——回归“完全加载后再显示”这条链路。
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--smoke-open", StringComparison.OrdinalIgnoreCase))
        {
            _smokeOpenReport = e.Args[1];
            if (e.Args.Length >= 3 && int.TryParse(e.Args[2], out int pages) && pages > 0)
                _smokeOpenPages = pages;   // 大文档冒烟：300 页走窗口懒加载
            StartupFilePath = Features.Diagnostics.SmokePdf.CreateTempFile(_smokeOpenPages);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }

        // 触摸屏：设置界面里的滚动容器开启手指平移（WPF 默认只能拖滚动条）。
        RegisterSettingsTouchPanning();

        // 线程池最小线程数抬到核数以上：打开文档瞬间要同时干「取页尺寸 / 读墨迹库 / 渲染首屏」，
        // 线程池冷启动默认只给 1~2 个线程、每秒才补一个，排队会让打开慢上半秒。
        try
        {
            int cores = Environment.ProcessorCount;
            ThreadPool.SetMinThreads(Math.Max(8, cores), Math.Max(8, cores));
        }
        catch { /* 设置失败只是没享受到，不影响启动 */ }

        // 启动后台预热：提前加载 pdfium / sqlite 原生库（首次打开文档、首次读写墨迹库少等一截）。
        StartupPrewarm.Run();

        // 设置界面「墨迹保存清晰度上限」滑条：SettingsView.xaml 过大（80KB+），改由代码在
        // 「墨迹书写」页末尾追加一张 SettingsCard（1~4 倍，值写回 Settings.json）。
        RegisterInkQualityCard();

        // 挂接父控制台：诊断 Console.WriteLine 在终端启动/调试时可见（WinExe 默认无控制台；
        // 双击启动无父控制台时静默失败，不产生窗口）。error.log 只存错误，诊断不进 log。
        AttachConsole(AttachParentProcess);

        // 启动参数：取第一个非开关（不以 - 或 / 开头）的参数作为要打开的 PDF；
        // 文件不存在或不是 .pdf 则静默忽略（文件关联打开时传入的就是裸路径）。
        foreach (var arg in e.Args)
        {
            if (arg.StartsWith('-') || arg.StartsWith('/'))
                continue;
            try
            {
                var full = Path.GetFullPath(arg);
                if (string.Equals(Path.GetExtension(full), ".pdf", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(full))
                {
                    StartupFilePath = full;
                    break;
                }
            }
            catch
            {
                // 非法路径参数：忽略并继续尝试下一个。
            }
        }

        // 固定浅色主题，不跟随系统、不做深色模式。
        ThemeManager.Current.ApplicationTheme = ApplicationTheme.Light;

        // 注册带 pdf.ico 图标的 .pdf ProgID（HKCU，幂等；失败仅记日志）
        Services.FileAssociationService.Register();

        // 启动自动清理超期墨迹数据（"数据存储"设置）已移至 MainWindow Loaded 之后
        // 由 StartAutoCleanInkBackground 在后台线程执行：窗口先出现，清理不阻塞启动。

        // UI 线程未处理异常：记录后弹出错误弹窗并标记已处理，关闭弹窗后应用继续运行
        DispatcherUnhandledException += (_, args) =>
        {
            Log("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
            try { ErrorWindow.ShowError("DispatcherUnhandledException", args.Exception); }
            catch (Exception showEx) { Log("ErrorWindow.Show", showEx); }   // 弹窗自身失败不得再入异常循环
        };

        // 任意线程的致命未处理异常：记录后尽力而为弹窗（进程随后仍会终止，弹窗可能来不及显示）
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Log("AppDomain.UnhandledException", args.ExceptionObject as Exception);
            try
            {
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    try { ErrorWindow.ShowError("AppDomain.UnhandledException", args.ExceptionObject as Exception); }
                    catch { /* 兜底失败仅记上面的日志 */ }
                });
            }
            catch { /* UI 调度器不可用时跳过 */ }
        };

        // 未观察到的 Task 异常
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log("TaskScheduler.UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

#if DEBUG
        // 调试阶段：启动时弹出示例错误窗口（仅 DEBUG 编译生效，后续按需移除）
        //ErrorWindow.ShowError("调试示例",
        //    new InvalidOperationException("这是启动时弹出的示例错误窗口（仅 DEBUG 编译生效）。"));
#endif

        // 手动建主窗口（App.xaml 里不再声明 StartupUri：自检模式取值时 WPF 会把 null 直接抛异常，
        // 且自检必须不拉起任何窗口。这里显式创建，顺序与原来"OnStartup 之后建窗口"一致）。
        if (_smokeUiReport is { } stagePath0)
            Stage(stagePath0, "before-create");
        var shell = new MainWindow();
        if (_smokeUiReport is { } stagePath1)
            Stage(stagePath1, "after-create");
        MainWindow = shell;
        shell.Show();

        // PDF 页面墨迹自愈：双指手势的抬指事件丢失后 EditingMode 会永久停在 None（光标还在，但笔和手指都写不出墨迹）。
        // 在这里挂而不再等 Application.Activated：WM_ACTIVATEAPP 可能在窗口构造途中就派发，
        // 那时命名元素（PagesScrollViewer）还没赋值。Show 之后构造一定完成，EnableInkRecovery 自身还有兜底。
        shell.EnableInkRecovery();

        if (_smokeUiReport is { } stagePath2)
            Stage(stagePath2, "after-show");

        if (_smokeOpenReport is { } openReport)
            StartOpenSmoke(shell, openReport, _smokeOpenPages);

        if (_smokeUiReport is { } reportPath)
        {
            Stage(reportPath, "timer-start");
            var report = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            report.Tick += (_, _) =>
            {
                report.Stop();
                Stage(reportPath, "timer-tick");
                try
                {
                    File.WriteAllText(reportPath,
                        $"OK\nIsLoaded={shell.IsLoaded}\nWidth={shell.ActualWidth:F0}\nHeight={shell.ActualHeight:F0}\nTitle={shell.Title}\nPages={(shell.DataContext is ViewModels.MainViewModel vm ? vm.Pages.Count : -1)}");
                }
                catch (Exception ex)
                {
                    Log("SmokeUi", ex);
                }
                Shutdown(0);
            };
            report.Start();
        }
    }

    /// <summary>--smoke-open：等样例 PDF 打开且预热收尾后，校验页数/位图/进度文案并写报告退出。</summary>
    private void StartOpenSmoke(MainWindow shell, string reportPath, int expectedPages)
    {
        var vm = shell.DataContext as ViewModels.MainViewModel;
        int waitedMs = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            waitedMs += 100;
            bool ready = vm != null && vm.HasPdf && !vm.IsOpeningPdf && !vm.IsPreloadingOpen && vm.Pages.Count > 0;
            if (!ready && waitedMs < 60000)
                return;
            timer.Stop();
            try
            {
                int pages = vm?.Pages.Count ?? -1;
                int loaded = vm?.Pages.Count(p => p.Image != null) ?? -1;
                string progress = vm?.OpenProgressText ?? "?";
                bool fullPreload = expectedPages <= Features.Diagnostics.SmokePdf.FullPreloadMaxPages;
                // 整份预热：每页都要有位图；大文档：只预热首页窗口（预取半径 15，最多约 40 页），其余按需
                bool pageCheck = fullPreload
                    ? loaded == pages
                    : loaded >= 1 && loaded <= 40 && loaded < pages;
                bool pass = ready
                            && pages == expectedPages
                            && pageCheck
                            && progress == "正在打开";   // 收尾后文案复位成默认值
                var report = new StringBuilder();
                report.AppendLine(ready ? "OPEN-READY" : "OPEN-TIMEOUT");
                report.AppendLine($"Mode={(fullPreload ? "full" : "window")}");
                report.AppendLine($"Pages={pages}");
                report.AppendLine($"LoadedPages={loaded}");
                report.AppendLine($"ProgressText={progress}");
                report.AppendLine($"WaitedMs={waitedMs}");
                report.AppendLine($"Title={shell.Title}");
                report.AppendLine(pass ? "PASS" : "FAIL");
                File.WriteAllText(reportPath, report.ToString());
                Shutdown(pass ? 0 : 1);
            }
            catch (Exception ex)
            {
                Log("SmokeOpen", ex);
                Shutdown(1);
            }
        };
        timer.Start();
    }

    /// <summary>--smoke-ui 阶段心跳：把当前阶段追加到报告旁的 .stage 文件，用于定位启动卡在哪一步。</summary>
    private static void Stage(string reportPath, string stage)
    {
        try
        {
            File.AppendAllText(reportPath + ".stage", $"{DateTime.Now:HH:mm:ss.fff} {stage}{Environment.NewLine}");
        }
        catch { /* 心跳失败不影响主流程 */ }
    }

    /// <summary>设置界面追加「墨迹保存清晰度上限」滑条（见 <see cref="AttachInkQualityCard"/>）。</summary>
    private void RegisterInkQualityCard()
    {
        void OnActivated(object? sender, EventArgs e)
        {
            // 窗口首帧渲染后才注入：SettingsView 的 ScrollViewer 内容面板此时才建好。
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                if (MainWindow is SchoolPdf.MainWindow window && AttachInkQualityCard(window))
                    Activated -= OnActivated;
            });
        }
        Activated += OnActivated;
    }

    private static bool _inkQualityCardAttached;

    /// <summary>往「墨迹书写」设置页末尾追加一张清晰度滑条卡片（1~4 倍）。
    /// 返回 true 表示已处理（无论注入成功或已注入过），调用方据此摘掉 Activated 钩子。</summary>
    private static bool AttachInkQualityCard(DependencyObject root)
    {
        if (_inkQualityCardAttached)
            return true;
        var view = FindDescendant<SchoolPdf.Controls.SettingsView>(root);
        var section = view?.FindName("WritingSection") as DependencyObject;
        var panel = section == null ? null : FindCardsPanel(section);
        if (panel == null)
            return false;   // 可视化树尚未建好，下次 Activated 再试

        var card = new iNKORE.UI.WPF.Modern.Controls.SettingsCard
        {
            Header = "墨迹保存清晰度上限",
            Description = "保存批注时墨迹按页面实际像素自适应生成，这里设上限：越大越清晰，内存和 PDF 体积同步增加。"
        };
        var slider = new Slider
        {
            Minimum = 1,
            Maximum = 4,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Width = 220,
            VerticalAlignment = VerticalAlignment.Center
        };
        var valueText = new TextBlock
        {
            Margin = new Thickness(12, 0, 0, 0),
            MinWidth = 100,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };

        double initial = SettingsService.Load().InkExportQualityScale;
        if (initial < 1 || initial > 4)
            initial = 4;
        slider.Value = initial;
        SetInkQualityText(valueText, initial);
        slider.ValueChanged += (_, args) =>
        {
            double value = Math.Clamp(args.NewValue, 1, 4);
            SetInkQualityText(valueText, value);
            try
            {
                var settings = SettingsService.Load();
                settings.InkExportQualityScale = value;
                SettingsService.Save(settings);
            }
            catch (Exception ex)
            {
                Log("墨迹清晰度设置", ex);
            }
        };

        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(slider);
        content.Children.Add(valueText);
        card.Content = content;
        panel.Children.Add(card);
        _inkQualityCardAttached = true;
        return true;
    }

    private static void SetInkQualityText(TextBlock text, double scale)
        => text.Text = $"×{scale:0.#}（约 {scale * 96:0}dpi）";

    /// <summary>在设置页里找到承载 SettingsCard 的内容面板（ScrollViewer 的 Content 即卡片容器）。</summary>
    private static Panel? FindCardsPanel(DependencyObject node)
    {
        if (node is ScrollViewer { Content: Panel panel })
            return panel;
        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            Panel? found = FindCardsPanel(VisualTreeHelper.GetChild(node, i));
            if (found != null)
                return found;
        }
        return null;
    }

    private static T? FindDescendant<T>(DependencyObject node) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is T match)
                return match;
            T? nested = FindDescendant<T>(child);
            if (nested != null)
                return nested;
        }
        return null;
    }

    /// <summary>设置界面触摸滚动修复：WPF ScrollViewer 的 PanningMode 默认是 None，手指按住拖动
    /// 不会被当成滚动，触摸屏上只能去拖细滚动条（鼠标滚轮另有一套 PreviewMouseWheel 处理）。
    /// 这里在类级别挂 ScrollViewer 的 Loaded，给设置覆盖层及其弹窗内、且**没有显式设置**过
    /// PanningMode 的滚动容器开启垂直平移。
    /// 不显式设置的一律跳过：PDF 阅读区 PagesScrollViewer 在 XAML 里写死 None（单指平移由
    /// MainWindow 的自定义手势接管，开 panning 会抢书写手势），不能被这里误改。</summary>
    private static void RegisterSettingsTouchPanning()
    {
        EventManager.RegisterClassHandler(typeof(ScrollViewer), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is not ScrollViewer scrollViewer)
                    return;
                // ReadLocalValue 为 UnsetValue = 没在任何地方显式赋值（XAML 里写 None 也算显式）
                if (scrollViewer.ReadLocalValue(ScrollViewer.PanningModeProperty) != DependencyProperty.UnsetValue)
                    return;
                if (!IsInsideSettingsSurface(scrollViewer))
                    return;
                scrollViewer.PanningMode = PanningMode.VerticalOnly;
            }));
    }

    /// <summary>是否位于设置界面内（设置覆盖层本体，或它弹出的内容对话框）。</summary>
    private static bool IsInsideSettingsSurface(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is SchoolPdf.Controls.SettingsView || node is iNKORE.UI.WPF.Modern.Controls.ContentDialog)
                return true;
            DependencyObject? parent = node is Visual ? VisualTreeHelper.GetParent(node) : null;
            parent ??= LogicalTreeHelper.GetParent(node);
            node = parent;
        }
        return false;
    }

    /// <summary>追加一行日志到用户数据目录下的错误日志文件。</summary>
    public static void Log(string source, Exception? ex)
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append("] ")
          .Append(source);
        if (ex != null)
            sb.AppendLine().Append(ex);
        sb.AppendLine().Append(new string('-', 80));

        lock (LogLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath) ?? AppContext.BaseDirectory);
                File.AppendAllText(LogPath, sb.ToString());
            }
            catch
            {
                // 日志写入失败不阻塞应用。
            }
        }
    }

    /// <summary>追加一段纯文本诊断日志（时间戳 + 分隔线与 Log 一致）。</summary>
    public static void LogText(string text)
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append("] ")
          .AppendLine(text).AppendLine(new string('-', 80));

        lock (LogLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath) ?? AppContext.BaseDirectory);
                File.AppendAllText(LogPath, sb.ToString());
            }
            catch
            {
                // 日志写入失败不阻塞应用。
            }
        }
    }
}
