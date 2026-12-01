using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using FastDM.Views;

namespace FastDM;

public partial class App : Application
{
    private const string MutexName = "FastDM_SingleInstance_Mutex_v1";
    private const string PipeName = "FastDM_SingleInstance_Pipe_v1";

    private Mutex? _instanceMutex;
    private CancellationTokenSource? _pipeCts;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool createdNew;
        try
        {
            _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out createdNew);
        }
        catch
        {
            createdNew = true;
        }

        if (!createdNew)
        {
            NotifyExistingInstance();
            Shutdown(0);
            return;
        }

        bool startMinimized = e.Args.Any(a =>
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("/minimized", StringComparison.OrdinalIgnoreCase));

        _mainWindow = new MainWindow(startMinimized);
        MainWindow = _mainWindow;
        if (!startMinimized)
            _mainWindow.Show();

        _pipeCts = new CancellationTokenSource();
        _ = Task.Run(() => ListenForActivationAsync(_pipeCts.Token));
    }

    private static void NotifyExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1500);
            var bytes = Encoding.UTF8.GetBytes("SHOW\n");
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
        }
        catch
        {
            // 忽略旧实例正在退出时的连接失败
        }
    }

    private async Task ListenForActivationAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var cmd = await reader.ReadLineAsync(ct);
                if (string.Equals(cmd?.Trim(), "SHOW", StringComparison.OrdinalIgnoreCase))
                {
                    _ = Dispatcher.BeginInvoke(() => _mainWindow?.RestoreFromTray());
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(200, ct);
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _pipeCts?.Cancel();
            _pipeCts?.Dispose();
        }
        catch { }

        try
        {
            _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
        }
        catch { }

        base.OnExit(e);
    }
}
