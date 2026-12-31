using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace LfmhUi;

public partial class App : System.Windows.Application
{
    private const string InstanceMutexName = @"Local\LFMH.UI.SingleInstance";
    private const string ShowWindowEventName = @"Local\LFMH.UI.ShowWindow";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private Task? _showWindowTask;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppLog.Log("应用程序启动");

        Mutex? mutex = null;
        var isNew = true;
        try
        {
            mutex = new Mutex(true, InstanceMutexName, out isNew);
        }
        catch (AbandonedMutexException)
        {
            AppLog.Log("检测到上一个实例异常退出，尝试接管单实例");
            try
            {
                mutex = new Mutex(true, InstanceMutexName, out isNew);
            }
            catch (Exception ex)
            {
                AppLog.Log("接管单实例失败: " + ex.Message);
            }
        }
        catch (Exception ex)
        {
            AppLog.Log("单实例互斥对象创建失败，继续运行: " + ex.Message);
        }

        if (mutex != null && !isNew)
        {
            AppLog.Log("检测到已有实例，请求唤醒其窗口");
            for (var i = 0; i < 40; i++)
            {
                try
                {
                    using var ev = EventWaitHandle.OpenExisting(ShowWindowEventName);
                    ev.Set();
                    break;
                }
                catch (WaitHandleCannotBeOpenedException)
                {
                    Thread.Sleep(50);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (UnauthorizedAccessException)
                {
                    break;
                }
            }

            mutex.Dispose();
            Shutdown();
            return;
        }

        _instanceMutex = mutex;

        try
        {
            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        }
        catch (Exception ex)
        {
            AppLog.Log("窗口通知事件创建失败: " + ex.Message);
        }

        if (_showWindowEvent != null)
        {
            _showWindowTask = Task.Run(() =>
            {
                while (true)
                {
                    try
                    {
                        if (!_showWindowEvent.WaitOne(1000)) continue;
                    }
                    catch
                    {
                        break;
                    }

                    var app = Current;
                    if (app == null) break;

                    app.Dispatcher.Invoke(() =>
                    {
                        var window = app.Windows.OfType<MainWindow>().FirstOrDefault();
                        if (window == null) return;
                        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                        if (!window.IsVisible) window.Show();
                        window.Activate();
                        AppLog.Log("已从第二个实例请求显示主窗口");
                    });
                }
            });
        }

        try
        {
            _mainWindow = new MainWindow();
            _mainWindow.Show();
            if (e.Args.Contains("--tray-exit", StringComparer.OrdinalIgnoreCase))
                _mainWindow.TestExitAfter(TimeSpan.FromSeconds(15));
        }
        catch (Exception ex)
        {
            AppLog.LogException("主窗口初始化失败", ex);
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _showWindowEvent?.Dispose(); } catch { }
        try { _instanceMutex?.Dispose(); } catch { }
        AppLog.Log("应用程序退出");
        base.OnExit(e);
    }
}