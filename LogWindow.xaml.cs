using System.Windows;
using System.Windows.Threading;

namespace LfmhUi;

public partial class LogWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public LogWindow()
    {
        InitializeComponent();
        Closed += (_, _) => _timer.Stop();
        _timer.Tick += (_, _) => RefreshLog();
        Loaded += (_, _) =>
        {
            _timer.Start();
            RefreshLog();
        };
    }

    public void RefreshLog()
    {
        try
        {
            var text = AppLog.ReadTail(300);
            LogBox.Text = text;
            LogStatusText.Text = text.Length == 0
                ? "日志文件尚不可用"
                : $"最近 300 行 · {AppLog.FilePath}";
            if (text.Length > 0)
            {
                LogBox.CaretIndex = LogBox.Text.Length;
                LogBox.ScrollToEnd();
            }
        }
        catch (Exception ex)
        {
            LogStatusText.Text = "读取日志失败";
            LogBox.Text = ex.Message;
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        RefreshLog();
        LogStatusText.Text = $"已刷新 · {DateTime.Now:HH:mm:ss}";
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(LogBox.Text);
            LogStatusText.Text = "已复制日志";
        }
        catch
        {
            LogStatusText.Text = "复制失败：剪贴板不可用";
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}