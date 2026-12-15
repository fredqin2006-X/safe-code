using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;
using SafeCode.Core;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SafeCode.Desktop;

public sealed class MainWindow : Window
{
    private readonly WebView2 browser = new();
    private readonly WindowsClients clients = new();
    private readonly ClientServices services;
    private readonly ClientPreferences preferences;
    private DownloadedInstaller? downloadedUpdate;
    private bool installingUpdate;
    private int maintenanceOperations;
    private readonly CancellationTokenSource lifetime = new();
    private SshSession? session;
    private readonly WorkspaceSessions backgroundSessions = new();
    private CancellationTokenSource? connecting;
    private bool connectionPending;
    private (string Token,HostKeyInfo Key)? pendingHostTrust;
    private readonly object logLock=new();
    private readonly Queue<(string Step,string Line)> logQueue=new();
    private readonly Dictionary<string,DiagnosticTrace> diagnosticTraces=new();
    private CancellationTokenSource? browsing;
    private readonly System.Windows.Threading.DispatcherTimer logTimer=new(){Interval=TimeSpan.FromMilliseconds(120)};
    private readonly System.Windows.Threading.DispatcherTimer integrationTimer=new(){Interval=TimeSpan.FromSeconds(5)};
    private bool integrationSampling;
    private string activeStep = "";
    private bool deploying;
    private GatewayWindow? gatewayWindow;
    private DesktopKeyAccess.ManagementTarget? openIssuer;
    private (SshSession Session,int Generation,bool Enabled,string Outcome)? gatewayObservation;
    private bool closingApproved;
    private bool exitRequested,exitInProgress;
    private WindowState mainWindowState = WindowState.Normal;
    private (string Layout, bool Wide)? deferredLayout;
    private const string MainPageUrl = "https://safe-code.local/web/index.html";
    private readonly MainPageRecovery mainPageRecovery = new();
    private MountTray? mountTray;
    private DesktopKeyAccess? keyAccess;
    private DesktopKeyAccess.DeviceSetup? pendingKeyDevice;
    private WindowsDeviceTunnel? keyDeviceTunnel;
    private SshSession? keyStartedHost;
    private WindowsHostControl? hostControl;
    private ClaudeCodexBridge? claudeBridge;
    private string? acceptanceFingerprint;
    private readonly string[] arguments;
    private readonly ConnectionSettings? supportSettings;
    private readonly string? supportFingerprint;
    private bool IsAcceptance=>arguments.Length>=3&&(arguments[0]=="--acceptance"||arguments[0]=="--services-acceptance"||arguments[0]=="--connection-acceptance"||arguments[0]=="--maintenance-acceptance"||arguments[0]=="--ip-acceptance"||arguments[0]=="--updates-acceptance");
    private bool CanReportDiagnostics=>!IsAcceptance;
    private readonly string dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SafeCode");
    private string? pendingTrialCode;
    internal void ReceiveWebsiteTrial(string code)
    {
        if (!WebsiteTrialPipe.Valid(code)) return;
        pendingTrialCode = code;
        ShowMainWindow();
        _ = PresentWebsiteTrialAsync();
    }

    private async Task PresentWebsiteTrialAsync()
    {
        var page = browser.CoreWebView2;
        if (pendingTrialCode == null || page?.Source != "https://safe-code.local/web/index.html") return;
        var code = pendingTrialCode;
        try
        {
            if (await page.ExecuteScriptAsync("typeof window.safeCodeWebsiteTrial === 'function'") != "true") return;
            if (pendingTrialCode != code) return;
            pendingTrialCode = null;
            await page.ExecuteScriptAsync("void window.safeCodeWebsiteTrial(" + JsonSerializer.Serialize(code) + ")");
        }
        catch (InvalidOperationException) { pendingTrialCode ??= code; }
    }

    private void ResizeForScreen(string layout, bool wide)
    {
        if (WindowState != WindowState.Normal) { deferredLayout = (layout, wide); return; }
        deferredLayout = null;
        // Each screen opens at a size that shows all of it and cannot shrink below the size
        // its layout was designed for. Heights include the 43px title bar drawn by the page.
        var (width, height, minWidth, minHeight) = layout switch
        {
            "connecting" => (535, 106, 535, 106),
            "failed" => (535, 173, 535, 173),
            "identity" => (520, 390, 520, 390),
            "api" => (720, 780, 660, 535),
            _ => wide ? (900, 740, 820, 720) : (360, 536, 360, 536)
        };
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var area = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        var origin = PointToScreen(new System.Windows.Point());
        double w = Math.Min(width, area.Width / dpi.DpiScaleX);
        double h = Math.Min(height, area.Height / dpi.DpiScaleY);
        // Keep the centre on the same monitor, including monitors left of the primary display.
        double x = Math.Clamp(origin.X + (ActualWidth - w) * dpi.DpiScaleX / 2,
            area.Left, Math.Max(area.Left, area.Right - w * dpi.DpiScaleX));
        double y = Math.Clamp(origin.Y + (ActualHeight - h) * dpi.DpiScaleY / 2,
            area.Top, Math.Max(area.Top, area.Bottom - h * dpi.DpiScaleY));
        MinWidth = Math.Min(minWidth, area.Width / dpi.DpiScaleX);
        MinHeight = Math.Min(minHeight, area.Height / dpi.DpiScaleY);
        Left += (x - origin.X) / dpi.DpiScaleX;
        Top += (y - origin.Y) / dpi.DpiScaleY;
        Width = w;
        Height = h;
    }

