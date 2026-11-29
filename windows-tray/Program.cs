using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Text;
using Microsoft.Win32;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var instanceMutex = new Mutex(true, @"Local\CoachKtoolTray", out var createdNew);
        if (!createdNew) return;

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayContext());
        GC.KeepAlive(instanceMutex);
    }
}

internal sealed class TrayContext : ApplicationContext
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "CoachKtool";
    private const string HealthUrl = "http://127.0.0.1:32145/health";
    private const string DraftPageUrl = "https://coachkarakal.com/drafting";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(1) };
    private static readonly object LogLock = new();

    private readonly NotifyIcon trayIcon;
    private readonly ToolStripMenuItem statusItem;
    private readonly ToolStripMenuItem startupItem;
    private readonly System.Windows.Forms.Timer healthTimer;
    private Process? serviceProcess;
    private bool ownsServiceProcess;
    private bool checkingHealth;

    public TrayContext()
    {
        statusItem = new ToolStripMenuItem("Starting CoachKtool…") { Enabled = false };
        startupItem = new ToolStripMenuItem("Start with Windows")
        {
            Checked = IsStartupEnabled(),
            CheckOnClick = false,
        };
        startupItem.Click += (_, _) => ToggleStartup();

        var menu = new ContextMenuStrip();
        menu.Items.Add(statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Restart companion", null, async (_, _) => await RestartServiceAsync()));
        menu.Items.Add(startupItem);
        menu.Items.Add(new ToolStripMenuItem("Open Coach K drafting page", null, (_, _) => OpenDraftPage()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => ExitThread()));

        trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "CoachKtool · Starting",
            Visible = true,
            ContextMenuStrip = menu,
        };
        trayIcon.DoubleClick += (_, _) => OpenDraftPage();

        healthTimer = new System.Windows.Forms.Timer { Interval = 2500 };
        healthTimer.Tick += async (_, _) => await RefreshStatusAsync();
        healthTimer.Start();
        _ = StartIfNeededAsync();
    }

    private async Task StartIfNeededAsync()
    {
        if (await IsServiceHealthyAsync())
        {
            SetStatus("Local companion is running");
            return;
        }

        try
        {
            StartServiceProcess();
            SetStatus("Starting local companion…");
        }
        catch (Exception error)
        {
            SetStatus("Companion failed to start");
            ShowError(error.Message);
        }
    }

    private async Task RestartServiceAsync()
    {
        if (ownsServiceProcess && serviceProcess is { HasExited: false })
        {
            try { serviceProcess.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            try { await serviceProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (TimeoutException) { }
        }

        if (await IsServiceHealthyAsync())
        {
            SetStatus("Local companion is already running");
            return;
        }

        try
        {
            StartServiceProcess();
            SetStatus("Restarting local companion…");
        }
        catch (Exception error)
        {
            SetStatus("Companion failed to start");
            ShowError(error.Message);
        }
    }

    private void StartServiceProcess()
    {
        var servicePath = ExtractServiceExecutable();
        var process = new Process
        {
            StartInfo = new ProcessStartInfo(servicePath)
            {
                WorkingDirectory = Path.GetDirectoryName(servicePath)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
            EnableRaisingEvents = true,
        };
        process.OutputDataReceived += (_, args) => AppendLog(args.Data);
        process.ErrorDataReceived += (_, args) => AppendLog(args.Data);
        if (!process.Start()) throw new InvalidOperationException("Windows did not start the local companion process.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        serviceProcess = process;
        ownsServiceProcess = true;
    }

    private static string ExtractServiceExecutable()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CoachKtool");
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, "CoachKtool-Service.exe");
        using var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("CoachKtool.Service.exe")
            ?? throw new InvalidOperationException("The bundled local service was not found inside CoachKtool.exe.");
        using var output = File.Create(destination);
        source.CopyTo(output);
        return destination;
    }

    private static async Task<bool> IsServiceHealthyAsync()
    {
        try
        {
            using var response = await Http.GetAsync(HealthUrl);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { return false; }
        catch (TaskCanceledException) { return false; }
    }

    private async Task RefreshStatusAsync()
    {
        if (checkingHealth) return;
        checkingHealth = true;
        try
        {
            if (await IsServiceHealthyAsync())
            {
                SetStatus("Local companion is running");
            }
            else if (ownsServiceProcess && serviceProcess is { HasExited: true })
            {
                SetStatus("Companion stopped · choose Restart companion");
            }
            else
            {
                SetStatus("Waiting for local companion…");
            }
        }
        finally { checkingHealth = false; }
    }

    private void ToggleStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
                ?? throw new InvalidOperationException("Could not open the current-user startup settings.");
            if (IsStartupEnabled())
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
            else
            {
                var executable = EnsureStableStartupCopy();
                key.SetValue(RunValueName, $"\"{executable}\"", RegistryValueKind.String);
            }
            startupItem.Checked = IsStartupEnabled();
            SetStatus(startupItem.Checked ? "Starts with Windows" : "Startup disabled");
        }
        catch (Exception error)
        {
            ShowError(error.Message);
            startupItem.Checked = IsStartupEnabled();
        }
    }

    private static bool IsStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(RunValueName) is string value && !string.IsNullOrWhiteSpace(value);
    }

    private static string EnsureStableStartupCopy()
    {
        var runningPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Could not locate the running CoachKtool executable.");
        var appDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CoachKtool");
        Directory.CreateDirectory(appDirectory);
        var stablePath = Path.Combine(appDirectory, "CoachKtool.exe");
        if (!string.Equals(Path.GetFullPath(runningPath), Path.GetFullPath(stablePath), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(runningPath, stablePath, overwrite: true);
        }
        return stablePath;
    }

    private void SetStatus(string text)
    {
        statusItem.Text = text;
        trayIcon.Text = text.Length <= 63 ? text : text[..60] + "…";
    }

    private void ShowError(string text) => trayIcon.ShowBalloonTip(
        3500, "CoachKtool", text, ToolTipIcon.Error);

    private static void AppendLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CoachKtool");
            Directory.CreateDirectory(directory);
            lock (LogLock)
            {
                File.AppendAllText(Path.Combine(directory, "companion.log"), $"{DateTimeOffset.Now:O} {line}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void OpenDraftPage() => Process.Start(new ProcessStartInfo(DraftPageUrl) { UseShellExecute = true });

    protected override void ExitThreadCore()
    {
        healthTimer.Stop();
        if (ownsServiceProcess && serviceProcess is { HasExited: false })
        {
            try { serviceProcess.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        trayIcon.Visible = false;
        trayIcon.Dispose();
        healthTimer.Dispose();
        serviceProcess?.Dispose();
        base.ExitThreadCore();
    }
}