    public MainWindow(string[] arguments)
    {
        this.arguments=arguments;
        if(arguments.Contains("--acceptance")||arguments.Contains("--services-acceptance"))dataDirectory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SafeCode-Acceptance");
        if(arguments.Contains("--connection-acceptance")){dataDirectory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SafeCode-Connection-Acceptance");LocalSecrets.DirectoryOverride=dataDirectory;}
        if(arguments.Contains("--maintenance-acceptance")){
            using var testConfig=JsonDocument.Parse(File.ReadAllText(arguments[1]));var target=testConfig.RootElement;supportSettings=LocalSecrets.Load();
            if(supportSettings==null||supportSettings.Host!=target.GetProperty("allowedHost").GetString()||!target.GetProperty("allowMaintenance").GetBoolean())throw new InvalidOperationException("维护验收需要明确指定已授权的测试目标。");
            supportFingerprint=new HostTrustStore(dataDirectory).Describe(supportSettings.Host,supportSettings.Port,"").PreviousFingerprint;
            if(string.IsNullOrEmpty(supportFingerprint)||supportFingerprint!=target.GetProperty("expectedFingerprint").GetString())throw new InvalidOperationException("验收目标指纹未匹配已确认记录。");
            dataDirectory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SafeCode-Maintenance-Acceptance");LocalSecrets.DirectoryOverride=dataDirectory;
        }
        if(arguments.Length>=1&&arguments[0] is "--ip-acceptance" or "--ip-manual")
        {
            dataDirectory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SafeCode-IP-Acceptance");LocalSecrets.DirectoryOverride=dataDirectory;
            if(arguments[0]=="--ip-acceptance")
            {
                using var cfg=JsonDocument.Parse(File.ReadAllText(arguments[1]));
                if(!cfg.RootElement.GetProperty("allowNetworkChanges").GetBoolean()||cfg.RootElement.GetProperty("host").GetString()!=cfg.RootElement.GetProperty("ingressIp").GetString())throw new InvalidOperationException("IP 验收需要明确授权并指定目标入口。");
                acceptanceFingerprint=cfg.RootElement.GetProperty("fingerprint").GetString();
            }
        }
        if(arguments.Length>=3&&arguments[0]=="--updates-acceptance"){dataDirectory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SafeCode-Updates-Acceptance");LocalSecrets.DirectoryOverride=dataDirectory;}
        services=new ClientServices(dataDirectory);preferences=new ClientPreferences(dataDirectory);
        clients.ResizePreferences=new RdpResizePreferences(dataDirectory);
        if(CanReportDiagnostics)clients.DisplayOperationCompleted=error=>
        {
            var trace=services.BeginDiagnostic("desktop_display");
            if(trace!=null)_=services.SendDiagnosticAsync(trace,error,lifetime.Token);
        };
        Title = "Safe Code"; Width = 360; Height = 536;
        UseLayoutRounding = SnapsToDevicePixels = true;
        MinWidth = 360; MinHeight = 536; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.CanResize; Background = Brushes.White;
        Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/Icons/safe-code-shortcut.ico"));
        // Remove the native caption strip as well as the HTML caption; keep edge resizing.
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 0, ResizeBorderThickness = new Thickness(5), GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false, NonClientFrameEdges = System.Windows.Shell.NonClientFrameEdges.None
        });
        Content = browser;
        logTimer.Tick+=async(_,_)=>await FlushLogsAsync();logTimer.Start();
        void PowerChanged(object sender,PowerModeChangedEventArgs args)
        {
            if(args.Mode is PowerModes.Suspend or PowerModes.Resume)
            {
                keyDeviceTunnel?.Invalidate();
                session?.InvalidateHostVerification();
            }
        }
        SystemEvents.PowerModeChanged+=PowerChanged;
        Closed+=(_,_)=>SystemEvents.PowerModeChanged-=PowerChanged;
        Loaded += LoadMainPage;
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Normal && deferredLayout is {} next)
                Dispatcher.BeginInvoke(() => ResizeForScreen(next.Layout, next.Wide));
        };
        if(!IsAcceptance)
        {
            keyAccess=new DesktopKeyAccess(dataDirectory,LocalSecrets.Protect,LocalSecrets.Unprotect,diagnostics:CanReportDiagnostics?services:null, authorizePolicy:WindowsPolicyConsent.Apply);
            Activated+=(_,_)=>keyAccess?.WakeHistory();
            claudeBridge=new ClaudeCodexBridge(dataDirectory);
            integrationTimer.Tick+=async(_,_)=>
            {
                if(integrationSampling)return;integrationSampling=true;
                try{await claudeBridge.RefreshAsync(lifetime.Token);await claudeBridge.TickAsync(lifetime.Token);}
                catch(OperationCanceledException){}
                catch(Exception){}
                finally{integrationSampling=false;}
            };
            integrationTimer.Start();
            mountTray=new MountTray(this,()=>session?.GetMountStatus()??new(0,"idle","未挂载目录",0,0,0,0,0),ShowMainWindow,ReconnectMountsFromTrayAsync,()=>{exitRequested=true;Close();},PublishMountStatus,TrayStatus,()=>KeyAccess.ListKeysAsync(lifetime.Token),
                async id=>await KeyAccess.SavedBalanceAsync(id,lifetime.Token),dataDirectory);
            StateChanged += (_, _) =>
            {
                if (WindowState == WindowState.Minimized) HideMainWindow();
                else mainWindowState = WindowState;
            };
        }
        Closing += async (_, e) =>
        {
            if(!closingApproved&&(exitInProgress||installingUpdate)){e.Cancel=true;return;}
            if(!closingApproved&&!IsAcceptance&&!exitRequested&&(session?.HasMounts==true||hostControl?.Enabled==true||claudeBridge?.Running==true||keyAccess?.Running==true||deploying))
            {e.Cancel=true;HideMainWindow();mountTray?.NotifyHidden();return;}
            if(!closingApproved&&(connectionPending||deploying||maintenanceOperations>0||gatewayWindow?.Busy==true))
            {e.Cancel=true;exitRequested=false;ShowMainWindow();MessageBox.Show(this,"任务正在执行，请等待完成后退出。","Safe Code");return;}
            if(!closingApproved)
            {
                e.Cancel=true;
                exitInProgress=true;
                mountTray?.SetExiting(true);
                integrationTimer.Stop();
                try
                {
                    await System.Windows.Threading.Dispatcher.Yield();
                    // Confirm synchronization before releasing the authenticated file channel.
                    if(session is {HasMounts:true} mounted)await Task.Run(()=>mounted.UnmountAsync(lifetime.Token));
                    if(claudeBridge?.Running==true)await claudeBridge.StopAsync(lifetime.Token,suspend:true);
                    await StopKeyDeviceAsync();
                    if(hostControl?.Enabled==true)await hostControl.DisableAsync(lifetime.Token);
                    if(keyAccess!=null)await keyAccess.StopAsync();
                    closingApproved=true;
                }
                catch(Exception error)
                {
                    exitRequested=false;
                    ShowMainWindow();
                    MessageBox.Show(this,ConnectionErrors.DescribeOperation(error),"暂未退出",MessageBoxButton.OK,MessageBoxImage.Warning);
                }
                finally
                {
                    exitInProgress=false;
                    if(!closingApproved){mountTray?.SetExiting(false);if(!IsAcceptance)integrationTimer.Start();}
                }
                if(closingApproved)Close();
                return;
            }
            claudeBridge?.Dispose();hostControl?.Dispose();mountTray?.Dispose();integrationTimer.Stop();logTimer.Stop();lifetime.Cancel();services.Dispose();clients.Dispose();session?.Dispose();backgroundSessions.Dispose();browser.Dispose();
        };
    }
    private async void LoadMainPage(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadMainPage;
        await InitializeAsync();
    }

    private void HideMainWindow()
    {
        // Hide the WebView before its host so it can be shown again in a laid-out window.
        browser.Visibility = Visibility.Hidden;
        Hide();
        ShowInTaskbar = false;
    }

    internal bool ActivateFromLaunch(string? code)
    {
        if (exitInProgress || closingApproved || lifetime.IsCancellationRequested) return false;
        if (code == null) ShowMainWindow();
        else ReceiveWebsiteTrial(code);
        return true;
    }

    private void ShowMainWindow()
    {
        var restoredState = mainWindowState;
        mainPageRecovery.WindowShown();
        ShowInTaskbar = true;
        Show();
        WindowState = restoredState;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!IsVisible || lifetime.IsCancellationRequested) return;
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            // A re-shown WPF window can still have the native minimized state.
            if (IsIconic(handle))
                ShowWindow(handle, restoredState == WindowState.Maximized ? ShowMaximized : RestoreWindow);
            Activate();
            browser.Visibility = Visibility.Visible;
            RecoverMainPage();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void ScheduleMainPageRecovery(string detail)
    {
        RecordMainPageFailure(detail);
        mainPageRecovery.Failed();
        _ = Dispatcher.InvokeAsync(RecoverMainPage, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void RecoverMainPage()
    {
        if (lifetime.IsCancellationRequested || browser.CoreWebView2 is not { } view) return;
        switch (mainPageRecovery.Next(IsVisible && WindowState != WindowState.Minimized))
        {
            case MainPageAction.Reload:
                try { view.Navigate(MainPageUrl); }
                catch (COMException error) { ScheduleMainPageRecovery($"Navigate: {error.HResult:X8}"); }
                break;
            case MainPageAction.ShowError:
                MessageBox.Show(this, "主界面重新加载失败。请从托盘重新打开主窗口再试一次。", "Safe Code", MessageBoxButton.OK, MessageBoxImage.Warning);
                break;
        }
    }

    private void RecordMainPageFailure(string detail)
    {
        try
        {
            File.WriteAllText(Path.Combine(dataDirectory, "last-error.txt"),
                $"{DateTimeOffset.Now:O} Safe Code main WebView: {detail}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    private async Task ReconnectMountsFromTrayAsync()
    {
        if(exitInProgress||session is not {HasMounts:true} target)return;
        var trace=CanReportDiagnostics?services.BeginDiagnostic("mount_reconnect"):null;
        Exception? failure=null;
        try
        {
            await Task.Run(()=>target.RecoverMountsAsync(lifetime.Token),lifetime.Token);
            var status=target.GetMountStatus();
            if(status.State is "reconnecting" or "attention")failure=status.AuthenticationRequired
                ? new Renci.SshNet.Common.SshAuthenticationException("Mount authentication required.") : new IOException();
        }
        catch(Exception error){failure=error;MessageBox.Show(this,ConnectionErrors.DescribeOperation(error),"挂载守护");}
        finally{if(trace!=null)_=services.SendDiagnosticAsync(trace,failure,lifetime.Token);}
    }

    private Task<T> RunWithDiagnosticAsync<T>(string operation,Func<Task<T>> run,bool background=false)
        =>CanReportDiagnostics?services.WithDiagnosticAsync(operation,run,lifetime.Token,background):run();

    private async Task<JsonElement> ReadGatewayStatusAsync(SshSession target)
    {
        var previous=gatewayObservation;
        bool recovering=previous is {Enabled:true,Outcome:not "none"} saved&&ReferenceEquals(saved.Session,target);
        var trace=CanReportDiagnostics?services.BeginDiagnostic(recovering?"gateway_reconnect":"gateway_status",true):null;
        bool enabled=false;
        Exception? failure=null;
        try
        {
            var status=await target.ReadPublicGatewayAsync(true,lifetime.Token);
            enabled=status.TryGetProperty("enabled",out var field)&&field.ValueKind==JsonValueKind.True;
            return status;
        }
        catch(Exception error){failure=error;throw;}
        finally
        {
            if(trace!=null&&ReferenceEquals(session,target))
            {
                bool knownEnabled=failure!=null&&previous is {Enabled:true} prior&&ReferenceEquals(prior.Session,target);
                var next=(Session:target,Generation:trace.Generation,Enabled:enabled||knownEnabled,Outcome:DiagnosticTrace.ErrorKind(failure));
                bool changed=gatewayObservation!=next;
                gatewayObservation=next;
                if(changed)_=services.SendDiagnosticAsync(trace,failure,lifetime.Token);
            }
        }
    }
    private object TrayStatus()
    {
        var host=keyDeviceTunnel?.Status(hostControl?.Enabled==true)??hostControl?.Status;
        var c=claudeBridge?.Status;
        return new {apiMode=preferences.PrefersApiAccess,running=keyAccess?.Running==true,startedAt=keyAccess?.StartedAt,connection=keyAccess?.ConnectionStatus,
            mount=session?.GetMountStatus(),host=new{enabled=host?.Enabled==true},exiting=exitInProgress,
            codex=IntegrationTrayPresenter.Codex(c?.Running==true,c?.Connected==true,c?.StartedAt,c?.StoppedAt,c?.Usage,c?.UsageSource??"",DateTimeOffset.UtcNow)};
    }
    private void PublishMountStatus(MountStatus status)
    {
        if(browser.CoreWebView2!=null&&!lifetime.IsCancellationRequested)_=Publish();
        async Task Publish(){try{await browser.CoreWebView2.ExecuteScriptAsync("window.safeCodeMountStatus?.("+JsonSerializer.Serialize(status,JsonDefaults.Options)+")");}catch{}}
    }
    private async Task InitializeAsync()
    {
        try
        {
            if(IsAcceptance)File.AppendAllText(arguments[2]+".stage.log","窗口已加载\n");
            Directory.CreateDirectory(dataDirectory);
            var options = new CoreWebView2EnvironmentOptions();
            if(IsAcceptance)options.AdditionalBrowserArguments="--disable-gpu";
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(dataDirectory, "WebView"), options);
            await browser.EnsureCoreWebView2Async(environment);
            if(IsAcceptance)File.AppendAllText(arguments[2]+".stage.log","WebView 已就绪\n");
            if (arguments.Length>=3&&arguments[0]=="--acceptance")
            { using var cfg = JsonDocument.Parse(File.ReadAllText(arguments[1])); acceptanceFingerprint = cfg.RootElement.GetProperty("fingerprint").GetString(); }
            browser.CoreWebView2.SetVirtualHostNameToFolderMapping("safe-code.local", Path.Combine(AppContext.BaseDirectory, "Web"), CoreWebView2HostResourceAccessKind.DenyCors);
            await browser.CoreWebView2.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache);
            if(IsAcceptance)await browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync("window.__safeCodeAcceptance=true;window.__safeCodeConnectionAcceptance="+(arguments[0]=="--connection-acceptance"?"true":"false")+";");
            if(ClientServices.UpdatesDisabled)
                await browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync("window.__safeCodeFixedVersion="+JsonSerializer.Serialize(ClientServices.Version)+";");
            await browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync("""
                window.__safeCodeDesktop=true;
                for(const name of ['click','keydown'])document.addEventListener(name,e=>{if(!window.safeCodeNativeReady&&!e.target.closest?.('[data-safe-code-startup-close]')){e.preventDefault();e.stopImmediatePropagation();}},true);
                document.addEventListener('DOMContentLoaded',()=>{
                  if(window.safeCodeNativeReady)return;
                  document.querySelector('main')?.setAttribute('inert','');
                  const panel=document.createElement('div');panel.style.cssText='position:fixed;inset:0;background:white;display:grid;place-content:center;padding:35px;font:14px system-ui,sans-serif;color:#4b6654;text-align:center';
                  const message=document.createElement('p');message.textContent='客户端核心模块加载失败，已停止运行。请检查软件包是否完整。';
                  const close=document.createElement('button');close.setAttribute('data-safe-code-startup-close','');close.textContent='退出';close.onclick=()=>window.chrome.webview.postMessage({id:'failed-startup-close',op:'window.close',args:{}});panel.append(message,close);document.body.append(panel);
                });
                """);
            browser.CoreWebView2.Settings.IsPasswordAutosaveEnabled=false;
            browser.CoreWebView2.Settings.IsGeneralAutofillEnabled=false;
            browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            browser.CoreWebView2.Settings.IsStatusBarEnabled = false;
            browser.CoreWebView2.Settings.AreDevToolsEnabled = false;
            ulong mainNavigation = 0;
            browser.CoreWebView2.NavigationStarting += (_, e) =>
            {
                if (e.Uri.StartsWith("https://safe-code.local/", StringComparison.Ordinal)) { mainNavigation = e.NavigationId; return; }
                e.Cancel = true;
                if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && (uri.Scheme == "https" || uri.Scheme == "http")) WindowsClients.OpenUrl(e.Uri);
            };
            browser.CoreWebView2.NewWindowRequested += (_, e) => { e.Handled = true; try { WindowsClients.OpenUrl(e.Uri); } catch { } };
            browser.CoreWebView2.WebMessageReceived += OnMessage;
            browser.CoreWebView2.ProcessFailed += (_, e) =>
            {
                var detail = $"ProcessFailed: {e.ProcessFailedKind}, {e.Reason}, {e.ExitCode}";
                if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
                    ScheduleMainPageRecovery(detail);
                else RecordMainPageFailure(detail);
            };
            browser.CoreWebView2.NavigationCompleted += async (_, e) =>
            {
                if (e.NavigationId != mainNavigation || e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
                if (!e.IsSuccess || e.HttpStatusCode >= 400)
                {
                    ScheduleMainPageRecovery($"NavigationCompleted: {e.WebErrorStatus}, HTTP {e.HttpStatusCode}");
                    return;
                }
                mainPageRecovery.Loaded();
                await PresentWebsiteTrialAsync();
                if(e.IsSuccess&&IsAcceptance){if(arguments[0]=="--updates-acceptance")await browser.CoreWebView2.ExecuteScriptAsync("window.safeCodeRunUpdateAcceptance()");else if(arguments[0]=="--ip-acceptance"){using var cfg=JsonDocument.Parse(File.ReadAllText(arguments[1]));await browser.CoreWebView2.ExecuteScriptAsync("window.safeCodeRunIpAcceptance("+cfg.RootElement.GetRawText()+")");}else if(arguments[0]=="--maintenance-acceptance")await browser.CoreWebView2.ExecuteScriptAsync("window.safeCodeRunMaintenanceAcceptance()");else if(arguments[0]=="--connection-acceptance"){using var cfg=JsonDocument.Parse(File.ReadAllText(arguments[1]));await browser.CoreWebView2.ExecuteScriptAsync("window.safeCodeRunConnectionAcceptance("+cfg.RootElement.GetRawText()+")");}else if(arguments[0]=="--services-acceptance")await browser.CoreWebView2.ExecuteScriptAsync("window.safeCodeRunServicesAcceptance()");else await RunAcceptanceAsync(arguments[1],arguments[2]);}
            };
            browser.Source = new Uri(MainPageUrl);
        }
        catch (Exception error)
        {
            if(IsAcceptance)File.WriteAllText(arguments[2]+".error.txt",error.ToString());
            MessageBox.Show(this, "客户端初始化失败。请安装 Microsoft Edge WebView2 Runtime。\n\n" + ConnectionErrors.DescribeOperation(error), "Safe Code", MessageBoxButton.OK, MessageBoxImage.Warning); Close();
        }
    }
    private async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!e.Source.StartsWith("https://safe-code.local/", StringComparison.Ordinal)) return;
        string id = "",operation="";
        DiagnosticTrace? diagnostic=null;Exception? diagnosticError=null;
        try
        {
            using var document = JsonDocument.Parse(e.WebMessageAsJson); var root = document.RootElement;
            id = root.GetProperty("id").GetString() ?? ""; operation = root.GetProperty("op").GetString() ?? "";
            if(IsAcceptance)File.AppendAllText(arguments[2]+".stage.log","RPC "+operation+"\n");
            var args = root.TryGetProperty("args", out var value) ? value : default;
            if(exitInProgress)throw new InvalidOperationException("正在安全退出，请稍候。");
            if(installingUpdate)throw new InvalidOperationException("正在准备安装更新，请稍候。");
            bool maintenance=operation is "cloud.install" or "cloud.expose" or "mount.install" or "mount.apply" or "ip.apply" or "terminal" or "host.enable" or "host.disable" or "bridge.start" or "bridge.stop" or "safeCodeApi.enablePublic" or "safeCodeApi.deployWebsite" or "safeCodeApi.repair" or "desktopKey.enable" or "desktopKey.authorizeDevice" or "desktopKey.refreshModels" or "desktopKey.disable" or "connection.reauthenticate";
            bool keyChange=operation is "desktopKey.enable" or "desktopKey.authorizeDevice" or "desktopKey.disable" or "desktopKey.cancelDevice";
            if(keyChange&&maintenanceOperations>0)throw new InvalidOperationException("请等待当前操作完成。");
            if(maintenance)maintenanceOperations++;
            if(CanReportDiagnostics)
            {
                string? diagnosticOperation=DiagnosticTrace.OperationFor(operation,args);
                if(diagnosticOperation!=null)diagnostic=services.BeginDiagnostic(diagnosticOperation,DiagnosticTrace.IsBackgroundOperation(diagnosticOperation,args));
                if(diagnostic!=null)lock(logLock)diagnosticTraces[diagnostic.Operation]=diagnostic;
            }
            object? answer;try{answer=await HandleAsync(operation,args,error=>diagnosticError=error);}finally{if(maintenance)maintenanceOperations--;}

            await FlushLogsAsync();
            await RespondAsync(id, answer, null);
        }
        catch (Exception error) { KeyEnableDiagnosis.MarkRpcFailure(operation,error);diagnosticError=error;string? issue=diagnostic==null?null:services.RecordFailure(diagnostic,error);await RespondAsync(id, null, ConnectionErrors.DescribeOperation(error)+(issue==null?"":"\n问题编号："+issue)); }
        finally
        {
            if(diagnostic!=null)
            {
                lock(logLock){if(diagnosticTraces.GetValueOrDefault(diagnostic.Operation)==diagnostic)diagnosticTraces.Remove(diagnostic.Operation);}
                if(operation!="connect"||pendingHostTrust==null||diagnosticError!=null)_=services.SendDiagnosticAsync(diagnostic,diagnosticError,lifetime.Token);
            }
        }
    }
    private DesktopKeyAccess KeyAccess => keyAccess??=new DesktopKeyAccess(dataDirectory,LocalSecrets.Protect,
        LocalSecrets.Unprotect,diagnostics:CanReportDiagnostics?services:null, authorizePolicy:WindowsPolicyConsent.Apply);

    private async Task<object> AuthorizeKeyDeviceAsync(CancellationToken ct)
    {
        var setup=pendingKeyDevice??throw new InvalidOperationException("请重新验证接入 Key。");
        if(deploying)throw new InvalidOperationException("请等待当前操作完成。");
        if(setup.Switching)
        {
            try
            {
                try{await KeyAccess.DisableAsync(ct);}
                finally{await StopKeyDeviceAsync();}
                if(KeyAccess.Configured)throw new InvalidOperationException("原网关尚未确认解绑，请先点击「重试解绑」查看结果。");
            }
            catch(Exception error)
            {
                KeyEnableDiagnosis.Mark(error,KeyEnablePhase.PreviousBinding);
                throw;
            }
            setup=setup with {Switching=false};
            pendingKeyDevice=setup;
        }
        var control=hostControl??=new WindowsHostControl(dataDirectory);
        if(setup.HostSession is { } target)
            return await AuthorizeKeyHostControlAsync(setup,target,control,ct);
        if(control.Enabled)throw new InvalidOperationException("本机已有控制通道，请先停用后再部署 Key 接入。");
        await StopKeyDeviceAsync();
        deploying=true;
        activeStep="host_enable";
        DesktopKeyAccess.DeviceBinding? device=setup.Existing;
        WindowsDeviceTunnel? tunnel=null;
        bool startedLocal=false;
        var phase=KeyEnablePhase.DeviceRegistration;
        try
        {
            device??=await WindowsDeviceTunnel.PrepareAsync(setup.Remote,ct);
            if(setup.Existing!=null)
                await DesktopKeyAccess.DeviceControlAsync(setup.Remote,
                    new{action="renew",device.DeviceId,device.DeviceProof},ct);
            phase=KeyEnablePhase.LocalSsh;
            var ssh=await control.EnableDeviceAsync(device.PublicKey,ct);
            startedLocal=true;
            phase=KeyEnablePhase.Tunnel;
            tunnel=await WindowsDeviceTunnel.ConnectAsync(setup.Remote,device,ssh.Port,dataDirectory,ct);
            phase=KeyEnablePhase.SshVerification;
            await tunnel.VerifyAsync(ssh,ct);
            var activeTunnel=tunnel;
            var path=new DesktopKeyAccess.DevicePath(()=>activeTunnel.ConnectionProblem(control.Enabled),
                (force,token)=>activeTunnel.CheckReturnAsync(force,control.Enabled,token));
            var result=await KeyAccess.EnableAsync("",ct,setup.Replace,setup.UseSaved,setup,device,devicePath:path);
            keyDeviceTunnel=tunnel;
            tunnel=null;
            pendingKeyDevice=null;
            return result;
        }
        catch(Exception failure)
        {
            KeyEnableDiagnosis.Mark(failure,phase);
            if(tunnel!=null)await tunnel.DisposeAsync();
            if(startedLocal)await control.DisableAsync(CancellationToken.None);
            if(setup.Existing==null&&device!=null)
            {
                try{await DesktopKeyAccess.DeviceControlAsync(setup.Remote,
                    new{action="revoke",device.DeviceId,device.DeviceProof},CancellationToken.None);}
                catch(Exception error) when(error is HttpRequestException or InvalidOperationException or OperationCanceledException){}
            }
            throw;
        }
        finally{deploying=false;activeStep="";}
    }

    private async Task<object> AuthorizeKeyHostControlAsync(DesktopKeyAccess.DeviceSetup setup,SshSession target,
        WindowsHostControl control,CancellationToken ct)
    {
        if(!ReferenceEquals(RequireSession(),target))
            throw new InvalidOperationException("SSH 会话已变更，请重新验证接入 Key。");
        if(control.Enabled&&!control.IsEnabledFor(target))
            throw new InvalidOperationException("现有本机远程控制属于另一台 VPS。请先在本机远程控制中停用它。");
        deploying=true;
        activeStep="host_enable";
        bool startedHere=false;
        var phase=KeyEnablePhase.DeviceCapability;
        try
        {
            if(!await target.CanReuseHostControlForKeyAsync(setup.Remote,ct))
                throw new InvalidOperationException("该 Key 或网关的设备授权已变更，请重新验证接入 Key。");
            phase=KeyEnablePhase.LocalSsh;
            if(!control.Enabled)
            {
                await control.EnableAsync(target,control.DefaultAlias,ct);
                startedHere=true;
            }
            else if(target.HostControlStatus.State!="connected")
                await target.MaintainHostControlForChatAsync(ct);
            var leaseReady=target.CaptureVerifiedHostControl();
            // A workspace switch does not change the Key's verified host or SSH lease.
            bool HostReady()=>control.IsEnabledFor(target)&&leaseReady();
            string hostname=Environment.MachineName.Length<=48?Environment.MachineName:Environment.MachineName[..48];
            phase=KeyEnablePhase.DeviceRegistration;
            var binding=await target.BindPublicGatewayHostAsync(setup.Remote,hostname,ct);
            var device=new DesktopKeyAccess.DeviceBinding(binding.GetProperty("deviceId").GetString()!,
                binding.GetProperty("deviceProof").GetString()!,binding.GetProperty("alias").GetString()!,0,"");
            var result=await KeyAccess.EnableAsync("",ct,setup.Replace,setup.UseSaved,setup,device,hostReady:HostReady,
                devicePath:new(()=>HostReady()?null:target.HostControlStatus.State=="connected"?"本次授权的 SSH 会话已断开，请重新启用接入。":target.HostControlStatus.Message,
                    (force,token)=>target.MaintainHostControlForChatAsync(token,force)));
            if(startedHere)keyStartedHost=target;
            pendingKeyDevice=null;
            return result;
        }
        catch(Exception failure)
        {
            KeyEnableDiagnosis.Mark(failure,phase);
            if(startedHere)await control.DisableAsync(CancellationToken.None);
            throw;
        }
        finally{deploying=false;activeStep="";}
    }

    private async Task StopKeyDeviceAsync()
    {
        if(keyDeviceTunnel is { } tunnel)
        {
            keyDeviceTunnel=null;
            try{await tunnel.DisposeAsync();}
            finally{if(hostControl?.Enabled==true)await hostControl.DisableAsync();}
        }
        if(keyStartedHost is { } target)
        {
            keyStartedHost=null;
            if(hostControl?.IsEnabledFor(target)==true)await hostControl.DisableAsync();
        }
    }

    private async Task<object?> HandleAsync(string operation,JsonElement args,Action<Exception>? observeFailure=null)
    {
        string Read(string key, string fallback = "") => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var value) ? value.GetString() ?? fallback : fallback;
        switch (operation)
        {
            case "bridge.status": claudeBridge??=new ClaudeCodexBridge(dataDirectory);return await claudeBridge.RefreshAsync(lifetime.Token);
            case "bridge.start":
                if(!args.TryGetProperty("thirdPartyAccepted",out var accepted)||!accepted.GetBoolean())throw new InvalidOperationException("请先确认第三方适配器和数据处理说明。");
                if(deploying)throw new InvalidOperationException("请等待当前操作完成。");
                claudeBridge??=new ClaudeCodexBridge(dataDirectory);deploying=true;activeStep="codex_bridge";
                try{return await claudeBridge.StartAsync(RequireSession(),args.GetProperty("port").GetInt32(),Read("model").Trim(),args.TryGetProperty("writable",out var writable)&&writable.GetBoolean(),lifetime.Token);}finally{deploying=false;activeStep="";}
            case "bridge.stop":
                if(deploying)throw new InvalidOperationException("请等待当前操作完成。");deploying=true;activeStep="codex_bridge";
                try{return claudeBridge==null?new ClaudeCodexStatus(false,false,false,18797,"sonnet",false,"未启动"):await claudeBridge.StopAsync(lifetime.Token);}finally{deploying=false;activeStep="";}
            case "desktopKey.connection":return keyAccess?.ConnectionStatus;
            case "desktopKey.mode":
                if (args.ValueKind==JsonValueKind.Object && args.TryGetProperty("enabled",out var apiMode))
                    preferences.SetApiAccessMode(apiMode.GetBoolean());
                return preferences.PrefersApiAccess;
            case "desktopKey.status":
                return await KeyAccess.RestoreAsync(lifetime.Token,
                    interactive:args.TryGetProperty("interactive",out var interactive)&&interactive.ValueKind==JsonValueKind.True);
            case "desktopKey.legacySessions": return await KeyAccess.LegacyHistoryAsync(null, [], lifetime.Token);
            case "desktopKey.restoreLegacySessions":
                return await KeyAccess.LegacyHistoryAsync(Read("context"), args.GetProperty("ids").Deserialize<string[]>() ?? [], lifetime.Token);
            case "desktopKey.list": return await KeyAccess.ListKeysAsync(lifetime.Token);
            case "desktopKey.websiteTrial":
                return await KeyAccess.ImportWebsiteTrialAsync(Read("code"),lifetime.Token);
            case "desktopKey.save":
                await KeyAccess.SaveKeyAsync(Read("key"),Read("name"),lifetime.Token);
                return true;
            case "desktopKey.rename":
                await KeyAccess.RenameKeyAsync(Read("id"),Read("name"),lifetime.Token);
                return true;
            case "desktopKey.forget":
                await KeyAccess.ForgetKeyAsync(Read("id"),lifetime.Token);
                return true;
            case "desktopKey.savedBalance": return await KeyAccess.SavedBalanceAsync(Read("id"),lifetime.Token);
            case "desktopKey.enable":
                pendingKeyDevice=null;
                var keyResult=await KeyAccess.EnableAsync(Read("key"),lifetime.Token,
                    replace:args.TryGetProperty("replace",out var replaceKey)&&replaceKey.ValueKind==JsonValueKind.True,
                    useSaved:args.TryGetProperty("useSaved",out var useSavedKey)&&useSavedKey.ValueKind==JsonValueKind.True,
                    savedId:Read("savedId"),checkDevice:true,deviceSession:!connectionPending&&session?.IsConnected==true&&session.Server!=null?session:null);
                if(keyResult is not DesktopKeyAccess.DeviceSetup setup)return keyResult;
                pendingKeyDevice=setup;
                if(Read("savedId")!=""&&await KeyAccess.HasDeviceConsentAsync(setup.Remote,lifetime.Token))
                    return await AuthorizeKeyDeviceAsync(lifetime.Token);
                var keyHost=setup.HostSession;
                bool existingControl=keyHost!=null&&hostControl?.IsEnabledFor(keyHost)==true;
                return new { requiresDevice=true, reuseControl=keyHost!=null, existingControl,
                    alias=existingControl?keyHost!.HostControlStatus.Alias:setup.Existing?.Alias };
            case "desktopKey.authorizeDevice":
                if(!args.TryGetProperty("riskAccepted",out var deviceConsent)||deviceConsent.ValueKind!=JsonValueKind.True)
                    throw new InvalidOperationException("请先阅读并同意本机远程控制权限说明。");
                return await AuthorizeKeyDeviceAsync(lifetime.Token);
            case "desktopKey.refreshModels": return await KeyAccess.RefreshModelsAsync(lifetime.Token);
            case "desktopKey.balance": return await KeyAccess.ReadBalanceAsync(lifetime.Token);
            case "desktopKey.dashboardBalance":
                return await KeyAccess.DashboardBalanceAsync(lifetime.Token,
                    args.TryGetProperty("refreshSubscription",out var refreshSubscription) && refreshSubscription.ValueKind==JsonValueKind.True);
            case "desktopKey.clearUsageRows": return await KeyAccess.ClearDashboardRowsAsync(Read("snapshotId"),lifetime.Token);
            case "desktopKey.cancelDevice":
                pendingKeyDevice=null;
                return true;
            case "desktopKey.deviceStatus":
                return keyDeviceTunnel?.Status(hostControl?.Enabled==true);
            case "desktopKey.disable":
                pendingKeyDevice=null;
                try{return await KeyAccess.DisableAsync(lifetime.Token);}
                finally{await StopKeyDeviceAsync();}
            case "safeCodeApi.deployWebsite":
                if (deploying) throw new InvalidOperationException("请等待当前部署操作完成。");
                var websiteSession=RequireGatewaySession();
                deploying=true;
                try
                {
                    var website=await websiteSession.DeployWebsiteAsync(lifetime.Token);
                    if (!ReferenceEquals(websiteSession,RequireGatewaySession())) throw new InvalidOperationException("服务器连接已切换，请重新打开网关设置。");
                    WindowsClients.OpenUrl(website.AdminUrl);
                    return new { url=website.Url, port=website.Port };
                }
                finally { deploying=false; }
            case "safeCodeApi.refreshSubscription":
                return await RequireGatewaySession().RefreshPublicGatewaySubscriptionAsync(lifetime.Token);
            case "safeCodeApi.publicStatus":
                return await ReadGatewayStatusAsync(RequireGatewaySession());
            case "safeCodeApi.install":
                if (!args.TryGetProperty("accepted", out var installAccepted) || installAccepted.ValueKind != JsonValueKind.True)
                    throw new InvalidOperationException("请先确认安装 Safe Code API 服务。");
                if(deploying)throw new InvalidOperationException("请等待当前操作完成。");
                var installSession=RequireGatewaySession();
                deploying=true;activeStep="gateway_install";
                try{return await installSession.InstallPublicGatewayAsync(lifetime.Token,
                    args.TryGetProperty("cloudcli",out var cloudcliInstall)?cloudcliInstall:null,
                    args.TryGetProperty("authorizeExisting",out var authorizeExisting) && authorizeExisting.ValueKind==JsonValueKind.True,
                    args.TryGetProperty("useBundled",out var installBundled) && installBundled.ValueKind==JsonValueKind.True);}
                finally{deploying=false;activeStep="";}
            case "safeCodeApi.repair":
                if (!args.TryGetProperty("accepted",out var repairAccepted) || repairAccepted.ValueKind!=JsonValueKind.True)
                    throw new InvalidOperationException("请先确认故障修复范围。");
                if(deploying||gatewayWindow?.Busy==true)throw new InvalidOperationException("请等待当前操作完成。");
                var repairSession=RequireGatewaySession();
                deploying=true;activeStep="gateway_repair";
                try{
                    if(args.TryGetProperty("cleanup",out var cleanup) && cleanup.ValueKind==JsonValueKind.True)
                        return await repairSession.CleanupPublicGatewayAsync(lifetime.Token);
                    return await repairSession.RepairPublicGatewayAsync(
                    args.TryGetProperty("reinstallCloudCLI",out var reinstallCloud) && reinstallCloud.ValueKind==JsonValueKind.True,lifetime.Token,
                    args.TryGetProperty("useBundled",out var repairBundled) && repairBundled.ValueKind==JsonValueKind.True,
                    args.TryGetProperty("updateManagedCloudCLI",out var updateCloud) && updateCloud.ValueKind==JsonValueKind.True);}
                finally{deploying=false;activeStep="";}
            case "safeCodeApi.enablePublic":
                if (!args.TryGetProperty("accepted", out var publicAccepted) || publicAccepted.ValueKind != JsonValueKind.True)
                    throw new InvalidOperationException("请先点击公网网关的「启用」。");
                if(deploying)throw new InvalidOperationException("请等待当前操作完成。");
                return await RequireGatewaySession().EnablePublicGatewayAsync(lifetime.Token);
            case "window.gateway.open":
                bool fromApiAccess = args.TryGetProperty("fromApiAccess", out var apiGateway) && apiGateway.ValueKind == JsonValueKind.True;
                var workspace = RequireGatewaySession(fromApiAccess);
                DesktopKeyAccess.ManagementTarget? issuer = null;
                if (fromApiAccess) issuer = await KeyAccess.RequireManagementGatewayAsync(workspace, backgroundSessions, lifetime.Token);
                else await workspace.RequirePublicGatewayAsync(lifetime.Token);
                if(exitInProgress||installingUpdate||!ReferenceEquals(workspace,RequireGatewaySession(fromApiAccess)))
                    throw new InvalidOperationException("SSH 会话已变更，请重新打开网关管理。");
                if(gatewayWindow!=null && ((openIssuer!=null)!=fromApiAccess ||
                   (openIssuer!=null && (!openIssuer.IsCurrent() || !ReferenceEquals(openIssuer.Session,issuer?.Session)))))
                    throw new InvalidOperationException("请先关闭已打开的网关管理窗口，再从当前入口打开。");
                if(gatewayWindow!=null){gatewayWindow.Activate();return true;}
                var gatewaySession = issuer?.Session ?? workspace;
                var gateway=new GatewayWindow(browser.CoreWebView2.Environment, options=>
                {
                    Task<JsonElement> ManageAsync()
                    {
                        if(installingUpdate||!ReferenceEquals(workspace,RequireGatewaySession())||issuer?.IsCurrent()==false)
                            throw new InvalidOperationException("SSH 会话已变更，请重新打开网关管理。");
                        var request=options.Deserialize<Dictionary<string,JsonElement>>()!;
                        return gatewaySession.ManagePublicGatewayAsync(request,lifetime.Token);
                    }
                    var diagnostic=DiagnosticTrace.GatewayOperation(options);
                    return diagnostic==null?ManageAsync():RunWithDiagnosticAsync(diagnostic,ManageAsync,DiagnosticTrace.IsBackgroundOperation(diagnostic,options));
                }){Owner=this,Icon=Icon};
                gatewayWindow=gateway;
                openIssuer=issuer;
                gateway.Closed+=(_,_)=>{gatewayWindow=null;openIssuer=null;};
                gateway.Show();
                return true;
            case "claudeDesktop.language": return await WindowsClaudeDesktop.LanguageAsync(
                KeyAccess,dataDirectory,Read("action","status"),lifetime.Token);
            case "claudeDesktop.reopen": return await WindowsClaudeDesktop.OpenAsync(KeyAccess,true,lifetime.Token);
            case "claudeDesktop.open": return await WindowsClaudeDesktop.OpenAsync(KeyAccess,false,lifetime.Token);
            case "codex.open": return WindowsClients.OpenCodex();
            case "bridge.copy-config": if(claudeBridge==null)throw new InvalidOperationException("请先启动适配器。");Clipboard.SetText(claudeBridge.Configuration);return true;
            case "bridge.copy-key": if(claudeBridge==null)throw new InvalidOperationException("请先启动适配器。");Clipboard.SetText(claudeBridge.Token);return true;
            case "host.status":
                if(HostControlOnOtherServer)return new HostControlStatus(false,"disabled","","","本机控制正由另一台服务器使用，请先切回该服务器。");
                hostControl??=new WindowsHostControl(dataDirectory);return keyDeviceTunnel?.Status(hostControl.Enabled)??hostControl.Status;
            case "host.enable":
                if(HostControlOnOtherServer)throw new InvalidOperationException("本机控制正由另一台服务器使用，请先切回该服务器。");
                if(!args.TryGetProperty("riskAccepted",out var risk)||!risk.GetBoolean())throw new InvalidOperationException("请先阅读并确认本机远程控制权限说明。");
                if(deploying)throw new InvalidOperationException("请等待当前操作完成。");
                hostControl??=new WindowsHostControl(dataDirectory);deploying=true;activeStep="host_enable";
                try{return await hostControl.EnableAsync(RequireSession(),Read("alias"),lifetime.Token);}finally{deploying=false;activeStep="";}
            case "host.disable":
                if(HostControlOnOtherServer)throw new InvalidOperationException("本机控制正由另一台服务器使用，请先切回该服务器。");
                if(deploying)throw new InvalidOperationException("请等待当前操作完成。");
                if(keyDeviceTunnel!=null)
                {
                    try{await KeyAccess.DisableAsync(lifetime.Token);}
                    finally{await StopKeyDeviceAsync();}
                }
                if(keyAccess?.ReusesHostControl==true)
                {
                    await keyAccess.StopAsync();
                    keyStartedHost=null;
                }
                return hostControl==null?new HostControlStatus(false,"disabled","","","未启用"):await hostControl.DisableAsync(lifetime.Token);
            case "preview.begin":
                if(connectionPending||deploying||maintenanceOperations>0||session?.HasMounts==true||hostControl?.Enabled==true||claudeBridge?.Running==true)throw new InvalidOperationException("请先结束当前操作并卸载目录，再进入开发预览。");
                if(gatewayWindow?.Busy==true)throw new InvalidOperationException("请等待当前密钥操作完成。");
                gatewayWindow?.Close();
                connecting?.Cancel();pendingHostTrust=null;clients.CloseServerClients();session?.Dispose();session=null;return true;
            case "window.resize":
                ResizeForScreen(Read("layout"), args.GetProperty("wide").GetBoolean());
                return true;
            case "window.drag":
                ReleaseCapture(); SendMessage(new System.Windows.Interop.WindowInteropHelper(this).Handle, 0xA1, (IntPtr)2, IntPtr.Zero); return true;
            case "window.minimize":
                if (IsAcceptance) WindowState = WindowState.Minimized;
                else HideMainWindow();
                return true;
            case "window.maximize": WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; return true;
            case "window.close": Close(); return true;
            case "copy": Clipboard.SetText(Read("text")); return true;
            case "services.preferences": return services.Preferences();
            case "services.confirm": return await services.ConfirmConsentAsync();
            case "services.consent": return await services.SetConsentAsync(args.GetProperty("enabled").GetBoolean(),args.TryGetProperty("confirmed",out var consent)&&consent.GetBoolean());
            case "diagnostics.consent": return services.SetDiagnosticConsent(args.GetProperty("enabled").GetBoolean());
            case "feedback.send": await services.SendFeedbackAsync(Read("message"),lifetime.Token);return true;
            case "updates.check": return await services.CheckUpdateAsync(args.TryGetProperty("force",out var force)&&force.GetBoolean(),lifetime.Token);
            case "updates.download":
                downloadedUpdate=await services.DownloadUpdateAsync((done,total)=>{_ = Dispatcher.BeginInvoke(async()=>{if(browser.CoreWebView2!=null&&!lifetime.IsCancellationRequested)await browser.CoreWebView2.ExecuteScriptAsync("window.safeCodeUpdateProgress?.("+done+","+total+")");});},lifetime.Token);return true;
            case "updates.install":
                if(ClientServices.UpdatesDisabled)throw new InvalidOperationException("本地构建已禁用软件更新。");
                if(deploying||maintenanceOperations>0)throw new InvalidOperationException("请等待当前操作完成后安装更新。");
                if(downloadedUpdate==null||!File.Exists(downloadedUpdate.Path))throw new InvalidOperationException("请先下载并校验安装包。");
                installingUpdate=true;
                try{await ClientServices.VerifyInstallerAsync(downloadedUpdate,lifetime.Token);LocalSecrets.CheckpointLogin();if(claudeBridge?.Running==true)await claudeBridge.StopAsync(suspend:true);if(hostControl?.Enabled==true)await hostControl.DisableAsync();if(session?.HasMounts==true)await session.UnmountAsync();await StopKeyDeviceAsync();if(keyAccess!=null)await keyAccess.StopAsync();
                Process.Start(new ProcessStartInfo(downloadedUpdate.Path){UseShellExecute=true});closingApproved=true;Close();return true;}
                catch{installingUpdate=false;throw;}
            case "gateways.resume-settings":
                if(IsAcceptance)return null;
                var remembered=LocalSecrets.Load();
                return remembered!=null&&(claudeBridge?.Preference.Matches(remembered)==true||SshSession.CanResumePublicGateway(dataDirectory,remembered))?remembered:null;
            case "login.restoreAvailable": return LocalSecrets.HasSavedLogin;
            case "login.load": case "login.restoreSaved": return LocalSecrets.Load();
            case "login.servers": return LocalSecrets.Login.List(backgroundSessions.IsConnected);
            case "login.note":
                return LocalSecrets.Login.SetNote(Read("host"), Read("username"), args.GetProperty("port").GetInt32(), Read("note"));
            case "connection.info": return session==null?null:new{host=session.Host,port=session.Port,username=session.LoginUsername};
            case "connection.reauthenticate":
                if(deploying||connectionPending||maintenanceOperations>1)throw new InvalidOperationException("请等待当前操作完成后更新登录密码。");
                var recovering=session??throw new InvalidOperationException("请先登录服务器。");deploying=true;
                try
                {
                    using var recoveryTimeout=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);recoveryTimeout.CancelAfter(TimeSpan.FromSeconds(90));
                    await Task.Run(()=>recovering.ReauthenticateAsync(Read("password"),recoveryTimeout.Token));
                    try{LocalSecrets.Save(new(recovering.Host,recovering.LoginUsername,Read("password"),recovering.Port));}catch{QueueLog("connection","新密码已验证，但登录记忆未能保存，下次请重新填写。");}
                    return new{ready=true,mount=recovering.GetMountStatus()};
                }
                catch(Exception error){throw new InvalidOperationException(ConnectionErrors.Describe(error),error);}
                finally{deploying=false;}
            case "pickFolder": var dialog = new OpenFolderDialog { Title = "选择要挂载到 VPS 的本地目录", InitialDirectory=Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) }; return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
            case "acceptance.capture":
                if(!IsAcceptance)throw new InvalidOperationException("未启用验收模式。");
                string tag=Read("tag");if(tag!="login"&&tag!="notice"&&tag!="deployment"&&tag!="mount"&&tag!="custom"&&tag!="services"&&tag!="loading"&&tag!="error"&&tag!="advanced"&&tag!="trust"&&tag!="resolution"&&tag!="draft"&&tag!="install"&&tag!="folder"&&tag!="maintenance"&&tag!="ip"&&tag!="update"&&tag!="switch")throw new ArgumentException("截图标识无效。");
                await Task.Delay(200);using(var image=File.Create(arguments[2]+"."+tag+".png"))await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png,image);return true;
            case "acceptance.window-sizes":
                if(!IsAcceptance)throw new InvalidOperationException("未启用验收模式。");
                using(var window=new RdpDesktop(new(1024,768))){window.Show();await Task.Delay(150);var small=new{width=window.Width,height=window.Height};window.ApplyResolution(new(1600,900));var large=new{width=window.Width,height=window.Height};if(large.width<=small.width)throw new InvalidOperationException("分辨率增加后窗口未变大。");window.ApplyResolution(new(1024,768));if(window.Width!=small.width||window.Height!=small.height)throw new InvalidOperationException("分辨率减小后窗口未还原。");window.ApplyResolution(new(1920,1080));var area=System.Windows.Forms.Screen.FromControl(window).WorkingArea;if(!area.Contains(window.Bounds))throw new InvalidOperationException("桌面窗口超出工作区。");window.Close();return new{success=true,small,large,screenBoundsRespected=true};}
            case "acceptance.connect-current":
                if(!IsAcceptance||arguments[0]!="--maintenance-acceptance"||supportSettings==null)throw new InvalidOperationException("未启用维护验收。");
                session=new SshSession(dataDirectory);session.Log+=text=>QueueLog(activeStep,text);session.DirectoryLog+=text=>QueueLog("folder",text);
                var inspected=await Task.Run(()=>session.ConnectAsync(supportSettings,key=>key.Fingerprint==supportFingerprint,lifetime.Token));return new{server=inspected,username=supportSettings.Username};
            case "acceptance.hostname":
                if(!IsAcceptance||arguments[0]!="--maintenance-acceptance")throw new InvalidOperationException("未启用维护验收。");return (await RequireSession().ExecuteTextAsync("hostname",lifetime.Token)).Trim();
            case "acceptance.cloud-http":
                if(!IsAcceptance||arguments[0]!="--maintenance-acceptance")throw new InvalidOperationException("未启用维护验收。");uint preview=await RequireSession().ForwardAsync(3001,lifetime.Token);using(var http=new System.Net.Http.HttpClient{Timeout=TimeSpan.FromSeconds(15)}){using var reply=await http.GetAsync("http://127.0.0.1:"+preview,lifetime.Token);return new{status=(int)reply.StatusCode};}
            case "client.verify":
                if(!IsAcceptance)throw new InvalidOperationException("未启用验收模式。");
                return new{nativeSsh=await clients.VerifyNativeSshAsync(RequireSession(),lifetime.Token),desktopLogin=await clients.VerifyDesktopLoginAsync(RequireSession(),lifetime.Token),savedLogin=LocalSecrets.Load()?.Host==RequireSession().Host};
            case "acceptance.done":
                if (!IsAcceptance) throw new InvalidOperationException("当前未启用验收模式。");
                string output = arguments[2]; Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
                File.WriteAllText(output + ".json", args.GetRawText());
                await Task.Delay(400);
                using (var file = File.Create(output + ".png")) await browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, file);
                Environment.ExitCode = args.GetProperty("success").GetBoolean() ? 0 : 1;
                _ = Dispatcher.BeginInvoke(() => Close()); return true;
            case "connection.cancel": connecting?.Cancel();pendingHostTrust=null;return true;
            case "connection.disconnect":
                bool keepSession = args.TryGetProperty("switching", out var switching) && switching.ValueKind == JsonValueKind.True;
                if (keepSession &&
                    (session?.HasMounts == true || BlocksWorkspaceSwitch || claudeBridge?.Running == true))
                    throw new InvalidOperationException("请先停用本机控制和正在运行的本机通道，并安全卸载目录，再切换服务器。");
                if(connectionPending||deploying||maintenanceOperations>0||gatewayWindow?.Busy==true)
                    throw new InvalidOperationException("请等待当前操作完成后再退出登录。");
                exitInProgress=true;
                try
                {
                    if(session is {HasMounts:true} mounted)await mounted.UnmountAsync(lifetime.Token);
                    if(claudeBridge?.Running==true)await claudeBridge.StopAsync(lifetime.Token,suspend:true);
                    if(!keepSession && WorkspaceHostControlEnabled && !HostControlOnOtherServer)
                    {
                        if(keyAccess?.ReusesHostControl==true)await keyAccess.StopAsync();
                        await hostControl!.DisableAsync(lifetime.Token);
                        keyStartedHost=null;
                    }
                    gatewayWindow?.Close();
                    clients.CloseServerClients();
                    if(session is {} leaving)
                    {
                        if(keepSession) backgroundSessions.Park(leaving);
                        else await Task.Run(leaving.Dispose);
                    }
                    session=null;pendingHostTrust=null;gatewayObservation=null;
                    return true;
                }
                finally{exitInProgress=false;}
            case "host.trust":
                if(pendingHostTrust is not {} challenge||challenge.Token!=Read("token"))throw new InvalidOperationException("服务器身份确认已失效，请重新连接。");
                new HostTrustStore(dataDirectory).Accept(challenge.Key);pendingHostTrust=null;return true;
            case "notice.state":
                string noticePath=Path.Combine(dataDirectory,"notice-accepted-v2");bool noticeAccepted=File.Exists(noticePath)||services.NoticeWasConfirmed;if(noticeAccepted&&!File.Exists(noticePath))File.WriteAllText(noticePath,DateTimeOffset.UtcNow.ToString("O"));return new{accepted=noticeAccepted};
            case "notice.accept": File.WriteAllText(Path.Combine(dataDirectory,"notice-accepted-v2"),DateTimeOffset.UtcNow.ToString("O"));return true;
            case "connect":
                if(deploying||maintenanceOperations>0||session?.HasMounts==true||BlocksWorkspaceSwitch||claudeBridge?.Running==true)throw new InvalidOperationException("请先完成任务、停用本机控制，并安全卸载目录，再更换连接。");
                if(connectionPending)throw new InvalidOperationException("连接正在处理中，请稍候。");
                if(gatewayWindow?.Busy==true)throw new InvalidOperationException("请等待当前密钥操作完成。");
                gatewayWindow?.Close();
                connectionPending=true;try{connecting?.Dispose();connecting=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    if(session != null)
                    {
                        if(session.HasHostControl)throw new InvalidOperationException("请先通过「切换服务器」保留原有控制通道。");
                        clients.CloseServerClients();
                        session.Dispose();
                        session=null;
                    }
                    var loginHost = Read("host");
                    var loginUser = Read("username");
                    int sshPort = args.TryGetProperty("port", out var port) ? port.GetInt32() : 22;
                    bool useSaved = args.TryGetProperty("savedProfile", out var savedProfile) && savedProfile.ValueKind == JsonValueKind.True;
                    var settings = useSaved
                        ? LocalSecrets.Login.Find(loginHost, loginUser, sshPort)
                        : new ConnectionSettings(loginHost, loginUser, Read("password"), sshPort);
                    var pooled = await backgroundSessions.TakeAsync(settings, useSaved, connecting.Token);
                    var currentSession = session = pooled ?? new SshSession(dataDirectory);
                    if (pooled == null)
                    {
                        currentSession.Log += line =>
                        {
                            if (!ReferenceEquals(session, currentSession)) return;
                            if(IsAcceptance) File.AppendAllText(arguments[2]+".stage.log","SSH "+line+"\n");
                            QueueLog(activeStep,line);
                        };
                        currentSession.DirectoryLog+=line=>{if(ReferenceEquals(session,currentSession))QueueLog("folder",line);};
                    }
                    var server = pooled?.Server ?? await Task.Run(()=>currentSession.ConnectAsync(settings,
                        host=>acceptanceFingerprint!=null&&acceptanceFingerprint==host.Fingerprint,connecting.Token),connecting.Token);
                    pendingHostTrust=null;
                    var gatewayWarnings=new List<string>();
                    try{LocalSecrets.Save(settings);}
                    catch(Exception error) when(error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
                    {
                        gatewayWarnings.Add("连接已成功，但无法保存本机登录信息。");
                    }
                    if(!IsAcceptance)
                    {
                        deploying=true;
                        try
                        {
                            if(claudeBridge?.Preference is {} bridgePreference&&bridgePreference.Matches(currentSession))
                            {
                                using var restoreDeadline = CancellationTokenSource.CreateLinkedTokenSource(connecting.Token);
                                restoreDeadline.CancelAfter(TimeSpan.FromSeconds(90));
                                try{await RunWithDiagnosticAsync("codex_bridge_restore",()=>claudeBridge.StartAsync(currentSession,bridgePreference.LocalPort,bridgePreference.Model,bridgePreference.Writable,restoreDeadline.Token),background:true);}catch(Exception error){gatewayWarnings.Add("Codex 网关恢复失败："+ConnectionErrors.DescribeOperation(error));}
                            }
                        }
                        finally{deploying=false;}
                    }
                    connecting.Token.ThrowIfCancellationRequested();
                    return new{ready=true,server,gatewayWarnings,reused=pooled!=null};
                }catch(HostTrustRequiredException error){string token=Guid.NewGuid().ToString("N");pendingHostTrust=(token,error.Key);return new{requiresTrust=true,token,key=error.Key};}
                catch(Exception error){
                    pendingHostTrust=null;
                    if(args.TryGetProperty("automatic",out var automatic)&&automatic.ValueKind==JsonValueKind.True&&ConnectionErrors.CanRetry(error)){
                        observeFailure?.Invoke(error);
                        return new{retryable=true,message=ConnectionErrors.Describe(error)};
                    }
                    throw new InvalidOperationException(ConnectionErrors.Describe(error),error);
                }
                finally{connectionPending=false;}

            case "job.resume":
                if(deploying)throw new InvalidOperationException("已有任务正在监控。");deploying=true;activeStep=Read("operation");
                try{return await RequireSession().ResumeJobAsync(Read("jobId"),lifetime.Token);}finally{deploying=false;activeStep="";}
            case "inspect": return await RequireSession().RequestAsync<ServerInfo>("inspect", null, lifetime.Token);
            case "ip.info": return await IpIntelligenceService.QueryAsync(Read("ip"),lifetime.Token);
            case "metrics": return await RequireSession().MeasureNetworkAsync(lifetime.Token);
            case "resources": return await RequireSession().ReadResourceStatsAsync(lifetime.Token);
            case "environment.assess": return await RequireSession().AssessEnvironmentAsync(lifetime.Token);
            case "deploy":
                if(Read("step")=="account"&&claudeBridge?.Running==true)throw new InvalidOperationException("请先停止 Codex 模型适配器，再更新工作账户。");
                if (deploying) throw new InvalidOperationException("另一个任务正在执行，请等待。");
                deploying = true; activeStep = Read("step");
                try
                {
                    var target = RequireSession();
                    var locale = activeStep=="input_remove" ? null : preferences.RequireDeploymentChoices(target);
                    var draft = activeStep=="account" ? preferences.ReadDraft(target) ?? throw new InvalidOperationException("请先保存工作账户设置。") : null;
                    var result = await target.DeployAsync(activeStep, locale, draft?.Username??"workspace", lifetime.Token, draft?.Password??"", draft?.Hostname??"");
                    if(activeStep=="account"&&result.Statuses.GetValueOrDefault("account"))preferences.ClearDraft(target);
                    if (activeStep == "ssh") await target.VerifyWorkspaceKeyAsync(lifetime.Token);
                    return result;
                }
                finally { deploying = false; activeStep = ""; }
            case "folder.create": return await RequireSession().CreateDirectoryAsync(Read("path"),Read("name"),lifetime.Token);
            case "folder.cancel": try{browsing?.Cancel();}catch(ObjectDisposedException){}return true;
            case "folder.list":
                try{browsing?.Cancel();}catch(ObjectDisposedException){}browsing=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                using(var timeout=browsing){timeout.CancelAfter(TimeSpan.FromSeconds(12));try{return await RequireSession().ListDirectoriesAsync(Read("path"),timeout.Token);}catch(Exception error)when(error is OperationCanceledException or Renci.SshNet.Common.SshOperationTimeoutException){throw new TimeoutException("读取目录超时，请检查网络或挂载目录，稍后重试。",error);}}
            case "account.draft.get": return preferences.ReadDraft(RequireSession());
            case "account.change.status": return new{requiresConfirmation=preferences.RequiresAccountConfirmation(RequireSession())};
            case "account.draft.save": preferences.SaveDraft(RequireSession(),new(Read("username"),Read("hostname"),Read("password")));return true;
            case "deployment.settings.get": return preferences.ReadDeploymentChoices(RequireSession());
            case "deployment.locale.save": return preferences.SaveDeploymentLocale(RequireSession(),Read("region"));
            case "desktop.resolution.get": return preferences.ReadResolution();
            case "desktop.resolution.save": var resolution=new DesktopResolution(args.GetProperty("width").GetInt32(),args.GetProperty("height").GetInt32());preferences.SaveResolution(resolution);return clients.ResizeOpenDesktops(resolution);
            case "account": return await RequireSession().RequestAsync<AccountInfo>("account_info", null, lifetime.Token);
            case "desktop": await clients.OpenDesktopAsync(RequireSession(), lifetime.Token,preferences.ReadResolution()); return true;
            case "terminal": await clients.OpenTerminalAsync(RequireSession(), lifetime.Token); return RequireSession().Server;
            case "cloud.install":
                if(deploying)throw new InvalidOperationException("已有任务正在执行，请等待完成。");deploying=true;activeStep="cloud";
                try{return await Task.Run(()=>RequireSession().RequestAsync<ServerInfo>("cloud",null,lifetime.Token));}finally{deploying=false;activeStep="";}
            case "cloud.login":
                return await RequireSession().ReadCloudCliLoginAsync(lifetime.Token);
            case "codexLogin.status" or "codexLogin.start" or "codexLogin.wait" or "codexLogin.cancel":
                return await RequireSession().CodexLoginAsync(operation,Read("attempt"),lifetime.Token);
            case "cloud.open":
                var cloudSession = RequireSession();
                if (cloudSession.Server?.CloudReady != true) throw new InvalidOperationException("请先安装 CloudCLI。");
                if(deploying)throw new InvalidOperationException("请等待当前部署完成后打开 CloudCLI。");
                await cloudSession.RequestAsync<ServerInfo>("cloud_setup",null,lifetime.Token);
                uint cloudPort = await cloudSession.ForwardCloudCliAsync(lifetime.Token);
                WindowsClients.OpenUrl("http://127.0.0.1:" + cloudPort); return true;
            case "cloud.expose":
                if (RequireSession().Server?.CloudReady != true) throw new InvalidOperationException("请先安装 CloudCLI。");
                if (deploying) throw new InvalidOperationException("已有任务正在执行，请等待完成。");
                deploying = true; activeStep = "cloud_public";
                try
                {
                    string host = RequireSession().Host;
                    return await Task.Run(() => RequireSession().RequestAsync<JsonElement>("cloud_public", new { host }, lifetime.Token));
                }
                finally { deploying = false; activeStep = ""; }
            case "mount.settings": return RequireSession().ReadMountMappings();
            case "mount.install":
                if(deploying)throw new InvalidOperationException("已有任务正在执行，请等待完成。");deploying=true;activeStep="mount_install";
                try{return await Task.Run(()=>RequireSession().RequestAsync<ServerInfo>("mount_install",null,lifetime.Token));}finally{deploying=false;activeStep="";}
            case "mount.status": return session?.GetMountStatus()??new MountStatus(0,"idle","未挂载目录",0,0,0,0,0);
            case "mount.status.open": mountTray?.Open(); return true;
            case "mount.apply":
                var mappings=JsonSerializer.Deserialize<List<MountMapping>>(args.GetProperty("mappings"), JsonDefaults.Options) ?? [];
                if(deploying)throw new InvalidOperationException("已有任务正在执行，请等待完成。");deploying=true;activeStep="mount_apply";
                try{return await Task.Run(()=>RequireSession().ApplyMountsAsync(mappings,lifetime.Token));}finally{deploying=false;activeStep="";}
            case "ip.apply":
                if(deploying)throw new InvalidOperationException("已有任务正在执行，请等待完成。");deploying=true;activeStep="ip_policy";
                try
                {
                    var changed=await RequireSession().ApplyIpPolicyAsync(JsonSerializer.Deserialize<IpPolicySettings>(args,JsonDefaults.Options)??throw new ArgumentException("缺少 IP 设置。"),lifetime.Token);
                    try{var saved=LocalSecrets.Load();if(saved!=null)LocalSecrets.Login.Save(saved with{Host=RequireSession().Host,Port=RequireSession().Port}, saved);}catch(Exception){QueueLog(activeStep,"服务器设置已保存；本机连接记忆未能更新，下次请填写新入口。");}
                    return changed;
                }
                finally{deploying=false;activeStep="";}
            case "socks.status":
                return await RequireSession().RequestAsync<SocksEgressStatus>("socks_status",null,lifetime.Token);
            case "socks.probe":
            case "socks.enable":
            case "socks.disable":
                if(deploying)throw new InvalidOperationException("已有任务正在执行，请等待完成。");
                deploying=true;
                try
                {
                    var target=RequireSession();
                    if(operation=="socks.probe")return await target.ProbeSocksEgressAsync(Read("proxyUrl"),lifetime.Token);
                    if(operation=="socks.enable"&&(!args.TryGetProperty("accepted",out var acceptedSocks)||acceptedSocks.ValueKind!=JsonValueKind.True))
                        throw new InvalidOperationException("请先确认整机代理的影响。");
                    return await target.SetSocksEgressAsync(operation=="socks.enable"?Read("proxyUrl"):null,lifetime.Token);
                }
                finally{deploying=false;}
            default: throw new InvalidOperationException("未知客户端操作。");
        }
    }
    private async Task FlushLogsAsync()
    {
        List<object> lines=[];lock(logLock){while(logQueue.Count>0){var item=logQueue.Dequeue();lines.Add(new{step=item.Step,line=item.Line});}}
        if(lines.Count>0&&!lifetime.IsCancellationRequested&&browser.CoreWebView2!=null)try{await browser.CoreWebView2.ExecuteScriptAsync("window.safeCodeNativeLogs?.("+JsonSerializer.Serialize(lines,JsonDefaults.Options)+")");}catch{}
    }
    private void QueueLog(string step,string line)
    {
        lock(logLock)
        {
            string operation=step=="folder"?"directory_list":string.IsNullOrEmpty(step)?"connection":step;
            if(diagnosticTraces.TryGetValue(operation,out var diagnostic)||
                (operation=="connection"&&diagnosticTraces.TryGetValue("gateway_reconnect",out diagnostic)))diagnostic.Observe(line);
            logQueue.Enqueue((step,line));
            while(logQueue.Count>1000)logQueue.Dequeue();
        }
    }
    private bool HostControlOnOtherServer => WorkspaceHostControlEnabled &&
        (session == null || hostControl?.IsEnabledFor(session) != true);
    private bool BlocksWorkspaceSwitch => WorkspaceHostControlEnabled && !HostControlOnOtherServer &&
        keyAccess?.ReusesHostControl != true;
    private bool WorkspaceHostControlEnabled => keyDeviceTunnel == null && hostControl?.Enabled == true;
    private SshSession RequireGatewaySession(bool fromApiAccess = false) => !connectionPending && session?.Server != null
        ? session : throw new InvalidOperationException(fromApiAccess ? DesktopKeyAccess.ManagementLoginRequired : "请先连接服务器。");
    private SshSession RequireSession() => !connectionPending&&session?.IsConnected == true&&session.Server!=null ? session : throw new SshSessionUnavailableException("SSH 连接已断开，请重新连接。");
    private async Task RespondAsync(string id, object? result, string? error)
    {
        if (lifetime.IsCancellationRequested || browser.CoreWebView2 == null) return;
        string json = JsonSerializer.Serialize(new { id, result, error }, JsonDefaults.Options);
        await browser.CoreWebView2.ExecuteScriptAsync("window.safeCodeNativeResponse(" + json + ")");
    }
    private async Task RunAcceptanceAsync(string configPath, string output)
    {
        try
        {
            string ready=await browser.CoreWebView2.ExecuteScriptAsync("Boolean(window.safeCodeNativeReady)");
            if(ready!="true")throw new InvalidOperationException("核心模块未加载，已阻止概念稿模拟逻辑。");
            var config = JsonDocument.Parse(File.ReadAllText(configPath));
            string result = await browser.CoreWebView2.ExecuteScriptAsync("window.safeCodeRunAcceptance(" + config.RootElement.GetRawText() + ")");
            File.WriteAllText(output + ".bootstrap.json", result);
            // 页面通过后续消息完成连接，截图由命令驱动的验收代码触发，凭据不写入图片或结果。
        }
        catch (Exception error) { File.WriteAllText(output + ".error.txt", error.Message); Environment.ExitCode=1; Close(); }
    }
    private const int ShowMaximized = 3;
    private const int RestoreWindow = 9;
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
}
